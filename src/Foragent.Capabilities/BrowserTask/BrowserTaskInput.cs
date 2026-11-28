namespace Foragent.Capabilities.BrowserTask;

/// <summary>
/// Validated input for <c>browser_task</c> (spec §5.2). Built by
/// <see cref="Create"/> from the transport's typed arguments; the validation
/// (mandatory allowlist, start URL inside it, budget clamps) lives here so
/// every transport gets the same rules.
/// </summary>
public sealed record BrowserTaskInput
{
    public const int DefaultMaxSteps = 60;
    public const int CeilingMaxSteps = 150;
    public const int DefaultMaxSeconds = 120;
    public const int CeilingMaxSeconds = 600;

    private BrowserTaskInput(
        string intent,
        Uri? url,
        string? credentialId,
        HostAllowlist allowlist,
        int maxSteps,
        int maxSeconds)
    {
        Intent = intent;
        Url = url;
        CredentialId = credentialId;
        Allowlist = allowlist;
        MaxSteps = maxSteps;
        MaxSeconds = maxSeconds;
    }

    /// <summary>Free-form description of what to accomplish.</summary>
    public string Intent { get; }

    /// <summary>Optional starting URL; always inside <see cref="Allowlist"/>.</summary>
    public Uri? Url { get; }

    /// <summary>Optional credential id, resolved inside Foragent (spec §6.2).</summary>
    public string? CredentialId { get; }

    /// <summary>The mandatory per-task host allowlist (spec §7.1).</summary>
    public HostAllowlist Allowlist { get; }

    /// <summary>Tool-call budget, clamped to 1..<see cref="CeilingMaxSteps"/>.</summary>
    public int MaxSteps { get; }

    /// <summary>Wall-clock budget in seconds, clamped to 1..<see cref="CeilingMaxSeconds"/>.</summary>
    public int MaxSeconds { get; }

    /// <summary>
    /// Validates the raw arguments. Returns the input, or an error message
    /// fit to show the caller.
    /// </summary>
    public static (BrowserTaskInput? Input, string? Error) Create(
        string? intent,
        IReadOnlyList<string>? allowedHosts,
        string? url = null,
        string? credentialId = null,
        int? maxSteps = null,
        int? maxSeconds = null)
    {
        if (string.IsNullOrWhiteSpace(intent))
            return Fail("Missing 'intent' — a natural-language description of what to do.");

        if (allowedHosts is null || allowedHosts.Count == 0)
            return Fail(
                "Missing 'allowedHosts' — browser_task requires an explicit host allowlist (spec §7.1). "
                + "Use [\"*\"] to accept any host.");

        HostAllowlist allowlist;
        try
        {
            allowlist = HostAllowlist.Parse(allowedHosts);
        }
        catch (ArgumentException ex)
        {
            return Fail(ex.Message);
        }

        Uri? parsedUrl = null;
        if (!string.IsNullOrWhiteSpace(url))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out parsedUrl) ||
                (parsedUrl.Scheme != Uri.UriSchemeHttp && parsedUrl.Scheme != Uri.UriSchemeHttps))
                return Fail($"'url' must be an absolute http(s) URL; got '{url}'.");
            if (!allowlist.IsAllowed(parsedUrl))
                return Fail($"Starting URL host '{parsedUrl.Host}' is not in the allowlist.");
        }

        var steps = Math.Clamp(maxSteps ?? DefaultMaxSteps, 1, CeilingMaxSteps);
        var seconds = Math.Clamp(maxSeconds ?? DefaultMaxSeconds, 1, CeilingMaxSeconds);

        return (new BrowserTaskInput(
            intent.Trim(),
            parsedUrl,
            string.IsNullOrWhiteSpace(credentialId) ? null : credentialId.Trim(),
            allowlist,
            steps,
            seconds), null);
    }

    private static (BrowserTaskInput?, string?) Fail(string message) => (null, message);
}
