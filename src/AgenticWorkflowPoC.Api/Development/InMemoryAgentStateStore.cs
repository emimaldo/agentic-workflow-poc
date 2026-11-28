using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AgenticWorkflowPoC.Core.Entities;
using AgenticWorkflowPoC.Core.Interfaces;

namespace AgenticWorkflowPoC.Api.Development
{
    /// <summary>
    /// Development and test stand-in for <c>SqlAgentStateStore</c>, with the same fencing rule
    /// (<see cref="AgentStatePayload.Supersedes"/>).
    /// </summary>
    public sealed class InMemoryAgentStateStore : IAgentStateStore
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<(string TenantId, Guid SessionId), AgentWorkflowState> _states = new();
        private readonly List<AgentStateDeadLetter> _deadLetters = [];
        private readonly TimeProvider _timeProvider;

        public InMemoryAgentStateStore(TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
        }

        public IReadOnlyList<AgentStateDeadLetter> DeadLetters
        {
            get
            {
                lock (_gate)
                {
                    return [.. _deadLetters];
                }
            }
        }

        public Task<StateUpsertResult> UpsertAsync(AgentStatePayload payload, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                var key = (payload.TenantId, payload.SessionId);
                var exists = _states.TryGetValue(key, out var current);
                if (exists && !payload.Supersedes(current!.Generation, current.OccurredAt))
                {
                    return Task.FromResult(StateUpsertResult.Stale);
                }

                _states[key] = new AgentWorkflowState(
                    payload.TenantId,
                    payload.SessionId,
                    payload.Stage,
                    payload.Generation,
                    payload.OutcomeCode,
                    payload.ContextJson ?? current?.ContextJson,
                    payload.OccurredAt,
                    _timeProvider.GetUtcNow());
                return Task.FromResult(exists ? StateUpsertResult.Updated : StateUpsertResult.Inserted);
            }
        }

        public Task DeadLetterAsync(AgentStateDeadLetter deadLetter, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _deadLetters.Add(deadLetter);
            }

            return Task.CompletedTask;
        }

        public Task<AgentWorkflowState?> GetAsync(string tenantId, Guid sessionId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                return Task.FromResult(_states.GetValueOrDefault((tenantId, sessionId)));
            }
        }
    }
}
