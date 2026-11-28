using System;

namespace AgenticWorkflowPoC.Core.Entities
{
    /// <summary>Lifecycle stages of a workflow session, as projected into <c>dbo.AgentWorkflowStates</c>.</summary>
    public enum WorkflowStage
    {
        Suspended,
        Approved,
        RejectedByOperator,
        Processing,
        Completed,
        Rejected,
        Invalidated,
        Failed
    }

    /// <summary>
    /// Immutable workflow-state change offloaded from the request path (Chapter 4). It carries its own
    /// <see cref="TenantId"/>, so the consumer never infers the tenant from anything but the payload.
    /// It never carries the user prompt or raw model output: <see cref="ContextJson"/> is the command
    /// that already passed <c>IExtractionValidator</c>.
    /// </summary>
    public readonly record struct AgentStatePayload(
        string TenantId,
        Guid SessionId,
        WorkflowStage Stage,
        string? OutcomeCode,
        string? ContextJson,
        DateTimeOffset OccurredAt)
    {
        /// <summary>
        /// Fencing token. It comes from the lifecycle, not from a shared counter: producers on different
        /// threads (the request and the HITL worker) cannot agree on a counter, but they agree on the stage.
        /// Ties within a generation are broken by <see cref="OccurredAt"/>.
        /// </summary>
        public int Generation => GenerationOf(Stage);

        public static int GenerationOf(WorkflowStage stage) => stage switch
        {
            WorkflowStage.Suspended => 1,
            WorkflowStage.Approved or WorkflowStage.RejectedByOperator => 2,
            WorkflowStage.Processing => 3,
            WorkflowStage.Completed or WorkflowStage.Rejected or WorkflowStage.Invalidated or WorkflowStage.Failed => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "Unknown workflow stage.")
        };

        /// <summary>True when this payload must replace the stored state (same fencing rule as the T-SQL upsert).</summary>
        public bool Supersedes(int currentGeneration, DateTimeOffset currentOccurredAt) =>
            Generation > currentGeneration || (Generation == currentGeneration && OccurredAt > currentOccurredAt);
    }

    /// <summary>The persisted projection row.</summary>
    public sealed record AgentWorkflowState(
        string TenantId,
        Guid SessionId,
        WorkflowStage Stage,
        int Generation,
        string? OutcomeCode,
        string? ContextJson,
        DateTimeOffset OccurredAt,
        DateTimeOffset UpdatedAt);

    /// <summary>A payload that could not be persisted, routed to the dead letter queue (Chapter 4, 4.4).</summary>
    public sealed record AgentStateDeadLetter(
        AgentStatePayload Payload,
        string ErrorKind,
        int? ErrorNumber,
        int Attempts,
        DateTimeOffset FailedAt);
}
