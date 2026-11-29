using Foragent.Capabilities.Takeover;
using ModelContextProtocol.Protocol;

namespace Foragent.Agent.Mcp;

/// <summary>
/// Maps a <see cref="TakeoverRequest"/> to a URL-mode elicitation and its
/// answer back to a <see cref="TakeoverOffer"/>. The live-view link goes only
/// into <c>url</c>, never into the message: a client shows the message and
/// asks consent before opening the link, and the link must not land in a
/// transcript.
/// </summary>
internal static class TakeoverElicitation
{
    /// <summary>The MRTR input key for a takeover offer.</summary>
    public const string InputKey = "takeover";

    public const string UrlMode = "url";

    public static ElicitRequestParams Build(TakeoverRequest request) => new()
    {
        Mode = UrlMode,
        Url = request.ViewUrl.ToString(),
        ElicitationId = request.ElicitationId,
        Message = BuildMessage(request),
    };

    /// <summary>Accept means the human agreed to open the link; anything else declines.</summary>
    public static TakeoverOffer Parse(ElicitResult? result) =>
        result is { Action: "accept" } ? TakeoverOffer.Accepted : TakeoverOffer.Declined;

    private static string BuildMessage(TakeoverRequest request)
    {
        var host = request.PageUrl is { IsAbsoluteUri: true, Host.Length: > 0 } url ? url.Host : "a web page";
        var reason = request.Reason.Length <= 300 ? request.Reason : request.Reason[..299] + "…";
        return $"Foragent needs a person for a step it can't do itself on {host}: {reason}\n"
            + "Open the link to take over Foragent's browser, finish that step there, then press Done on that page. "
            + "The link is for you alone: don't share it.";
    }
}
