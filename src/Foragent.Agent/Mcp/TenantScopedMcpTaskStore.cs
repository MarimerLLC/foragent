using System.Collections.Concurrent;
using System.Text.Json;
using Foragent.Agent.Auth;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace Foragent.Agent.Mcp;

/// <summary>
/// Scopes MCP tasks to the tenant that created them (spec §7.5). The SDK's
/// task store has no notion of an owner, and the server is stateless, so on
/// its own any authenticated caller holding a task id could read another
/// tenant's result (<c>tasks/get</c> carries it), answer its input requests,
/// or cancel it.
/// </summary>
/// <remarks>
/// <para>
/// The store's methods take no principal, so the owner is read from the
/// current HTTP request (<see cref="IHttpContextAccessor"/>): the tenant of
/// the <c>tools/call</c> that created the task is recorded, and a later
/// <c>tasks/get</c>, <c>tasks/update</c> or <c>tasks/cancel</c> from any other
/// tenant sees the task as not existing.
/// </para>
/// <para>
/// Calls with no HTTP request in flight are the server's own background
/// execution recording progress and results, and pass through. The methods
/// only the executing tool uses (<see cref="SetCompletedAsync"/>,
/// <see cref="SetFailedAsync"/>, <see cref="SetInputRequestsAsync"/>) are
/// never caller-reachable and pass through unchanged.
/// </para>
/// </remarks>
internal sealed class TenantScopedMcpTaskStore(
    IMcpTaskStore inner,
    IHttpContextAccessor httpContextAccessor,
    TimeSpan ownerRetention) : IMcpTaskStore
{
    private readonly ConcurrentDictionary<string, (string Tenant, DateTimeOffset Created)> _owners =
        new(StringComparer.Ordinal);

    private long _creates;

    public event Action<InputResponseReceivedEventArgs>? InputResponseReceived
    {
        add => inner.InputResponseReceived += value;
        remove => inner.InputResponseReceived -= value;
    }

    public async Task<McpTaskInfo> CreateTaskAsync(CancellationToken cancellationToken)
    {
        var info = await inner.CreateTaskAsync(cancellationToken);
        _owners[info.TaskId] = (CurrentTenant() ?? AnonymousTenant, DateTimeOffset.UtcNow);
        if (Interlocked.Increment(ref _creates) % 256 == 0)
            PruneOwners();
        return info;
    }

    public async Task<McpTaskInfo?> GetTaskAsync(string taskId, CancellationToken cancellationToken)
    {
        if (!IsVisible(taskId))
            return null; // indistinguishable from an unknown or expired task
        var info = await inner.GetTaskAsync(taskId, cancellationToken);
        if (info is null)
            _owners.TryRemove(taskId, out _);
        return info;
    }

    public Task<bool> SetCancelledAsync(string taskId, CancellationToken cancellationToken) =>
        IsVisible(taskId) ? inner.SetCancelledAsync(taskId, cancellationToken) : Task.FromResult(false);

    public Task ResolveInputRequestsAsync(
        string taskId, IDictionary<string, InputResponse> responses, CancellationToken cancellationToken) =>
        IsVisible(taskId) ? inner.ResolveInputRequestsAsync(taskId, responses, cancellationToken) : Task.CompletedTask;

    public Task SetCompletedAsync(string taskId, JsonElement result, CancellationToken cancellationToken) =>
        inner.SetCompletedAsync(taskId, result, cancellationToken);

    public Task SetFailedAsync(string taskId, JsonElement error, CancellationToken cancellationToken) =>
        inner.SetFailedAsync(taskId, error, cancellationToken);

    public Task SetInputRequestsAsync(
        string taskId, IDictionary<string, InputRequest> requests, CancellationToken cancellationToken) =>
        inner.SetInputRequestsAsync(taskId, requests, cancellationToken);

    private const string AnonymousTenant = "anonymous";

    /// <summary>
    /// Whether <paramref name="user"/> may see or act on <paramref name="taskId"/>.
    /// Used by the incoming message filter, which runs before the SDK's own
    /// <c>tasks/*</c> handlers: <c>tasks/cancel</c> cancels the running
    /// execution directly, without going through this store.
    /// </summary>
    public bool CallerMayAccess(string taskId, System.Security.Claims.ClaimsPrincipal? user)
    {
        var tenant = user?.Identity?.IsAuthenticated == true ? ClaimsCallerContext.From(user).TenantId : null;
        return tenant is not null
            && _owners.TryGetValue(taskId, out var owner)
            && string.Equals(owner.Tenant, tenant, StringComparison.Ordinal);
    }

    private bool IsVisible(string taskId)
    {
        var tenant = CurrentTenant();
        if (tenant is null)
            return true; // server-internal: no caller in flight
        // Every task is created through this wrapper, so a task with no
        // recorded owner has expired or been pruned: no caller may see it.
        return _owners.TryGetValue(taskId, out var owner)
            && string.Equals(owner.Tenant, tenant, StringComparison.Ordinal);
    }

    private string? CurrentTenant()
    {
        var user = httpContextAccessor.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
            return null;
        return ClaimsCallerContext.From(user).TenantId;
    }

    private void PruneOwners()
    {
        var cutoff = DateTimeOffset.UtcNow - ownerRetention;
        foreach (var (id, owner) in _owners)
        {
            if (owner.Created < cutoff)
                _owners.TryRemove(id, out _);
        }
    }
}
