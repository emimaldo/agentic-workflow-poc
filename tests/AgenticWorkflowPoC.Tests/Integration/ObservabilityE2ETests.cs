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

        [Fact]
        public async Task HitlSession_ExecutionContinuesTheSuspensionTrace_AndLinksTheResume_WithoutPii()
        {
            using var telemetry = new TelemetryCapture();
            var scenario = new TransferScenario(FakeChatClient.HighValueTransfer());
            var factory = ApiFactory.Create(_factory, scenario);
            var sessionId = Guid.NewGuid();
            var session = sessionId.ToString();

            var invoke = await ApiFactory.CreateClient(factory, ApiFactory.UserKeyA)
                .PostAsJsonAsync("/api/agent/invoke", new { SessionId = sessionId, Prompt = FakeChatClient.HighValueIntent });
            Assert.Equal(HttpStatusCode.Accepted, invoke.StatusCode);
            var resume = await ApiFactory.CreateClient(factory, ApiFactory.AdminKeyA)
                .PostAsJsonAsync($"/api/v1/tenants/{TransferScenario.TenantA}/sessions/{sessionId}/resume", new { IsApproved = true });
            Assert.Equal(HttpStatusCode.Accepted, resume.StatusCode);

            var execute = await WaitForSpanAsync(telemetry, session, HitlWorkProcessor.ExecutionSpanName);
            var suspended = Assert.Single(telemetry.SpansFor(WorkflowTelemetry.Tags.SessionId, session), s => s.OperationName == AgentService.InvokeSpanName);
            var resumed = Assert.Single(telemetry.SpansFor(WorkflowTelemetry.Tags.SessionId, session), s => s.OperationName == AgentService.ResumeSpanName);

            // The execution is a child of the suspension's business span: one TraceId from instruction to transfer.
            Assert.Equal(suspended.TraceId, execute.TraceId);
            Assert.Equal(suspended.SpanId, execute.ParentSpanId);
            Assert.Equal("Completed", execute.GetTagItem(WorkflowTelemetry.Tags.ExecutionOutcome));

            // The resume is another request with its own trace, linked both ways.
            Assert.NotEqual(suspended.TraceId, resumed.TraceId);
            Assert.Contains(resumed.Links, l => l.Context.TraceId == suspended.TraceId && l.Context.SpanId == suspended.SpanId);
            Assert.Contains(execute.Links, l => l.Context.TraceId == resumed.TraceId && l.Context.SpanId == resumed.SpanId);

            var stored = await scenario.Repository.GetAsync(TransferScenario.TenantA, sessionId);
            Assert.Equal(suspended.Id, stored?.SuspendTraceParent);
            Assert.Equal(resumed.Id, stored?.ResumeTraceParent);

            // No PII in any span of either trace: not the prompt, the IBAN, the amount or the source account.
            var traces = new[] { suspended.TraceId, resumed.TraceId };
            var values = telemetry.Spans
                .Where(s => traces.Contains(s.TraceId))
                .SelectMany(s => s.TagObjects.Select(t => t.Value?.ToString() ?? string.Empty).Append(s.StatusDescription ?? string.Empty))
                .ToArray();
            Assert.NotEmpty(values);
            foreach (var forbidden in new[] { FakeChatClient.HighValueIntent, "DE89", "12500", "12,500", TransferScenario.OperatingAccount })
            {
                Assert.DoesNotContain(values, v => v.Contains(forbidden, StringComparison.OrdinalIgnoreCase));
            }
        }

        private static async Task<System.Diagnostics.Activity> WaitForSpanAsync(TelemetryCapture telemetry, string session, string name)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                var span = telemetry.SpansFor(WorkflowTelemetry.Tags.SessionId, session).FirstOrDefault(s => s.OperationName == name);
                if (span is not null)
                {
                    return span;
                }

                Assert.True(DateTime.UtcNow < deadline, $"No '{name}' span for session {session}.");
                await Task.Delay(20);
            }
        }

        private Task<System.Net.Http.HttpResponseMessage> InvokeAsync(TransferScenario scenario, Guid sessionId, string prompt) =>
            ApiFactory.CreateClient(ApiFactory.Create(_factory, scenario), ApiFactory.UserKeyA)
                .PostAsJsonAsync("/api/agent/invoke", new { SessionId = sessionId, Prompt = prompt });
    }
}
