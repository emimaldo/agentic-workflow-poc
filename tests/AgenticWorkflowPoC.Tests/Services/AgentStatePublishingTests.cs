using System;
using System.Linq;
using System.Threading.Tasks;
using AgenticWorkflowPoC.Api.Development;
using AgenticWorkflowPoC.Api.Services;
using AgenticWorkflowPoC.Core.Entities;
using AgenticWorkflowPoC.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgenticWorkflowPoC.Tests.Services
{
    /// <summary>
    /// Chapter 4, producer side: every workflow outcome is offloaded to the bounded state channel,
    /// with its tenant, never with the prompt, and never for a request that reused a session id.
    /// </summary>
    public class AgentStatePublishingTests
    {
        private const string TenantA = TransferScenario.TenantA;

        [Fact]
        public async Task Channel_WhenFull_MakesTheProducerWait_InsteadOfDropping()
        {
            var channel = AgentStateChannel.Create(capacity: 1);
            var publisher = new ChannelAgentStatePublisher(channel.Writer, NullLogger<ChannelAgentStatePublisher>.Instance);
            var first = Payload(WorkflowStage.Suspended);
            var second = Payload(WorkflowStage.Approved);

            await publisher.PublishAsync(first);
            var waiting = publisher.PublishAsync(second).AsTask();
            await Task.Delay(50);

            Assert.False(waiting.IsCompleted); // backpressure: the producer waits for capacity

            Assert.True(channel.Reader.TryRead(out var drained));
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(channel.Reader.TryRead(out var next));
            Assert.Equal([first, second], new[] { drained, next });
        }

        [Fact]
        public async Task Publisher_WhenTheChannelWasCompletedOnShutdown_DoesNotThrow()
        {
            var channel = AgentStateChannel.Create(capacity: 4);
            channel.Writer.Complete();
            var publisher = new ChannelAgentStatePublisher(channel.Writer, NullLogger<ChannelAgentStatePublisher>.Instance);

            await publisher.PublishAsync(Payload(WorkflowStage.Completed));
        }

        [Fact]
        public async Task Invoke_BelowThreshold_PublishesCompletedWithTheValidatedCommand()
        {
            var scenario = new TransferScenario(FakeChatClient.LowValueTransfer());
            var sessionId = Guid.NewGuid();

            await scenario.CreateAgentService().InvokeAsync(sessionId, FakeChatClient.LowValueIntent);

            var state = Assert.Single(scenario.PublishedStates());
            Assert.Equal((TenantA, sessionId, WorkflowStage.Completed, 4), (state.TenantId, state.SessionId, state.Stage, state.Generation));
            Assert.Null(state.OutcomeCode);
            Assert.Equal(scenario.Time.GetUtcNow(), state.OccurredAt);
            Assert.Contains(FakeChatClient.DestinationIban, state.ContextJson);
            Assert.DoesNotContain(FakeChatClient.LowValueIntent, state.ContextJson);
        }

        [Fact]
        public async Task Invoke_AboveThreshold_PublishesSuspended_WithTheSameContextThatWasPersisted()
        {
            var scenario = new TransferScenario(FakeChatClient.HighValueTransfer());
            var sessionId = Guid.NewGuid();

            await scenario.CreateAgentService().InvokeAsync(sessionId, FakeChatClient.HighValueIntent);

            var state = Assert.Single(scenario.PublishedStates());
            Assert.Equal(WorkflowStage.Suspended, state.Stage);
            Assert.Equal((await scenario.Repository.GetAsync(TenantA, sessionId))?.SerializedContext, state.ContextJson);
        }

        [Fact]
        public async Task Invoke_RejectedByValidation_PublishesRejectedWithTheCode_AndNoContext()
        {
            var scenario = new TransferScenario(new FakeChatClient(
                "{\"destinationAccount\":\"DE89370400440532013000\",\"amount\":250.00,\"currency\":\"EUR\",\"tool\":\"delete\"}"));

            await scenario.CreateAgentService().InvokeAsync(Guid.NewGuid(), FakeChatClient.LowValueIntent);

            var state = Assert.Single(scenario.PublishedStates());
            Assert.Equal((WorkflowStage.Rejected, "SchemaViolation"), (state.Stage, state.OutcomeCode));
            Assert.Null(state.ContextJson);
        }

        [Fact]
        public async Task Invoke_RejectedByTheDomain_PublishesRejectedWithTheDomainCode()
        {
            var scenario = new TransferScenario(FakeChatClient.HighValueTransfer());
            scenario.Ledger.SeedAccount(TenantA, TransferScenario.OperatingAccount, "EUR", 100m);

            await scenario.CreateAgentService().InvokeAsync(Guid.NewGuid(), FakeChatClient.HighValueIntent);

            var state = Assert.Single(scenario.PublishedStates());
            Assert.Equal((WorkflowStage.Rejected, "InsufficientFunds"), (state.Stage, state.OutcomeCode));
            Assert.Null(state.ContextJson);
        }

        [Fact]
        public async Task Invoke_WithAReusedSessionId_PublishesNothing_SoTheOriginalSessionKeepsItsState()
        {
            var scenario = new TransferScenario(FakeChatClient.HighValueTransfer());
            var sessionId = Guid.NewGuid();
            await scenario.Repository.TryCreatePendingAsync(scenario.PendingSession(sessionId));

            await scenario.CreateAgentService().InvokeAsync(sessionId, FakeChatClient.HighValueIntent);

            Assert.Empty(scenario.PublishedStates());
        }

        [Fact]
        public async Task ApprovedSession_PublishesApproved_ThenProcessing_ThenCompleted()
        {
            var scenario = new TransferScenario();
            var sessionId = Guid.NewGuid();
            await scenario.Repository.TryCreatePendingAsync(scenario.PendingSession(sessionId));

            await scenario.CreateAgentService().ResumeAsync(sessionId, true);
            await scenario.CreateProcessor().ProcessNextAsync();

            var states = scenario.PublishedStates();
            Assert.Equal([WorkflowStage.Approved, WorkflowStage.Processing, WorkflowStage.Completed], states.Select(s => s.Stage));
            Assert.All(states, s => Assert.Equal((TenantA, sessionId), (s.TenantId, s.SessionId)));
            Assert.Equal([2, 3, 4], states.Select(s => s.Generation));
        }

        [Fact]
        public async Task RejectedByOperator_PublishesRejectedByOperator()
        {
            var scenario = new TransferScenario();
            var sessionId = Guid.NewGuid();
            await scenario.Repository.TryCreatePendingAsync(scenario.PendingSession(sessionId));

            await scenario.CreateAgentService().ResumeAsync(sessionId, false);

            Assert.Equal(WorkflowStage.RejectedByOperator, Assert.Single(scenario.PublishedStates()).Stage);
        }

        [Fact]
        public async Task InvalidatedByBoundedReevaluation_PublishesInvalidatedWithTheDomainCode()
        {
            var scenario = new TransferScenario();
            var sessionId = Guid.NewGuid();
            await scenario.Repository.TryCreatePendingAsync(scenario.PendingSession(sessionId));
            await scenario.CreateAgentService().ResumeAsync(sessionId, true);
            scenario.Ledger.Freeze(TenantA, TransferScenario.OperatingAccount);

            await scenario.CreateProcessor().ProcessNextAsync();

            var last = scenario.PublishedStates().Last();
            Assert.Equal((WorkflowStage.Invalidated, "AccountFrozen"), (last.Stage, last.OutcomeCode));
        }

        private static AgentStatePayload Payload(WorkflowStage stage) =>
            new(TenantA, Guid.NewGuid(), stage, null, null, DateTimeOffset.UnixEpoch);
    }
}
