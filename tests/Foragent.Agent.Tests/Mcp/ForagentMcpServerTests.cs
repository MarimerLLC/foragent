using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Foragent.Agent.Mcp;
using Foragent.Agent.Tests.BrowserTask;
using Foragent.Agent.Tests.Forms;
using Foragent.Browser;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Foragent.Agent.Tests.Mcp;

/// <summary>
/// End-to-end tests of the MCP surface over real streamable HTTP: tool
/// annotations, auth, plain and task-mode calls, progress, resources,
/// cancellation, and that credential values never cross the boundary.
/// </summary>
public class ForagentMcpServerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ListTools_AdvertisesThreeToolsWithAnnotations()
    {
        await using var server = await ForagentServerHarness.StartAsync(new ScriptedChatClient());
        var client = await server.ConnectAsync();

        var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name);

        Assert.Equal(
            [ForagentTools.BrowserTaskName, ForagentTools.ExecuteFormBatchName, ForagentTools.LearnFormSchemaName],
            tools.Keys.Order(StringComparer.Ordinal));

        // The caller's consequential-action gate keys off readOnlyHint: the
        // two tools that can change the world must never claim read-only.
        var browser = tools[ForagentTools.BrowserTaskName].ProtocolTool.Annotations!;
        Assert.False(browser.ReadOnlyHint);
        Assert.True(browser.DestructiveHint);
        Assert.True(browser.OpenWorldHint);

        var batch = tools[ForagentTools.ExecuteFormBatchName].ProtocolTool.Annotations!;
        Assert.False(batch.ReadOnlyHint);
        Assert.True(batch.DestructiveHint);

        var learn = tools[ForagentTools.LearnFormSchemaName].ProtocolTool.Annotations!;
        Assert.True(learn.ReadOnlyHint);
        Assert.False(learn.DestructiveHint);

        // Required arguments are advertised as required.
        var schema = tools[ForagentTools.BrowserTaskName].ProtocolTool.InputSchema;
        var required = schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("intent", required);
        Assert.Contains("allowedHosts", required);
        Assert.NotNull(tools[ForagentTools.BrowserTaskName].ProtocolTool.OutputSchema);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-key")]
    public async Task Unauthenticated_Requests_Get401(string? apiKey)
    {
        await using var server = await ForagentServerHarness.StartAsync(new ScriptedChatClient());
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, server.McpUri)
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""",
                Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (apiKey is not null)
            request.Headers.Add("X-Api-Key", apiKey);

        using var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task BearerToken_IsAcceptedAsApiKey()
    {
        await using var server = await ForagentServerHarness.StartAsync(new ScriptedChatClient());
        var transport = new HttpClientTransportOptions
        {
            Endpoint = server.McpUri,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {ForagentServerHarness.ApiKey}" },
        };
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(transport));

        Assert.NotEmpty(await client.ListToolsAsync());
    }

    [Fact]
    public async Task BrowserTask_PlainCall_ReturnsStructuredContent_AndProgress()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.ToolCall("snapshot"),
            ScriptedChatClient.ToolCall("done", new { summary = "found it", result = "Example Domain" }),
            ScriptedChatClient.Text("stopping"));
        await using var server = await ForagentServerHarness.StartAsync(model);
        var recorder = new RecordingHandler();
        var client = await server.ConnectAsync(recorder: recorder);
        // Passing a sink makes the client send a progress token.
        var progress = new RecordingProgress();

        var result = await client.CallToolAsync(
            ForagentTools.BrowserTaskName,
            new Dictionary<string, object?>
            {
                ["intent"] = "read the title",
                ["allowedHosts"] = new[] { "example.com" },
                ["url"] = "https://example.com/",
            },
            progress).AsTask().WaitAsync(Timeout);

        Assert.NotEqual(true, result.IsError);
        var structured = Assert.IsType<JsonElement>(result.StructuredContent);
        Assert.Equal("done", structured.GetProperty("status").GetString());
        Assert.Equal("Example Domain", structured.GetProperty("result").GetString());
        Assert.Equal(1, structured.GetProperty("steps").GetInt32());

        // The text block carries the same JSON for clients that ignore structuredContent.
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("done", JsonDocument.Parse(text).RootElement.GetProperty("status").GetString());

        // Progress is on the wire, ahead of the result (Foragent awaits each
        // notification on a plain call). Asserted on the response stream, not
        // through the sink: the client SDK can still drop a notification that
        // arrives just before the result on a loaded machine (seen on 2-CPU
        // Linux runners, on main too), which isn't Foragent's to fix.
        var stream = Assert.Single(recorder.Responses, r => r.Contains("\"result\"", StringComparison.Ordinal)
            && r.Contains("Step 1: snapshot example.com", StringComparison.Ordinal));
        Assert.Contains("notifications/progress", stream);
        Assert.True(
            stream.IndexOf("Step 1: snapshot example.com", StringComparison.Ordinal)
                < stream.IndexOf("\"result\"", StringComparison.Ordinal),
            "the progress notification should precede the result");
    }

    [Fact]
    public async Task BrowserTask_AsTask_ReturnsResult()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.ToolCall("done", new { summary = "ran as a task" }),
            ScriptedChatClient.Text("stopping"));
        await using var server = await ForagentServerHarness.StartAsync(model);
        var client = await server.ConnectAsync();

        var result = await client.CallToolWithPollingAsync(
            ForagentServerHarness.Call(ForagentTools.BrowserTaskName, new
            {
                intent = "anything",
                allowedHosts = new[] { "*" },
            }),
            20).AsTask().WaitAsync(Timeout);

        Assert.NotEqual(true, result.IsError);
        var structured = Assert.IsType<JsonElement>(result.StructuredContent);
        Assert.Equal("done", structured.GetProperty("status").GetString());
        Assert.Equal("ran as a task", structured.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task BrowserTask_InvalidInput_IsAnErrorResult()
    {
        await using var server = await ForagentServerHarness.StartAsync(new ScriptedChatClient());
        var client = await server.ConnectAsync();

        var result = await client.CallToolAsync(
            ForagentTools.BrowserTaskName,
            new Dictionary<string, object?> { ["intent"] = "go", ["allowedHosts"] = Array.Empty<string>() });

        Assert.True(result.IsError);
        Assert.Contains("allowedHosts", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Empty(server.Browser.AgentPage.Actions);
    }

    [Fact]
    public async Task BrowserTask_WithCredential_NeverReturnsTheSecret()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.ToolCall("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stopping"));
        await using var server = await ForagentServerHarness.StartAsync(model);
        var client = await server.ConnectAsync();

        var result = await client.CallToolAsync(
            ForagentTools.BrowserTaskName,
            new Dictionary<string, object?>
            {
                ["intent"] = "log in",
                ["allowedHosts"] = new[] { "example.com" },
                ["credentialId"] = ForagentServerHarness.CanaryCredentialId,
            });

        Assert.NotEqual(true, result.IsError);
        Assert.DoesNotContain(ForagentServerHarness.CanarySecret, JsonSerializer.Serialize(result));
        // Nor did the model ever see it.
        Assert.DoesNotContain(
            model.FirstMessages,
            m => (m.Text ?? string.Empty).Contains(ForagentServerHarness.CanarySecret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task BrowserTask_ClientCancellation_StopsTheRun()
    {
        var model = new BlockingChatClient();
        await using var server = await ForagentServerHarness.StartAsync(model);
        var client = await server.ConnectAsync();
        using var cts = new CancellationTokenSource();

        var call = client.CallToolAsync(
            ForagentTools.BrowserTaskName,
            new Dictionary<string, object?> { ["intent"] = "wait forever", ["allowedHosts"] = new[] { "*" } },
            cancellationToken: cts.Token).AsTask();

        await model.Started.Task.WaitAsync(Timeout);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await model.Cancelled.Task.WaitAsync(Timeout);
    }

    [Fact]
    public async Task LearnFormSchema_ReturnsSchema_WithStableEnumCasing()
    {
        await using var server = await ForagentServerHarness.StartAsync(new ScriptedChatClient());
        server.Browser.PageResponder = _ => new StubBrowserPage { FormScan = LearnFormSchemaCapabilityTests.SampleScan() };
        var client = await server.ConnectAsync();

        var result = await client.CallToolAsync(
            ForagentTools.LearnFormSchemaName,
            new Dictionary<string, object?>
            {
                ["url"] = "https://example.com/contact",
                ["allowedHosts"] = new[] { "example.com" },
            });

        Assert.NotEqual(true, result.IsError);
        var structured = Assert.IsType<JsonElement>(result.StructuredContent);
        var skillName = structured.GetProperty("skillName").GetString()!;
        Assert.StartsWith("sites/example-com/forms/", skillName);
        var types = structured.GetProperty("schema").GetProperty("fields").EnumerateArray()
            .Select(f => f.GetProperty("type").GetString()).ToList();
        Assert.Equal(["email", "textArea"], types);
    }

    [Fact]
    public async Task ExecuteFormBatch_BindsRowsAndInlineSchema_AndReportsPerRowProgress()
    {
        await using var server = await ForagentServerHarness.StartAsync(new ScriptedChatClient());
        server.Browser.PageResponder = _ => ExecuteFormBatchCapabilityTests.SubmittingPage();
        // The batch is confirmed once (through MRTR, since this is a plain call).
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer("approve"));
        var progress = new RecordingProgress();
        var schema = JsonSerializer.SerializeToElement(
            ExecuteFormBatchCapabilityTests.SampleSchema(), Capabilities.Forms.FormSchema.SerializerOptions);

        var result = await client.CallToolAsync(
            ForagentTools.ExecuteFormBatchName,
            new Dictionary<string, object?>
            {
                ["schema"] = schema,
                ["allowedHosts"] = new[] { "example.com" },
                ["rows"] = new object[]
                {
                    new Dictionary<string, object> { ["email"] = "a@example.com", ["message"] = "hi" },
                    new Dictionary<string, object> { ["email"] = "b@example.com", ["message"] = 42 },
                },
            },
            progress);

        Assert.NotEqual(true, result.IsError);
        var structured = Assert.IsType<JsonElement>(result.StructuredContent);
        Assert.Equal("done", structured.GetProperty("status").GetString());
        Assert.Equal(2, structured.GetProperty("successCount").GetInt32());
        await progress.WaitForAsync(v => v.Message == "Row 2 of 2: success" && v.Total == 2);
        // Field values never appear in progress messages.
        Assert.DoesNotContain(progress.Values, v => (v.Message ?? "").Contains("a@example.com", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CredentialsResource_ListsIdsAndKinds_NeverValues()
    {
        await using var server = await ForagentServerHarness.StartAsync(new ScriptedChatClient());
        var client = await server.ConnectAsync();

        var resources = await client.ListResourcesAsync();
        Assert.Contains(resources, r => r.Uri == ForagentResources.CredentialsUri);

        var read = await client.ReadResourceAsync(ForagentResources.CredentialsUri);
        var text = Assert.IsType<TextResourceContents>(Assert.Single(read.Contents)).Text;

        using var doc = JsonDocument.Parse(text);
        var entry = Assert.Single(doc.RootElement.GetProperty("credentials").EnumerateArray());
        Assert.Equal(ForagentServerHarness.CanaryCredentialId, entry.GetProperty("id").GetString());
        Assert.Equal("username-password", entry.GetProperty("kind").GetString());
        Assert.DoesNotContain(ForagentServerHarness.CanarySecret, text);
        Assert.DoesNotContain("someone", text);
    }

    [Fact]
    public async Task SkillResources_ListSiteSkills_AndReadContentAndSchemas()
    {
        await using var server = await ForagentServerHarness.StartAsync(new ScriptedChatClient());
        const string formSkill = "sites/example-com/forms/contact";
        await ExecuteFormBatchCapabilityTests.SeedSchemaAsync(
            server.Skills, formSkill, ExecuteFormBatchCapabilityTests.SampleSchema());
        await server.Skills.SaveAsync(new RockBot.Host.Skill("internal/not-exposed", "hidden", "secret stuff", DateTimeOffset.UtcNow));
        var client = await server.ConnectAsync();

        var list = await client.ReadResourceAsync(ForagentResources.SkillsUri);
        using var doc = JsonDocument.Parse(Assert.IsType<TextResourceContents>(Assert.Single(list.Contents)).Text);
        var entry = Assert.Single(doc.RootElement.GetProperty("skills").EnumerateArray());
        Assert.Equal(formSkill, entry.GetProperty("name").GetString());
        Assert.True(entry.GetProperty("hasSchema").GetBoolean());

        var templates = await client.ListResourceTemplatesAsync();
        Assert.Contains(templates, t => t.UriTemplate == ForagentResources.SkillUriTemplate);
        Assert.Contains(templates, t => t.UriTemplate == ForagentResources.SchemaUriTemplate);

        var content = await client.ReadResourceAsync($"foragent://skills/{formSkill}");
        Assert.Equal("seeded", Assert.IsType<TextResourceContents>(Assert.Single(content.Contents)).Text);

        var schema = await client.ReadResourceAsync($"foragent://schemas/{formSkill}");
        var schemaText = Assert.IsType<TextResourceContents>(Assert.Single(schema.Contents)).Text;
        Assert.Equal("https://example.com/form", Capabilities.Forms.FormSchema.Deserialize(schemaText).Url);

        await Assert.ThrowsAsync<McpProtocolException>(
            () => client.ReadResourceAsync("foragent://skills/internal/not-exposed").AsTask());
    }

    [Fact]
    public async Task Tasks_AreInvisibleToOtherTenants()
    {
        var model = new BlockingChatClient();
        await using var server = await ForagentServerHarness.StartAsync(model);
        var owner = await server.ConnectAsync();
        var other = await server.ConnectAsync(ForagentServerHarness.OtherApiKey);

        var created = await owner.CallToolAsTaskAsync(
            ForagentServerHarness.Call(ForagentTools.BrowserTaskName, new { intent = "wait", allowedHosts = new[] { "*" } }));
        Assert.True(created.IsTask);
        var taskId = created.TaskCreated!.TaskId;
        await model.Started.Task.WaitAsync(Timeout);

        // The owner sees its task.
        var mine = await owner.GetTaskAsync(taskId);
        Assert.Equal(McpTaskStatus.Working, mine.Status);

        // Another tenant can neither read nor cancel it, even with the id.
        await Assert.ThrowsAnyAsync<McpException>(() => other.GetTaskAsync(taskId).AsTask());
        try
        {
            await other.CancelTaskAsync(taskId);
        }
        catch (McpException)
        {
            // Refused as unknown — also fine.
        }
        await Task.Delay(300);
        Assert.False(model.Cancelled.Task.IsCompleted, "another tenant's cancel reached the run");
        Assert.Equal(McpTaskStatus.Working, (await owner.GetTaskAsync(taskId)).Status);

        // The owner can cancel it.
        await owner.CancelTaskAsync(taskId);
        await model.Cancelled.Task.WaitAsync(Timeout);
    }

    [Fact]
    public async Task OutputSchemas_DescribeTheSerializedPayload()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.ToolCall("done", new { summary = "no result value" }),
            ScriptedChatClient.Text("stopping"));
        await using var server = await ForagentServerHarness.StartAsync(model);
        var client = await server.ConnectAsync();
        var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name);

        // Enum values in the schema are the camelCase strings the payload carries.
        var learnSchema = tools[ForagentTools.LearnFormSchemaName].ProtocolTool.OutputSchema!.Value.GetRawText();
        Assert.Contains("\"textArea\"", learnSchema);
        Assert.Contains("\"email\"", learnSchema);
        Assert.DoesNotContain("\"TextArea\"", learnSchema);

        // A null value is written, not omitted, so properties the schema
        // requires are always present.
        var result = await client.CallToolAsync(
            ForagentTools.BrowserTaskName,
            new Dictionary<string, object?> { ["intent"] = "go", ["allowedHosts"] = new[] { "*" } });
        var structured = Assert.IsType<JsonElement>(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, structured.GetProperty("result").ValueKind);

        var browserSchema = tools[ForagentTools.BrowserTaskName].ProtocolTool.OutputSchema!.Value;
        if (browserSchema.TryGetProperty("required", out var required))
        {
            foreach (var name in required.EnumerateArray())
                Assert.True(structured.TryGetProperty(name.GetString()!, out _), $"required '{name}' missing from payload");
        }
    }

    [Fact]
    public async Task ExecuteFormBatch_NullRow_IsARowIndexedError()
    {
        await using var server = await ForagentServerHarness.StartAsync(new ScriptedChatClient());
        var client = await server.ConnectAsync();

        var result = await client.CallToolAsync(
            ForagentTools.ExecuteFormBatchName,
            new Dictionary<string, object?>
            {
                ["schemaRef"] = "sites/example-com/forms/contact",
                ["allowedHosts"] = new[] { "example.com" },
                ["rows"] = new object?[] { new Dictionary<string, object> { ["email"] = "a@x" }, null },
            });

        Assert.True(result.IsError);
        Assert.Contains("Row 1 is not an object", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    private sealed class RecordingProgress : IProgress<ProgressNotificationValue>
    {
        private readonly List<ProgressNotificationValue> _values = [];

        public IReadOnlyList<ProgressNotificationValue> Values
        {
            get { lock (_values) return [.. _values]; }
        }

        public void Report(ProgressNotificationValue value)
        {
            lock (_values) _values.Add(value);
        }

        /// <summary>
        /// Waits for a matching notification. The client can deliver progress
        /// after the call's result, so asserting right after the call races.
        /// </summary>
        public async Task WaitForAsync(Func<ProgressNotificationValue, bool> match)
        {
            for (var i = 0; i < 200; i++)
            {
                if (Values.Any(match))
                    return;
                await Task.Delay(25);
            }
            Assert.Contains(Values, v => match(v));
        }
    }
}
