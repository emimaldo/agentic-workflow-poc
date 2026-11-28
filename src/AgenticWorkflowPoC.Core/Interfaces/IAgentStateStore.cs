using System;
using System.Threading;
using System.Threading.Tasks;
using AgenticWorkflowPoC.Core.Entities;

namespace AgenticWorkflowPoC.Core.Interfaces
{
    public enum StateUpsertResult
    {
        Inserted,
        Updated,

        /// <summary>An equal or newer state is already stored; the payload was fenced out. Not an error.</summary>
        Stale
    }

    /// <summary>Durable store for the workflow-state projection, written only by the drain worker.</summary>
    public interface IAgentStateStore
    {
        Task<StateUpsertResult> UpsertAsync(AgentStatePayload payload, CancellationToken cancellationToken = default);

        Task DeadLetterAsync(AgentStateDeadLetter deadLetter, CancellationToken cancellationToken = default);

        Task<AgentWorkflowState?> GetAsync(string tenantId, Guid sessionId, CancellationToken cancellationToken = default);
    }
}
