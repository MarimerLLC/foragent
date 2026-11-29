using System.ClientModel;
using Foragent.Agent;
using Foragent.Agent.Mcp;
using Foragent.Agent.Sessions;
using Foragent.Agent.Takeover;
using Foragent.Browser;
using Foragent.Capabilities;
using Foragent.Credentials;
using Microsoft.Extensions.AI;
using OpenAI;
using RockBot.Host;
using RockBot.Llm;
using RockBot.Messaging.InProcess;

// Foragent: an MCP server (streamable HTTP at /mcp, with the Tasks extension)
// exposing three task-level browser tools — browser_task, learn_form_schema,
// execute_form_batch (spec v0.3 §5.2). Built on the RockBot framework for LLM
// tiers, skills, memory and the dream loop; it talks to no message broker.
var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddUserSecrets<Program>(optional: true);

// RockBot's function-invoking chat client logs every tool call's arguments
// and the start of its result at Information. For Foragent's planner those
// are the text it types (possibly a password) and page content, which must
// never reach logs (spec §7.4). Its warnings carry no arguments, so keep
// those. Framework-side redaction is tracked in docs/framework-feedback.md.
builder.Logging.AddFilter("RockBot.Host.RockBotFunctionInvokingChatClient", LogLevel.Warning);

// RockBot 0.19's host registers services whose dependencies (IToolRegistry,
// ProfileHolder) only exist in the full RockBot agent. Foragent never
// resolves them, but Development's build-time validation would refuse to
// start (`dotnet run` uses the Development profile). Keep scope validation;
// skip whole-container validation. Tracked in docs/framework-feedback.md.
builder.Host.UseDefaultServiceProvider((context, opts) =>
{
    opts.ValidateScopes = context.HostingEnvironment.IsDevelopment();
    opts.ValidateOnBuild = false;
});

// ── LLM (required — browser_task's planner and form-schema enrichment reason
//    over page content via Microsoft.Extensions.AI). Config is namespaced
//    under ForagentLlm so it can differ from any caller's LLM config. ──────

var llmSection = builder.Configuration.GetSection("ForagentLlm");
var llmEndpoint = llmSection["Endpoint"] is { Length: > 0 } e ? e
    : throw new InvalidOperationException("ForagentLlm:Endpoint is required. Set FORAGENT_LLM_ENDPOINT.");
var llmModelId = llmSection["ModelId"] is { Length: > 0 } m ? m
    : throw new InvalidOperationException("ForagentLlm:ModelId is required. Set FORAGENT_LLM_MODEL_ID.");
var llmApiKey = llmSection["ApiKey"] is { Length: > 0 } k ? k
    : throw new InvalidOperationException("ForagentLlm:ApiKey is required. Set FORAGENT_LLM_API_KEY.");

var openAiClient = new OpenAIClient(
    new ApiKeyCredential(llmApiKey),
    new OpenAIClientOptions { Endpoint = new Uri(llmEndpoint) });
var foragentChatClient = openAiClient.GetChatClient(llmModelId).AsIChatClient();

// ── Embeddings (optional, spec §5.6). Separate config section because
//    embedding deployments often live on a different Azure AI Foundry
//    subscription than chat completions. Missing config is logged once and
//    downgrades skill/memory retrieval to BM25-only. ────────────────────────
var embedSection = builder.Configuration.GetSection("ForagentEmbeddings");
var embedEndpoint = embedSection["Endpoint"];
var embedModelId = embedSection["ModelId"];
var embedApiKey = embedSection["ApiKey"];
var embeddingsConfigured = !string.IsNullOrWhiteSpace(embedEndpoint)
    && !string.IsNullOrWhiteSpace(embedModelId)
    && !string.IsNullOrWhiteSpace(embedApiKey);
if (embeddingsConfigured)
{
    var embeddingClient = new OpenAIClient(
        new ApiKeyCredential(embedApiKey!),
        new OpenAIClientOptions { Endpoint = new Uri(embedEndpoint!) })
        .GetEmbeddingClient(embedModelId!)
        .AsIEmbeddingGenerator();
    builder.Services.AddSingleton(embeddingClient);
}

// ── Messaging. The RockBot agent host still wants a bus (it subscribes and
//    the scheduler publishes), but nothing outside this process listens: an
//    in-process bus, as RockBot's own MCP servers use. ──────────────────────

builder.Services.AddRockBotInProcessMessaging();

// ── Tiered chat clients (spec §3.7, Appendix #17). One configured model is
//    aliased across Low/Balanced/High; capabilities that inject IChatClient
//    receive the Balanced tier. The factory inside AddRockBotTieredChatClients
//    already wraps with RockBotFunctionInvokingChatClient — AddRockBotChatClient
//    is redundant once this is called.
builder.Services.AddRockBotTieredChatClients(
    lowInnerClient: foragentChatClient,
    balancedInnerClient: foragentChatClient,
    highInnerClient: foragentChatClient);

// ── Agent host ──────────────────────────────────────────────────────────────

var agentName = builder.Configuration["Foragent:AgentName"] ?? "Foragent";

// Skill + long-term memory paths. File-backed stores from RockBot.Host; both
// directories are created on first write. docker-compose mounts a named volume
// at these paths so learned site knowledge survives container restarts.
var memorySection = builder.Configuration.GetSection("ForagentMemory");
var skillsPath = memorySection["SkillsPath"] ?? "data/skills";
var memoryPath = memorySection["MemoryPath"] ?? "data/memory";

// The framework's tool-call log otherwise resolves under the directives
// folder in the binary directory, which isn't writable in the container.
// It only records RockBot agent-loop sessions, which Foragent doesn't run,
// but the directory is created when the log is first resolved.
var toolCallLogPath = Path.GetFullPath(memorySection["ToolCallLogPath"] ?? "data/tool-call-log");
builder.Services.Configure<ToolCallLogOptions>(opts => opts.BasePath = toolCallLogPath);

// Dream loop (step 7.5). Opt-in via ForagentDreams:Enabled — default off so
// local `dotnet run` smoke tests don't trigger scheduled LLM calls. The
// docker-compose harness sets this to true. CronSchedule defaults to 03:00
// UTC daily; framework default is every 12 hours, too frequent for a browser
// worker. Directive files ship alongside the binary under ./directives/ —
// DreamService resolves each directive path relative to
// AgentProfileOptions.BasePath (relative paths combine against
// AppContext.BaseDirectory).
var dreamsSection = builder.Configuration.GetSection("ForagentDreams");
var dreamsEnabled = dreamsSection.GetValue<bool?>("Enabled") ?? false;
var directivesPath = dreamsSection["DirectivesPath"] ?? "directives";
var dreamsCron = dreamsSection["CronSchedule"] ?? "0 3 * * *";

builder.Services.Configure<AgentProfileOptions>(opts => opts.BasePath = directivesPath);

builder.Services.AddRockBotHost(agent =>
{
    agent.WithIdentity(agentName);

    // RockBot's tiered chat clients resolve IWorkingMemory on every call
    // (framework 0.19). Foragent doesn't use working memory itself; the
    // in-memory TTL cache it registers is cheap.
    agent.WithWorkingMemory();

    // Skills + long-term memory as the learning substrate (spec §5.6).
    // FileSkillStore / FileMemoryStore pick up an IEmbeddingGenerator from DI
    // when registered (see ForagentEmbeddings above); otherwise they fall back
    // to BM25 retrieval.
    agent.WithSkills(opts => opts.BasePath = skillsPath);
    agent.WithLongTermMemory(opts => opts.BasePath = memoryPath);

    if (dreamsEnabled)
    {
        agent.AddScheduling();
        agent.WithDreaming(opts =>
        {
            opts.Enabled = true;
            opts.CronSchedule = dreamsCron;

            // Task-shaped dream subtypes (see directives/dream.md).
            opts.SkillGapEnabled = true;
            opts.SequenceSkillDetectionEnabled = true;
            opts.MemoryMiningEnabled = true;

            // Personality-shaped subtypes — not applicable to a browser
            // worker. Disabling these skips both the LLM call and the
            // directive-file lookup.
            opts.PreferenceInferenceEnabled = false;
            opts.EpisodeExtractionEnabled = false;
            opts.TierRoutingReviewEnabled = false;
            opts.EntityExtractionEnabled = false;
            opts.GraphConsolidationEnabled = false;
            opts.IdentityReflectionEnabled = false;
            opts.DlqReviewEnabled = false;
            opts.WispFailureAnalysisEnabled = false;

            // No protected skills: the goal is that the dream improves
            // primer skills over time, not that primers are frozen (operator
            // can still edit them through other channels). RockBot 0.10.45
            // removed DreamOptions.ProtectedSkillPrefixes; Foragent had it
            // empty, so nothing changes.
        });
    }

    agent.Services.AddForagentCapabilities();
    agent.Services.AddHostedService<BskySeedSkillService>();
});

builder.Services.AddForagentBrowser();

// ── Credentials ─────────────────────────────────────────────────────────────
// In-memory broker bound to the "Credentials" config section (populated via
// user-secrets in dev). Production deployments swap in the k8s-secrets
// broker (spec §6.3, step 13).
builder.Services.AddForagentCredentials(builder.Configuration);

// ── Saved sessions (spec §6.5). With ForagentSessions:Path (appsettings sets
//    data/sessions) a signed-in browser session is kept per tenant and
//    credential id in Data Protection-encrypted files that survive a
//    restart; the key ring sits at ForagentSessions:KeysPath. ─────────────
builder.Services.AddForagentSessions(builder.Configuration);

// ── MCP server (streamable HTTP + Tasks), behind API-key auth ──────────────

builder.Services.AddHealthChecks();
builder.Services.AddForagentMcpServer(builder.Configuration);

var app = builder.Build();

// The takeover live view streams over a WebSocket (spec §5.7 item 2).
app.UseWebSockets();
app.UseAuthentication();
app.UseAuthorization();
app.MapHealthChecks("/health");
app.MapForagentMcp();
app.MapForagentTakeover();

app.Logger.LogInformation(
    "Foragent starting — MCP at {Path} on {Urls}",
    ForagentMcpServiceCollectionExtensions.McpPath,
    string.Join(", ", app.Urls.DefaultIfEmpty("(default)")));

if (embeddingsConfigured)
{
    app.Logger.LogInformation(
        "ForagentEmbeddings configured ({ModelId}); skill + memory retrieval will use hybrid BM25 + vector.",
        embedModelId);
}
else
{
    app.Logger.LogWarning(
        "ForagentEmbeddings not configured — skill + memory retrieval will use BM25 only. "
        + "Set ForagentEmbeddings:Endpoint/ModelId/ApiKey to enable semantic retrieval.");
}

if (dreamsEnabled)
{
    app.Logger.LogInformation(
        "ForagentDreams enabled; daily dream pass on schedule '{Cron}' will consolidate skills and memory.",
        dreamsCron);
}
else
{
    app.Logger.LogInformation(
        "ForagentDreams disabled. Learned skills will accumulate without consolidation; "
        + "set ForagentDreams:Enabled=true to turn on the daily dream pass.");
}

app.Run();

public partial class Program;
