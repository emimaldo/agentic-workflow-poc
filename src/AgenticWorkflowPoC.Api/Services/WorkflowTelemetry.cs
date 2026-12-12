using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AgenticWorkflowPoC.Api.Services
{
    /// <summary>
    /// Semantic observability (Chapter 5): one <see cref="ActivitySource"/> and one <see cref="Meter"/> for the
    /// whole router, plus the attribute names in a single place. Spans and metrics carry identifiers
    /// (tenant, session, model) and outcomes, never the prompt, the model output, an IBAN or an amount.
    /// </summary>
    public static class WorkflowTelemetry
    {
        public const string SourceName = "AgenticWorkflowPoC.SemanticRouter";
        public const string MeterName = "AgenticWorkflowPoC.Metrics";

        /// <summary>Used when a model call reaches the middleware without a tenant. It should never appear.</summary>
        public const string OrphanTenant = "SYSTEM_ORPHAN";

        public static readonly ActivitySource Source = new(SourceName);
        public static readonly Meter Meter = new(MeterName);

        /// <summary>Tokens per tenant (the book's billing and auditing counter), split by input and output.</summary>
        public static readonly Counter<long> TokenUsage = Meter.CreateCounter<long>(
            "ai.semantic.token.usage",
            unit: "{token}",
            description: "Tokens consumed per tenant, by token type and model.");

        public static readonly Histogram<double> OperationDuration = Meter.CreateHistogram<double>(
            "gen_ai.client.operation.duration",
            unit: "s",
            description: "Duration of model calls, per tenant and model.");

        public static readonly Counter<long> WorkflowOutcomes = Meter.CreateCounter<long>(
            "workflow.outcomes",
            unit: "{request}",
            description: "Closed routing outcomes per tenant: completed (200), suspended (202), rejected (422).");

        /// <summary>Parses a W3C traceparent persisted in SQL (Chapter 5); false for null or malformed values.</summary>
        public static bool TryParseTraceParent(string? traceParent, out ActivityContext context)
        {
            context = default;
            return !string.IsNullOrWhiteSpace(traceParent)
                && ActivityContext.TryParse(traceParent, traceState: null, isRemote: true, out context);
        }

        // Chapter 4 pipeline, observed (Chapter 5).

        /// <summary>Payloads waiting in the state channel: +1 when published, -1 when the drain worker takes them.</summary>
        public static readonly UpDownCounter<long> StateChannelDepth = Meter.CreateUpDownCounter<long>(
            "agent_state.channel.depth",
            unit: "{payload}",
            description: "Workflow-state payloads waiting in the bounded channel.");

        public static readonly Counter<long> StateUpserts = Meter.CreateCounter<long>(
            "agent_state.upserts",
            unit: "{payload}",
            description: "Fenced upserts per tenant and result: inserted, updated or stale.");

        public static readonly Counter<long> StateDeadLetters = Meter.CreateCounter<long>(
            "agent_state.dead_letters",
            unit: "{payload}",
            description: "Payloads written to the dead letter queue, per tenant and error type.");

        public static readonly Counter<long> StateHolds = Meter.CreateCounter<long>(
            "agent_state.holds",
            unit: "{hold}",
            description: "Times the drain worker retained a payload because SQL Server was unavailable.");

        public static class Tags
        {
            public const string TenantId = "tenant.id";
            public const string SessionId = "session.id";
            public const string WorkflowIntent = "workflow.intent";
            public const string WorkflowOutcome = "workflow.outcome";
            public const string RejectionCode = "workflow.rejection_code";
            public const string ResumeOutcome = "workflow.resume_outcome";
            public const string ExecutionOutcome = "workflow.execution_outcome";
            public const string UpsertResult = "agent_state.upsert_result";
            public const string HoldReason = "agent_state.hold_reason";
            public const string PromptVersion = "prompt.version";
            public const string OperationName = "gen_ai.operation.name";
            public const string ProviderName = "gen_ai.provider.name";
            public const string RequestModel = "gen_ai.request.model";
            public const string ResponseModel = "gen_ai.response.model";
            public const string InputTokens = "gen_ai.usage.input_tokens";
            public const string OutputTokens = "gen_ai.usage.output_tokens";
            public const string TokenType = "gen_ai.token.type";
            public const string ErrorType = "error.type";
        }

        public static class Outcomes
        {
            public const string Completed = "completed";
            public const string Suspended = "suspended";
            public const string Rejected = "rejected";
        }
    }
}
