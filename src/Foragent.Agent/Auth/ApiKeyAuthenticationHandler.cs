using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Foragent.Agent.Auth;

/// <summary>
/// One configured API key: the key itself is the dictionary key under
/// <c>ApiKeys</c> in configuration; this entry says who the caller is.
/// Tenant identity comes from here, never from a tool argument (spec §7.5).
/// </summary>
public sealed class ApiKeyEntry
{
    /// <summary>Stable caller id recorded in audit logs. Required.</summary>
    public string? CallerId { get; set; }

    /// <summary>Tenant the caller belongs to. Defaults to <see cref="CallerId"/>.</summary>
    public string? TenantId { get; set; }

    /// <summary>
    /// Whether this caller may pass <c>confirm: "never"</c> to skip the human
    /// confirmation before consequential steps. Off by default; only for
    /// trusted callers that confirm on their own side.
    /// </summary>
    public bool AllowConfirmNever { get; set; }
}

public sealed class ApiKeyAuthenticationOptions : AuthenticationSchemeOptions
{
    /// <summary>Configured keys, keyed by the key value.</summary>
    public Dictionary<string, ApiKeyEntry> Keys { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Authenticates MCP callers with a static API key, sent as <c>X-Api-Key</c>
/// or as <c>Authorization: Bearer &lt;key&gt;</c>. The key maps to a caller
/// and tenant id, which become the principal's claims. MCP OAuth replaces
/// this later (spec §7.5); the claims stay the same shape.
/// </summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<ApiKeyAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<ApiKeyAuthenticationOptions>(options, logger, encoder)
{
    public const string SchemeName = "ForagentApiKey";
    public const string HeaderName = "X-Api-Key";
    public const string CallerIdClaim = "foragent:caller";
    public const string TenantIdClaim = "foragent:tenant";
    public const string AllowConfirmNeverClaim = "foragent:allow-confirm-never";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var presented = ReadKey();
        if (presented is null)
            return Task.FromResult(AuthenticateResult.NoResult());

        var match = FindEntry(presented);
        if (match is null || string.IsNullOrWhiteSpace(match.CallerId))
        {
            // Never log the presented key.
            Logger.LogWarning("Rejected MCP request with an unknown API key.");
            return Task.FromResult(AuthenticateResult.Fail("Unknown API key."));
        }

        var tenant = string.IsNullOrWhiteSpace(match.TenantId) ? match.CallerId : match.TenantId;
        List<Claim> claims =
        [
            new Claim(ClaimTypes.NameIdentifier, match.CallerId),
            new Claim(ClaimTypes.Name, match.CallerId),
            new Claim(CallerIdClaim, match.CallerId),
            new Claim(TenantIdClaim, tenant)
        ];
        if (match.AllowConfirmNever)
            claims.Add(new Claim(AllowConfirmNeverClaim, "true"));
        var identity = new ClaimsIdentity(claims, SchemeName);

        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    private string? ReadKey()
    {
        var header = Request.Headers[HeaderName].ToString();
        if (!string.IsNullOrWhiteSpace(header))
            return header.Trim();

        var auth = Request.Headers.Authorization.ToString();
        const string bearer = "Bearer ";
        if (auth.StartsWith(bearer, StringComparison.OrdinalIgnoreCase))
        {
            var token = auth[bearer.Length..].Trim();
            return token.Length == 0 ? null : token;
        }
        return null;
    }

    private ApiKeyEntry? FindEntry(string presented)
    {
        // Constant-time comparison across every configured key so response
        // timing doesn't reveal how much of a key matched.
        var presentedBytes = Encoding.UTF8.GetBytes(presented);
        ApiKeyEntry? found = null;
        foreach (var (key, entry) in Options.Keys)
        {
            if (CryptographicOperations.FixedTimeEquals(presentedBytes, Encoding.UTF8.GetBytes(key)))
                found = entry;
        }
        return found;
    }
}
