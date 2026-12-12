using System.Diagnostics;
using System.Text.Json;
using AgenticWorkflowPoC.Core.Entities;
using AgenticWorkflowPoC.Core.Interfaces;
using AgenticWorkflowPoC.Plugins.Financial;

namespace AgenticWorkflowPoC.Api.Services
{
    public sealed class HitlWorkProcessor
    {
        private static readonly TimeSpan ProcessingLease = TimeSpan.FromMinutes(2);
        private const int MaxAttempts = 3;

        private readonly IHitlSessionRepository _repository;
        private readonly FinancialTransferPlugin _transferPlugin;
        private readonly IAgentStatePublisher _statePublisher;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<HitlWorkProcessor> _logger;

        public HitlWorkProcessor(
            IHitlSessionRepository repository,
            FinancialTransferPlugin transferPlugin,
            IAgentStatePublisher statePublisher,
            TimeProvider timeProvider,
            ILogger<HitlWorkProcessor> logger)
        {
            _repository = repository;
            _transferPlugin = transferPlugin;
            _statePublisher = statePublisher;
            _timeProvider = timeProvider;
            _logger = logger;
        }

        public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken = default)
        {
            var session = await _repository.TryClaimNextApprovedAsync(_timeProvider.GetUtcNow(), ProcessingLease, cancellationToken);
            if (session is null)
            {
                return false;
            }

            using var activity = StartExecutionSpan(session);
            try
            {
                await ExecuteClaimedAsync(session, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                activity?.SetTag(WorkflowTelemetry.Tags.ErrorType, exception.GetType().FullName);
                activity?.SetStatus(ActivityStatusCode.Error);
                throw;
            }

            return true;
        }

        public const string ExecutionSpanName = "workflow execute";

        /// <summary>
        /// Chapter 5: the execution continues the trace of the request that suspended the session (same TraceId,
        /// child of its business span) and links the operator's resume request, which has a trace of its own.
        /// The context comes from SQL, so it also works for a session recovered by the sweep.
        /// </summary>
        private static Activity? StartExecutionSpan(HitlSession session)
        {
            WorkflowTelemetry.TryParseTraceParent(session.SuspendTraceParent, out var parent);
            ActivityLink[]? links = WorkflowTelemetry.TryParseTraceParent(session.ResumeTraceParent, out var resume)
                ? [new ActivityLink(resume)]
                : null;

            var activity = WorkflowTelemetry.Source.StartActivity(ExecutionSpanName, ActivityKind.Internal, parent, links: links);
            activity?.SetTag(WorkflowTelemetry.Tags.TenantId, session.TenantId);
            activity?.SetTag(WorkflowTelemetry.Tags.SessionId, session.SessionId.ToString());
            activity?.SetTag(WorkflowTelemetry.Tags.WorkflowIntent, AgentService.TransferIntent);
            return activity;
        }

        private async Task ExecuteClaimedAsync(HitlSession session, CancellationToken cancellationToken)
        {
            // A reclaimed lease publishes Processing again; the later OccurredAt wins within the generation.
            await PublishAsync(session, WorkflowStage.Processing, null, cancellationToken);

            EnrichedTransferCommand? command;
            try
            {
                command = JsonSerializer.Deserialize<EnrichedTransferCommand>(session.SerializedContext);
            }
            catch (JsonException exception)
            {
                _logger.LogError(exception, "HITL session {SessionId} has an invalid stored context.", session.SessionId);
                await TransitionAsync(session, HitlSessionStatus.Failed, cancellationToken);
                return;
            }

            if (command is null)
            {
                _logger.LogError("HITL session {SessionId} has an empty stored context.", session.SessionId);
                await TransitionAsync(session, HitlSessionStatus.Failed, cancellationToken);
                return;
            }

            // Defense in depth: the stored context must belong to the tenant that owns the session row.
            if (!string.Equals(command.TenantId, session.TenantId, StringComparison.Ordinal))
            {
                _logger.LogCritical(
                    "HITL session {SessionId} context does not match its tenant; refusing to execute.",
                    session.SessionId);
                await TransitionAsync(session, HitlSessionStatus.Failed, cancellationToken);
                return;
            }

            if (session.ExecutionAttempts > MaxAttempts)
            {
                await FinalizeExhaustedAsync(session, command, cancellationToken);
                return;
            }

            try
            {
                // No LLM here: the immutable context is re-evaluated deterministically by the plugin.
                var outcome = await _transferPlugin.ExecuteApprovedTransferAsync(session.SessionId, command, cancellationToken);

                if (outcome.Kind == TransferOutcomeKind.Completed)
                {
                    await TransitionAsync(session, HitlSessionStatus.Completed, cancellationToken);
                    return;
                }

                // Bounded Re-evaluation failed: the domain changed since approval. Terminal, nothing executed.
                var reason = $"{outcome.RejectionCode}: {outcome.Message}";
                if (await _repository.TryInvalidateAsync(
                        session.TenantId,
                        session.SessionId,
                        reason.Length <= 200 ? reason : reason[..200],
                        cancellationToken))
                {
                    Activity.Current?.SetTag(WorkflowTelemetry.Tags.ExecutionOutcome, nameof(HitlSessionStatus.Invalidated));
                    Activity.Current?.SetTag(WorkflowTelemetry.Tags.RejectionCode, outcome.RejectionCode?.ToString());
                    await PublishAsync(session, WorkflowStage.Invalidated, outcome.RejectionCode?.ToString(), cancellationToken);
                }
                else
                {
                    _logger.LogWarning("HITL session {SessionId} could not be invalidated.", session.SessionId);
                }

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // Retried after the lease expires: the span shows the failed attempt, the type only.
                Activity.Current?.SetTag(WorkflowTelemetry.Tags.ErrorType, exception.GetType().FullName);
                Activity.Current?.SetStatus(ActivityStatusCode.Error);
                _logger.LogError(
                    exception,
                    "Attempt {Attempt}/{MaxAttempts} failed for approved HITL session {SessionId}.",
                    session.ExecutionAttempts,
                    MaxAttempts,
                    session.SessionId);

                // Backoff: leave the session in Processing. It is retried only after its lease expires
                // and the worker's sweep reclaims it, so a transient outage (failover, deadlock, network
                // blip) cannot burn every attempt in a tight loop. Execution is idempotent by operation id,
                // so a retry after an effect that did commit completes without a second debit.
                // After the last attempt, the next reclaim settles the final status against the ledger.
                return;
            }
        }

        /// <summary>
        /// All attempts are spent. The final status comes from the ledger, never from the error count:
        /// an attempt may have committed the debit and then failed before recording Completed, and a
        /// session must never report Failed for money that actually moved.
        /// </summary>
        private async Task FinalizeExhaustedAsync(
            HitlSession session,
            EnrichedTransferCommand command,
            CancellationToken cancellationToken)
        {
            bool executed;
            try
            {
                executed = await _transferPlugin.HasExecutedAsync(session.SessionId, command, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Cannot verify the ledger right now: stay in Processing and decide on the next reclaim.
                _logger.LogError(exception, "Could not verify the ledger for exhausted HITL session {SessionId}.", session.SessionId);
                return;
            }

            if (executed)
            {
                _logger.LogWarning(
                    "HITL session {SessionId} exhausted its attempts but the transfer had executed; marking Completed.",
                    session.SessionId);
                await TransitionAsync(session, HitlSessionStatus.Completed, cancellationToken);
                return;
            }

            _logger.LogError("HITL session {SessionId} exhausted its processing attempts.", session.SessionId);
            await TransitionAsync(session, HitlSessionStatus.Failed, cancellationToken);
        }

        private async Task TransitionAsync(
            HitlSession session,
            HitlSessionStatus nextStatus,
            CancellationToken cancellationToken)
        {
            var transitioned = await _repository.TryTransitionAsync(
                session.TenantId,
                session.SessionId,
                HitlSessionStatus.Processing,
                nextStatus,
                cancellationToken);
            if (!transitioned)
            {
                _logger.LogWarning(
                    "HITL session {SessionId} could not transition from Processing to {Status}.",
                    session.SessionId,
                    nextStatus);
                return;
            }

            Activity.Current?.SetTag(WorkflowTelemetry.Tags.ExecutionOutcome, nextStatus.ToString());
            var stage = nextStatus switch
            {
                HitlSessionStatus.Completed => WorkflowStage.Completed,
                HitlSessionStatus.Failed => WorkflowStage.Failed,
                _ => throw new ArgumentOutOfRangeException(nameof(nextStatus), nextStatus, "Not a terminal worker status.")
            };
            await PublishAsync(session, stage, null, cancellationToken);
        }

        private ValueTask PublishAsync(HitlSession session, WorkflowStage stage, string? outcomeCode, CancellationToken cancellationToken) =>
            _statePublisher.PublishAsync(
                new AgentStatePayload(session.TenantId, session.SessionId, stage, outcomeCode, null, _timeProvider.GetUtcNow()),
                cancellationToken);
    }
}
