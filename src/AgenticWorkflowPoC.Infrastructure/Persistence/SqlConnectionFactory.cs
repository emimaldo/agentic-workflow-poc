using System;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;

namespace AgenticWorkflowPoC.Infrastructure.Persistence
{
    public sealed class SqlConnectionFactory : IDbConnectionFactory
    {
        public const string TenantKey = "TenantId";
        public const string SystemScopeKey = "SystemScope";
        public const string NoSystemScope = "none";
        public const string HitlClaimScope = "hitl-claim";

        // Both keys are always set, and always read-only: code that runs later on the same session cannot
        // switch tenant or grant itself a system scope. A pooled connection is reset (sp_reset_connection)
        // before its first command, so the values never leak to the next user of the connection.
        private const string PinScopeSql = """
            EXEC sys.sp_set_session_context @key = N'TenantId', @value = @TenantId, @read_only = 1;
            EXEC sys.sp_set_session_context @key = N'SystemScope', @value = @SystemScope, @read_only = 1;
            """;

        private readonly string _connectionString;

        public SqlConnectionFactory(string connectionString)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
            _connectionString = connectionString;
        }

        public Task<SqlConnection> OpenForTenantAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
            return OpenPinnedAsync(tenantId, NoSystemScope, cancellationToken);
        }

        // The empty tenant matches no row: the claim sees HitlSessions only through its system scope.
        public Task<SqlConnection> OpenForHitlClaimAsync(CancellationToken cancellationToken = default) =>
            OpenPinnedAsync(string.Empty, HitlClaimScope, cancellationToken);

        private async Task<SqlConnection> OpenPinnedAsync(string tenantId, string systemScope, CancellationToken cancellationToken)
        {
            var connection = new SqlConnection(_connectionString);
            try
            {
                await connection.OpenAsync(cancellationToken);
                await connection.ExecuteAsync(new CommandDefinition(
                    PinScopeSql,
                    new { TenantId = tenantId, SystemScope = systemScope },
                    cancellationToken: cancellationToken));
                return connection;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
    }
}
