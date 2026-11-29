using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace Foragent.Credentials.Kubernetes;

/// <summary>
/// A Kubernetes Secret as the brokers see it. Not a record: a record's
/// generated <c>ToString</c> would print <see cref="Data"/>.
/// </summary>
internal sealed class SecretRecord(
    string name,
    IReadOnlyDictionary<string, string>? labels,
    IReadOnlyDictionary<string, string>? annotations,
    IReadOnlyDictionary<string, byte[]>? data,
    string? resourceVersion = null)
{
    public string Name { get; } = name;
    public IReadOnlyDictionary<string, string> Labels { get; } = labels ?? new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Annotations { get; } = annotations ?? new Dictionary<string, string>();

    /// <summary>Secret material. Never log it.</summary>
    public IReadOnlyDictionary<string, byte[]> Data { get; } = data ?? new Dictionary<string, byte[]>();

    public string? ResourceVersion { get; } = resourceVersion;

    public string? Annotation(string key) => Annotations.TryGetValue(key, out var value) ? value : null;

    public override string ToString() => $"SecretRecord(Name={Name})";
}

/// <summary>
/// The few Secret operations the brokers need, so they can be tested without
/// an API server. <see cref="KubernetesSecretSource"/> is the real one.
/// </summary>
internal interface ISecretSource
{
    Task<IReadOnlyList<SecretRecord>> ListAsync(string @namespace, string labelSelector, CancellationToken cancellationToken);

    /// <summary>The Secret, or null when it doesn't exist.</summary>
    Task<SecretRecord?> GetAsync(string @namespace, string name, CancellationToken cancellationToken);

    /// <summary>Creates it; <see cref="SecretConflictException"/> when it already exists.</summary>
    Task CreateAsync(string @namespace, SecretRecord secret, CancellationToken cancellationToken);

    /// <summary>Replaces it at its <see cref="SecretRecord.ResourceVersion"/>; <see cref="SecretConflictException"/> when that is stale.</summary>
    Task ReplaceAsync(string @namespace, SecretRecord secret, CancellationToken cancellationToken);

    /// <summary>Deletes it; a no-op when it doesn't exist.</summary>
    Task DeleteAsync(string @namespace, string name, CancellationToken cancellationToken);
}

/// <summary>
/// A Kubernetes API call failed. Names the namespace, the Secret and the HTTP
/// status only: the client's own exception carries the request, whose body
/// can hold Secret data, so it is never attached as the inner exception.
/// </summary>
public class SecretSourceException(string message, HttpStatusCode? status) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>A create or replace lost a race (HTTP 409).</summary>
public sealed class SecretConflictException(string message) : SecretSourceException(message, HttpStatusCode.Conflict);

/// <summary><see cref="ISecretSource"/> over the Kubernetes API (<c>CoreV1</c> Secrets).</summary>
internal sealed class KubernetesSecretSource(IKubernetes client) : ISecretSource
{
    public async Task<IReadOnlyList<SecretRecord>> ListAsync(string @namespace, string labelSelector, CancellationToken cancellationToken)
    {
        try
        {
            var list = await client.CoreV1.ListNamespacedSecretAsync(
                @namespace, labelSelector: labelSelector, cancellationToken: cancellationToken);
            return [.. list.Items.Select(ToRecord)];
        }
        catch (HttpOperationException ex)
        {
            throw Fail("list Secrets", @namespace, null, ex);
        }
    }

    public async Task<SecretRecord?> GetAsync(string @namespace, string name, CancellationToken cancellationToken)
    {
        try
        {
            return ToRecord(await client.CoreV1.ReadNamespacedSecretAsync(name, @namespace, cancellationToken: cancellationToken));
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (HttpOperationException ex)
        {
            throw Fail("read Secret", @namespace, name, ex);
        }
    }

    public async Task CreateAsync(string @namespace, SecretRecord secret, CancellationToken cancellationToken)
    {
        try
        {
            await client.CoreV1.CreateNamespacedSecretAsync(ToV1(secret), @namespace, cancellationToken: cancellationToken);
        }
        catch (HttpOperationException ex)
        {
            throw Fail("create Secret", @namespace, secret.Name, ex);
        }
    }

    public async Task ReplaceAsync(string @namespace, SecretRecord secret, CancellationToken cancellationToken)
    {
        try
        {
            await client.CoreV1.ReplaceNamespacedSecretAsync(ToV1(secret), secret.Name, @namespace, cancellationToken: cancellationToken);
        }
        catch (HttpOperationException ex)
        {
            throw Fail("replace Secret", @namespace, secret.Name, ex);
        }
    }

    public async Task DeleteAsync(string @namespace, string name, CancellationToken cancellationToken)
    {
        try
        {
            await client.CoreV1.DeleteNamespacedSecretAsync(name, @namespace, cancellationToken: cancellationToken);
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
        {
        }
        catch (HttpOperationException ex)
        {
            throw Fail("delete Secret", @namespace, name, ex);
        }
    }

    private static SecretSourceException Fail(string action, string @namespace, string? name, HttpOperationException ex)
    {
        var status = ex.Response?.StatusCode;
        var target = name is null ? $"namespace '{@namespace}'" : $"'{@namespace}/{name}'";
        var message = $"Kubernetes API: could not {action} in {target} (HTTP {(status is { } s ? (int)s : 0)}).";
        return status == HttpStatusCode.Conflict
            ? new SecretConflictException(message)
            : new SecretSourceException(message, status);
    }

    private static SecretRecord ToRecord(V1Secret secret) => new(
        secret.Metadata?.Name ?? string.Empty,
        secret.Metadata?.Labels is { } labels ? new Dictionary<string, string>(labels) : null,
        secret.Metadata?.Annotations is { } annotations ? new Dictionary<string, string>(annotations) : null,
        secret.Data is { } data ? new Dictionary<string, byte[]>(data) : null,
        secret.Metadata?.ResourceVersion);

    private static V1Secret ToV1(SecretRecord secret) => new()
    {
        ApiVersion = "v1",
        Kind = "Secret",
        Type = "Opaque",
        Metadata = new V1ObjectMeta
        {
            Name = secret.Name,
            Labels = new Dictionary<string, string>(secret.Labels),
            Annotations = new Dictionary<string, string>(secret.Annotations),
            ResourceVersion = secret.ResourceVersion,
        },
        Data = new Dictionary<string, byte[]>(secret.Data),
    };
}
