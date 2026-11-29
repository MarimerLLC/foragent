using System.Text;
using Foragent.Credentials.Kubernetes;

namespace Foragent.Agent.Tests.Credentials;

/// <summary>An in-memory Kubernetes namespace of Secrets, with fault injection.</summary>
internal sealed class FakeSecretSource : ISecretSource
{
    private readonly Dictionary<(string Ns, string Name), SecretRecord> _secrets = [];
    private readonly Lock _gate = new();
    private int _version;

    public int ListCalls { get; private set; }
    public List<string> LabelSelectors { get; } = [];
    public Exception? FailList { get; set; }

    /// <summary>Conflicts to throw on the next creates/replaces.</summary>
    public int ConflictsToThrow { get; set; }

    public int Writes { get; private set; }

    public void Put(string ns, SecretRecord secret)
    {
        lock (_gate)
            _secrets[(ns, secret.Name)] = WithVersion(secret);
    }

    public static SecretRecord Credential(
        string name, string? tenants, string? id = null, string? kind = null, string? hosts = null,
        IReadOnlyDictionary<string, string>? values = null, bool labelled = true)
    {
        var annotations = new Dictionary<string, string>();
        if (tenants is not null) annotations[KubernetesSecretsCredentialBroker.TenantsAnnotation] = tenants;
        if (id is not null) annotations[KubernetesSecretsCredentialBroker.IdAnnotation] = id;
        if (kind is not null) annotations[KubernetesSecretsCredentialBroker.KindAnnotation] = kind;
        if (hosts is not null) annotations[KubernetesSecretsCredentialBroker.HostsAnnotation] = hosts;
        var data = (values ?? new Dictionary<string, string> { ["identifier"] = "someone", ["password"] = "secret-" + name })
            .ToDictionary(kvp => kvp.Key, kvp => Encoding.UTF8.GetBytes(kvp.Value));
        var labels = labelled
            ? new Dictionary<string, string> { [KubernetesSecretsCredentialBroker.CredentialLabel] = "true" }
            : new Dictionary<string, string>();
        return new SecretRecord(name, labels, annotations, data);
    }

    public SecretRecord? Find(string ns, string name)
    {
        lock (_gate)
            return _secrets.GetValueOrDefault((ns, name));
    }

    public IReadOnlyList<SecretRecord> All(string ns)
    {
        lock (_gate)
            return [.. _secrets.Where(kvp => kvp.Key.Ns == ns).Select(kvp => kvp.Value)];
    }

    public Task<IReadOnlyList<SecretRecord>> ListAsync(string @namespace, string labelSelector, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ListCalls++;
            LabelSelectors.Add(labelSelector);
            if (FailList is { } failure)
                throw failure;
            var (key, value) = (labelSelector.Split('=')[0], labelSelector.Split('=')[1]);
            IReadOnlyList<SecretRecord> list = [.. _secrets
                .Where(kvp => kvp.Key.Ns == @namespace && kvp.Value.Labels.TryGetValue(key, out var v) && v == value)
                .Select(kvp => kvp.Value)];
            return Task.FromResult(list);
        }
    }

    public Task<SecretRecord?> GetAsync(string @namespace, string name, CancellationToken cancellationToken) =>
        Task.FromResult(Find(@namespace, name));

    public Task CreateAsync(string @namespace, SecretRecord secret, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (ConflictsToThrow > 0)
            {
                ConflictsToThrow--;
                throw new SecretConflictException("conflict");
            }
            if (_secrets.ContainsKey((@namespace, secret.Name)))
                throw new SecretConflictException("exists");
            Writes++;
            _secrets[(@namespace, secret.Name)] = WithVersion(secret);
        }
        return Task.CompletedTask;
    }

    public Task ReplaceAsync(string @namespace, SecretRecord secret, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (ConflictsToThrow > 0)
            {
                ConflictsToThrow--;
                throw new SecretConflictException("conflict");
            }
            if (!_secrets.TryGetValue((@namespace, secret.Name), out var current) || current.ResourceVersion != secret.ResourceVersion)
                throw new SecretConflictException("stale");
            Writes++;
            _secrets[(@namespace, secret.Name)] = WithVersion(secret);
        }
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string @namespace, string name, CancellationToken cancellationToken)
    {
        lock (_gate)
            _secrets.Remove((@namespace, name));
        return Task.CompletedTask;
    }

    private SecretRecord WithVersion(SecretRecord secret) => new(
        secret.Name, secret.Labels, secret.Annotations, secret.Data, (++_version).ToString());
}
