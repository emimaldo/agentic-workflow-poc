using System.Threading.Channels;
using AgenticWorkflowPoC.Core.Entities;

namespace AgenticWorkflowPoC.Api.Services
{
    public sealed class AgentStateOffloadOptions
    {
        public const string SectionName = "AgentStateOffload";

        /// <summary>Bounded capacity of the in-memory state channel. When full, producers wait.</summary>
        public int Capacity { get; set; } = 2048;

        /// <summary>Maximum payloads the drain worker reads per round before writing them.</summary>
        public int BatchSize { get; set; } = 64;

        /// <summary>Retries of a transient failure, with exponential backoff and jitter.</summary>
        public int MaxRetryAttempts { get; set; } = 4;

        public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(200);

        /// <summary>Timeout of each single upsert attempt.</summary>
        public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>How long the circuit stays open once SQL Server looks down (Polly minimum: 500 ms).</summary>
        public TimeSpan BreakDuration { get; set; } = TimeSpan.FromSeconds(15);

        /// <summary>Pause between attempts while a batch is retained because SQL Server is unreachable.</summary>
        public TimeSpan HoldDelay { get; set; } = TimeSpan.FromSeconds(5);
    }

    public static class AgentStateChannel
    {
        /// <summary>
        /// Unbounded channels are prohibited (Chapter 4, 4.2): with <see cref="BoundedChannelFullMode.Wait"/>
        /// a traffic spike slows producers down instead of exhausting memory or dropping state.
        /// </summary>
        public static Channel<AgentStatePayload> Create(int capacity) =>
            Channel.CreateBounded<AgentStatePayload>(new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });
    }

    /// <summary>
    /// Producer side of the state offload (Chapter 4). Publishing never touches the database: the payload
    /// goes to the bounded channel and the drain worker persists it.
    /// </summary>
    public interface IAgentStatePublisher
    {
        ValueTask PublishAsync(AgentStatePayload payload, CancellationToken cancellationToken = default);
    }

    public sealed class ChannelAgentStatePublisher : IAgentStatePublisher
    {
        private readonly ChannelWriter<AgentStatePayload> _writer;
        private readonly ILogger<ChannelAgentStatePublisher> _logger;

        public ChannelAgentStatePublisher(ChannelWriter<AgentStatePayload> writer, ILogger<ChannelAgentStatePublisher> logger)
        {
            _writer = writer;
            _logger = logger;
        }

        public async ValueTask PublishAsync(AgentStatePayload payload, CancellationToken cancellationToken = default)
        {
            try
            {
                // Waits (asynchronously) while the channel is full: backpressure, never a silent drop.
                await _writer.WriteAsync(payload, cancellationToken);
                WorkflowTelemetry.StateChannelDepth.Add(1);
            }
            catch (ChannelClosedException)
            {
                // The host is shutting down and the drain worker already completed the channel. The source of
                // truth (HitlSessions, Transfers) is committed; losing this projection update must not turn a
                // completed transfer into a 500.
                _logger.LogWarning(
                    "State channel closed; projection update dropped for session {SessionId} ({Stage}).",
                    payload.SessionId,
                    payload.Stage);
            }
        }
    }
}
