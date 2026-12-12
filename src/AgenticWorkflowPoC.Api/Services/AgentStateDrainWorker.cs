using System.Threading.Channels;
using AgenticWorkflowPoC.Core.Entities;
using AgenticWorkflowPoC.Core.Interfaces;
using AgenticWorkflowPoC.Infrastructure.Persistence;
using Microsoft.Extensions.Options;
using Polly;
using Polly.CircuitBreaker;
using Polly.Registry;
using Polly.Retry;
using Polly.Timeout;

namespace AgenticWorkflowPoC.Api.Services
{
    /// <summary>
    /// Single consumer of the state channel (Chapter 4, 4.4). Drains it in batches, keeps only the newest
    /// payload per session, and persists each one through a resilience pipeline. A payload that cannot be
    /// written goes to the dead letter queue; if the dead letter queue cannot be written either (SQL Server
    /// is down), the batch is retained and the channel is not read until SQL Server answers again, so the
    /// backpressure reaches the producers and nothing is discarded.
    /// </summary>
    public sealed class AgentStateDrainWorker : BackgroundService
    {
        public const string PipelineName = "agent-state-upsert";

        private readonly ChannelReader<AgentStatePayload> _reader;
        private readonly ChannelWriter<AgentStatePayload> _writer;
        private readonly IAgentStateStore _store;
        private readonly ResiliencePipeline _pipeline;
        private readonly AgentStateOffloadOptions _options;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<AgentStateDrainWorker> _logger;

        // Cancelled only when the host's shutdown timeout expires: stopping the host first completes the
        // channel and lets the worker drain what is already in it.
        private readonly CancellationTokenSource _hardStop = new();

        public AgentStateDrainWorker(
            ChannelReader<AgentStatePayload> reader,
            ChannelWriter<AgentStatePayload> writer,
            IAgentStateStore store,
            ResiliencePipelineProvider<string> pipelines,
            IOptions<AgentStateOffloadOptions> options,
            TimeProvider timeProvider,
            ILogger<AgentStateDrainWorker> logger)
        {
            _reader = reader;
            _writer = writer;
            _store = store;
            _pipeline = pipelines.GetPipeline(PipelineName);
            _options = options.Value;
            _timeProvider = timeProvider;
            _logger = logger;
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            // Producers that publish from now on get a logged drop (the source of truth is already committed).
            _writer.TryComplete();
            await using var hardStop = cancellationToken.Register(_hardStop.Cancel);
            await base.StopAsync(cancellationToken);
        }

        public override void Dispose()
        {
            _hardStop.Dispose();
            base.Dispose();
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var token = _hardStop.Token;
            var batch = new List<AgentStatePayload>(_options.BatchSize);
            try
            {
                // Ends when the channel is completed (graceful shutdown) and fully drained.
                while (await _reader.WaitToReadAsync(token))
                {
                    batch.Clear();
                    while (batch.Count < _options.BatchSize && _reader.TryRead(out var payload))
                    {
                        batch.Add(payload);
                    }

                    WorkflowTelemetry.StateChannelDepth.Add(-batch.Count);

                    foreach (var payload in Coalesce(batch))
                    {
                        await PersistAsync(payload, token);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _logger.LogWarning("Shutdown timeout reached; workflow-state payloads still in memory were not persisted.");
            }
        }

        /// <summary>
        /// N changes of one session in a batch become one upsert: the newest by the same fencing rule as
        /// the T-SQL. The context travels only with the first stage, so the winner inherits it.
        /// </summary>
        internal static IEnumerable<AgentStatePayload> Coalesce(IReadOnlyCollection<AgentStatePayload> batch) =>
            batch
                .GroupBy(p => (p.TenantId, p.SessionId))
                .Select(group =>
                {
                    var newest = group.Aggregate((best, p) => p.Supersedes(best.Generation, best.OccurredAt) ? p : best);
                    return newest.ContextJson is not null
                        ? newest
                        : newest with { ContextJson = group.LastOrDefault(p => p.ContextJson is not null).ContextJson };
                });

        private async Task PersistAsync(AgentStatePayload payload, CancellationToken token)
        {
            while (true)
            {
                var attempts = 0;
                try
                {
                    var result = await _pipeline.ExecuteAsync(
                        async ct =>
                        {
                            attempts++;
                            return await _store.UpsertAsync(payload, ct);
                        },
                        token);

                    WorkflowTelemetry.StateUpserts.Add(
                        1,
                        new KeyValuePair<string, object?>(WorkflowTelemetry.Tags.TenantId, payload.TenantId),
                        new KeyValuePair<string, object?>(WorkflowTelemetry.Tags.UpsertResult, result.ToString().ToLowerInvariant()));

                    if (result == StateUpsertResult.Stale)
                    {
                        _logger.LogDebug(
                            "Stale state for session {SessionId} fenced out (generation {Generation}).",
                            payload.SessionId,
                            payload.Generation);
                    }

                    return;
                }
                catch (BrokenCircuitException)
                {
                    RecordHold(payload, "circuit_open");
                    // SQL Server looks down: not this payload's fault. Hold it, and with it the channel.
                    _logger.LogWarning("State store circuit is open; holding the batch.");
                    await Task.Delay(_options.HoldDelay, _timeProvider, token);
                    continue;
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    if (await TryDeadLetterAsync(payload, exception, attempts, token))
                    {
                        return;
                    }

                    await Task.Delay(_options.HoldDelay, _timeProvider, token);
                }
            }
        }

        private async Task<bool> TryDeadLetterAsync(AgentStatePayload payload, Exception failure, int attempts, CancellationToken token)
        {
            var deadLetter = new AgentStateDeadLetter(
                payload,
                failure.GetType().Name,
                (failure as Microsoft.Data.SqlClient.SqlException)?.Number,
                attempts,
                _timeProvider.GetUtcNow());

            try
            {
                await _store.DeadLetterAsync(deadLetter, token);
                WorkflowTelemetry.StateDeadLetters.Add(
                    1,
                    new KeyValuePair<string, object?>(WorkflowTelemetry.Tags.TenantId, payload.TenantId),
                    new KeyValuePair<string, object?>(WorkflowTelemetry.Tags.ErrorType, deadLetter.ErrorKind));
                _logger.LogError(
                    "State for session {SessionId} (generation {Generation}) dead-lettered after {Attempts} attempt(s): {ErrorKind} {ErrorNumber}.",
                    payload.SessionId,
                    payload.Generation,
                    attempts,
                    deadLetter.ErrorKind,
                    deadLetter.ErrorNumber);
                return true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
            {
                // Neither the table nor its fallback can be written: SQL Server is unreachable. Retain the batch.
                RecordHold(payload, "dlq_unavailable");
                _logger.LogCritical(
                    "Dead letter queue unavailable ({ErrorKind}); holding state for session {SessionId} (generation {Generation}).",
                    exception.GetType().Name,
                    payload.SessionId,
                    payload.Generation);
                return false;
            }
        }

        private static void RecordHold(AgentStatePayload payload, string reason) =>
            WorkflowTelemetry.StateHolds.Add(
                1,
                new KeyValuePair<string, object?>(WorkflowTelemetry.Tags.TenantId, payload.TenantId),
                new KeyValuePair<string, object?>(WorkflowTelemetry.Tags.HoldReason, reason));
    }

    public static class AgentStateResilience
    {
        /// <summary>
        /// Retry (exponential, jitter) around a circuit breaker around a per-attempt timeout. Only transient
        /// failures are retried or counted by the breaker; an open circuit is not retried here, the worker
        /// holds the batch instead.
        /// </summary>
        public static ResiliencePipelineBuilder Configure(ResiliencePipelineBuilder builder, AgentStateOffloadOptions options)
        {
            var transient = new PredicateBuilder()
                .Handle<Exception>(SqlTransientErrors.IsTransient)
                .Handle<TimeoutRejectedException>();

            return builder
                .AddRetry(new RetryStrategyOptions
                {
                    ShouldHandle = transient,
                    MaxRetryAttempts = options.MaxRetryAttempts,
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,
                    Delay = options.RetryBaseDelay
                })
                .AddCircuitBreaker(new CircuitBreakerStrategyOptions
                {
                    ShouldHandle = transient,
                    FailureRatio = 0.5,
                    MinimumThroughput = 10,
                    SamplingDuration = TimeSpan.FromSeconds(30),
                    BreakDuration = options.BreakDuration
                })
                .AddTimeout(options.AttemptTimeout);
        }
    }
}
