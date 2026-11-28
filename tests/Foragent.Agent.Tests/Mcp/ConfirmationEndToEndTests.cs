using System.Text.Json;
using System.Text.Json.Nodes;
using Foragent.Agent.Mcp;
using Foragent.Agent.Tests.BrowserTask;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Foragent.Agent.Tests.Mcp;

/// <summary>
/// Confirmation over real streamable HTTP, all three ways it travels (spec
/// §5.7 item 3): as a task (<c>ElicitAsync</c> through the task store), as a
/// plain call from an MRTR client (the run parks between requests), and with
/// no way to ask (a clean <c>rejected</c>). In every case the consequential
/// click happens only after an approval.
/// </summary>
public class ConfirmationEndToEndTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private const string PostRef = "e5";
    private const string TextRef = "e3";

    /// <summary>The planner's script for "post hello": type, confirm, click, done.</summary>
    private static ScriptedChatClient PostingModel() => new(
        ScriptedChatClient.ToolCall("type", new { @ref = TextRef, text = "hello from the test" }),
        ScriptedChatClient.ToolCall("confirm", new { @ref = PostRef, action = "Publish post", summary = "Posts the text publicly." }),
        ScriptedChatClient.ToolCall("click", new { @ref = PostRef }),
        ScriptedChatClient.ToolCall("done", new { summary = "posted" }),
        ScriptedChatClient.Text("stopping"));

    private static async Task<ForagentServerHarness> StartAsync(
        IChatClient? model = null, Dictionary<string, string?>? settings = null)
    {
        var server = await ForagentServerHarness.StartAsync(model ?? PostingModel(), settings);
        var page = server.Browser.AgentPage;
        page.CurrentUrl = new Uri("https://social.example/compose");
        page.Descriptions[PostRef] = FakeBrowserAgentPage.PostButton();
        page.Descriptions[TextRef] = FakeBrowserAgentPage.TextBox("Post text");
        return server;
    }

    private static Dictionary<string, object?> PostArgs(string? confirm = null, string? sessionRef = null)
    {
        var args = new Dictionary<string, object?>
        {
            ["intent"] = "post hello",
            ["allowedHosts"] = new[] { "social.example" },
        };
        if (confirm is not null)
            args["confirm"] = confirm;
        if (sessionRef is not null)
            args["sessionRef"] = sessionRef;
        return args;
    }

    private static JsonElement Structured(CallToolResult result)
    {
        Assert.NotEqual(true, result.IsError);
        return Assert.IsType<JsonElement>(result.StructuredContent);
    }

    private static string Text(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    private static HeldRunRegistry Registry(ForagentServerHarness server) =>
        server.Services.GetRequiredService<HeldRunRegistry>();

    // ── Task mode ────────────────────────────────────────────────────────

    [Fact]
    public async Task TaskMode_Approve_Posts()
    {
        await using var server = await StartAsync();
        var seen = new List<ElicitRequestParams?>();
        var observed = new List<(int Clicks, int Parked)>();
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer("approve", seen, _ =>
        {
            observed.Add((server.Browser.AgentPage.Clicks.Count, Registry(server).Count));
            return Task.CompletedTask;
        }));

        var result = await client.CallToolWithPollingAsync(
            ForagentServerHarness.Call(ForagentTools.BrowserTaskName, PostArgs()), 20).AsTask().WaitAsync(Timeout);

        Assert.Equal("done", Structured(result).GetProperty("status").GetString());
        Assert.Equal([PostRef], server.Browser.AgentPage.Clicks);
        // Asked before the click, through the task (pins McpCallMode.IsTask:
        // a task never parks a run, and a parked run inside a task would fail it).
        Assert.Equal([(0, 0)], observed);
        var question = Assert.Single(seen)!;
        Assert.Contains("Click 'Post'", question.Message);
        Assert.Contains("hello from the test", question.Message);
        Assert.Contains("social.example", question.Message);
        var field = Assert.IsType<ElicitRequestParams.TitledSingleSelectEnumSchema>(
            Assert.Single(question.RequestedSchema!.Properties).Value);
        Assert.Equal(["approve", "reject"], field.OneOf.Select(o => o.Const));
        Assert.Equal(["decision"], question.RequestedSchema.Required);
    }

    [Fact]
    public async Task TaskMode_Decline_IsRejected_AndNothingIsClicked()
    {
        await using var server = await StartAsync();
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer(decision: null));

        var result = await client.CallToolWithPollingAsync(
            ForagentServerHarness.Call(ForagentTools.BrowserTaskName, PostArgs()), 20).AsTask().WaitAsync(Timeout);

        Assert.Equal("rejected", Structured(result).GetProperty("status").GetString());
        Assert.Empty(server.Browser.AgentPage.Clicks);
    }

    [Fact]
    public async Task TaskMode_AcceptWithReject_IsRejected()
    {
        await using var server = await StartAsync();
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer("reject"));

        var result = await client.CallToolWithPollingAsync(
            ForagentServerHarness.Call(ForagentTools.BrowserTaskName, PostArgs()), 20).AsTask().WaitAsync(Timeout);

        Assert.Equal("rejected", Structured(result).GetProperty("status").GetString());
        Assert.Empty(server.Browser.AgentPage.Clicks);
    }

    // ── Plain calls from an MRTR client ──────────────────────────────────

    [Fact]
    public async Task PlainCall_Approve_ParksTheRunAcrossRequests_AndPosts()
    {
        await using var server = await StartAsync();
        var observed = new List<(int Clicks, int Parked)>();
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer("approve", beforeAnswer: _ =>
        {
            observed.Add((server.Browser.AgentPage.Clicks.Count, Registry(server).Count));
            return Task.CompletedTask;
        }));

        var result = await client.CallToolAsync(ForagentTools.BrowserTaskName, PostArgs())
            .AsTask().WaitAsync(Timeout);

        Assert.Equal("done", Structured(result).GetProperty("status").GetString());
        // While the human was being asked: no click yet, and the run was
        // parked (pins McpCallMode: a plain call is not mistaken for a task).
        Assert.Equal([(0, 1)], observed);
        Assert.Equal([PostRef], server.Browser.AgentPage.Clicks);
        Assert.Equal(0, Registry(server).Count);
    }

    [Fact]
    public async Task PlainCall_Decline_IsRejected_AndNothingIsClicked()
    {
        await using var server = await StartAsync();
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer(decision: null));

        var result = await client.CallToolAsync(ForagentTools.BrowserTaskName, PostArgs()).AsTask().WaitAsync(Timeout);

        Assert.Equal("rejected", Structured(result).GetProperty("status").GetString());
        Assert.Empty(server.Browser.AgentPage.Clicks);
    }

    [Fact]
    public async Task PlainCall_CallerCancellation_CancelsTheParkedRun()
    {
        var model = new BlockingChatClient();
        await using var server = await StartAsync(model);
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer("approve"));
        using var cts = new CancellationTokenSource();

        var call = client.CallToolAsync(ForagentTools.BrowserTaskName, PostArgs(), cancellationToken: cts.Token).AsTask();
        await model.Started.Task.WaitAsync(Timeout);
        Assert.Equal(1, Registry(server).Count);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await model.Cancelled.Task.WaitAsync(Timeout);
        // The run is cancelled first and removed right after, on the server's side.
        for (var i = 0; i < 200 && Registry(server).Count > 0; i++)
            await Task.Delay(25);
        Assert.Equal(0, Registry(server).Count);
    }

    [Fact]
    public void ConfirmationForm_StripsUserInfo_AndOnlyAcceptApproveApproves()
    {
        var question = ConfirmationElicitation.Build(new Capabilities.Confirmation.ConfirmationRequest(
            "browser_task", "Click 'Send'", "Sends it.", new Uri("https://user:hunter2@mail.example/compose?x=1"),
            [Capabilities.Confirmation.ConfirmationField.Create("Password", "hunter2", mask: true)]));

        Assert.DoesNotContain("hunter2", question.Message);
        Assert.Contains("https://mail.example/compose?x=1", question.Message);

        static ElicitResult Answer(string action, string? decision) => new()
        {
            Action = action,
            Content = decision is null ? null : new Dictionary<string, JsonElement> { ["decision"] = JsonSerializer.SerializeToElement(decision) },
        };
        Assert.Equal(Capabilities.Confirmation.ConfirmationOutcome.Approved, ConfirmationElicitation.Parse(Answer("accept", "approve")));
        Assert.Equal(Capabilities.Confirmation.ConfirmationOutcome.Rejected, ConfirmationElicitation.Parse(Answer("accept", "reject")));
        Assert.Equal(Capabilities.Confirmation.ConfirmationOutcome.Rejected, ConfirmationElicitation.Parse(Answer("accept", null)));
        Assert.Equal(Capabilities.Confirmation.ConfirmationOutcome.Rejected, ConfirmationElicitation.Parse(Answer("decline", "approve")));
        Assert.Equal(Capabilities.Confirmation.ConfirmationOutcome.Rejected, ConfirmationElicitation.Parse(null));
    }

    public static TheoryData<string> TamperCases => new() { "tampered", "other-tenant", "other-arguments" };

    [Theory]
    [MemberData(nameof(TamperCases))]
    public async Task PlainCall_BadRequestState_IsAnError_AndNothingIsDone(string tamper)
    {
        await using var server = await StartAsync(settings: new() { ["ForagentHold:HoldTimeout"] = "00:00:05" });
        var rewriter = tamper switch
        {
            "tampered" => new RetryRewriter(p => p["requestState"] = Flip(p["requestState"]!.GetValue<string>())),
            "other-tenant" => new RetryRewriter(ApiKeyOnRetry: ForagentServerHarness.OtherApiKey),
            _ => new RetryRewriter(p => p["arguments"]!["intent"] = "post something else"),
        };
        var client = await server.ConnectAsync(
            elicit: ForagentServerHarness.Answer("approve"), rewriteRetry: rewriter);

        var result = await client.CallToolAsync(ForagentTools.BrowserTaskName, PostArgs()).AsTask().WaitAsync(Timeout);

        Assert.True(result.IsError);
        Assert.Equal(ForagentTools.UnknownHeldRunError, Text(result));
        Assert.Empty(server.Browser.AgentPage.Clicks);
    }

    [Fact]
    public async Task PlainCall_WithoutAnElicitationHandler_IsRejected_WithGuidance()
    {
        await using var server = await StartAsync();
        var client = await server.ConnectAsync(elicit: null);

        var result = await client.CallToolAsync(ForagentTools.BrowserTaskName, PostArgs()).AsTask().WaitAsync(Timeout);

        var structured = Structured(result);
        Assert.Equal("rejected", structured.GetProperty("status").GetString());
        Assert.Contains("MCP task", structured.GetProperty("summary").GetString());
        Assert.Empty(server.Browser.AgentPage.Clicks);
        Assert.Equal(0, Registry(server).Count);
    }

    // ── confirm=never ────────────────────────────────────────────────────

    [Fact]
    public async Task ConfirmNever_FromAnOrdinaryKey_IsStillAsked()
    {
        await using var server = await StartAsync();
        var seen = new List<ElicitRequestParams?>();
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer("approve", seen));

        var result = await client.CallToolAsync(ForagentTools.BrowserTaskName, PostArgs(confirm: "never"))
            .AsTask().WaitAsync(Timeout);

        Assert.Equal("done", Structured(result).GetProperty("status").GetString());
        Assert.Single(seen);
    }

    [Fact]
    public async Task ConfirmNever_FromATrustedKey_IsNotAsked()
    {
        await using var server = await StartAsync();
        var seen = new List<ElicitRequestParams?>();
        var client = await server.ConnectAsync(ForagentServerHarness.TrustedApiKey, ForagentServerHarness.Answer("reject", seen));

        var result = await client.CallToolAsync(ForagentTools.BrowserTaskName, PostArgs(confirm: "never"))
            .AsTask().WaitAsync(Timeout);

        Assert.Equal("done", Structured(result).GetProperty("status").GetString());
        Assert.Empty(seen);
        Assert.Equal([PostRef], server.Browser.AgentPage.Clicks);
    }

    // ── Hold timeout and resume ──────────────────────────────────────────

    [Fact]
    public async Task PlainCall_HoldTimeout_IsSuspended_AndTheSessionRefResumes()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.ToolCall("confirm", new { @ref = PostRef, action = "Publish post", summary = "Posts." }),
            ScriptedChatClient.ToolCall("click", new { @ref = PostRef }),
            ScriptedChatClient.Text("stopping"),
            // The resumed run.
            ScriptedChatClient.ToolCall("done", new { summary = "resumed" }),
            ScriptedChatClient.Text("stopping"));
        await using var server = await StartAsync(model, new() { ["ForagentHold:HoldTimeout"] = "00:00:00.300" });
        // The human answers too late: the hold has timed out by then.
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer("approve",
            beforeAnswer: ct => Task.Delay(TimeSpan.FromSeconds(1.5), ct)));

        var suspended = Structured(await client.CallToolAsync(ForagentTools.BrowserTaskName, PostArgs())
            .AsTask().WaitAsync(Timeout));

        Assert.Equal("suspended", suspended.GetProperty("status").GetString());
        Assert.Empty(server.Browser.AgentPage.Clicks);
        var sessionRef = suspended.GetProperty("sessionRef").GetString()!;

        var resumed = Structured(await client.CallToolAsync(ForagentTools.BrowserTaskName, PostArgs(sessionRef: sessionRef))
            .AsTask().WaitAsync(Timeout));

        Assert.Equal("done", resumed.GetProperty("status").GetString());
        Assert.Equal(server.Browser.ExportedState, server.Browser.StorageStates[^1]);
    }

    [Fact]
    public async Task TaskMode_HoldTimeout_IsSuspended()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.ToolCall("confirm", new { @ref = PostRef, action = "Publish post", summary = "Posts." }),
            ScriptedChatClient.Text("stopping"));
        await using var server = await StartAsync(model, new() { ["ForagentHold:HoldTimeout"] = "00:00:00.300" });
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer("approve",
            beforeAnswer: ct => Task.Delay(TimeSpan.FromSeconds(1.5), ct)));

        var created = await client.CallToolAsTaskAsync(
            ForagentServerHarness.Call(ForagentTools.BrowserTaskName, PostArgs()));
        var taskId = created.TaskCreated!.TaskId;

        // Poll without answering: the hold timeout alone must finish the task.
        CallToolResult? done = null;
        for (var i = 0; i < 200 && done is null; i++)
        {
            if (await client.GetTaskAsync(taskId) is CompletedTaskResult completed)
                done = completed.Result.Deserialize<CallToolResult>(ModelContextProtocol.McpJsonUtilities.DefaultOptions);
            else
                await Task.Delay(25);
        }

        Assert.NotNull(done);
        var structured = Structured(done);
        Assert.Equal("suspended", structured.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(structured.GetProperty("sessionRef").GetString()));
        Assert.Empty(server.Browser.AgentPage.Clicks);
    }

    [Fact]
    public async Task SessionRef_FromAnotherTenant_IsUnknown()
    {
        await using var server = await StartAsync(new ScriptedChatClient());
        var store = server.Services.GetRequiredService<Capabilities.Confirmation.ISessionStateStore>();
        var othersRef = store.Save(ForagentServerHarness.OtherCallerId, "{}");
        var client = await server.ConnectAsync();

        var result = await client.CallToolAsync(ForagentTools.BrowserTaskName, PostArgs(sessionRef: othersRef))
            .AsTask().WaitAsync(Timeout);

        Assert.True(result.IsError);
        Assert.Equal(Capabilities.BrowserTask.BrowserTaskCapability.UnknownSessionRefError, Text(result));
        Assert.Empty(server.Browser.StorageStates);
    }

    // ── execute_form_batch ───────────────────────────────────────────────

    [Fact]
    public async Task FormBatch_Declined_SubmitsNoRow()
    {
        await using var server = await StartAsync(new ScriptedChatClient());
        var opened = 0;
        server.Browser.PageResponder = _ =>
        {
            Interlocked.Increment(ref opened);
            return Forms.ExecuteFormBatchCapabilityTests.SubmittingPage();
        };
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer(decision: null));

        var result = await client.CallToolAsync(
            ForagentTools.ExecuteFormBatchName,
            new Dictionary<string, object?>
            {
                ["schema"] = JsonSerializer.SerializeToElement(
                    Forms.ExecuteFormBatchCapabilityTests.SampleSchema(), Capabilities.Forms.FormSchema.SerializerOptions),
                ["allowedHosts"] = new[] { "example.com" },
                ["rows"] = new object[] { new Dictionary<string, object> { ["email"] = "a@example.com" } },
            }).AsTask().WaitAsync(Timeout);

        var structured = Structured(result);
        Assert.Equal("rejected", structured.GetProperty("status").GetString());
        Assert.Equal(1, structured.GetProperty("pending").GetInt32());
        Assert.Equal(0, opened);
    }

    private static string Flip(string token) =>
        token[..^2] + (token[^2] == 'A' ? 'B' : 'A') + token[^1];
}
