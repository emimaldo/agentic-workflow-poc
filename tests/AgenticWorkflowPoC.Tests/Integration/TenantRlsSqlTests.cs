using System;
using System.Threading.Tasks;
using AgenticWorkflowPoC.Core.Entities;
using AgenticWorkflowPoC.Infrastructure.Persistence;
using AgenticWorkflowPoC.Plugins.Financial;
using AgenticWorkflowPoC.Tests.Support;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AgenticWorkflowPoC.Tests.Integration
{
    /// <summary>
    /// Row-Level Security (Chapter 4, 4.3), tested as a second barrier: the queries below deliberately
    /// ask for another tenant's rows by TenantId, which only the policy can stop.
    /// </summary>
    [Collection(SqlServerCollection.Name)]
    public class TenantRlsSqlTests
    {
        private const string Account = "OPS-EUR-001";
        private const string Iban = "DE89370400440532013000";
        private const int BlockPredicateViolation = 33504;

        private readonly SqlServerFixture _sql;

        public TenantRlsSqlTests(SqlServerFixture sql)
        {
            _sql = sql;
        }

        [DockerFact]
        public async Task TenantConnection_CannotReadOrWriteAnotherTenantsRows_InAnyTenantTable()
        {
            var (tenantA, tenantB) = (NewTenant(), NewTenant());
            await SeedTenantAsync(tenantB);

            await using var connection = await _sql.Connections.OpenForTenantAsync(tenantA);
            foreach (var table in new[] { "dbo.Accounts", "dbo.Transfers", "dbo.BlockedBeneficiaries", "dbo.HitlSessions", "dbo.AgentWorkflowStates" })
            {
                Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                    $"SELECT COUNT(*) FROM {table} WHERE TenantId = @tenantB;", new { tenantB }));
            }

            // Writing a row for another tenant is rejected by the block predicates, not silently filtered.
            await AssertBlockedAsync(connection,
                "INSERT INTO dbo.Accounts (TenantId, AccountId, Currency, Balance) VALUES (@tenantB, N'X-1', 'EUR', 1);", tenantB);
            await AssertBlockedAsync(connection,
                "INSERT INTO dbo.BlockedBeneficiaries (TenantId, Iban, BlockedAt) VALUES (@tenantB, N'X', SYSDATETIMEOFFSET());", tenantB);
            await AssertBlockedAsync(connection,
                """
                INSERT INTO dbo.HitlSessions (SessionId, TenantId, Reason, SerializedContext, Status, SuspendedAt, ExecutionAttempts)
                VALUES (NEWID(), @tenantB, N'r', N'{}', N'PendingReview', SYSDATETIMEOFFSET(), 0);
                """, tenantB);
            await AssertBlockedAsync(connection,
                """
                INSERT INTO dbo.AgentWorkflowStates (TenantId, SessionId, Stage, Generation, OccurredAt, UpdatedAt)
                VALUES (@tenantB, NEWID(), N'Completed', 4, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());
                """, tenantB);

            // Moving one of its own rows to another tenant is blocked too (AFTER UPDATE). A key that the other
            // tenant already uses would fail first with a PK violation (2627): RLS does not hide existence
            // through unique constraints, which is why tenant-owned keys always lead with TenantId.
            await _sql.SeedAccountAsync(tenantA, Account, "EUR", 10m);
            await AssertBlockedAsync(connection,
                "UPDATE dbo.Accounts SET TenantId = @tenantB, AccountId = N'MOVED-1' WHERE TenantId = CAST(SESSION_CONTEXT(N'TenantId') AS nvarchar(100));", tenantB);
        }

        [DockerFact]
        public async Task HitlClaimScope_SeesEveryTenantsSessions_ButNoLedgerRows()
        {
            var (tenantA, tenantB) = (NewTenant(), NewTenant());
            await SeedTenantAsync(tenantA);
            await SeedTenantAsync(tenantB);

            await using var claim = await _sql.Connections.OpenForHitlClaimAsync();

            Assert.Equal(2, await claim.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.HitlSessions WHERE TenantId IN (@tenantA, @tenantB);", new { tenantA, tenantB }));
            foreach (var table in new[] { "dbo.Accounts", "dbo.Transfers", "dbo.BlockedBeneficiaries", "dbo.AgentWorkflowStates" })
            {
                Assert.Equal(0, await claim.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {table};"));
            }

            // It may claim (update) any session, but it can never create one.
            Assert.Equal(1, await claim.ExecuteAsync(
                "UPDATE dbo.HitlSessions SET ExecutionAttempts = ExecutionAttempts + 1 WHERE TenantId = @tenantB;", new { tenantB }));
            await AssertBlockedAsync(claim,
                """
                INSERT INTO dbo.HitlSessions (SessionId, TenantId, Reason, SerializedContext, Status, SuspendedAt, ExecutionAttempts)
                VALUES (NEWID(), @tenantB, N'r', N'{}', N'PendingReview', SYSDATETIMEOFFSET(), 0);
                """, tenantB);
        }

        [DockerFact]
        public async Task UnscopedConnection_SeesNoTenantRows_EvenAsSysadmin()
        {
            var tenant = NewTenant();
            await SeedTenantAsync(tenant);

            await using var unscoped = await _sql.OpenAsync();

            Assert.Equal(0, await unscoped.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.Accounts WHERE TenantId = @tenant;", new { tenant }));
        }

        [DockerFact]
        public async Task PooledConnection_DoesNotLeakTheTenantToItsNextUser()
        {
            // A one-connection pool: every open below reuses the same SQL Server session.
            var singleConnection = new SqlConnectionStringBuilder(_sql.ConnectionString) { MaxPoolSize = 1 }.ConnectionString;
            var connections = new SqlConnectionFactory(singleConnection);
            var (tenantA, tenantB) = (NewTenant(), NewTenant());
            await SeedTenantAsync(tenantA);

            int spid;
            await using (var first = await connections.OpenForTenantAsync(tenantA))
            {
                spid = await first.ExecuteScalarAsync<int>("SELECT @@SPID;");
                Assert.Equal(1, await first.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM dbo.Accounts WHERE TenantId = @tenantA;", new { tenantA }));
            }

            await using (var raw = new SqlConnection(singleConnection))
            {
                await raw.OpenAsync();
                Assert.Equal(spid, await raw.ExecuteScalarAsync<int>("SELECT @@SPID;"));
                Assert.Null(await raw.ExecuteScalarAsync<string?>("SELECT CAST(SESSION_CONTEXT(N'TenantId') AS nvarchar(100));"));
            }

            await using var second = await connections.OpenForTenantAsync(tenantB);
            Assert.Equal(spid, await second.ExecuteScalarAsync<int>("SELECT @@SPID;"));
            Assert.Equal(0, await second.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.Accounts WHERE TenantId = @tenantA;", new { tenantA }));
        }

        [DockerFact]
        public async Task Migration_008_IsIdempotent()
        {
            var connectionString = await _sql.CreateDatabaseFromScriptsAsync(
                "Ch04Rls",
                "scripts/001-create-hitl-sessions.sql",
                "scripts/002-hitl-tenant-and-work-queue.sql",
                "scripts/003-fintech-ledger.sql",
                "scripts/004-hitl-serialized-context.sql",
                "scripts/005-hitl-tenant-scoped-key.sql",
                "scripts/006-retire-agent-sessions.sql",
                "scripts/007-agent-workflow-state.sql",
                "scripts/008-tenant-rls.sql",
                "scripts/008-tenant-rls.sql");

            await using var connection = new SqlConnection(connectionString);
            var protectedTables = await connection.ExecuteScalarAsync<int>("""
                SELECT COUNT(DISTINCT p.target_object_id)
                FROM sys.security_predicates AS p
                JOIN sys.security_policies AS sp ON sp.object_id = p.object_id
                WHERE sp.name = N'TenantIsolationPolicy' AND sp.is_enabled = 1;
                """);

            Assert.Equal(5, protectedTables);
        }

        private async Task SeedTenantAsync(string tenant)
        {
            await _sql.SeedAccountAsync(tenant, Account, "EUR", 1_000m);
            await new SqlTransferExecutor(_sql.Connections).ExecuteAsync(TransferOf(tenant));

            await using var connection = await _sql.Connections.OpenForTenantAsync(tenant);
            await connection.ExecuteAsync("""
                INSERT INTO dbo.BlockedBeneficiaries (TenantId, Iban, BlockedAt) VALUES (@tenant, @Iban, SYSDATETIMEOFFSET());
                INSERT INTO dbo.HitlSessions (SessionId, TenantId, Reason, SerializedContext, Status, SuspendedAt, ExecutionAttempts)
                VALUES (NEWID(), @tenant, N'r', N'{}', N'PendingReview', SYSDATETIMEOFFSET(), 0);
                INSERT INTO dbo.AgentWorkflowStates (TenantId, SessionId, Stage, Generation, OccurredAt, UpdatedAt)
                VALUES (@tenant, NEWID(), N'Completed', 4, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());
                """, new { tenant, Iban });
        }

        private static async Task AssertBlockedAsync(SqlConnection connection, string sql, string tenantB)
        {
            var exception = await Assert.ThrowsAsync<SqlException>(() => connection.ExecuteAsync(sql, new { tenantB }));
            Assert.Equal(BlockPredicateViolation, exception.Number);
        }

        private static string NewTenant() => $"t-{Guid.NewGuid():N}";

        private static TransferExecutionRequest TransferOf(string tenant) => new(
            Guid.NewGuid(),
            new EnrichedTransferCommand
            {
                TenantId = tenant,
                SourceAccountId = Account,
                DestinationAccount = Iban,
                Amount = 10m,
                Currency = "EUR"
            },
            DailyLimit: 1_000_000m,
            AsOfUtc: DateTimeOffset.UtcNow);
    }
}
