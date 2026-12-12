using System;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using AgenticWorkflowPoC.Api.Development;
using AgenticWorkflowPoC.Api.Services;
using AgenticWorkflowPoC.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace AgenticWorkflowPoC.Tests.Integration
{
    /// <summary>
    /// Chapter 5, end to end and zero tokens: the span tree of a request, the closed outcome on the business span,
    /// and the continuity of a HITL session across the suspension, the resume and the worker.
    /// </summary>
    public class ObservabilityE2ETests : IClassFixture<WebApplicationFactory<AgenticWorkflowPoC.Api.Program>>
    {
        private readonly WebApplicationFactory<AgenticWorkflowPoC.Api.Program> _factory;

        public ObservabilityE2ETests(WebApplicationFactory<AgenticWorkflowPoC.Api.Program> factory)
        {
            _factory = factory;
        }

        [Fact]
        public async Task Invoke_ProducesServerSpan_ThenBusinessSpan_ThenModelSpan()
        {
            using var telemetry = new TelemetryCapture();
            var scenario = new TransferScenario(FakeChatClient.HighValueTransfer());
            var sessionId = Guid.NewGuid();

            var response = await InvokeAsync(scenario, sessionId, FakeChatClient.HighValueIntent);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            var business = Assert.Single(telemetry.SpansFor(WorkflowTelemetry.Tags.SessionId, sessionId.ToString()),
                s => s.OperationName == AgentService.InvokeSpanName);
            Assert.Equal(TransferScenario.TenantA, business.GetTagItem(WorkflowTelemetry.Tags.TenantId));
            Assert.Equal("transfer", business.GetTagItem(WorkflowTelemetry.Tags.WorkflowIntent));
            Assert.Equal(WorkflowTelemetry.Outcomes.Suspended, business.GetTagItem(WorkflowTelemetry.Tags.WorkflowOutcome));

            var model = Assert.Single(telemetry.Spans, s => s.ParentSpanId == business.SpanId);
            Assert.Equal(TenantTelemetryChatClient.SpanName, model.OperationName);
            Assert.Equal(TransferScenario.TenantA, model.GetTagItem(WorkflowTelemetry.Tags.TenantId));

            var server = Assert.Single(telemetry.Spans, s => s.SpanId == business.ParentSpanId);
            Assert.Equal("Microsoft.AspNetCore", server.Source.Name);
        }

        [Theory]
        [InlineData(false, HttpStatusCode.OK, "completed", null)]
        [InlineData(true, (HttpStatusCode)422, "rejected", "SchemaViolation")]
        public async Task BusinessSpan_RecordsTheClosedOutcome(bool hallucinate, HttpStatusCode expected, string outcome, string? code)
        {
            using var telemetry = new TelemetryCapture();
            var chat = hallucinate
                ? new FakeChatClient("{\"destinationAccount\":\"DE89370400440532013000\",\"amount\":250.00,\"currency\":\"EUR\",\"tool\":\"delete\"}")
                : FakeChatClient.LowValueTransfer();
            var sessionId = Guid.NewGuid();

            var response = await InvokeAsync(new TransferScenario(chat), sessionId, FakeChatClient.LowValueIntent);
            Assert.Equal(expected, response.StatusCode);

            var business = Assert.Single(telemetry.SpansFor(WorkflowTelemetry.Tags.SessionId, sessionId.ToString()),
                s => s.OperationName == AgentService.InvokeSpanName);
            Assert.Equal(outcome, business.GetTagItem(WorkflowTelemetry.Tags.WorkflowOutcome));
            Assert.Equal(code, business.GetTagItem(WorkflowTelemetry.Tags.RejectionCode));
            Assert.Contains(telemetry.Measurements("workflow.outcomes", TransferScenario.TenantA),
                m => Equals(m.Tag(WorkflowTelemetry.Tags.WorkflowOutcome), outcome));
        }

        private Task<System.Net.Http.HttpResponseMessage> InvokeAsync(TransferScenario scenario, Guid sessionId, string prompt) =>
            ApiFactory.CreateClient(ApiFactory.Create(_factory, scenario), ApiFactory.UserKeyA)
                .PostAsJsonAsync("/api/agent/invoke", new { SessionId = sessionId, Prompt = prompt });
    }
}
