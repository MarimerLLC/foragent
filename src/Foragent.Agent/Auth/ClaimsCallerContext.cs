using System.Security.Claims;
using Foragent.Capabilities;

namespace Foragent.Agent.Auth;

/// <summary>
/// <see cref="ICallerContext"/> read from the principal the MCP request was
/// authenticated as (claims set by <see cref="ApiKeyAuthenticationHandler"/>).
/// Built from <c>RequestContext.User</c>, which the SDK carries into task-mode
/// runs too, so it stays correct after the HTTP request has ended.
/// </summary>
internal sealed class ClaimsCallerContext : ICallerContext
{
    private ClaimsCallerContext(string callerId, string tenantId, bool allowConfirmNever)
    {
        CallerId = callerId;
        TenantId = tenantId;
        AllowConfirmNever = allowConfirmNever;
    }

    public string CallerId { get; }

    public string TenantId { get; }

    public bool AllowConfirmNever { get; }

    public static ICallerContext From(ClaimsPrincipal? user)
    {
        var caller = user?.FindFirst(ApiKeyAuthenticationHandler.CallerIdClaim)?.Value;
        if (string.IsNullOrWhiteSpace(caller))
            return AnonymousCallerContext.Instance;
        var tenant = user!.FindFirst(ApiKeyAuthenticationHandler.TenantIdClaim)?.Value;
        var allowNever = string.Equals(
            user.FindFirst(ApiKeyAuthenticationHandler.AllowConfirmNeverClaim)?.Value, "true", StringComparison.Ordinal);
        return new ClaimsCallerContext(caller, string.IsNullOrWhiteSpace(tenant) ? caller : tenant, allowNever);
    }
}
