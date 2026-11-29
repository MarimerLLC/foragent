using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Foragent.Browser.Tests;

/// <summary>
/// An OpenAI-compatible <c>/v1/chat/completions</c> endpoint that plays the
/// planner for a sign-in: <c>snapshot</c>, then <c>fill_credential</c> for the
/// username and password boxes it finds in the snapshot, click "Log in",
/// <c>done</c>. A request without tools (the skill synthesizer) gets plain
/// text. Records every request body, so a test can check what the model
/// provider would have seen. Answers streaming requests as SSE too.
/// </summary>
internal sealed class FakeOpenAiServer : IAsyncDisposable
{
    /// <summary>What the fake planner types into the password box with <c>type</c>.</summary>
    public const string TypedSecret = "HOST-TYPED-SECRET-8f04-do-not-leak";

    private readonly WebApplication _app;
    private readonly ConcurrentQueue<string> _requests = new();

    private FakeOpenAiServer(WebApplication app) => _app = app;

    /// <summary>Base URL for <c>ForagentLlm:Endpoint</c> (ends in <c>/v1/</c>).</summary>
    public string Endpoint { get; private set; } = string.Empty;

    public IReadOnlyCollection<string> Requests => _requests;

    /// <summary>Exceptions the fake threw (answered as HTTP 500).</summary>
    public ConcurrentQueue<string> Errors { get; } = new();

    public static async Task<FakeOpenAiServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var server = new FakeOpenAiServer(app);
        app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
        {
            try
            {
                await server.HandleAsync(ctx);
            }
            catch (Exception ex)
            {
                server.Errors.Enqueue(ex.ToString());
                throw;
            }
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server.Endpoint = address.TrimEnd('/') + "/v1/";
        return server;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task HandleAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync();
        _requests.Enqueue(body);
        var request = JsonNode.Parse(body)!.AsObject();
        var stream = request["stream"]?.GetValue<bool>() == true;
        var (toolName, arguments, text) = Decide(request);

        if (!stream)
        {
            var message = new JsonObject { ["role"] = "assistant" };
            if (toolName is null)
                message["content"] = text;
            else
                message["tool_calls"] = new JsonArray(ToolCall(toolName, arguments!, withIndex: false));
            await context.Response.WriteAsJsonAsync(new JsonObject
            {
                ["id"] = "chatcmpl-fake",
                ["object"] = "chat.completion",
                ["created"] = 0,
                ["model"] = "fake",
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["index"] = 0,
                    ["message"] = message,
                    ["finish_reason"] = toolName is null ? "stop" : "tool_calls",
                }),
                ["usage"] = new JsonObject { ["prompt_tokens"] = 1, ["completion_tokens"] = 1, ["total_tokens"] = 2 },
            });
            return;
        }

        context.Response.ContentType = "text/event-stream";
        var delta = new JsonObject { ["role"] = "assistant" };
        if (toolName is null)
            delta["content"] = text;
        else
            delta["tool_calls"] = new JsonArray(ToolCall(toolName, arguments!, withIndex: true));
        await WriteChunkAsync(context, delta, null);
        await WriteChunkAsync(context, new JsonObject(), toolName is null ? "stop" : "tool_calls");
        await context.Response.WriteAsync("data: [DONE]\n\n");
    }

    private static async Task WriteChunkAsync(HttpContext context, JsonObject delta, string? finish)
    {
        var chunk = new JsonObject
        {
            ["id"] = "chatcmpl-fake",
            ["object"] = "chat.completion.chunk",
            ["created"] = 0,
            ["model"] = "fake",
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["delta"] = delta,
                ["finish_reason"] = finish,
            }),
        };
        await context.Response.WriteAsync("data: " + chunk.ToJsonString() + "\n\n");
        await context.Response.Body.FlushAsync();
    }

    private static JsonObject ToolCall(string name, JsonObject arguments, bool withIndex)
    {
        var call = new JsonObject
        {
            ["id"] = "call_" + Guid.NewGuid().ToString("N")[..8],
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments.ToJsonString() },
        };
        if (withIndex)
            call["index"] = 0;
        return call;
    }

    private static (string? Tool, JsonObject? Arguments, string? Text) Decide(JsonObject request)
    {
        if (request["tools"] is not JsonArray { Count: > 0 })
            return (null, null, "# Sign in\n\nUse the login form: username, password, then Log in.");

        var messages = request["messages"]!.AsArray();
        var toolResults = messages.Where(m => m?["role"]?.GetValue<string>() == "tool").ToList();
        switch (toolResults.Count)
        {
            case 0:
                return ("snapshot", new JsonObject(), null);
            case 1:
            case 2:
            case 3:
            case 4:
                var snapshot = ContentOf(toolResults[0]!);
                var user = Ref(snapshot, "textbox", "Username");
                var password = Ref(snapshot, "textbox", "Password");
                var login = Ref(snapshot, "button", "Log in");
                return toolResults.Count switch
                {
                    1 => ("fill_credential", new JsonObject { ["ref"] = user, ["field"] = "identifier" }, null),
                    // Text the planner types itself (overwritten by the
                    // credential next): RockBot's function invoker would log
                    // it verbatim without Program.cs's filter.
                    2 => ("type", new JsonObject { ["ref"] = password, ["text"] = TypedSecret }, null),
                    3 => ("fill_credential", new JsonObject { ["ref"] = password, ["field"] = "password" }, null),
                    _ => ("click", new JsonObject { ["ref"] = login }, null),
                };
            case 5:
                return ("done", new JsonObject { ["summary"] = "signed in" }, null);
            default:
                return (null, null, "stopping");
        }
    }

    private static string ContentOf(JsonNode message) => message["content"] switch
    {
        // The function result is serialized, so a string result arrives JSON-encoded.
        JsonValue value => value.GetValue<string>() is { } s && s.StartsWith('"') ? JsonSerializer.Deserialize<string>(s) ?? s : value.GetValue<string>(),
        JsonArray parts => string.Concat(parts.Select(p => p?["text"]?.GetValue<string>())),
        _ => string.Empty,
    };

    private static string Ref(string snapshot, string role, string name)
    {
        var match = Regex.Match(snapshot, $"{role} \"{Regex.Escape(name)}\"[^\\n]*?\\[ref=(e\\d+)\\]");
        if (!match.Success)
            throw new InvalidOperationException($"No {role} '{name}' in the snapshot: {snapshot}");
        return match.Groups[1].Value;
    }
}
