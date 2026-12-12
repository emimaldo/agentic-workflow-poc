using System.Collections.Generic;
using AgenticWorkflowPoC.Api.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Xunit;

namespace AgenticWorkflowPoC.Tests.Configuration
{
    public class ObservabilitySetupTests
    {
        [Fact]
        public void WithoutAnEndpoint_NothingIsExported()
        {
            using var provider = Build(endpoint: null);

            Assert.Null(provider.GetService<TracerProvider>());
            Assert.Null(provider.GetService<MeterProvider>());
        }

        [Fact]
        public void WithAnEndpoint_TracesAndMetricsAreExported()
        {
            using var provider = Build(endpoint: "http://localhost:4317");

            Assert.NotNull(provider.GetService<TracerProvider>());
            Assert.NotNull(provider.GetService<MeterProvider>());
        }

        private static ServiceProvider Build(string? endpoint)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [ObservabilityServiceCollectionExtensions.EndpointKey] = endpoint })
                .Build();
            return new ServiceCollection().AddLogging().AddObservability(configuration).BuildServiceProvider();
        }
    }
}
