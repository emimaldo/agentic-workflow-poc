using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AgenticWorkflowPoC.Core.Entities;
using AgenticWorkflowPoC.Core.Interfaces;
using AgenticWorkflowPoC.Infrastructure.Persistence;
using AgenticWorkflowPoC.Tests.Support;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AgenticWorkflowPoC.Tests.Integration
{
    /// <summary>
    /// Zero-token tests of the Chapter 4 workflow-state projection against a real SQL Server:
    /// fencing, concurrent upserts of one key, the pooled-isolation errata and the dead letter queue.
    /// </summary>
    [Collection(SqlServerCollection.Name)]
    public class AgentStateStoreSqlTests
    {
        private static readonly DateTimeOffset T0 = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
        private const string Context = """{"amount":12500.00,"currency":"EUR"}""";

        private readonly SqlServerFixture _sql;

        public AgentStateStoreSqlTests(SqlServerFixture sql)
        {
            _sql = sql;
        }

        [DockerFact]
        public async Task Upsert_FencesByGeneration_ThenByOccurredAt()
        {
            var store = new SqlAgentStateStore(_sql.Connections);
            var tenant = NewTenant();
            var session = Guid.NewGuid();

            Assert.Equal(StateUpsertResult.Inserted, await store.UpsertAsync(Payload(tenant, session, WorkflowStage.Suspended, T0, Context)));
            Assert.Equal(StateUpsertResult.Updated, await store.UpsertAsync(Payload(tenant, session, WorkflowStage.Processing, T0.AddSeconds(2))));

            // Older generation arriving late: fenced out.
            Assert.Equal(StateUpsertResult.Stale, await store.UpsertAsync(Payload(tenant, session, WorkflowStage.Approved, T0.AddSeconds(1))));

            // Same generation: only a newer OccurredAt wins (a reclaimed lease re-publishes Processing).
            Assert.Equal(StateUpsertResult.Stale, await store.UpsertAsync(Payload(tenant, session, WorkflowStage.Processing, T0.AddSeconds(2))));
            Assert.Equal(StateUpsertResult.Updated, await store.UpsertAsync(Payload(tenant, session, WorkflowStage.Processing, T0.AddSeconds(3))));
            Assert.Equal(StateUpsertResult.Updated, await store.UpsertAsync(Payload(tenant, session, WorkflowStage.Completed, T0.AddSeconds(4))));

            var stored = await store.GetAsync(tenant, session);
            Assert.NotNull(stored);
            Assert.Equal(WorkflowStage.Completed, stored.Stage);
            Assert.Equal(4, stored.Generation);
            Assert.Equal(T0.AddSeconds(4), stored.OccurredAt);

            // Later stages carry no context: the one captured at suspension is kept.
            Assert.Equal(Context, stored.ContextJson);
        }

        [DockerFact]
        public async Task Upsert_ConcurrentWritersOfOneKey_NeverViolateThePrimaryKey_AndTheNewestStateWins()
        {
            var store = new SqlAgentStateStore(_sql.Connections);
            var tenant = NewTenant();
            var session = Guid.NewGuid();
            var stages = Enum.GetValues<WorkflowStage>();
            var random = new Random(42);

            var payloads = Enumerable.Range(0, 50)
                .Select(i => Payload(tenant, session, stages[random.Next(stages.Length)], T0.AddMilliseconds(random.Next(1_000))))
                .ToArray();

            var results = await Task.WhenAll(payloads.Select(p => Task.Run(() => store.UpsertAsync(p))));

            var newest = payloads.Aggregate((best, p) => p.Supersedes(best.Generation, best.OccurredAt) ? p : best);
            var stored = await store.GetAsync(tenant, session);
            Assert.Single(results, r => r == StateUpsertResult.Inserted);
            Assert.Equal(newest.Generation, stored?.Generation);
            Assert.Equal(newest.OccurredAt, stored?.OccurredAt);
        }

        [DockerFact]
        public async Task Upsert_ResetsIsolationLevel_BeforeThePooledConnectionIsReused()
        {
            // A one-connection pool: the next open is guaranteed to reuse the upsert's session.
            var singleConnection = new SqlConnectionStringBuilder(_sql.ConnectionString) { MaxPoolSize = 1 }.ConnectionString;
            var connections = new SqlConnectionFactory(singleConnection);
            var tenant = NewTenant();

            await new SqlAgentStateStore(connections).UpsertAsync(Payload(tenant, Guid.NewGuid(), WorkflowStage.Completed, T0));

            await using var reused = await connections.OpenForTenantAsync(tenant);
            var isolationLevel = await reused.ExecuteScalarAsync<short>(
                "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID;");
            Assert.Equal(2, isolationLevel); // 2 = READ COMMITTED, 4 = SERIALIZABLE

            // READPAST fails under SERIALIZABLE (error 650); this is what the HITL claim relies on.
            await reused.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.HitlSessions WITH (READPAST);");
        }

        [DockerFact]
        public async Task DeadLetter_StoresTheSerializedPayload_WithoutTheExceptionMessage()
        {
            var store = new SqlAgentStateStore(_sql.Connections);
            var tenant = NewTenant();
            var payload = Payload(tenant, Guid.NewGuid(), WorkflowStage.Suspended, T0, Context);

            await store.DeadLetterAsync(new AgentStateDeadLetter(payload, "SqlException", 1205, 5, T0.AddMinutes(1)));

            await using var connection = await _sql.OpenAsync();
            var row = await connection.QuerySingleAsync<(string Payload, string ErrorKind, int? ErrorNumber, int Attempts, DateTimeOffset? ReplayedAt)>(
                "SELECT Payload, ErrorKind, ErrorNumber, Attempts, ReplayedAt FROM dlq.AgentStateDeadLetters WHERE TenantId = @tenant;",
                new { tenant });

            Assert.Equal(payload, JsonSerializer.Deserialize<AgentStatePayload>(row.Payload, SqlAgentStateStore.PayloadSerializerOptions));
            Assert.Equal(("SqlException", 1205, 5), (row.ErrorKind, row.ErrorNumber, row.Attempts));
            Assert.Null(row.ReplayedAt);
        }

        [DockerFact]
        public async Task DlqReplay_AppliesPendingPayloadsThroughTheFence_AndMarksThemReplayed()
        {
            var store = new SqlAgentStateStore(_sql.Connections);
            var tenant = NewTenant();
            var (behind, missing) = (Guid.NewGuid(), Guid.NewGuid());

            // "behind" already reached Completed; its dead-lettered Suspended is older and must not win.
            await store.UpsertAsync(Payload(tenant, behind, WorkflowStage.Completed, T0.AddMinutes(5)));
            await store.DeadLetterAsync(new AgentStateDeadLetter(Payload(tenant, behind, WorkflowStage.Suspended, T0, Context), "SqlException", 1205, 5, T0));
            // "missing" never reached the projection.
            await store.DeadLetterAsync(new AgentStateDeadLetter(Payload(tenant, missing, WorkflowStage.Suspended, T0, Context), "SqlException", 1205, 5, T0));

            await _sql.RunScriptAsync("scripts/dlq-replay-agent-state.sql");

            Assert.Equal(WorkflowStage.Completed, (await store.GetAsync(tenant, behind))?.Stage);
            var replayed = await store.GetAsync(tenant, missing);
            Assert.Equal((WorkflowStage.Suspended, Context), (replayed?.Stage, replayed?.ContextJson));

            await using var connection = await _sql.OpenAsync();
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dlq.AgentStateDeadLetters WHERE TenantId = @tenant AND ReplayedAt IS NULL;", new { tenant }));
        }

        [DockerFact]
        public async Task Migrations_006And007_UpgradeALegacyDatabase_AndAreIdempotent()
        {
            var connectionString = await _sql.CreateDatabaseFromScriptsAsync(
                "Ch04Upgrade",
                "scripts/001-create-hitl-sessions.sql",
                "scripts/002-hitl-tenant-and-work-queue.sql",
                "scripts/003-fintech-ledger.sql",
                "scripts/004-hitl-serialized-context.sql",
                "scripts/005-hitl-tenant-scoped-key.sql",
                "scripts/006-retire-agent-sessions.sql",
                "scripts/006-retire-agent-sessions.sql",
                "scripts/007-agent-workflow-state.sql",
                "scripts/007-agent-workflow-state.sql");

            await using var connection = new SqlConnection(connectionString);
            var tables = (await connection.QueryAsync<string>(
                "SELECT SCHEMA_NAME(schema_id) + '.' + name FROM sys.tables ORDER BY 1;")).ToArray();

            Assert.Contains("dbo.AgentWorkflowStates", tables);
            Assert.Contains("dlq.AgentStateDeadLetters", tables);
            Assert.DoesNotContain("dbo.AgentSessions", tables);

            var store = new SqlAgentStateStore(new SqlConnectionFactory(connectionString));
            Assert.Equal(StateUpsertResult.Inserted, await store.UpsertAsync(Payload("tenant-a", Guid.NewGuid(), WorkflowStage.Suspended, T0, Context)));
        }

        private static AgentStatePayload Payload(
            string tenant,
            Guid session,
            WorkflowStage stage,
            DateTimeOffset occurredAt,
            string? context = null) =>
            new(tenant, session, stage, OutcomeCode: null, context, occurredAt);

        private static string NewTenant() => $"t-{Guid.NewGuid():N}";
    }
}
