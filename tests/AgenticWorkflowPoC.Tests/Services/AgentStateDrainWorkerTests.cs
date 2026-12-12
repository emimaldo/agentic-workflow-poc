using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AgenticWorkflowPoC.Api.Development;
using AgenticWorkflowPoC.Api.Services;
using AgenticWorkflowPoC.Core.Entities;
using AgenticWorkflowPoC.Core.Interfaces;
using AgenticWorkflowPoC.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Registry;
using Xunit;

namespace AgenticWorkflowPoC.Tests.Services
{
    /// <summary>
    /// Chapter 4, consumer side: batching, the resilience pipeline, the dead letter queue and the
    /// "never discard" rule when SQL Server is down. Zero tokens, no database: the store is scripted.
    /// </summary>
    public class AgentStateDrainWorkerTests
    {
        private const string Tenant = "tenant-a";
        private const string Context = """{"amount":12500.00}""";
        private static readonly DateTimeOffset T0 = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);

        [Fact]
        public async Task Drain_WritesOnlyTheNewestStatePerSession_AndKeepsTheSuspensionContext()
        {
            var store = new ScriptedStore();
            var (worker, channel) = CreateWorker(store);
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            await channel.Writer.WriteAsync(Payload(first, WorkflowStage.Suspended, T0, Context));
            await channel.Writer.WriteAsync(Payload(first, WorkflowStage.Approved, T0.AddSeconds(1)));
            await channel.Writer.WriteAsync(Payload(first, WorkflowStage.Processing, T0.AddSeconds(2)));
            await channel.Writer.WriteAsync(Payload(second, WorkflowStage.Completed, T0));

            await RunUntilDrainedAsync(worker, channel);

            Assert.Equal(2, store.UpsertCalls); // three changes of one session, one write
            var stored = await store.GetAsync(Tenant, first);
            Assert.Equal(WorkflowStage.Processing, stored?.Stage);
            Assert.Equal(Context, stored?.ContextJson);
            Assert.Equal(WorkflowStage.Completed, (await store.GetAsync(Tenant, second))?.Stage);
        }

        [Fact]
        public async Task Metrics_CountUpsertResultsAndDeadLetters_PerTenant()
        {
            using var telemetry = new TelemetryCapture();
            var tenant = $"t-{Guid.NewGuid():N}";
            var store = new ScriptedStore { UpsertFailure = call => call == 2 ? new InvalidOperationException("poison") : null };
            var (worker, channel) = CreateWorker(store);
            await channel.Writer.WriteAsync(Payload(Guid.NewGuid(), WorkflowStage.Completed, T0) with { TenantId = tenant });
            await channel.Writer.WriteAsync(Payload(Guid.NewGuid(), WorkflowStage.Completed, T0) with { TenantId = tenant });

            await RunUntilDrainedAsync(worker, channel);

            var upsert = Assert.Single(telemetry.Measurements("agent_state.upserts", tenant));
            Assert.Equal("inserted", upsert.Tag(WorkflowTelemetry.Tags.UpsertResult));
            var deadLetter = Assert.Single(telemetry.Measurements("agent_state.dead_letters", tenant));
            Assert.Equal(nameof(InvalidOperationException), deadLetter.Tag(WorkflowTelemetry.Tags.ErrorType));
        }

        [Fact]
        public async Task TransientFailures_AreRetried_AndNothingIsDeadLettered()
        {
            var store = new ScriptedStore { UpsertFailure = call => call <= 2 ? new TimeoutException() : null };
            var (worker, channel) = CreateWorker(store);
            var session = Guid.NewGuid();
            await channel.Writer.WriteAsync(Payload(session, WorkflowStage.Completed, T0));

            await RunUntilDrainedAsync(worker, channel);

            Assert.Equal(3, store.UpsertCalls);
            Assert.NotNull(await store.GetAsync(Tenant, session));
            Assert.Empty(store.DeadLetters);
        }

        [Fact]
        public async Task NonTransientFailure_GoesToTheDeadLetterQueue_WithoutRetrying()
        {
            var store = new ScriptedStore { UpsertFailure = _ => new InvalidOperationException("never stored") };
            var (worker, channel) = CreateWorker(store);
            var payload = Payload(Guid.NewGuid(), WorkflowStage.Suspended, T0, Context);
            await channel.Writer.WriteAsync(payload);

            await RunUntilDrainedAsync(worker, channel);

            var deadLetter = Assert.Single(store.DeadLetters);
            Assert.Equal(1, store.UpsertCalls);
            Assert.Equal(payload, deadLetter.Payload);
            Assert.Equal(("InvalidOperationException", (int?)null, 1), (deadLetter.ErrorKind, deadLetter.ErrorNumber, deadLetter.Attempts));
        }

        [Fact]
        public async Task ExhaustedRetries_GoToTheDeadLetterQueue()
        {
            var store = new ScriptedStore { UpsertFailure = _ => new TimeoutException() };
            var (worker, channel) = CreateWorker(store);
            await channel.Writer.WriteAsync(Payload(Guid.NewGuid(), WorkflowStage.Completed, T0));

            await RunUntilDrainedAsync(worker, channel);

            var deadLetter = Assert.Single(store.DeadLetters);
            Assert.Equal(5, store.UpsertCalls); // 1 attempt + 4 retries
            Assert.Equal(("TimeoutException", 5), (deadLetter.ErrorKind, deadLetter.Attempts));
        }

        [Fact]
        public async Task SqlServerDown_RetainsTheBatch_BackpressuresProducers_AndPersistsEverythingOnRecovery()
        {
            using var telemetry = new TelemetryCapture();
            var sqlDown = true;
            var store = new ScriptedStore
            {
                UpsertFailure = _ => Volatile.Read(ref sqlDown) ? new TimeoutException() : null,
                DeadLetterFailure = () => Volatile.Read(ref sqlDown) ? new TimeoutException() : null
            };
            var (worker, channel) = CreateWorker(store, capacity: 1);
            var publisher = new ChannelAgentStatePublisher(channel.Writer, NullLogger<ChannelAgentStatePublisher>.Instance);
            var sessions = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
            await worker.StartAsync(CancellationToken.None);

            await publisher.PublishAsync(Payload(sessions[0], WorkflowStage.Completed, T0));
            await WaitUntilAsync(() => store.UpsertCalls >= 10);                              // the worker holds the first payload
            await publisher.PublishAsync(Payload(sessions[1], WorkflowStage.Completed, T0)); // fills the channel
            var blocked = publisher.PublishAsync(Payload(sessions[2], WorkflowStage.Completed, T0)).AsTask();
            await Task.Delay(200);

            Assert.False(blocked.IsCompleted); // backpressure reaches the producer
            Assert.Empty(store.DeadLetters);   // the DLQ is down too: nothing written, nothing discarded
            Assert.Contains(telemetry.Measurements("agent_state.holds", Tenant),
                m => Equals(m.Tag(WorkflowTelemetry.Tags.HoldReason), "dlq_unavailable"));

            Volatile.Write(ref sqlDown, false);
            await blocked.WaitAsync(TimeSpan.FromSeconds(10));
            await worker.StopAsync(CancellationToken.None);

            foreach (var session in sessions)
            {
                Assert.Equal(WorkflowStage.Completed, (await store.GetAsync(Tenant, session))?.Stage);
            }

            Assert.Empty(store.DeadLetters);
        }

        private static (AgentStateDrainWorker Worker, Channel<AgentStatePayload> Channel) CreateWorker(IAgentStateStore store, int capacity = 64)
        {
            var options = new AgentStateOffloadOptions
            {
                RetryBaseDelay = TimeSpan.Zero,
                BreakDuration = TimeSpan.FromMilliseconds(500),
                HoldDelay = TimeSpan.FromMilliseconds(20)
            };
            var services = new ServiceCollection().AddLogging();
            services.AddResiliencePipeline(AgentStateDrainWorker.PipelineName, (pipeline, _) => AgentStateResilience.Configure(pipeline, options));
            var pipelines = services.BuildServiceProvider().GetRequiredService<ResiliencePipelineProvider<string>>();

            var channel = AgentStateChannel.Create(capacity);
            var worker = new AgentStateDrainWorker(
                channel.Reader,
                channel.Writer,
                store,
                pipelines,
                Options.Create(options),
                TimeProvider.System,
                NullLogger<AgentStateDrainWorker>.Instance);
            return (worker, channel);
        }

        /// <summary>
        /// Graceful shutdown: StopAsync completes the channel and waits for the worker to drain what it took.
        /// Since .NET 10, BackgroundService starts ExecuteAsync through Task.Run, and a stop requested before
        /// it starts cancels it outright, so the test first waits for the worker to take the batch.
        /// </summary>
        private static async Task RunUntilDrainedAsync(AgentStateDrainWorker worker, Channel<AgentStatePayload> channel)
        {
            await worker.StartAsync(CancellationToken.None);
            await WaitUntilAsync(() => channel.Reader.Count == 0);
            await worker.StopAsync(CancellationToken.None);
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!condition())
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        private static AgentStatePayload Payload(Guid session, WorkflowStage stage, DateTimeOffset occurredAt, string? context = null) =>
            new(Tenant, session, stage, null, context, occurredAt);

        /// <summary>In-memory store with scripted failures; the call counter starts at 1.</summary>
        private sealed class ScriptedStore : IAgentStateStore
        {
            private readonly InMemoryAgentStateStore _inner = new(TimeProvider.System);
            private int _upsertCalls;

            public Func<int, Exception?> UpsertFailure { get; init; } = _ => null;

            public Func<Exception?> DeadLetterFailure { get; init; } = () => null;

            public int UpsertCalls => Volatile.Read(ref _upsertCalls);

            public System.Collections.Generic.IReadOnlyList<AgentStateDeadLetter> DeadLetters => _inner.DeadLetters;

            public Task<StateUpsertResult> UpsertAsync(AgentStatePayload payload, CancellationToken cancellationToken = default)
            {
                var failure = UpsertFailure(Interlocked.Increment(ref _upsertCalls));
                return failure is null ? _inner.UpsertAsync(payload, cancellationToken) : Task.FromException<StateUpsertResult>(failure);
            }

            public Task DeadLetterAsync(AgentStateDeadLetter deadLetter, CancellationToken cancellationToken = default) =>
                DeadLetterFailure() is { } failure ? Task.FromException(failure) : _inner.DeadLetterAsync(deadLetter, cancellationToken);

            public Task<AgentWorkflowState?> GetAsync(string tenantId, Guid sessionId, CancellationToken cancellationToken = default) =>
                _inner.GetAsync(tenantId, sessionId, cancellationToken);
        }
    }
}
