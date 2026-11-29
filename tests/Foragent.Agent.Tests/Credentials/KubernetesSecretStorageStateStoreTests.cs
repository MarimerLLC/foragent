using System.Text;
using Foragent.Credentials;
using Foragent.Credentials.Kubernetes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Foragent.Agent.Tests.Credentials;

public class KubernetesSecretStorageStateStoreTests
{
    private const string Ns = "foragent-sessions";
    private const string State = """{"cookies":[{"name":"sid","value":"SESSION-COOKIE-123"}]}""";

    private readonly FakeSecretSource _source = new();
    private readonly ManualTimeProvider _time = new();
    private readonly CapturingLoggerProvider _logs = new();

    private KubernetesSecretStorageStateStore Store(TimeSpan? maxAge = null) => new(
        _source,
        Options.Create(new KubernetesSessionStoreOptions { Namespace = Ns }),
        Options.Create(new StorageStateOptions { MaxAge = maxAge ?? TimeSpan.FromDays(7) }),
        _logs.CreateFactory().CreateLogger<KubernetesSecretStorageStateStore>(),
        _time);

    [Fact]
    public async Task SaveThenLoad_RoundTrips_InASecretNamedByHash()
    {
        var store = Store();

        await store.SaveAsync("RockBot", "bluesky-rocky", State);
        var loaded = await store.LoadAsync("RockBot", "bluesky-rocky");

        Assert.Equal(State, loaded!.Json);
        Assert.Equal(_time.Now, loaded.SavedAt);
        var secret = Assert.Single(_source.All(Ns));
        Assert.Equal("session-" + StorageStateKey.For("RockBot", "bluesky-rocky"), secret.Name);
        Assert.DoesNotContain("RockBot", secret.Name);
        Assert.DoesNotContain("bluesky", secret.Name);
        Assert.Equal("true", secret.Labels[KubernetesSecretStorageStateStore.SessionLabel]);
        Assert.Equal("RockBot", secret.Annotations[KubernetesSecretStorageStateStore.TenantAnnotation]);
        Assert.DoesNotContain("SESSION-COOKIE-123", string.Join(",", secret.Annotations.Values));
    }

    [Fact]
    public async Task Save_ReplacesTheExistingSecret()
    {
        var store = Store();
        await store.SaveAsync("t1", "site", "old");
        _time.Now += TimeSpan.FromHours(1);

        await store.SaveAsync("t1", "site", State);

        Assert.Equal(State, (await store.LoadAsync("t1", "site"))!.Json);
        Assert.Single(_source.All(Ns));
    }

    [Fact]
    public async Task ASaveThatLosesARace_RetriesOnce()
    {
        var store = Store();
        _source.ConflictsToThrow = 1;

        await store.SaveAsync("t1", "site", State);

        Assert.Equal(State, (await store.LoadAsync("t1", "site"))!.Json);
    }

    [Fact]
    public async Task TwoLostRaces_Throw()
    {
        _source.ConflictsToThrow = 2;

        await Assert.ThrowsAsync<SecretConflictException>(() => Store().SaveAsync("t1", "site", State));
    }

    [Fact]
    public async Task ASecretCopiedOntoAnotherTenantsName_ReadsAsNothing()
    {
        var store = Store();
        await store.SaveAsync("tenant-a", "site", State);
        var original = Assert.Single(_source.All(Ns));
        _source.Put(Ns, new SecretRecord(
            KubernetesSecretStorageStateStore.SecretName("tenant-b", "site"),
            original.Labels, original.Annotations, original.Data));

        Assert.Null(await store.LoadAsync("tenant-b", "site"));
        Assert.NotNull(await store.LoadAsync("tenant-a", "site"));
    }

    [Fact]
    public async Task OtherTenants_AndOtherIds_DoNotShareASession()
    {
        var store = Store();
        await store.SaveAsync("tenant-a", "site", State);

        Assert.Null(await store.LoadAsync("Tenant-A", "site"));
        Assert.Null(await store.LoadAsync("tenant-b", "site"));
        Assert.Null(await store.LoadAsync("tenant-a", "Site"));
        // Same characters, split differently.
        Assert.NotEqual(
            KubernetesSecretStorageStateStore.SecretName("ab", "c"),
            KubernetesSecretStorageStateStore.SecretName("a", "bc"));
    }

    [Fact]
    public async Task AnEntryPastMaxAge_LoadsAsNothing_AndIsDeleted()
    {
        var store = Store(TimeSpan.FromDays(7));
        await store.SaveAsync("t1", "site", State);
        _time.Now += TimeSpan.FromDays(7);

        Assert.Null(await store.LoadAsync("t1", "site"));
        Assert.Empty(_source.All(Ns));
    }

    [Fact]
    public async Task AStateOverTheSecretLimit_IsNotSaved_AndOnlyItsSizeIsLogged()
    {
        var big = "{\"v\":\"" + new string('x', KubernetesSecretStorageStateStore.MaxStateBytes) + "SESSION-COOKIE-123\"}";

        await Store().SaveAsync("t1", "site", big);

        Assert.Empty(_source.All(Ns));
        var warning = Assert.Single(_logs.Records, r => r.Level == LogLevel.Warning);
        Assert.Contains(Encoding.UTF8.GetByteCount(big).ToString(), warning.Message);
        Assert.DoesNotContain("SESSION-COOKIE-123", _logs.AllText());
    }

    [Fact]
    public async Task Delete_RemovesTheSecret()
    {
        var store = Store();
        await store.SaveAsync("t1", "site", State);

        await store.DeleteAsync("t1", "site");

        Assert.Empty(_source.All(Ns));
        Assert.Null(await store.LoadAsync("t1", "site"));
    }
}
