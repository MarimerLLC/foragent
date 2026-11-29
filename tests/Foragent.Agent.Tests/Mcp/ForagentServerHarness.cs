using System.Text.Json;
using System.Text.Json.Nodes;
using Foragent.Agent.Mcp;
using Foragent.Agent.Takeover;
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

    /// <summary>A trusted caller whose key allows <c>confirm: "never"</c>.</summary>
    public const string TrustedApiKey = "trusted-key-789";
    public const string TrustedCallerId = "trusted-caller";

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
    /// With <paramref name="takeover"/>, <c>Takeover:PublicBaseUrl</c> is the
    /// harness's own address, so takeover links point back at it. With
    /// <paramref name="logs"/>, everything the server logs, at every level,
    /// goes there too.
    /// </summary>
    public static async Task<ForagentServerHarness> StartAsync(
        IChatClient chatClient, IReadOnlyDictionary<string, string?>? settings = null, bool takeover = false,
        CapturingLoggerProvider? logs = null)
    {
        // A pre-picked port can be taken by someone else before Kestrel binds
        // it; pick another and try again.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await StartOnceAsync(chatClient, settings, takeover, logs);
            }
            catch (IOException) when (takeover && attempt < 5)
            {
            }
        }
    }

    private static async Task<ForagentServerHarness> StartOnceAsync(
        IChatClient chatClient, IReadOnlyDictionary<string, string?>? settings, bool takeover, CapturingLoggerProvider? logs)
    {
        var builder = WebApplication.CreateSlimBuilder();
        // Takeover links need the address before the server starts (the
        // options are read when the endpoints are mapped), so pick a free
        // port up front instead of letting Kestrel choose.
        var port = takeover ? FreePort() : 0;
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.ClearProviders();
        if (logs is not null)
        {
            // A provider rule: the test bin's appsettings.json (Default=
            // Information) would otherwise win over a plain minimum level.
            builder.Logging.AddProvider(logs).AddFilter<CapturingLoggerProvider>(null, LogLevel.Trace);
        }
        var config = new Dictionary<string, string?>
        {
            [$"ApiKeys:{ApiKey}:CallerId"] = CallerId,
            [$"ApiKeys:{OtherApiKey}:CallerId"] = OtherCallerId,
            [$"ApiKeys:{TrustedApiKey}:CallerId"] = TrustedCallerId,
            [$"ApiKeys:{TrustedApiKey}:AllowConfirmNever"] = "true",
            [$"Credentials:{CanaryCredentialId}:Kind"] = "username-password",
            [$"Credentials:{CanaryCredentialId}:Values:identifier"] = "someone",
            [$"Credentials:{CanaryCredentialId}:Values:password"] = CanarySecret,
            // fill_credential needs the operator's bindings: where it may be
            // typed, and for whom (the caller id doubles as its tenant).
            [$"Credentials:{CanaryCredentialId}:Hosts"] = "social.example",
            [$"Credentials:{CanaryCredentialId}:Tenants"] = CallerId,
        };
        if (takeover)
            config["Takeover:PublicBaseUrl"] = $"http://127.0.0.1:{port}";
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            config[key] = value;
        builder.Configuration.AddInMemoryCollection(config);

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
        app.UseWebSockets();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapForagentMcp();
        app.MapForagentTakeover();
        try
        {
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new ForagentServerHarness(app, new Uri(address), browser, skills);
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal TakeoverRegistry Takeovers => Services.GetRequiredService<TakeoverRegistry>();

    public IStorageStateStore SavedSessions => Services.GetRequiredService<IStorageStateStore>();

    public IServiceProvider Services => _app.Services;

    /// <summary>
    /// Connects an MCP client that authenticates with <paramref name="apiKey"/>
    /// and answers elicitation with <paramref name="elicit"/> (no elicitation
    /// capability when null). Like RockBot, a client with a handler advertises
    /// form mode only, unless <paramref name="urlElicitation"/> also asks for
    /// URL mode. <paramref name="recorder"/> sees every HTTP exchange.
    /// </summary>
    public async Task<McpClient> ConnectAsync(
        string? apiKey = ApiKey,
        Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>>? elicit = null,
        RetryRewriter? rewriteRetry = null,
        bool urlElicitation = false,
        RecordingHandler? recorder = null,
        TimeSpan? httpTimeout = null,
        bool urlOnly = false)
    {
        var transport = new HttpClientTransportOptions
        {
            Endpoint = McpUri,
            TransportMode = HttpTransportMode.StreamableHttp,
        };
        if (apiKey is not null && rewriteRetry is null)
            transport.AdditionalHeaders = new Dictionary<string, string> { ["X-Api-Key"] = apiKey };
        var options = new McpClientOptions();
        if (elicit is not null)
            options.Handlers = new McpClientHandlers { ElicitationHandler = elicit };
        if (urlElicitation || urlOnly)
            options.Capabilities = new ClientCapabilities
            {
                Elicitation = urlOnly ? new ElicitationCapability { Url = new() } : new ElicitationCapability { Form = new(), Url = new() },
            };

        HttpMessageHandler handler = new HttpClientHandler();
        if (recorder is not null)
        {
            recorder.InnerHandler = handler;
            handler = recorder;
        }
        if (rewriteRetry is not null)
            handler = new RetryRewritingHandler(apiKey, rewriteRetry) { InnerHandler = handler };
        var http = rewriteRetry is null && recorder is null && httpTimeout is null
            ? new HttpClientTransport(transport)
            : new HttpClientTransport(
                transport,
                new HttpClient(handler) { Timeout = httpTimeout ?? TimeSpan.FromSeconds(100) },
                null,
                ownsHttpClient: true);
        var client = await McpClient.CreateAsync(http, options);
        _clients.Add(client);
        return client;
    }

    /// <summary>
    /// An elicitation handler that answers the confirmation form with
    /// <paramref name="decision"/> (or declines when null), recording each
    /// request. <paramref name="beforeAnswer"/> runs first, e.g. to assert the
    /// page saw no click yet.
    /// </summary>
    public static Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>> Answer(
        string? decision,
        List<ElicitRequestParams?>? seen = null,
        Func<CancellationToken, Task>? beforeAnswer = null) =>
        async (request, ct) =>
        {
            if (seen is not null)
            {
                lock (seen)
                    seen.Add(request);
            }
            if (beforeAnswer is not null)
                await beforeAnswer(ct);
            return decision is null
                ? new ElicitResult { Action = "decline" }
                : new ElicitResult
                {
                    Action = "accept",
                    Content = new Dictionary<string, JsonElement> { ["decision"] = JsonSerializer.SerializeToElement(decision) },
                };
        };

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
/// How to tamper with an MRTR retry (a <c>tools/call</c> that carries a
/// <c>requestState</c>): rewrite its params, and/or send it with another key.
/// </summary>
internal sealed record RetryRewriter(Action<JsonObject>? RewriteParams = null, string? ApiKeyOnRetry = null);

/// <summary>Applies a <see cref="RetryRewriter"/> to outgoing MCP requests.</summary>
internal sealed class RetryRewritingHandler(string? apiKey, RetryRewriter rewriter) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = apiKey;
        if (request.Content is not null && request.Method == HttpMethod.Post)
        {
            var body = await request.Content.ReadAsStringAsync(cancellationToken);
            if (JsonNode.Parse(body) is JsonObject message
                && message["params"] is JsonObject parameters
                && parameters.ContainsKey("requestState"))
            {
                rewriter.RewriteParams?.Invoke(parameters);
                key = rewriter.ApiKeyOnRetry ?? key;
                var content = new StringContent(message.ToJsonString(), System.Text.Encoding.UTF8);
                content.Headers.ContentType = request.Content.Headers.ContentType;
                request.Content = content;
            }
        }
        if (key is not null)
        {
            request.Headers.Remove("X-Api-Key");
            request.Headers.Add("X-Api-Key", key);
        }
        return await base.SendAsync(request, cancellationToken);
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

    /// <summary>What a session's export returns.</summary>
    public string ExportedState { get; set; } = """{"cookies":[{"name":"sid","value":"harness"}],"origins":[]}""";

    private readonly List<string?> _storageStates = [];

    /// <summary>The storage state each session was created with (null for a fresh one).</summary>
    public IReadOnlyList<string?> StorageStates
    {
        get { lock (_storageStates) return [.. _storageStates]; }
    }

    public Task<IBrowserSession> CreateSessionAsync(CancellationToken ct = default) =>
        CreateSessionAsync(_ => true, null, ct);

    public Task<IBrowserSession> CreateSessionAsync(Func<Uri, bool> allowedHost, CancellationToken ct = default) =>
        CreateSessionAsync(allowedHost, null, ct);

    public Task<IBrowserSession> CreateSessionAsync(Func<Uri, bool> allowedHost, string? storageState, CancellationToken ct = default)
    {
        lock (_storageStates)
            _storageStates.Add(storageState);
        return Task.FromResult<IBrowserSession>(new Session(this));
    }

    private sealed class Session(HarnessBrowserFactory owner) : IBrowserSession
    {
        public Task<IBrowserPage> OpenPageAsync(Uri url, CancellationToken ct = default) =>
            Task.FromResult(owner.PageResponder(url));

        public Task<IBrowserAgentPage> OpenAgentPageAsync(CancellationToken ct = default) =>
            Task.FromResult<IBrowserAgentPage>(owner.AgentPage);

        public Task<string> ExportStorageStateAsync(CancellationToken ct = default) =>
            Task.FromResult(owner.ExportedState);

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

/// <summary>Records every MCP request and response body (responses are buffered first).</summary>
internal sealed class RecordingHandler : DelegatingHandler
{
    private readonly List<string> _bodies = [];
    private readonly List<string> _responses = [];

    /// <summary>Only what the server sent back.</summary>
    public IReadOnlyList<string> Responses
    {
        get { lock (_bodies) return [.. _responses]; }
    }

    public IReadOnlyList<string> Bodies
    {
        get { lock (_bodies) return [.. _bodies]; }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is not null)
            Add(await request.Content.ReadAsStringAsync(cancellationToken));
        var response = await base.SendAsync(request, cancellationToken);
        await response.Content.LoadIntoBufferAsync(cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        Add(text);
        lock (_bodies)
            _responses.Add(text);
        return response;
    }

    private void Add(string body)
    {
        lock (_bodies)
            _bodies.Add(body);
    }
}
