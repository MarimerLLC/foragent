namespace Foragent.Capabilities;

/// <summary>
/// Who is calling, as established by the transport's authentication — never
/// by the request payload (spec §7.5). Used for audit-log scopes, tenant-scoped
/// session refs, saved sessions and per-tenant credential namespaces.
/// </summary>
public interface ICallerContext
{
    /// <summary>Stable id of the authenticated caller (e.g. the API-key entry's <c>CallerId</c>).</summary>
    string CallerId { get; }

    /// <summary>Tenant the caller belongs to. Defaults to the caller id when no tenant is configured.</summary>
    string TenantId { get; }

    /// <summary>
    /// Whether this caller may pass <c>confirm: "never"</c> and skip the
    /// human confirmation before consequential steps. Off unless the
    /// caller's key says otherwise.
    /// </summary>
    bool AllowConfirmNever { get; }
}

/// <summary>Fallback caller context for in-process use and tests.</summary>
public sealed class AnonymousCallerContext : ICallerContext
{
    public static AnonymousCallerContext Instance { get; } = new();

    public string CallerId => "anonymous";
    public string TenantId => "anonymous";
    public bool AllowConfirmNever => false;
}
