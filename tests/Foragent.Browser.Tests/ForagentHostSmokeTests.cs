using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Foragent.Browser.Tests;

/// <summary>
/// Boots the real <c>Program</c> — production DI graph, RockBot host, real
/// Chromium — with an unreachable LLM, and drives it over MCP. Catches what
/// the MCP harness in Foragent.Agent.Tests can't: framework registrations
/// that only <c>Program.cs</c> makes (a RockBot upgrade once required
/// <c>WithWorkingMemory()</c> and only failed on the first real tool call).
/// </summary>
[Collection("Playwright")]
public sealed class ForagentHostSmokeTests : IDisposable
{
    private const string ApiKey = "smoke-key";
    private const string Secret = "HOST-SMOKE-SECRET-5521";

    // Program reads its configuration while building the host, before the
    // factory's own configuration hooks run, so it's passed the way an
    // operator would pass it: environment variables.
    private static readonly Dictionary<string, string> Environment = new()
    {
        ["ForagentLlm__Endpoint"] = "http://127.0.0.1:9/v1/",
        ["ForagentLlm__ModelId"] = "unreachable",
        ["ForagentLlm__ApiKey"] = "unreachable",
        [$"ApiKeys__{ApiKey}__CallerId"] = "smoke",
        ["Credentials__smoke-site__Kind"] = "username-password",
        ["Credentials__smoke-site__Values__password"] = Secret,
        ["Credentials__smoke-site__Tenants"] = "smoke",
    };

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "foragent-smoke-" + Guid.NewGuid().ToString("N"));

    public ForagentHostSmokeTests(TestPageServerFixture fixture)
    {
        _ = fixture; // ensures Chromium is installed before the host launches it
        foreach (var (key, value) in Environment)
            System.Environment.SetEnvironmentVariable(key, value);
        System.Environment.SetEnvironmentVariable("ForagentMemory__SkillsPath", Path.Combine(_dataDir, "skills"));
        System.Environment.SetEnvironmentVariable("ForagentMemory__MemoryPath", Path.Combine(_dataDir, "memory"));
        System.Environment.SetEnvironmentVariable("ForagentMemory__ToolCallLogPath", Path.Combine(_dataDir, "tool-call-log"));
        System.Environment.SetEnvironmentVariable("ForagentMemory__AgentDataPath", Path.Combine(_dataDir, "agent"));
    }

    [Fact]
    public async Task RealHost_ServesTools_AndRunsBrowserTaskThroughTheProductionGraph()
    {
        var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b => b.UseEnvironment("Development"));
        try
        {
            await RunSmokeAsync(factory);
        }
        finally
        {
            try
            {
                await factory.DisposeAsync();
            }
            catch (ObjectDisposedException)
            {
                // Under WebApplicationFactory, Program's app.Run() stops and
                // disposes the host, then the factory stops it again. RockBot's
                // InboundNotificationService cancels its already-disposed token
                // on that second stop. A test-host artefact (production stops
                // once); noted in docs/framework-feedback.md step 10.
            }
        }
    }

    private static async Task RunSmokeAsync(WebApplicationFactory<Program> factory)
    {
        var http = factory.CreateClient();

        await using var client = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(http.BaseAddress!, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["X-Api-Key"] = ApiKey },
            },
            http,
            ownsHttpClient: false));

        var tools = await client.ListToolsAsync();
        Assert.Equal(3, tools.Count);

        var credentials = await client.ReadResourceAsync("foragent://credentials");
        var catalog = Assert.IsType<TextResourceContents>(Assert.Single(credentials.Contents)).Text;
        Assert.Contains("smoke-site", catalog);
        Assert.DoesNotContain(Secret, catalog);

        // The model is unreachable, so the run can't succeed — but it must
        // resolve every dependency, launch a context, and come back as a
        // Foragent result rather than an unhandled server exception.
        var result = await client.CallToolAsync(
            "browser_task",
            new Dictionary<string, object?>
            {
                ["intent"] = "read the page title",
                ["allowedHosts"] = new[] { "127.0.0.1" },
                ["credentialId"] = "smoke-site",
                ["maxSeconds"] = 20,
            });

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.DoesNotContain("An error occurred invoking", text);
        Assert.DoesNotContain(Secret, text);
        if (result.IsError == true)
        {
            Assert.StartsWith("Browser task failed:", text);
        }
        else
        {
            var status = JsonDocument.Parse(text).RootElement.GetProperty("status").GetString();
            Assert.Contains(status, new[] { "failed", "incomplete" });
        }
    }

    public void Dispose()
    {
        foreach (var key in Environment.Keys)
            System.Environment.SetEnvironmentVariable(key, null);
        System.Environment.SetEnvironmentVariable("ForagentMemory__SkillsPath", null);
        System.Environment.SetEnvironmentVariable("ForagentMemory__MemoryPath", null);
        System.Environment.SetEnvironmentVariable("ForagentMemory__ToolCallLogPath", null);
        System.Environment.SetEnvironmentVariable("ForagentMemory__AgentDataPath", null);
        try
        {
            if (Directory.Exists(_dataDir))
                Directory.Delete(_dataDir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS cleans the temp directory.
        }
    }
}
