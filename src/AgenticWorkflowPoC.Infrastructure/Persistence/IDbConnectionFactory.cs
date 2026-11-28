using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace AgenticWorkflowPoC.Infrastructure.Persistence
{
    /// <summary>
    /// Single entry point for SQL Server connections (Chapter 4). Every connection is opened with its
    /// tenant scope already pinned in <c>SESSION_CONTEXT</c>, read-only, so Row-Level Security sees the
    /// same tenant the C# code resolved from the authenticated request.
    /// </summary>
    public interface IDbConnectionFactory
    {
        /// <summary>Opens a connection that can only see and write rows of <paramref name="tenantId"/>.</summary>
        Task<SqlConnection> OpenForTenantAsync(string tenantId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Opens the only cross-tenant connection: the HITL work-queue claim. Its system scope is valid on
        /// <c>dbo.HitlSessions</c> alone; every other tenant table reads empty and rejects writes.
        /// </summary>
        Task<SqlConnection> OpenForHitlClaimAsync(CancellationToken cancellationToken = default);
    }
}
