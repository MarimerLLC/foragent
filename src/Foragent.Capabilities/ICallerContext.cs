namespace Foragent.Capabilities;

/// <summary>
/// Who is calling, as established by the transport's authentication — never
/// by the request payload (spec §7.5). Used for audit-log scopes today and
/// for per-tenant credential namespaces later.
/// </summary>
public interface ICallerContext
{
    /// <summary>Stable id of the authenticated caller (e.g. the API-key entry's <c>CallerId</c>).</summary>
    string CallerId { get; }

    /// <summary>Tenant the caller belongs to. Defaults to the caller id when no tenant is configured.</summary>
    string TenantId { get; }
}

/// <summary>Fallback caller context for in-process use and tests.</summary>
public sealed class AnonymousCallerContext : ICallerContext
{
    public static AnonymousCallerContext Instance { get; } = new();

    public string CallerId => "anonymous";
    public string TenantId => "anonymous";
}
