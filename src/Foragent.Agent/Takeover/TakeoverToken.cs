using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Foragent.Agent.Takeover;

/// <summary>
/// The token in a takeover link (<c>/takeover/{token}</c>). It names one
/// registered takeover and the tenant and caller it belongs to, and expires
/// with the hold. Encrypted and authenticated with an ephemeral Data
/// Protection key ring, like <see cref="Mcp.HeldRunToken"/>: a restart voids
/// every link together with the takeovers they point to.
/// </summary>
internal sealed class TakeoverToken
{
    private const string Purpose = "Foragent.takeover.v1";

    private readonly ITimeLimitedDataProtector _protector;

    public TakeoverToken(IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector(Purpose).ToTimeLimitedDataProtector();
    }

    public string Protect(TakeoverTicket ticket, TimeSpan lifetime) =>
        _protector.Protect(JsonSerializer.Serialize(new Payload
        {
            Id = ticket.TakeoverId,
            Tenant = ticket.TenantId,
            Caller = ticket.CallerId,
        }), lifetime);

    /// <summary>The ticket in <paramref name="token"/>, or null when it is tampered with, expired or malformed.</summary>
    public TakeoverTicket? Unprotect(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(_protector.Unprotect(token, out _));
            return payload is { Id: not null, Tenant: not null, Caller: not null }
                ? new TakeoverTicket(payload.Id, payload.Tenant, payload.Caller)
                : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    private sealed class Payload
    {
        public string? Id { get; set; }
        public string? Tenant { get; set; }
        public string? Caller { get; set; }
    }
}

/// <summary>What a <see cref="TakeoverToken"/> seals.</summary>
internal sealed record TakeoverTicket(string TakeoverId, string TenantId, string CallerId);
