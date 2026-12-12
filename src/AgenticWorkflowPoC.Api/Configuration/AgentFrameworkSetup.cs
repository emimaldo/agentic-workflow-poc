using System;
using AgenticWorkflowPoC.Api.Services;
using AgenticWorkflowPoC.Core.Entities;
using AgenticWorkflowPoC.Plugins;
using AgenticWorkflowPoC.Plugins.Financial;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using OllamaSharp;

namespace AgenticWorkflowPoC.Api.Configuration
{
    public static class AgentFrameworkSetup
    {
        /// <summary>Service key of the raw model client, below the MEAI middleware pipeline.</summary>
        public const string ModelClientKey = "model";

        public static IServiceCollection AddAgenticWorkflow(this IServiceCollection services, string modelId, string endpoint)
        {
            services.AddScoped<IHitlState, HitlStateService>();
            services.AddScoped<FinancialTransferPlugin>();

            // The model client is keyed so the fake profile and the tests can swap it while keeping the pipeline:
            // every call, real or fake, goes through the multi-tenant telemetry middleware (Chapter 5).
            services.AddKeyedSingleton<IChatClient>(ModelClientKey, (_, _) => new OllamaApiClient(new Uri(endpoint), modelId));
            services
                .AddChatClient(sp => sp.GetRequiredKeyedService<IChatClient>(ModelClientKey))
                .Use(inner => new TenantTelemetryChatClient(inner));
            services.AddSingleton<AIAgent>(sp => sp
                .GetRequiredService<IChatClient>()
                .AsAIAgent(
                    instructions: AgentDefaults.ExtractionPrompt,
                    name: "TransferIntentExtractor"));

            services.AddScoped<IExtractionValidator<EnrichedTransferCommand>, TransferExtractionValidator>();
            services.AddScoped<IAgentService, AgentService>();
            services.AddScoped<HitlWorkProcessor>();

            return services;
        }
    }
}
