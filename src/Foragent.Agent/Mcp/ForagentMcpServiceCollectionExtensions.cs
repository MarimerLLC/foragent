using Foragent.Agent.Auth;
using Microsoft.AspNetCore.Authentication;
using ModelContextProtocol.Extensions.Tasks;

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
        services
            .AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationHandler.SchemeName,
                opts => configuration.GetSection("ApiKeys").Bind(opts.Keys));
        services.AddAuthorization();

        // Stateless streamable HTTP, like RockBot's own MCP servers: no
        // server-held session, so a pod restart doesn't strand callers, and
        // in-task elicitation (steps 11–12) goes through the task store.
        // One replica with an in-memory task store: a restart loses in-flight
        // tasks, which the caller sees as a lost task and can retry (spec
        // §3.6). More replicas need a durable, shared IMcpTaskStore.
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
            .WithTasks(
                taskStore ?? new InMemoryMcpTaskStore { DefaultTimeToLive = TimeSpan.FromHours(2) },
                t => t.ExecutionModeSelector = _ => McpTaskExecutionMode.Optional)
            .WithTools<ForagentTools>()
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
