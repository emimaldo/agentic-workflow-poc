using System;
using System.Collections.Frozen;
using System.Linq;
using Microsoft.Data.SqlClient;

namespace AgenticWorkflowPoC.Infrastructure.Persistence
{
    /// <summary>
    /// Explicit allowlist of SQL Server errors worth retrying. Anything else (a constraint violation, an RLS
    /// block predicate, a schema mismatch) fails the same way on every attempt and goes to the dead letter queue.
    /// </summary>
    public static class SqlTransientErrors
    {
        private static readonly FrozenSet<int> TransientNumbers = new[]
        {
            -2,     // Client-side command timeout
            64,     // Connection dropped during login
            233,    // No process on the other end of the pipe
            1205,   // Deadlock victim
            1222,   // Lock request time out
            4060,   // Cannot open database (failover in progress)
            10053,  // Transport-level error (connection aborted)
            10054,  // Transport-level error (connection reset)
            10060,  // Network timeout
            40143,  // Azure SQL: connection could not be initialized
            40197,  // Azure SQL: service error processing the request
            40501,  // Azure SQL: service is busy
            40613,  // Azure SQL: database not currently available
            49918,  // Azure SQL: not enough resources to process the request
            49919,  // Azure SQL: too many create or update operations
            49920   // Azure SQL: too many operations in progress
        }.ToFrozenSet();

        public static bool IsTransient(Exception exception) => exception switch
        {
            SqlException sql => sql.Errors.Cast<SqlError>().Any(error => TransientNumbers.Contains(error.Number)),
            TimeoutException => true,
            _ => false
        };
    }
}
