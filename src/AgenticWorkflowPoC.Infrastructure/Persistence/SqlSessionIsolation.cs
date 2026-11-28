using System.Data;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;

namespace AgenticWorkflowPoC.Infrastructure.Persistence
{
    internal static class SqlSessionIsolation
    {
        /// <summary>
        /// SQL Server keeps a session's isolation level when the connection goes back to the pool,
        /// so a pooled connection would otherwise leak SERIALIZABLE into unrelated queries
        /// (e.g. the READPAST work-queue claim, which then fails). Call it in a <c>finally</c>
        /// after every SERIALIZABLE transaction.
        /// </summary>
        public static async Task ResetToReadCommittedAsync(SqlConnection connection)
        {
            if (connection.State != ConnectionState.Open)
            {
                return;
            }

            try
            {
                await connection.ExecuteAsync("SET TRANSACTION ISOLATION LEVEL READ COMMITTED;");
            }
            catch (SqlException)
            {
                // The connection is unusable; make sure it is not handed out again with a stale level.
                SqlConnection.ClearPool(connection);
            }
        }
    }
}
