using System;
using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AgenticWorkflowPoC.Core.Entities;
using AgenticWorkflowPoC.Core.Interfaces;
using Dapper;
using Microsoft.Data.SqlClient;

namespace AgenticWorkflowPoC.Infrastructure.Persistence
{
    /// <summary>
    /// Workflow-state projection (Chapter 4). Written only by the drain worker, through a fenced upsert:
    /// a payload is applied only when its generation is newer than the stored one, so producers on
    /// different threads can never move a session backwards.
    /// </summary>
    public sealed class SqlAgentStateStore : IAgentStateStore
    {
        /// <summary>How a payload is serialized into the dead letter queue (enums as names, for readable replays).</summary>
        public static readonly JsonSerializerOptions PayloadSerializerOptions = new()
        {
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly IDbConnectionFactory _connections;

        public SqlAgentStateStore(IDbConnectionFactory connections)
        {
            _connections = connections;
        }

        public async Task<StateUpsertResult> UpsertAsync(AgentStatePayload payload, CancellationToken cancellationToken = default)
        {
            // UPDLOCK + HOLDLOCK under SERIALIZABLE: when the row does not exist yet, the key-range lock makes
            // a concurrent writer of the same key wait instead of racing to the INSERT (PK violation).
            const string sql = """
                UPDATE dbo.AgentWorkflowStates WITH (UPDLOCK, HOLDLOCK)
                SET Stage = @Stage,
                    Generation = @Generation,
                    OutcomeCode = @OutcomeCode,
                    ContextJson = COALESCE(@ContextJson, ContextJson),
                    OccurredAt = @OccurredAt,
                    UpdatedAt = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
                WHERE TenantId = @TenantId AND SessionId = @SessionId
                  AND (Generation < @Generation OR (Generation = @Generation AND OccurredAt < @OccurredAt));

                IF @@ROWCOUNT = 1
                BEGIN
                    SELECT 2;
                    RETURN;
                END;

                IF EXISTS (SELECT 1 FROM dbo.AgentWorkflowStates WITH (UPDLOCK, HOLDLOCK)
                           WHERE TenantId = @TenantId AND SessionId = @SessionId)
                BEGIN
                    SELECT 0;
                    RETURN;
                END;

                INSERT INTO dbo.AgentWorkflowStates
                    (TenantId, SessionId, Stage, Generation, OutcomeCode, ContextJson, OccurredAt, UpdatedAt)
                VALUES
                    (@TenantId, @SessionId, @Stage, @Generation, @OutcomeCode, @ContextJson, @OccurredAt,
                     TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'));
                SELECT 1;
                """;

            await using var connection = await _connections.OpenForTenantAsync(payload.TenantId, cancellationToken);
            try
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
                    IsolationLevel.Serializable,
                    cancellationToken);

                var outcome = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                    sql,
                    new
                    {
                        payload.TenantId,
                        payload.SessionId,
                        Stage = payload.Stage.ToString(),
                        payload.Generation,
                        payload.OutcomeCode,
                        payload.ContextJson,
                        payload.OccurredAt
                    },
                    transaction,
                    cancellationToken: cancellationToken));

                await transaction.CommitAsync(cancellationToken);
                return outcome switch
                {
                    1 => StateUpsertResult.Inserted,
                    2 => StateUpsertResult.Updated,
                    _ => StateUpsertResult.Stale
                };
            }
            finally
            {
                // Errata, Chapter 4: the pool keeps the session's isolation level.
                await SqlSessionIsolation.ResetToReadCommittedAsync(connection);
            }
        }

        public async Task DeadLetterAsync(AgentStateDeadLetter deadLetter, CancellationToken cancellationToken = default)
        {
            // The exception message is never stored: it can carry server names or data values.
            const string sql = """
                INSERT INTO dlq.AgentStateDeadLetters
                    (TenantId, SessionId, Generation, Payload, ErrorKind, ErrorNumber, Attempts, FailedAt)
                VALUES
                    (@TenantId, @SessionId, @Generation, @Payload, @ErrorKind, @ErrorNumber, @Attempts, @FailedAt);
                """;

            var payload = deadLetter.Payload;
            await using var connection = await _connections.OpenForTenantAsync(payload.TenantId, cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                sql,
                new
                {
                    payload.TenantId,
                    payload.SessionId,
                    payload.Generation,
                    Payload = JsonSerializer.Serialize(payload, PayloadSerializerOptions),
                    deadLetter.ErrorKind,
                    deadLetter.ErrorNumber,
                    deadLetter.Attempts,
                    deadLetter.FailedAt
                },
                cancellationToken: cancellationToken));
        }

        public async Task<AgentWorkflowState?> GetAsync(string tenantId, Guid sessionId, CancellationToken cancellationToken = default)
        {
            const string sql = """
                SELECT TenantId, SessionId, Stage, Generation, OutcomeCode, ContextJson, OccurredAt, UpdatedAt
                FROM dbo.AgentWorkflowStates
                WHERE TenantId = @TenantId AND SessionId = @SessionId;
                """;

            await using var connection = await _connections.OpenForTenantAsync(tenantId, cancellationToken);
            var row = await connection.QuerySingleOrDefaultAsync<StateRow>(new CommandDefinition(
                sql,
                new { TenantId = tenantId, SessionId = sessionId },
                cancellationToken: cancellationToken));

            return row is null
                ? null
                : new AgentWorkflowState(
                    row.TenantId,
                    row.SessionId,
                    Enum.Parse<WorkflowStage>(row.Stage),
                    row.Generation,
                    row.OutcomeCode,
                    row.ContextJson,
                    row.OccurredAt,
                    row.UpdatedAt);
        }

        private sealed class StateRow
        {
            public string TenantId { get; init; } = string.Empty;
            public Guid SessionId { get; init; }
            public string Stage { get; init; } = string.Empty;
            public int Generation { get; init; }
            public string? OutcomeCode { get; init; }
            public string? ContextJson { get; init; }
            public DateTimeOffset OccurredAt { get; init; }
            public DateTimeOffset UpdatedAt { get; init; }
        }
    }
}
