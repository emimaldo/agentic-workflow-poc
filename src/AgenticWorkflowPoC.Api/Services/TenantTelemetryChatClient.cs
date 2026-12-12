using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AgenticWorkflowPoC.Api.Services
{
    /// <summary>
    /// Multi-tenant telemetry middleware for the MEAI pipeline (Chapter 5). Every model call gets a span with the
    /// OpenTelemetry GenAI attributes and is counted per tenant, so the platform can answer how many tokens a
    /// tenant consumed, which model and prompt version ran, and how long it took.
    /// </summary>
    /// <remarks>
    /// The tenant and the prompt version arrive in <see cref="ChatOptions.AdditionalProperties"/>, set by
    /// deterministic C# from the authenticated context, never by the model. They are removed before delegating:
    /// provider adapters may forward unknown properties to the model's API. Nothing from the conversation (prompt,
    /// output) and no exception message is recorded.
    /// </remarks>
    public sealed class TenantTelemetryChatClient : DelegatingChatClient
    {
        public const string TenantKey = "tenant.id";
        public const string PromptVersionKey = "prompt.version";
        public const string SpanName = "ChatCompletion.SemanticExtraction";
        public const string OperationName = "invoke_workflow";

        private readonly string _providerName;
        private readonly string? _defaultModelId;

        public TenantTelemetryChatClient(IChatClient innerClient)
            : base(innerClient)
        {
            var metadata = innerClient.GetService<ChatClientMetadata>();
            _providerName = metadata?.ProviderName ?? "unknown";
            _defaultModelId = metadata?.DefaultModelId;
        }

        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var call = Begin(options);
            try
            {
                var response = await base.GetResponseAsync(messages, call.Options, cancellationToken);
                call.Succeeded(response.ModelId, response.Usage);
                return response;
            }
            catch (Exception exception)
            {
                call.Failed(exception);
                throw;
            }
            finally
            {
                call.Dispose();
            }
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Not used by the router today, but no model call may bypass the telemetry or leak the tenant.
            var call = Begin(options);
            string? responseModel = null;
            UsageDetails? usage = null;
            await using var updates = base.GetStreamingResponseAsync(messages, call.Options, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            try
            {
                while (true)
                {
                    ChatResponseUpdate update;
                    try
                    {
                        if (!await updates.MoveNextAsync())
                        {
                            break;
                        }

                        update = updates.Current;
                    }
                    catch (Exception exception)
                    {
                        call.Failed(exception);
                        throw;
                    }

                    responseModel ??= update.ModelId;
                    foreach (var content in update.Contents.OfType<UsageContent>())
                    {
                        usage ??= new UsageDetails();
                        usage.Add(content.Details);
                    }

                    yield return update;
                }

                call.Succeeded(responseModel, usage);
            }
            finally
            {
                call.Dispose();
            }
        }

        private ModelCall Begin(ChatOptions? options)
        {
            var tenantId = TakeTelemetryValue(options, TenantKey) ?? WorkflowTelemetry.OrphanTenant;
            var promptVersion = TakeTelemetryValue(options, PromptVersionKey);
            var requestModel = options?.ModelId ?? _defaultModelId ?? "unknown";

            var activity = WorkflowTelemetry.Source.StartActivity(SpanName, ActivityKind.Client);
            if (activity is not null)
            {
                activity.SetTag(WorkflowTelemetry.Tags.OperationName, OperationName);
                activity.SetTag(WorkflowTelemetry.Tags.ProviderName, _providerName);
                activity.SetTag(WorkflowTelemetry.Tags.RequestModel, requestModel);
                activity.SetTag(WorkflowTelemetry.Tags.TenantId, tenantId);
                if (promptVersion is not null)
                {
                    activity.SetTag(WorkflowTelemetry.Tags.PromptVersion, promptVersion);
                }
            }

            return new ModelCall(activity, WithoutTelemetryValues(options), tenantId, requestModel, Stopwatch.GetTimestamp());
        }

        private static string? TakeTelemetryValue(ChatOptions? options, string key) =>
            options?.AdditionalProperties is { } properties && properties.TryGetValue(key, out var value)
                ? value?.ToString()
                : null;

        /// <summary>A copy of the options without the telemetry-only keys; the caller's options are not modified.</summary>
        private static ChatOptions? WithoutTelemetryValues(ChatOptions? options)
        {
            if (options?.AdditionalProperties is not { } properties
                || !(properties.ContainsKey(TenantKey) || properties.ContainsKey(PromptVersionKey)))
            {
                return options;
            }

            var copy = options.Clone();
            var remaining = new AdditionalPropertiesDictionary();
            foreach (var (key, value) in properties)
            {
                if (key is not (TenantKey or PromptVersionKey))
                {
                    remaining[key] = value;
                }
            }

            copy.AdditionalProperties = remaining.Count > 0 ? remaining : null;
            return copy;
        }

        private sealed class ModelCall(
            Activity? activity,
            ChatOptions? options,
            string tenantId,
            string requestModel,
            long startedAt) : IDisposable
        {
            private string? _errorType;

            public ChatOptions? Options { get; } = options;

            public void Succeeded(string? responseModel, UsageDetails? usage)
            {
                var input = usage?.InputTokenCount ?? 0;
                var output = usage?.OutputTokenCount ?? 0;

                // SaaS billing and auditing view: per tenant, split by token type (input and output are priced apart).
                WorkflowTelemetry.TokenUsage.Add(input, Tag(WorkflowTelemetry.Tags.TenantId, tenantId),
                    Tag(WorkflowTelemetry.Tags.TokenType, "input"), Tag(WorkflowTelemetry.Tags.RequestModel, requestModel));
                WorkflowTelemetry.TokenUsage.Add(output, Tag(WorkflowTelemetry.Tags.TenantId, tenantId),
                    Tag(WorkflowTelemetry.Tags.TokenType, "output"), Tag(WorkflowTelemetry.Tags.RequestModel, requestModel));

                if (activity is not null)
                {
                    activity.SetTag(WorkflowTelemetry.Tags.ResponseModel, responseModel);
                    activity.SetTag(WorkflowTelemetry.Tags.InputTokens, input);
                    activity.SetTag(WorkflowTelemetry.Tags.OutputTokens, output);
                    activity.SetStatus(ActivityStatusCode.Ok);
                }
            }

            public void Failed(Exception exception)
            {
                // The type only: an exception message can carry request data or internal names.
                _errorType = exception.GetType().FullName;
                activity?.SetTag(WorkflowTelemetry.Tags.ErrorType, _errorType);
                activity?.SetStatus(ActivityStatusCode.Error);
            }

            public void Dispose()
            {
                var elapsed = Stopwatch.GetElapsedTime(startedAt).TotalSeconds;
                if (_errorType is null)
                {
                    WorkflowTelemetry.OperationDuration.Record(elapsed,
                        Tag(WorkflowTelemetry.Tags.TenantId, tenantId), Tag(WorkflowTelemetry.Tags.RequestModel, requestModel));
                }
                else
                {
                    WorkflowTelemetry.OperationDuration.Record(elapsed,
                        Tag(WorkflowTelemetry.Tags.TenantId, tenantId), Tag(WorkflowTelemetry.Tags.RequestModel, requestModel),
                        Tag(WorkflowTelemetry.Tags.ErrorType, _errorType));
                }

                activity?.Dispose();
            }

            private static KeyValuePair<string, object?> Tag(string key, object? value) => new(key, value);
        }
    }
}
