using System.Text.Json.Nodes;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Foragent.Agent.Mcp;

/// <summary>
/// Tells a tool how its call runs, which decides how it may ask the human to
/// confirm a consequential step (spec §5.7 item 3). Ported from RockBot's
/// <c>ResearchCallMode</c>.
/// </summary>
/// <remarks>
/// <para>
/// Inside a task, a question must go through <c>ElicitAsync</c>: the Tasks
/// extension routes it through the task store (status <c>input_required</c>,
/// answered with <c>tasks/update</c>). Outside a task it is the reverse: the
/// stateless server can't send <c>elicitation/create</c>, and the SDK's own
/// MRTR continuation needs a stateful transport, so a plain call asks with
/// MRTR (<see cref="InputRequiredException"/>) and Foragent parks the run
/// itself (<see cref="HeldRunRegistry"/>).
/// </para>
/// <para>
/// The SDK does not tell a tool which way it is running, so this repeats the
/// Tasks filter's own test (<c>McpTasksBuilderExtensions</c>, 2.4.0): a call
/// runs as a task when the selector allows it (<see cref="Select"/> returns
/// <see cref="McpTaskExecutionMode.Optional"/>), the request is on the
/// 2026-07-28 protocol or later, and the client opted into the tasks
/// extension, in its capabilities or the request's <c>_meta</c>.
/// <c>CallToolWithPollingAsync</c> and <c>CallToolAsTaskAsync</c> opt in; a
/// plain <c>CallToolAsync</c> doesn't. <c>ConfirmationEndToEndTests</c> pins
/// both modes (a task never parks a run; a plain MRTR call always does), so an
/// SDK change that moves this fails them.
/// </para>
/// </remarks>
internal static class McpCallMode
{
    /// <summary>The selector the server registers with <c>WithTasks</c>.</summary>
    public static McpTaskExecutionMode Select(RequestContext<CallToolRequestParams> request) =>
        McpTaskExecutionMode.Optional;

    /// <summary>The first protocol revision with Tasks and MRTR.</summary>
    internal const string July2026ProtocolVersion = "2026-07-28";

    /// <summary>Revisions are dates, so they compare ordinally, as the SDK's internal check does.</summary>
    internal static bool IsJuly2026OrLater(string? protocolVersion) =>
        protocolVersion is not null && string.CompareOrdinal(protocolVersion, July2026ProtocolVersion) >= 0;

    /// <summary>The per-request client capabilities key in <c>_meta</c> (2026-07-28).</summary>
    private const string MetaClientCapabilities = "io.modelcontextprotocol/clientCapabilities";

    /// <summary>
    /// True when the client says it can answer form-mode elicitation (what a
    /// confirmation is), in the session's capabilities or the request's own
    /// <c>_meta</c>: <c>elicitation.form</c>, or an <c>elicitation</c> object
    /// naming no mode at all, which by the spec means form. A client that
    /// names only <c>url</c> can't answer a form.
    /// </summary>
    public static bool ClientCanElicit(RequestContext<CallToolRequestParams> request)
    {
        if (SupportsForm(request.Server?.ClientCapabilities?.Elicitation))
            return true;
        var rpc = request.JsonRpcRequest;
        if (SupportsForm(rpc?.Context?.ClientCapabilities?.Elicitation))
            return true;
        return rpc?.Params?["_meta"]?[MetaClientCapabilities]?["elicitation"] is JsonObject meta
            && (meta.ContainsKey("form") || !meta.ContainsKey("url"));
    }

    private static bool SupportsForm(ElicitationCapability? elicitation) =>
        elicitation is not null && (elicitation.Form is not null || elicitation.Url is null);

    /// <summary>
    /// True when the client says it can answer URL-mode elicitation
    /// (<c>elicitation.url</c>), in the session's capabilities or the
    /// request's own <c>_meta</c>. A client that only sets an elicitation
    /// handler advertises form mode alone (SDK 2.4), so this is opt-in:
    /// <c>McpClientOptions.Capabilities.Elicitation.Url</c>.
    /// </summary>
    public static bool ClientCanElicitUrl(RequestContext<CallToolRequestParams> request)
    {
        if (request.Server?.ClientCapabilities?.Elicitation?.Url is not null)
            return true;
        var rpc = request.JsonRpcRequest;
        if (rpc?.Context?.ClientCapabilities?.Elicitation?.Url is not null)
            return true;
        return rpc?.Params?["_meta"]?[MetaClientCapabilities]?["elicitation"]?["url"] is JsonObject;
    }

    /// <summary>True when the Tasks extension runs this call as a task.</summary>
    public static bool IsTask(RequestContext<CallToolRequestParams> request)
    {
        var rpc = request.JsonRpcRequest;
        if (rpc is null)
            return false;
        if (!IsJuly2026OrLater(rpc.Context?.ProtocolVersion))
            return false;
        if (rpc.Context?.ClientCapabilities?.Extensions?.ContainsKey(TasksProtocol.ExtensionId) == true)
            return true;
        return rpc.Params?["_meta"]?[MetaClientCapabilities]?["extensions"] is JsonObject extensions
               && extensions.ContainsKey(TasksProtocol.ExtensionId);
    }
}
