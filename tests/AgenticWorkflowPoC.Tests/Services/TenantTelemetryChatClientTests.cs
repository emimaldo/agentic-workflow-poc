using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgenticWorkflowPoC.Api.Development;
using AgenticWorkflowPoC.Api.Services;
using AgenticWorkflowPoC.Tests.Support;
using Microsoft.Extensions.AI;
using Xunit;

namespace AgenticWorkflowPoC.Tests.Services
{
    /// <summary>
    /// Chapter 5: the multi-tenant telemetry middleware, zero tokens. The fake model reports fixed token counts so
    /// the tests can tell a working counter from a broken one.
    /// </summary>
    public class TenantTelemetryChatClientTests
    {
        private static readonly ChatMessage[] Prompt = [new(ChatRole.User, FakeChatClient.LowValueIntent)];

        [Fact]
        public async Task Call_RecordsTheGenAiSpan_WithTenantModelTokensAndPromptVersion()
        {
            using var telemetry = new TelemetryCapture();
            var tenant = NewTenant();
            var client = new TenantTelemetryChatClient(FakeChatClient.LowValueTransfer());

            await client.GetResponseAsync(Prompt, OptionsFor(tenant));

            var span = Assert.Single(telemetry.SpansFor(WorkflowTelemetry.Tags.TenantId, tenant));
            Assert.Equal(TenantTelemetryChatClient.SpanName, span.OperationName);
            Assert.Equal(ActivityStatusCode.Ok, span.Status);
            Assert.Equal("invoke_workflow", span.GetTagItem(WorkflowTelemetry.Tags.OperationName));
            Assert.Equal("fake", span.GetTagItem(WorkflowTelemetry.Tags.ProviderName));
            Assert.Equal(FakeChatClient.ModelId, span.GetTagItem(WorkflowTelemetry.Tags.RequestModel));
            Assert.Equal(FakeChatClient.ModelId, span.GetTagItem(WorkflowTelemetry.Tags.ResponseModel));
            Assert.Equal((long)FakeChatClient.InputTokens, span.GetTagItem(WorkflowTelemetry.Tags.InputTokens));
            Assert.Equal((long)FakeChatClient.OutputTokens, span.GetTagItem(WorkflowTelemetry.Tags.OutputTokens));
            Assert.Equal(AgentDefaults.ExtractionPromptVersion, span.GetTagItem(WorkflowTelemetry.Tags.PromptVersion));
        }

        [Fact]
        public async Task TelemetryKeys_NeverReachTheModel_AndTheCallersOptionsAreUntouched()
        {
            var model = FakeChatClient.LowValueTransfer();
            var options = OptionsFor(NewTenant());
            options.AdditionalProperties!["num_ctx"] = 4096; // a provider option that must still go through

            await new TenantTelemetryChatClient(model).GetResponseAsync(Prompt, options);

            var received = model.LastOptions?.AdditionalProperties;
            Assert.NotNull(received);
            Assert.False(received.ContainsKey(TenantTelemetryChatClient.TenantKey));
            Assert.False(received.ContainsKey(TenantTelemetryChatClient.PromptVersionKey));
            Assert.Equal(4096, received["num_ctx"]);
            Assert.True(options.AdditionalProperties.ContainsKey(TenantTelemetryChatClient.TenantKey));
        }

        [Fact]
        public async Task MissingTenant_IsTaggedAsOrphan_WithoutFailingTheCall()
        {
            using var telemetry = new TelemetryCapture();
            var client = new TenantTelemetryChatClient(FakeChatClient.LowValueTransfer());

            var response = await client.GetResponseAsync(Prompt, new ChatOptions());

            Assert.NotEmpty(response.Text);
            Assert.NotEmpty(telemetry.SpansFor(WorkflowTelemetry.Tags.TenantId, WorkflowTelemetry.OrphanTenant));
        }

        [Fact]
        public async Task TokenUsage_AddsUpPerTenant_ByTokenType_WithoutMixingTenants()
        {
            using var telemetry = new TelemetryCapture();
            var (tenantA, tenantB) = (NewTenant(), NewTenant());
            var client = new TenantTelemetryChatClient(FakeChatClient.LowValueTransfer());

            await Task.WhenAll(
                client.GetResponseAsync(Prompt, OptionsFor(tenantA)),
                client.GetResponseAsync(Prompt, OptionsFor(tenantA)),
                client.GetResponseAsync(Prompt, OptionsFor(tenantB)));

            Assert.Equal(2 * FakeChatClient.InputTokens, Sum(telemetry, tenantA, "input"));
            Assert.Equal(2 * FakeChatClient.OutputTokens, Sum(telemetry, tenantA, "output"));
            Assert.Equal(FakeChatClient.InputTokens + FakeChatClient.OutputTokens, Sum(telemetry, tenantB, "input") + Sum(telemetry, tenantB, "output"));
        }

        [Fact]
        public async Task FailedCall_RecordsTheErrorType_NeverTheMessage()
        {
            using var telemetry = new TelemetryCapture();
            var tenant = NewTenant();
            var client = new TenantTelemetryChatClient(new FailingChatClient("IBAN DE89370400440532013000 rejected"));

            await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync(Prompt, OptionsFor(tenant)));

            var span = Assert.Single(telemetry.SpansFor(WorkflowTelemetry.Tags.TenantId, tenant));
            Assert.Equal(ActivityStatusCode.Error, span.Status);
            Assert.Null(span.StatusDescription);
            Assert.Equal(typeof(InvalidOperationException).FullName, span.GetTagItem(WorkflowTelemetry.Tags.ErrorType));
            Assert.DoesNotContain(span.TagObjects, tag => tag.Value?.ToString()?.Contains("DE89", StringComparison.Ordinal) == true);

            var duration = Assert.Single(telemetry.Measurements("gen_ai.client.operation.duration", tenant));
            Assert.Equal(typeof(InvalidOperationException).FullName, duration.Tag(WorkflowTelemetry.Tags.ErrorType));
        }

        [Fact]
        public async Task ThroughTheExtractionAgent_TheTenantComesFromTheAuthenticatedContext()
        {
            using var telemetry = new TelemetryCapture();
            var scenario = new TransferScenario(FakeChatClient.LowValueTransfer(), tenantId: TransferScenario.TenantB);

            await scenario.CreateValidator().ExtractAndValidateAsync(FakeChatClient.LowValueIntent);

            // The Agent Framework forwards the options' additional properties down to the middleware...
            Assert.NotEmpty(telemetry.SpansFor(WorkflowTelemetry.Tags.TenantId, TransferScenario.TenantB));
            // ...which removes the tenant before the model sees the options.
            Assert.False(scenario.Chat.LastOptions?.AdditionalProperties?.ContainsKey(TenantTelemetryChatClient.TenantKey) ?? false);
        }

        private static ChatOptions OptionsFor(string tenant) => new()
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [TenantTelemetryChatClient.TenantKey] = tenant,
                [TenantTelemetryChatClient.PromptVersionKey] = AgentDefaults.ExtractionPromptVersion
            }
        };

        private static double Sum(TelemetryCapture telemetry, string tenant, string tokenType) =>
            telemetry.Measurements("ai.semantic.token.usage", tenant)
                .Where(m => Equals(m.Tag(WorkflowTelemetry.Tags.TokenType), tokenType))
                .Sum(m => m.Value);

        private static string NewTenant() => $"t-{Guid.NewGuid():N}";

        private sealed class FailingChatClient(string message) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                Task.FromException<ChatResponse>(new InvalidOperationException(message));

            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
            }
        }
    }
}
