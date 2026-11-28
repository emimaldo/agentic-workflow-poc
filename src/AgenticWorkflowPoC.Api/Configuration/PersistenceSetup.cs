using AgenticWorkflowPoC.Core.Interfaces;
using AgenticWorkflowPoC.Infrastructure.Persistence;
using AgenticWorkflowPoC.Plugins.Financial;
using Microsoft.Extensions.Options;

namespace AgenticWorkflowPoC.Api.Configuration
{
    public sealed class SqlPersistenceOptions
    {
        public const string ConnectionStringName = "AgenticDatabase";

        public string ConnectionString { get; set; } = string.Empty;
    }

    public static class PersistenceServiceCollectionExtensions
    {
        /// <summary>
        /// SQL Server persistence (Dapper, no EF Core). The connection string is validated at startup,
        /// not on the first request that happens to need the database.
        /// </summary>
        public static IServiceCollection AddSqlPersistence(this IServiceCollection services, IConfiguration configuration)
        {
            services.AddOptions<SqlPersistenceOptions>()
                .Configure(options => options.ConnectionString =
                    configuration.GetConnectionString(SqlPersistenceOptions.ConnectionStringName) ?? string.Empty)
                .Validate(
                    options => !string.IsNullOrWhiteSpace(options.ConnectionString),
                    $"ConnectionStrings:{SqlPersistenceOptions.ConnectionStringName} is required.")
                .ValidateOnStart();

            services.AddSingleton<IDbConnectionFactory>(sp =>
                new SqlConnectionFactory(sp.GetRequiredService<IOptions<SqlPersistenceOptions>>().Value.ConnectionString));

            services.AddScoped<IHitlSessionRepository, SqlHitlSessionRepository>();
            services.AddScoped<ILedgerReader, SqlLedgerReader>();
            services.AddScoped<ITransferExecutor, SqlTransferExecutor>();
            services.AddSingleton<IAgentStateStore, SqlAgentStateStore>();

            return services;
        }
    }
}
