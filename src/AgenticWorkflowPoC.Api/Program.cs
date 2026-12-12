using System.Globalization;
using System.Threading.Channels;
using AgenticWorkflowPoC.Api.Configuration;
using AgenticWorkflowPoC.Api.Development;
using AgenticWorkflowPoC.Api.Security;
using AgenticWorkflowPoC.Api.Services;
using AgenticWorkflowPoC.Core.Entities;
using AgenticWorkflowPoC.Core.Interfaces;
using AgenticWorkflowPoC.Plugins.Financial;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Polly;

var builder = WebApplication.CreateBuilder( args );

// 1. Base API configuration
// Use NewtonsoftJson to avoid System.Text.Json async PipeWriter issues in TestServer
builder.Services.AddControllers().AddNewtonsoftJson();
builder.Services.AddEndpointsApiExplorer();

// Semantic observability (Chapter 5): OTLP export, only when OpenTelemetry:Endpoint is configured.
builder.Services.AddObservability(builder.Configuration);

// Development override (see the end of this file): fake model and in-memory stores, no SQL Server.
var useFakeChat = builder.Configuration["USE_FAKE_CHAT"] == "true";

// 2. Infrastructure (SQL Server via Dapper, Chapter 4 connection factory)
if (!useFakeChat)
{
    builder.Services.AddSqlPersistence(builder.Configuration);
}

builder.Services.AddHostedService<HitlSessionWorker>();

// HITL resume signals (Chapter 3): bounded channel used only as a wake-up trigger after the
// approval has been committed to SQL.
builder.Services.Configure<HitlWorkerOptions>(builder.Configuration.GetSection(HitlWorkerOptions.SectionName));
builder.Services.AddSingleton(sp =>
    ResumeSignalChannel.Create(sp.GetRequiredService<IOptions<HitlWorkerOptions>>().Value.ChannelCapacity));
builder.Services.AddSingleton(sp => sp.GetRequiredService<Channel<ResumedWorkflowEvent>>().Reader);
builder.Services.AddSingleton(sp => sp.GetRequiredService<Channel<ResumedWorkflowEvent>>().Writer);

// Workflow-state offload (Chapter 4): the request publishes to a bounded channel and returns; a background
// worker persists the projection. HITL suspensions and transfers are NOT offloaded: they stay synchronous.
builder.Services.Configure<AgentStateOffloadOptions>(builder.Configuration.GetSection(AgentStateOffloadOptions.SectionName));
builder.Services.AddSingleton(sp =>
    AgentStateChannel.Create(sp.GetRequiredService<IOptions<AgentStateOffloadOptions>>().Value.Capacity));
builder.Services.AddSingleton(sp => sp.GetRequiredService<Channel<AgentStatePayload>>().Reader);
builder.Services.AddSingleton(sp => sp.GetRequiredService<Channel<AgentStatePayload>>().Writer);
builder.Services.AddSingleton<IAgentStatePublisher, ChannelAgentStatePublisher>();

// Drain worker: Polly v8 pipeline (retry + circuit breaker + timeout) and a dead letter queue (Chapter 4, 4.4).
// The resilience enricher tags Polly's metrics, which the observability chapter exports.
builder.Services.AddResilienceEnricher();
builder.Services.AddResiliencePipeline(AgentStateDrainWorker.PipelineName, (pipeline, context) =>
    AgentStateResilience.Configure(
        pipeline,
        context.ServiceProvider.GetRequiredService<IOptions<AgentStateOffloadOptions>>().Value));
builder.Services.AddHostedService<AgentStateDrainWorker>();

builder.Services
    .AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthenticationHandler.SchemeName,
        _ => { });
builder.Services.AddAuthorization(options =>
    options.AddPolicy(AuthorizationPolicies.RequireAdminRole, policy => policy.RequireRole("Admin")));

// Tenant context (Chapter 2): resolved only from the authenticated principal.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ITenantAccessor, HttpContextTenantAccessor>();
builder.Services.AddTenantPolicies(builder.Configuration);
builder.Services.AddSingleton(TimeProvider.System);

// 3. Agent Framework setup (local Ollama by default)
string modelId = builder.Configuration["Ollama:Model"] ?? "llama3.1";
string endpoint = builder.Configuration["Ollama:Endpoint"] ?? "http://localhost:11434";

builder.Services.AddAgenticWorkflow(modelId, endpoint);

// Development override: when USE_FAKE_CHAT=true the app registers a deterministic fake IChatClient
// and in-memory HITL/ledger stores, so local runs and HTTP tests work without Ollama or SQL Server.
if (useFakeChat)
{
    var highValue = builder.Configuration["FAKE_HIGH_VALUE_TRANSFER"] != "false";
    builder.Services.RemoveAllKeyed<IChatClient>(AgentFrameworkSetup.ModelClientKey);
    builder.Services.AddKeyedSingleton<IChatClient>(
        AgentFrameworkSetup.ModelClientKey,
        highValue ? FakeChatClient.HighValueTransfer() : FakeChatClient.LowValueTransfer());
    builder.Services.AddSingleton<IHitlSessionRepository, InMemoryHitlSessionRepository>();
    builder.Services.AddSingleton<IAgentStateStore, InMemoryAgentStateStore>();

    var ledger = new InMemoryLedger();
    foreach (var account in builder.Configuration.GetSection("DevLedger:Accounts").GetChildren())
    {
        ledger.SeedAccount(
            account["TenantId"] ?? throw new InvalidOperationException("DevLedger account requires TenantId."),
            account["AccountId"] ?? throw new InvalidOperationException("DevLedger account requires AccountId."),
            account["Currency"] ?? throw new InvalidOperationException("DevLedger account requires Currency."),
            decimal.Parse(account["Balance"] ?? "0", CultureInfo.InvariantCulture));
    }

    builder.Services.AddSingleton(ledger);
    builder.Services.AddSingleton<ILedgerReader>(sp => sp.GetRequiredService<InMemoryLedger>());
    builder.Services.AddSingleton<ITransferExecutor>(sp => sp.GetRequiredService<InMemoryLedger>());
}

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

app.Run();
