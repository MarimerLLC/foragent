using Foragent.Agent.Auth;
using Foragent.Agent.Takeover;
using Foragent.Capabilities.Confirmation;
using Foragent.Capabilities.Takeover;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace Foragent.Agent.Mcp;

/// <summary>
/// Wires Foragent's MCP server: API-key authentication, the three tools, the
/// resources, and the Tasks extension. Kept out of <c>Program.cs</c> so tests
/// can host the real MCP surface against test doubles without the LLM and
/// framework setup the executable needs.
/// </summary>
public static class ForagentMcpServiceCollectionExtensions
{
    /// <summary>The path the MCP endpoint is mapped at.</summary>
    public const string McpPath = "/mcp";

    /// <summary>How long a finished task's result stays retrievable.</summary>
    public static readonly TimeSpan TaskTimeToLive = TimeSpan.FromHours(2);

    /// <summary>
    /// How much longer than the hold timeout a parked run's token stays
    /// valid, so a retry that arrives just after a timeout still gets the
    /// suspended (resumable) result instead of "unknown".
    /// </summary>
    public static readonly TimeSpan HeldRunTokenMargin = TimeSpan.FromMinutes(5);

    /// <summary>The caller-facing task methods that name a task by id.</summary>
    private static readonly HashSet<string> TaskMethods = new(StringComparer.Ordinal)
    {
        TasksProtocol.MethodTasksGet,
        TasksProtocol.MethodTasksUpdate,
        TasksProtocol.MethodTasksCancel,
    };

    /// <summary>
    /// Registers authentication (keys from the <c>ApiKeys</c> config section:
    /// <c>ApiKeys:{key}:CallerId</c>, optional <c>ApiKeys:{key}:TenantId</c>),
    /// authorization, and the MCP server. <paramref name="taskStore"/>
    /// defaults to an in-memory store with a two-hour time-to-live.
    /// </summary>
    public static IServiceCollection AddForagentMcpServer(
        this IServiceCollection services,
        IConfiguration configuration,
        IMcpTaskStore? taskStore = null)
    {
        var apiKeys = configuration.GetSection("ApiKeys");
        services
            .AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationHandler.SchemeName,
                opts => apiKeys.Bind(opts.Keys));
        // Rebuild the scheme's options when the ApiKeys section changes, so a
        // rotated or revoked key takes effect without a restart.
        services.AddSingleton<IOptionsChangeTokenSource<ApiKeyAuthenticationOptions>>(
            new ConfigurationChangeTokenSource<ApiKeyAuthenticationOptions>(
                ApiKeyAuthenticationHandler.SchemeName, apiKeys));
        services.AddAuthorization();

        // Confirmation hold bounds (spec §3.5), and the parked-run machinery
        // for plain MRTR calls. The token key ring is ephemeral on purpose:
        // it only has to outlive a hold, and the registry it points into is
        // in-memory too, so a restart invalidates both together.
        services.AddOptions<ContextHoldOptions>().Bind(configuration.GetSection(ContextHoldOptions.SectionName));
        services.TryAddSingleton<HeldRunRegistry>();
        services.TryAddSingleton(sp => new HeldRunToken(
            new EphemeralDataProtectionProvider(sp.GetRequiredService<ILoggerFactory>()),
            sp.GetRequiredService<IOptions<ContextHoldOptions>>().Value.HoldTimeout + HeldRunTokenMargin));

        // Browser takeover (spec §5.7 item 2): the registry serves live views
        // at /takeover/{token} (MapForagentTakeover) and is the capabilities'
        // ITakeoverHost. Without Takeover:PublicBaseUrl it opens nothing, so
        // every takeover is unavailable. Replaces the capabilities' default
        // host whichever registers first.
        services.AddOptions<TakeoverOptions>().Bind(configuration.GetSection(TakeoverOptions.SectionName));
        services.TryAddSingleton<TakeoverRegistry>();
        services.RemoveAll<ITakeoverHost>();
        services.AddSingleton<ITakeoverHost>(sp => sp.GetRequiredService<TakeoverRegistry>());

        // Required by TenantScopedMcpTaskStore: ASP.NET only populates the
        // ambient HttpContext when IHttpContextAccessor is registered. Without
        // it the store sees no caller and can't scope tasks to a tenant.
        services.AddHttpContextAccessor();

        // Stateless streamable HTTP, like RockBot's own MCP servers: no
        // server-held session, so a pod restart doesn't strand callers, and
        // in-task elicitation (steps 11–12) goes through the task store.
        // One replica with an in-memory task store: a restart loses in-flight
        // tasks, which the caller sees as a lost task and can retry (spec
        // §3.6). More replicas need a durable, shared IMcpTaskStore.
        //
        // Tasks are scoped to the tenant that created them (spec §7.5): the
        // store records the owner and hides other tenants' tasks, and the
        // incoming filter below rejects tasks/get|update|cancel for a task the
        // caller doesn't own before the SDK's handlers run (tasks/cancel
        // cancels the execution directly, not through the store).
        // HttpContextAccessor reads a static AsyncLocal, so this instance sees
        // the same request as DI's.
        var scopedStore = new TenantScopedMcpTaskStore(
            taskStore ?? new InMemoryMcpTaskStore { DefaultTimeToLive = TaskTimeToLive },
            new HttpContextAccessor(),
            ownerRetention: TaskTimeToLive + TimeSpan.FromHours(1));

        services.AddMcpServer(opts =>
            {
                opts.ServerInfo = new() { Name = "Foragent", Version = ServerVersion };
                opts.ServerInstructions =
                    "Foragent drives a real browser for task-level work: browser_task for free-form intents, " +
                    "learn_form_schema then execute_form_batch for bulk form entry. Every call needs an explicit " +
                    "allowedHosts list. Credentials are passed by id (see the foragent://credentials resource), " +
                    "never by value.";
            })
            .WithHttpTransport(o => o.Stateless = true)
            .WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, ct) =>
            {
                if (context.JsonRpcMessage is JsonRpcRequest request
                    && TaskMethods.Contains(request.Method)
                    && request.Params?["taskId"] is JsonValue idNode
                    && idNode.TryGetValue<string>(out var taskId)
                    && !scopedStore.CallerMayAccess(taskId, context.User))
                {
                    // The same answer as for a task that doesn't exist.
                    throw new McpProtocolException($"Task '{taskId}' not found.", McpErrorCode.InvalidParams);
                }
                await next(context, ct);
            }))
            .WithTasks(scopedStore, t => t.ExecutionModeSelector = McpCallMode.Select)
            .WithTools<ForagentTools>(ForagentTools.ToolJsonOptions)
            .WithResources<ForagentResources>();

        return services;
    }

    /// <summary>Maps the MCP endpoint at <see cref="McpPath"/>, behind authentication.</summary>
    public static IEndpointConventionBuilder MapForagentMcp(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapMcp(McpPath).RequireAuthorization();

    private static string ServerVersion =>
        typeof(ForagentMcpServiceCollectionExtensions).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";
}
