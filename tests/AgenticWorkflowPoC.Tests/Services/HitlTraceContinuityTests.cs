using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using AgenticWorkflowPoC.Api.Services;
using AgenticWorkflowPoC.Core.Entities;
using AgenticWorkflowPoC.Tests.Support;
using Xunit;

namespace AgenticWorkflowPoC.Tests.Services
{
    /// <summary>
    /// Chapter 5: the trace context lives in SQL, not in the in-memory resume signal, so a session recovered by the
    /// sweep (no signal at all) still continues the suspension's trace and links the resume.
    /// </summary>
    public class HitlTraceContinuityTests
    {
        private const string SuspendTrace = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
        private const string ResumeTrace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

        [Fact]
        public async Task SessionClaimedWithoutASignal_ContinuesTheStoredTrace()
        {
            using var telemetry = new TelemetryCapture();
            var scenario = new TransferScenario();
            var sessionId = Guid.NewGuid();
            await scenario.Repository.TryCreatePendingAsync(scenario.PendingSession(sessionId) with { SuspendTraceParent = SuspendTrace });
            await scenario.Repository.TryResolveAsync(TransferScenario.TenantA, sessionId, HitlSessionStatus.Approved, "op", scenario.Time.GetUtcNow(), ResumeTrace);

            Assert.True(await scenario.CreateProcessor().ProcessNextAsync());

            var execute = Assert.Single(telemetry.SpansFor(WorkflowTelemetry.Tags.SessionId, sessionId.ToString()));
            Assert.Equal(HitlWorkProcessor.ExecutionSpanName, execute.OperationName);
            Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", execute.TraceId.ToHexString());
            Assert.Equal("00f067aa0ba902b7", execute.ParentSpanId.ToHexString());
            var link = Assert.Single(execute.Links);
            Assert.Equal("0af7651916cd43dd8448eb211c80319c", link.Context.TraceId.ToHexString());
            Assert.Equal(TransferScenario.TenantA, execute.GetTagItem(WorkflowTelemetry.Tags.TenantId));
        }

        [Fact]
        public async Task SessionWithoutTraceContext_StillExecutes_AsANewTrace()
        {
            using var telemetry = new TelemetryCapture();
            var scenario = new TransferScenario();
            var sessionId = Guid.NewGuid();
            await scenario.Repository.TryCreatePendingAsync(scenario.PendingSession(sessionId) with { SuspendTraceParent = "not-a-traceparent" });
            await scenario.Repository.TryResolveAsync(TransferScenario.TenantA, sessionId, HitlSessionStatus.Approved, "op", scenario.Time.GetUtcNow());

            Assert.True(await scenario.CreateProcessor().ProcessNextAsync());

            var execute = Assert.Single(telemetry.SpansFor(WorkflowTelemetry.Tags.SessionId, sessionId.ToString()));
            Assert.Equal(default, execute.ParentSpanId);
            Assert.Empty(execute.Links);
            Assert.Equal(HitlSessionStatus.Completed, (await scenario.Repository.GetAsync(TransferScenario.TenantA, sessionId))?.Status);
        }
    }
}
