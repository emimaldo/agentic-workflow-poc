using AgenticWorkflowPoC.Api.Services;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace AgenticWorkflowPoC.Api.Configuration
{
    public static class ObservabilityServiceCollectionExtensions
    {
        public const string EndpointKey = "OpenTelemetry:Endpoint";

        /// <summary>
        /// OpenTelemetry export (Chapter 5). Enabled only when <c>OpenTelemetry:Endpoint</c> points to an OTLP
        /// collector (locally, the Aspire Dashboard in docker-compose): tests and the fake profile export nothing.
        /// </summary>
        public static IServiceCollection AddObservability(this IServiceCollection services, IConfiguration configuration)
        {
            var endpoint = configuration[EndpointKey];
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                return services;
            }

            services.AddOpenTelemetry()
                .ConfigureResource(resource => resource.AddService("AgenticWorkflowPoC.Api"))
                .WithTracing(tracing => tracing
                    .AddSource(WorkflowTelemetry.SourceName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation())
                .WithMetrics(metrics => metrics
                    .AddMeter(WorkflowTelemetry.MeterName)
                    .AddMeter("Polly") // Chapter 4 resilience pipeline, tagged by the resilience enricher
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation())
                .UseOtlpExporter(OtlpExportProtocol.Grpc, new Uri(endpoint));

            return services;
        }
    }
}
