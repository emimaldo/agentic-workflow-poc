using System;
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

        public async Task<RoutingOutcome> InvokeAsync(Guid sessionId, string prompt, CancellationToken cancellationToken = default)
        {
            if (sessionId == Guid.Empty)
            {
                throw new ArgumentException("A non-empty session id is required.", nameof(sessionId));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(prompt);

            // 0. A session id identifies one operation per tenant: reject reuse before spending any tokens.
            var tenantId = _tenantAccessor.GetCurrentTenantId();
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
                            _timeProvider.GetUtcNow()),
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

        private static RoutingOutcome.Rejected SessionIdAlreadyUsed(Guid sessionId) =>
            new(sessionId, [new RoutingError("SessionIdAlreadyUsed", "This session id was already used; start a new session for a new transfer.")]);

        public async Task<ResumeOutcome> ResumeAsync(Guid sessionId, bool isApproved, CancellationToken cancellationToken = default)
        {
            var tenantId = _tenantAccessor.GetCurrentTenantId();

            var pendingSession = await _hitlSessionRepository.GetAsync(tenantId, sessionId, cancellationToken);
            if (pendingSession is null)
            {
                return new ResumeOutcome.NotFound(sessionId);
            }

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
