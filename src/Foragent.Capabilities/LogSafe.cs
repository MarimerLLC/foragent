namespace Foragent.Capabilities;

/// <summary>
/// Renders values for logs without the parts that commonly carry caller
/// data (spec §7.4). Query strings and fragments hold invite tokens,
/// prefilled form values and session ids, so they never reach a log.
/// </summary>
public static class LogSafe
{
    /// <summary>
    /// <c>scheme://host[:port]/path</c> — no user info, query or fragment.
    /// A marker shows that a query was dropped, so the line stays honest.
    /// </summary>
    public static string Url(Uri? url)
    {
        if (url is null)
            return "(none)";
        if (!url.IsAbsoluteUri)
            return "(relative url)";
        var trimmed = $"{url.Scheme}://{url.Authority}{url.AbsolutePath}";
        return url.Query.Length > 1 || url.Fragment.Length > 1 ? trimmed + "?…" : trimmed;
    }
}
