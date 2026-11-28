using System.Text.Json;
using Foragent.Agent.Mcp;
using Foragent.Agent.Tests.BrowserTask;
using Foragent.Browser;
using Foragent.Capabilities;
using Foragent.Credentials;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using RockBot.Host;

namespace Foragent.Agent.Tests.Mcp;

/// <summary>
/// Foragent's MCP surface in-process over real streamable HTTP: the
/// production <see cref="ForagentMcpServiceCollectionExtensions.AddForagentMcpServer"/>
/// wiring (auth, tools, resources, Tasks) and the real capabilities, with a
/// scripted model, fake browser and in-memory stores behind them.
/// </summary>
internal sealed class ForagentServerHarness : IAsyncDisposable
{
    public const string ApiKey = "test-key-123";
    public const string CallerId = "test-caller";

    /// <summary>A second, unrelated tenant.</summary>
    public const string OtherApiKey = "other-key-456";
    public const string OtherCallerId = "other-caller";

    /// <summary>A credential whose value must never leave the process.</summary>
    public const string CanaryCredentialId = "canary-site";
    public const string CanarySecret = "CANARY-7f3e9b-do-not-leak";

    private readonly WebApplication _app;
    private readonly List<McpClient> _clients = [];

    private ForagentServerHarness(WebApplication app, Uri baseUri, HarnessBrowserFactory browser, FakeSkillStore skills)
    {
        _app = app;
        BaseUri = baseUri;
        Browser = browser;
        Skills = skills;
    }

    public Uri BaseUri { get; }

    public Uri McpUri => new(BaseUri, ForagentMcpServiceCollectionExtensions.McpPath);

    public HarnessBrowserFactory Browser { get; }

    public FakeSkillStore Skills { get; }

    /// <summary>
    /// Starts the server. <paramref name="chatClient"/> is the raw model; the
    /// harness wraps it with function invocation the way production does.
    /// </summary>
    public static async Task<ForagentServerHarness> StartAsync(IChatClient chatClient)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ApiKeys:{ApiKey}:CallerId"] = CallerId,
            [$"ApiKeys:{OtherApiKey}:CallerId"] = OtherCallerId,
            [$"Credentials:{CanaryCredentialId}:Kind"] = "username-password",
            [$"Credentials:{CanaryCredentialId}:Values:identifier"] = "someone",
            [$"Credentials:{CanaryCredentialId}:Values:password"] = CanarySecret,
        });

        var browser = new HarnessBrowserFactory();
        var skills = new FakeSkillStore();

        builder.Services.AddSingleton<IBrowserSessionFactory>(browser);
        builder.Services.AddSingleton<ISkillStore>(skills);
        builder.Services.AddSingleton<ILongTermMemory>(new FakeLongTermMemory());
        builder.Services.AddSingleton(new ChatClientBuilder(chatClient).UseFunctionInvocation().Build());
        builder.Services.AddForagentCredentials(builder.Configuration);
        builder.Services.AddForagentCapabilities();
        builder.Services.AddForagentMcpServer(
            builder.Configuration,
            new InMemoryMcpTaskStore { DefaultPollIntervalMs = 20 });

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapForagentMcp();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new ForagentServerHarness(app, new Uri(address), browser, skills);
    }

    /// <summary>Connects an MCP client that authenticates with <paramref name="apiKey"/>.</summary>
    public async Task<McpClient> ConnectAsync(string? apiKey = ApiKey)
    {
        var transport = new HttpClientTransportOptions
        {
            Endpoint = McpUri,
            TransportMode = HttpTransportMode.StreamableHttp,
        };
        if (apiKey is not null)
            transport.AdditionalHeaders = new Dictionary<string, string> { ["X-Api-Key"] = apiKey };
        var client = await McpClient.CreateAsync(new HttpClientTransport(transport));
        _clients.Add(client);
        return client;
    }

    public static CallToolRequestParams Call(string tool, object arguments) => new()
    {
        Name = tool,
        Arguments = JsonSerializer.SerializeToElement(arguments)
            .EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.Clone()),
    };

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
            await client.DisposeAsync();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>
/// Browser double for the harness: one <see cref="FakeBrowserAgentPage"/> for
/// <c>browser_task</c>, and a responder for the form tools' plain pages.
/// </summary>
internal sealed class HarnessBrowserFactory : IBrowserSessionFactory
{
    public FakeBrowserAgentPage AgentPage { get; } = new();

    public Func<Uri, IBrowserPage> PageResponder { get; set; } = _ => new StubBrowserPage();

    public Task<IBrowserSession> CreateSessionAsync(CancellationToken ct = default) =>
        Task.FromResult<IBrowserSession>(new Session(this));

    public Task<IBrowserSession> CreateSessionAsync(Func<Uri, bool> allowedHost, CancellationToken ct = default) =>
        Task.FromResult<IBrowserSession>(new Session(this));

    private sealed class Session(HarnessBrowserFactory owner) : IBrowserSession
    {
        public Task<IBrowserPage> OpenPageAsync(Uri url, CancellationToken ct = default) =>
            Task.FromResult(owner.PageResponder(url));

        public Task<IBrowserAgentPage> OpenAgentPageAsync(CancellationToken ct = default) =>
            Task.FromResult<IBrowserAgentPage>(owner.AgentPage);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>A model that blocks until the call is cancelled, recording that it was.</summary>
internal sealed class BlockingChatClient : IChatClient
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started.TrySetResult();
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Cancelled.TrySetResult();
            throw;
        }
        throw new InvalidOperationException("unreachable");
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}
