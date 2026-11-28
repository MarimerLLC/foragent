using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Foragent.Agent.Mcp;

/// <summary>
/// The <c>requestState</c> a plain (MRTR) call carries between Foragent's
/// question and the retried call that brings the answer. It names a parked
/// run in <see cref="HeldRunRegistry"/> and the question round it answers.
/// </summary>
/// <remarks>
/// The token comes back from the client, so it is untrusted: it is encrypted
/// and authenticated with ASP.NET Core Data Protection, expires after the hold
/// timeout plus a margin, and is bound to the caller's tenant and to the
/// call's tool and arguments, so it cannot be replayed by another tenant or
/// onto another call. A token that fails any check reads as invalid. The key
/// ring is ephemeral, like the registry: a restart invalidates both together.
/// Follows RockBot's <c>ResearchScopeToken</c>.
/// </remarks>
internal sealed class HeldRunToken
{
    private const string Purpose = "Foragent.held-run.v1";

    private readonly ITimeLimitedDataProtector _protector;

    public HeldRunToken(IDataProtectionProvider provider, TimeSpan lifetime)
    {
        _protector = provider.CreateProtector(Purpose).ToTimeLimitedDataProtector();
        Lifetime = lifetime;
    }

    /// <summary>How long an issued token stays valid.</summary>
    public TimeSpan Lifetime { get; }

    public string Protect(HeldRunTicket ticket) =>
        _protector.Protect(JsonSerializer.Serialize(new Payload
        {
            Run = ticket.RunId,
            Tenant = ticket.TenantId,
            Args = ticket.ArgsHash,
            Round = ticket.Round,
        }), Lifetime);

    /// <summary>
    /// The ticket sealed in <paramref name="token"/>, or null when it is
    /// tampered with, expired, malformed, another tenant's, or was issued for
    /// other arguments.
    /// </summary>
    public HeldRunTicket? Unprotect(string? token, string tenantId, string argsHash)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(_protector.Unprotect(token, out _));
            if (payload?.Run is null
                || !string.Equals(payload.Tenant, tenantId, StringComparison.Ordinal)
                || !string.Equals(payload.Args, argsHash, StringComparison.Ordinal))
                return null;
            return new HeldRunTicket(payload.Run, tenantId, argsHash, payload.Round);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// SHA-256 over the tool name and its arguments (keys in ordinal order,
    /// values as raw JSON), with lengths so fields can't run into each other.
    /// </summary>
    public static string ArgumentHash(string tool, IDictionary<string, JsonElement>? arguments)
    {
        var sb = new StringBuilder();
        sb.Append(tool.Length).Append(':').Append(tool).Append('|');
        if (arguments is not null)
        {
            foreach (var (key, value) in arguments.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                var raw = value.GetRawText();
                sb.Append(key.Length).Append(':').Append(key).Append('=')
                  .Append(raw.Length).Append(':').Append(raw).Append('|');
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private sealed class Payload
    {
        public string? Run { get; set; }
        public string? Tenant { get; set; }
        public string? Args { get; set; }
        public int Round { get; set; }
    }
}

/// <summary>What a <see cref="HeldRunToken"/> seals: which run, for whom, for which call, and which question.</summary>
internal sealed record HeldRunTicket(string RunId, string TenantId, string ArgsHash, int Round);
