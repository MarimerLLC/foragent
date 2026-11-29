namespace Foragent.Credentials;

/// <summary>
/// The per-tenant credential namespace rule (spec §7.5), shared by every
/// broker: a credential belongs to the tenants the operator listed for it
/// (<c>Credentials:{id}:Tenants</c>, or the <c>foragent.dev/tenants</c>
/// annotation on a Kubernetes Secret), and to no one else.
/// </summary>
public static class CredentialTenancy
{
    /// <summary>
    /// Whether a credential bound to <paramref name="tenants"/> is visible to
    /// <paramref name="tenantId"/>. Exact, ordinal match on trimmed entries:
    /// tenants that differ only by case or separators are different tenants.
    /// An empty list means no tenant, and <c>*</c> is not a wildcard (it
    /// matches only a tenant literally named <c>*</c>, which an API key can't
    /// be given), so the rule fails closed.
    /// </summary>
    public static bool IsVisibleTo(IEnumerable<string> tenants, string tenantId)
    {
        ArgumentNullException.ThrowIfNull(tenants);
        if (string.IsNullOrWhiteSpace(tenantId))
            return false;
        foreach (var tenant in tenants)
        {
            var trimmed = tenant.Trim();
            if (trimmed.Length > 0 && trimmed != "*" && string.Equals(trimmed, tenantId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>Splits a comma-separated binding (<c>a.com, b.com</c>) into trimmed, non-empty entries.</summary>
    public static IEnumerable<string> SplitList(string? items) =>
        string.IsNullOrWhiteSpace(items)
            ? []
            : items.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
