using System.Text;
using System.Text.Json;
using Foragent.Agent.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Foragent.Browser.Tests;

/// <summary>
/// The secret-leak sweep through the real host: the production
/// <c>Program</c> (RockBot's tiered, function-invoking chat client and the
/// log filter Program.cs puts on it, the Data Protection session store, the
/// file-backed skill and memory stores), real Chromium, and a fake
/// OpenAI-compatible model that signs in with <c>fill_credential</c>. Every log
/// level is captured, every activity recorded, every MCP body kept, and every
/// file Foragent wrote is read back; neither the credential value nor the
/// site's session cookie may appear in any of them, nor in anything sent to
/// the model provider.
/// </summary>
[Collection("Playwright")]
public sealed class SecretLeakHostTests : IDisposable
{
    private const string ApiKey = "leak-sweep-key";
    private const string Tenant = "leak-sweep";
    private const string Secret = "HOST-LEAK-SECRET-3e7a-do-not-leak";
    private const string User = "leak-user";

    private readonly TestPageServerFixture _pages;
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "foragent-leak-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _variables = [];

    public SecretLeakHostTests(TestPageServerFixture pages)
    {
        _pages = pages;
    }

    private void Set(string key, string value)
    {
        _variables.Add(key);
        Environment.SetEnvironmentVariable(key, value);
    }

    [Fact]
    public async Task SigningInWithACredential_LeaksItNowhere()
    {
        await using var model = await FakeOpenAiServer.StartAsync();
        var host = new Uri(_pages.BaseUrl).Host;
        // Program reads configuration while building the host, so it is passed
        // as an operator would: environment variables.
        Set("ForagentLlm__Endpoint", model.Endpoint);
        Set("ForagentLlm__ModelId", "fake");
        Set("ForagentLlm__ApiKey", "fake");
        Set($"ApiKeys__{ApiKey}__CallerId", Tenant);
        Set("Credentials__leak-site__Kind", "username-password");
        Set("Credentials__leak-site__Values__identifier", User);
        Set("Credentials__leak-site__Values__password", Secret);
        Set("Credentials__leak-site__Hosts", host);
        Set("Credentials__leak-site__Tenants", Tenant);
        Set("ForagentMemory__SkillsPath", Path.Combine(_dataDir, "skills"));
        Set("ForagentMemory__MemoryPath", Path.Combine(_dataDir, "memory"));
        Set("ForagentMemory__AgentDataPath", Path.Combine(_dataDir, "agent"));
        Set("ForagentMemory__ToolCallLogPath", Path.Combine(_dataDir, "tool-call-log"));
        Set("ForagentSessions__Path", Path.Combine(_dataDir, "sessions"));
        Set("ForagentSessions__KeysPath", Path.Combine(_dataDir, "keys"));
        // Everything, at every level, except what Program.cs filters itself.
        Set("Logging__LogLevel__Default", "Trace");
        Set("Logging__LogLevel__Microsoft.AspNetCore", "Trace");

        var logs = new CapturingLoggerProvider();
        using var activities = new ActivityCapture();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseEnvironment("Development")
            .ConfigureServices(s => s.AddSingleton<ILoggerProvider>(logs)));
        var recorder = new Recorder();
        try
        {
            var http = factory.CreateDefaultClient(recorder);
            await using var client = await McpClient.CreateAsync(new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = new Uri(http.BaseAddress!, "/mcp"),
                    TransportMode = HttpTransportMode.StreamableHttp,
                    AdditionalHeaders = new Dictionary<string, string> { ["X-Api-Key"] = ApiKey },
                },
                http,
                ownsHttpClient: false));

            var result = await client.CallToolAsync("browser_task", new Dictionary<string, object?>
            {
                ["intent"] = "sign in",
                ["url"] = _pages.Url("/login").ToString(),
                ["allowedHosts"] = new[] { host },
                ["credentialId"] = "leak-site",
                ["maxSeconds"] = 60,
            }).AsTask().WaitAsync(TimeSpan.FromSeconds(90));

            var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
            Assert.True(model.Errors.IsEmpty, string.Join("\n", model.Errors));
            Assert.False(result.IsError == true, text);
            Assert.Equal("done", JsonDocument.Parse(text).RootElement.GetProperty("status").GetString());
        }
        finally
        {
            await DisposeAsync(factory);
        }

        // The positive control: the credential really was typed and sent.
        Assert.Contains((User, Secret), _pages.Logins);
        Assert.Contains(model.Requests, r => r.Contains("fill_credential", StringComparison.Ordinal));
        Assert.NotEmpty(logs.Records);
        Assert.True(activities.Count > 0, "no activities were recorded");
        Assert.True(Directory.Exists(Path.Combine(_dataDir, "sessions")), "no session was saved");

        var files = Directory.EnumerateFiles(_dataDir, "*", SearchOption.AllDirectories)
            .Select(f => (Path: f, Text: Encoding.UTF8.GetString(File.ReadAllBytes(f))))
            .ToList();
        Assert.NotEmpty(files);
        var places = new Dictionary<string, string>
        {
            ["logs"] = logs.AllText(),
            ["traces"] = activities.AllText(),
            ["MCP bodies"] = string.Join("\n", recorder.Bodies),
            ["requests to the model provider"] = string.Join("\n", model.Requests),
        };
        foreach (var (path, content) in files)
            places[Path.GetRelativePath(_dataDir, path)] = content;

        foreach (var canary in new[] { Secret, TestPageServerFixture.LoginCookie })
        {
            foreach (var (where, content) in places)
                Assert.False(content.Contains(canary, StringComparison.Ordinal), $"'{canary}' leaked into {where}");
        }
        // Text the planner typed itself is in its own conversation, by
        // design, but nowhere else.
        Assert.Contains(model.Requests, r => r.Contains(FakeOpenAiServer.TypedSecret, StringComparison.Ordinal));
        foreach (var (where, content) in places.Where(p => p.Key != "requests to the model provider"))
            Assert.False(content.Contains(FakeOpenAiServer.TypedSecret, StringComparison.Ordinal), $"typed text leaked into {where}");
    }

    private static async Task DisposeAsync(WebApplicationFactory<Program> factory)
    {
        try
        {
            await factory.DisposeAsync();
        }
        catch (ObjectDisposedException)
        {
            // RockBot's InboundNotificationService on WebApplicationFactory's
            // second stop; see ForagentHostSmokeTests.
        }
    }

    public void Dispose()
    {
        foreach (var key in _variables)
            Environment.SetEnvironmentVariable(key, null);
        try
        {
            if (Directory.Exists(_dataDir))
                Directory.Delete(_dataDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Keeps every MCP request and response body.</summary>
    private sealed class Recorder : DelegatingHandler
    {
        private readonly List<string> _bodies = [];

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
            Add(await response.Content.ReadAsStringAsync(cancellationToken));
            return response;
        }

        private void Add(string body)
        {
            lock (_bodies)
                _bodies.Add(body);
        }
    }
}
