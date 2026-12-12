using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AgenticWorkflowPoC.Api.Models;
using AgenticWorkflowPoC.Api.Security;
using AgenticWorkflowPoC.Core.Entities;
using AgenticWorkflowPoC.Core.Interfaces;
using AgenticWorkflowPoC.Plugins;
using AgenticWorkflowPoC.Plugins.Financial;
using Microsoft.Extensions.Logging;

namespace AgenticWorkflowPoC.Api.Services
{
    /// <summary>
    /// Deterministic router: LLM extraction → validation → C# domain plugin → closed outcome.
    /// </summary>
    public class AgentService : IAgentService
    {
        private readonly IExtractionValidator<EnrichedTransferCommand> _validator;
        private readonly FinancialTransferPlugin _transferPlugin;
        private readonly IHitlState _hitlState;
        private readonly IHitlSessionRepository _hitlSessionRepository;
        private readonly ITenantAccessor _tenantAccessor;
        private readonly ChannelWriter<ResumedWorkflowEvent> _resumeSignals;
        private readonly IAgentStatePublisher _statePublisher;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<AgentService> _logger;

        public AgentService(
            IExtractionValidator<EnrichedTransferCommand> validator,
            FinancialTransferPlugin transferPlugin,
            IHitlState hitlState,
            IHitlSessionRepository hitlSessionRepository,
            ITenantAccessor tenantAccessor,
            ChannelWriter<ResumedWorkflowEvent> resumeSignals,
            IAgentStatePublisher statePublisher,
            TimeProvider timeProvider,
            ILogger<AgentService> logger)
        {
            _validator = validator;
            _transferPlugin = transferPlugin;
            _hitlState = hitlState;
            _hitlSessionRepository = hitlSessionRepository;
            _tenantAccessor = tenantAccessor;
            _resumeSignals = resumeSignals;
            _statePublisher = statePublisher;
            _timeProvider = timeProvider;
            _logger = logger;
        }

        public const string InvokeSpanName = "workflow transfer";
        public const string ResumeSpanName = "workflow resume";
        public const string TransferIntent = "transfer";

        public async Task<RoutingOutcome> InvokeAsync(Guid sessionId, string prompt, CancellationToken cancellationToken = default)
        {
            if (sessionId == Guid.Empty)
            {
                throw new ArgumentException("A non-empty session id is required.", nameof(sessionId));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(prompt);

            // Business span (Chapter 5): who, which session and which closed outcome. Never the prompt.
            var tenantId = _tenantAccessor.GetCurrentTenantId();
            using var activity = StartWorkflowSpan(InvokeSpanName, tenantId, sessionId);
            try
            {
                var outcome = await InvokeCoreAsync(tenantId, sessionId, prompt, cancellationToken);
                RecordOutcome(activity, tenantId, outcome);
                return outcome;
            }
            catch (Exception exception)
            {
                MarkFailed(activity, exception);
                throw;
            }
        }

        private async Task<RoutingOutcome> InvokeCoreAsync(
            string tenantId,
            Guid sessionId,
            string prompt,
            CancellationToken cancellationToken)
        {
            // 0. A session id identifies one operation per tenant: reject reuse before spending any tokens.
            if (await _hitlSessionRepository.GetAsync(tenantId, sessionId, cancellationToken) is not null)
            {
                return SessionIdAlreadyUsed(sessionId);
            }

            // 1. LLM as a pure parser, intercepted by the deterministic validator.
            var extraction = await _validator.ExtractAndValidateAsync(prompt, cancellationToken);
            if (!extraction.IsValid)
            {
                var errors = extraction.Errors.Select(e => new RoutingError(e.Code.ToString(), e.Message)).ToArray();
                await PublishStateAsync(tenantId, sessionId, WorkflowStage.Rejected, errors[0].Code, contextJson: null, cancellationToken);
                return new RoutingOutcome.Rejected(sessionId, errors);
            }

            var command = extraction.Data;

            // 2. C# owns execution and routing.
            var outcome = await _transferPlugin.ExecuteTransferAsync(sessionId, command, cancellationToken);

            switch (outcome.Kind)
            {
                case TransferOutcomeKind.Completed:
                    _logger.LogInformation("Transfer completed for SessionId={SessionId}", sessionId);
                    await PublishStateAsync(
                        command.TenantId, sessionId, WorkflowStage.Completed, null, JsonSerializer.Serialize(command), cancellationToken);
                    return new RoutingOutcome.Completed(sessionId, outcome.Message);

                case TransferOutcomeKind.Rejected:
                    var rejectionCode = outcome.RejectionCode?.ToString() ?? "DomainRejected";
                    await PublishStateAsync(command.TenantId, sessionId, WorkflowStage.Rejected, rejectionCode, contextJson: null, cancellationToken);
                    return new RoutingOutcome.Rejected(sessionId, [new RoutingError(rejectionCode, outcome.Message)]);

                case TransferOutcomeKind.RequiresApproval when _hitlState is { IsSuspended: true, Context: { } context }:
                    // 3. Persist the immutable suspended context BEFORE releasing the HTTP thread with 202.
                    //    This write stays synchronous (Chapter 4, 4.2): it is the source of truth for the approval.
                    var serializedContext = JsonSerializer.Serialize(context, context.GetType());
                    var created = await _hitlSessionRepository.TryCreatePendingAsync(
                        new HitlSession(
                            sessionId,
                            command.TenantId,
                            _hitlState.Reason,
                            serializedContext,
                            HitlSessionStatus.PendingReview,
                            _timeProvider.GetUtcNow(),
                            // Chapter 5: the worker's execution continues this trace hours later.
                            SuspendTraceParent: Activity.Current?.Id),
                        cancellationToken);
                    if (!created)
                    {
                        // A concurrent request with the same session id won the insert.
                        return SessionIdAlreadyUsed(sessionId);
                    }

                    _logger.LogWarning("Transfer suspended for SessionId={SessionId}: {Reason}", sessionId, _hitlState.Reason);
                    await PublishStateAsync(
                        command.TenantId, sessionId, WorkflowStage.Suspended, null, serializedContext, cancellationToken);
                    return new RoutingOutcome.Suspended(sessionId, command.TenantId, _hitlState.Reason);

                default:
                    throw new InvalidOperationException("The plugin required approval without setting the HITL state.");
            }
        }

        /// <summary>
        /// Offloads the projection update (Chapter 4). Not called for <see cref="SessionIdAlreadyUsed"/>:
        /// that rejection belongs to the request, not to the session that already owns the id.
        /// </summary>
        private ValueTask PublishStateAsync(
            string tenantId,
            Guid sessionId,
            WorkflowStage stage,
            string? outcomeCode,
            string? contextJson,
            CancellationToken cancellationToken) =>
            _statePublisher.PublishAsync(
                new AgentStatePayload(tenantId, sessionId, stage, outcomeCode, contextJson, _timeProvider.GetUtcNow()),
                cancellationToken);

        private static Activity? StartWorkflowSpan(string name, string tenantId, Guid sessionId)
        {
            var activity = WorkflowTelemetry.Source.StartActivity(name);
            activity?.SetTag(WorkflowTelemetry.Tags.TenantId, tenantId);
            activity?.SetTag(WorkflowTelemetry.Tags.SessionId, sessionId.ToString());
            activity?.SetTag(WorkflowTelemetry.Tags.WorkflowIntent, TransferIntent);
            return activity;
        }

        private static void RecordOutcome(Activity? activity, string tenantId, RoutingOutcome outcome)
        {
            var (name, rejectionCode) = outcome switch
            {
                RoutingOutcome.Completed => (WorkflowTelemetry.Outcomes.Completed, null),
                RoutingOutcome.Suspended => (WorkflowTelemetry.Outcomes.Suspended, null),
                RoutingOutcome.Rejected rejected => (WorkflowTelemetry.Outcomes.Rejected, rejected.Errors.FirstOrDefault()?.Code),
                _ => throw new UnreachableException()
            };

            activity?.SetTag(WorkflowTelemetry.Tags.WorkflowOutcome, name);
            if (rejectionCode is not null)
            {
                activity?.SetTag(WorkflowTelemetry.Tags.RejectionCode, rejectionCode);
            }

            WorkflowTelemetry.WorkflowOutcomes.Add(
                1,
                new KeyValuePair<string, object?>(WorkflowTelemetry.Tags.TenantId, tenantId),
                new KeyValuePair<string, object?>(WorkflowTelemetry.Tags.WorkflowOutcome, name));
        }

        private static void LinkTo(Activity? activity, string? traceParent)
        {
            if (activity is not null && WorkflowTelemetry.TryParseTraceParent(traceParent, out var context))
            {
                activity.AddLink(new ActivityLink(context));
            }
        }

        private static void MarkFailed(Activity? activity, Exception exception)
        {
            activity?.SetTag(WorkflowTelemetry.Tags.ErrorType, exception.GetType().FullName);
            activity?.SetStatus(ActivityStatusCode.Error);
        }

        private static RoutingOutcome.Rejected SessionIdAlreadyUsed(Guid sessionId) =>
            new(sessionId, [new RoutingError("SessionIdAlreadyUsed", "This session id was already used; start a new session for a new transfer.")]);

        public async Task<ResumeOutcome> ResumeAsync(Guid sessionId, bool isApproved, CancellationToken cancellationToken = default)
        {
            var tenantId = _tenantAccessor.GetCurrentTenantId();
            using var activity = StartWorkflowSpan(ResumeSpanName, tenantId, sessionId);
            try
            {
                var outcome = await ResumeCoreAsync(tenantId, sessionId, isApproved, cancellationToken);
                activity?.SetTag(WorkflowTelemetry.Tags.ResumeOutcome, outcome.GetType().Name);
                return outcome;
            }
            catch (Exception exception)
            {
                MarkFailed(activity, exception);
                throw;
            }
        }

        private async Task<ResumeOutcome> ResumeCoreAsync(
            string tenantId,
            Guid sessionId,
            bool isApproved,
            CancellationToken cancellationToken)
        {

            var pendingSession = await _hitlSessionRepository.GetAsync(tenantId, sessionId, cancellationToken);
            if (pendingSession is null)
            {
                return new ResumeOutcome.NotFound(sessionId);
            }

            // Chapter 5: the operator's request has its own trace, linked to the one that suspended the session.
            LinkTo(Activity.Current, pendingSession.SuspendTraceParent);

            if (pendingSession.Status != HitlSessionStatus.PendingReview)
            {
                return new ResumeOutcome.AlreadyResolved(sessionId, pendingSession.Status);
            }

            // The resume signal is a hint, not an authorization: the state transition is persisted
            // atomically (compare-and-set) and execution happens later, after re-evaluation.
            var resolvedStatus = isApproved ? HitlSessionStatus.Approved : HitlSessionStatus.Rejected;
            var transitioned = await _hitlSessionRepository.TryResolveAsync(
                tenantId,
                sessionId,
                resolvedStatus,
                _tenantAccessor.GetCurrentSubjectId(),
                _timeProvider.GetUtcNow(),
                Activity.Current?.Id,
                cancellationToken);

            if (!transitioned)
            {
                var current = await _hitlSessionRepository.GetAsync(tenantId, sessionId, cancellationToken);
                return new ResumeOutcome.AlreadyResolved(sessionId, current?.Status ?? resolvedStatus);
            }

            if (!isApproved)
            {
                await PublishStateAsync(tenantId, sessionId, WorkflowStage.RejectedByOperator, null, null, cancellationToken);
                return new ResumeOutcome.RejectedByOperator(sessionId);
            }

            await PublishStateAsync(tenantId, sessionId, WorkflowStage.Approved, null, null, cancellationToken);

            // SQL first, signal second. If this write is lost (crash, cancelled request), the worker's
            // periodic sweep still picks the approved session up from the durable queue.
            await _resumeSignals.WriteAsync(new ResumedWorkflowEvent(tenantId, sessionId), cancellationToken);
            return new ResumeOutcome.Queued(sessionId, tenantId);
        }
    }
}
