using Foragent.Capabilities.BrowserTask;

namespace Foragent.Capabilities.Forms;

/// <summary>
/// Validated input for <c>learn_form_schema</c> (spec §5.2, phase 1 of the
/// learn → review → execute pattern in §5.5).
/// </summary>
public sealed record LearnFormSchemaInput
{
    private LearnFormSchemaInput(
        Uri url,
        HostAllowlist allowlist,
        string? formSelector,
        string? credentialId,
        string? skillName,
        string? intent)
    {
        Url = url;
        Allowlist = allowlist;
        FormSelector = formSelector;
        CredentialId = credentialId;
        SkillName = skillName;
        Intent = intent;
    }

    /// <summary>Page hosting the form; always inside <see cref="Allowlist"/>.</summary>
    public Uri Url { get; }

    /// <summary>The mandatory per-task host allowlist (spec §7.1).</summary>
    public HostAllowlist Allowlist { get; }

    /// <summary>Optional CSS selector for the form. Defaults to the first <c>&lt;form&gt;</c>.</summary>
    public string? FormSelector { get; }

    /// <summary>Optional credential id: its saved session (spec §6.5) is loaded to reach a form behind a login.</summary>
    public string? CredentialId { get; }

    /// <summary>Optional override for the skill name; defaults to <c>sites/{host}/forms/{slug}</c>.</summary>
    public string? SkillName { get; }

    /// <summary>Optional prose stored in the skill primer.</summary>
    public string? Intent { get; }

    public static (LearnFormSchemaInput? Input, string? Error) Create(
        string? url,
        IReadOnlyList<string>? allowedHosts,
        string? formSelector = null,
        string? credentialId = null,
        string? skillName = null,
        string? intent = null)
    {
        if (string.IsNullOrWhiteSpace(url))
            return Fail("Missing 'url' — the page hosting the form.");

        if (allowedHosts is null || allowedHosts.Count == 0)
            return Fail("Missing 'allowedHosts' — learn_form_schema requires an explicit allowlist (spec §7.1).");

        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsedUrl) ||
            (parsedUrl.Scheme != Uri.UriSchemeHttp && parsedUrl.Scheme != Uri.UriSchemeHttps))
            return Fail($"'url' must be an absolute http(s) URL; got '{url}'.");

        HostAllowlist allowlist;
        try
        {
            allowlist = HostAllowlist.Parse(allowedHosts);
        }
        catch (ArgumentException ex)
        {
            return Fail(ex.Message);
        }

        if (!allowlist.IsAllowed(parsedUrl))
            return Fail($"URL host '{parsedUrl.Host}' is not in the allowlist.");

        return (new LearnFormSchemaInput(
            parsedUrl,
            allowlist,
            NullIfBlank(formSelector),
            NullIfBlank(credentialId),
            NullIfBlank(skillName),
            NullIfBlank(intent)), null);
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static (LearnFormSchemaInput?, string?) Fail(string message) => (null, message);
}
