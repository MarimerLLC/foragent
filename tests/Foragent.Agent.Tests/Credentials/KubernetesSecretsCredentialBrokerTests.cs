using System.Net;
using Foragent.Credentials;
using Foragent.Credentials.Kubernetes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Foragent.Agent.Tests.Credentials;

public class KubernetesSecretsCredentialBrokerTests
{
    private const string Ns = "foragent-credentials";

    private readonly FakeSecretSource _source = new();
    private readonly ManualTimeProvider _time = new();
    private readonly CapturingLoggerProvider _logs = new();

    private KubernetesSecretsCredentialBroker Broker(TimeSpan? refresh = null) => new(
        _source,
        Options.Create(new KubernetesCredentialBrokerOptions { Namespace = Ns, RefreshInterval = refresh ?? TimeSpan.FromSeconds(30) }),
        _logs.CreateFactory().CreateLogger<KubernetesSecretsCredentialBroker>(),
        _time);

    [Fact]
    public async Task Resolves_DataAsBytes_AndAnnotationsAsBindings()
    {
        _source.Put(Ns, FakeSecretSource.Credential(
            "bluesky-rocky", tenants: "RockBot, other", id: "rockbot/social/bluesky-rocky", kind: "app-password",
            hosts: "bsky.app, *.bsky.app"));
        var broker = Broker();

        var cred = await broker.ResolveAsync("RockBot", "rockbot/social/bluesky-rocky");

        Assert.Equal("rockbot/social/bluesky-rocky", cred.Id);
        Assert.Equal("app-password", cred.Kind);
        Assert.Equal("secret-bluesky-rocky", cred.RequireText("password"));
        Assert.Equal(["bsky.app", "*.bsky.app"], cred.AllowedHosts);
        Assert.Equal(["RockBot", "other"], cred.AllowedTenants);
        Assert.True(cred.CanBeTypedFor("RockBot", out _));
        Assert.Equal($"{KubernetesSecretsCredentialBroker.CredentialLabel}=true", Assert.Single(_source.LabelSelectors));
    }

    [Fact]
    public async Task IdDefaultsToTheSecretName_AndKindToUsernamePassword()
    {
        _source.Put(Ns, FakeSecretSource.Credential("plain", tenants: "t1"));

        var cred = await Broker().ResolveAsync("t1", "plain");

        Assert.Equal("plain", cred.Id);
        Assert.Equal("username-password", cred.Kind);
        Assert.Empty(cred.AllowedHosts);
    }

    [Fact]
    public async Task UnlabelledSecrets_AreNotCredentials()
    {
        _source.Put(Ns, FakeSecretSource.Credential("llm-key", tenants: "t1", labelled: false));

        await Assert.ThrowsAsync<CredentialNotFoundException>(() => Broker().ResolveAsync("t1", "llm-key"));
    }

    [Fact]
    public async Task AnotherTenantsCredential_ReadsExactlyLikeAnUnknownId_InResolveAndCatalog()
    {
        _source.Put(Ns, FakeSecretSource.Credential("a-site", tenants: "tenant-a"));
        _source.Put(Ns, FakeSecretSource.Credential("b-site", tenants: "tenant-b"));
        _source.Put(Ns, FakeSecretSource.Credential("shared", tenants: "tenant-a,tenant-b"));
        var broker = Broker();

        var foreign = await Assert.ThrowsAsync<CredentialNotFoundException>(() => broker.ResolveAsync("tenant-b", "a-site"));
        var unknown = await Assert.ThrowsAsync<CredentialNotFoundException>(() => broker.ResolveAsync("tenant-b", "nope"));

        Assert.Equal(unknown.Message.Replace("nope", "a-site"), foreign.Message);
        Assert.Equal(["a-site", "shared"], (await broker.ListAsync("tenant-a")).Select(c => c.Id));
        Assert.Equal(["b-site", "shared"], (await broker.ListAsync("tenant-b")).Select(c => c.Id));
    }

    [Theory]
    [InlineData("Tenant-A")]
    [InlineData("tenant_a")]
    [InlineData("tenanta")]
    [InlineData("")]
    [InlineData("*")]
    public async Task TenantsDifferingByCaseOrSeparators_DoNotCollide(string tenant)
    {
        _source.Put(Ns, FakeSecretSource.Credential("a-site", tenants: "tenant-a"));
        var broker = Broker();

        await Assert.ThrowsAsync<CredentialNotFoundException>(() => broker.ResolveAsync(tenant, "a-site"));
        Assert.Empty(await broker.ListAsync(tenant));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("*")]
    public async Task ASecretWithoutTenants_IsVisibleToNoOne(string? tenants)
    {
        _source.Put(Ns, FakeSecretSource.Credential("orphan", tenants: tenants));
        var broker = Broker();

        await Assert.ThrowsAsync<CredentialNotFoundException>(() => broker.ResolveAsync("t1", "orphan"));
        Assert.Empty(await broker.ListAsync("t1"));
    }

    [Fact]
    public async Task ASecretWithOnlyEmptyValues_IsNotConfigured()
    {
        _source.Put(Ns, FakeSecretSource.Credential("empty", tenants: "t1",
            values: new Dictionary<string, string> { ["password"] = "" }));

        await Assert.ThrowsAsync<CredentialNotFoundException>(() => Broker().ResolveAsync("t1", "empty"));
    }

    [Fact]
    public async Task DuplicateIds_TheFirstSecretByNameWins_AndTheOtherIsLogged()
    {
        _source.Put(Ns, FakeSecretSource.Credential("b-copy", tenants: "t1", id: "site"));
        _source.Put(Ns, FakeSecretSource.Credential("a-original", tenants: "t1", id: "site"));

        var cred = await Broker().ResolveAsync("t1", "site");

        Assert.Equal("secret-a-original", cred.RequireText("password"));
        var warning = Assert.Single(_logs.Records, r => r.Level == LogLevel.Warning);
        Assert.Contains("b-copy", warning.Message);
        Assert.DoesNotContain("secret-", _logs.AllText());
    }

    [Fact]
    public async Task TheList_IsCachedForTheRefreshInterval()
    {
        _source.Put(Ns, FakeSecretSource.Credential("first", tenants: "t1"));
        var broker = Broker(TimeSpan.FromSeconds(30));
        await broker.ResolveAsync("t1", "first");

        _source.Put(Ns, FakeSecretSource.Credential("second", tenants: "t1"));
        await Assert.ThrowsAsync<CredentialNotFoundException>(() => broker.ResolveAsync("t1", "second"));
        Assert.Equal(1, _source.ListCalls);

        _time.Now += TimeSpan.FromSeconds(30);
        Assert.Equal("second", (await broker.ResolveAsync("t1", "second")).Id);
        Assert.Equal(2, _source.ListCalls);
    }

    [Fact]
    public async Task AFailedRefresh_KeepsThePreviousList()
    {
        _source.Put(Ns, FakeSecretSource.Credential("site", tenants: "t1"));
        var broker = Broker();
        await broker.ResolveAsync("t1", "site");

        _time.Now += TimeSpan.FromMinutes(1);
        _source.FailList = new SecretSourceException("Kubernetes API: could not list Secrets (HTTP 503).", HttpStatusCode.ServiceUnavailable);

        Assert.Equal("site", (await broker.ResolveAsync("t1", "site")).Id);
        Assert.Contains(_logs.Records, r => r.Level == LogLevel.Warning && r.Message.Contains("503"));
    }

    [Fact]
    public async Task AFailureBeforeTheFirstList_Propagates()
    {
        _source.FailList = new SecretSourceException("Kubernetes API: could not list Secrets (HTTP 403).", HttpStatusCode.Forbidden);

        var ex = await Assert.ThrowsAsync<SecretSourceException>(() => Broker().ListAsync("t1"));
        Assert.Equal(HttpStatusCode.Forbidden, ex.Status);
    }

    [Fact]
    public async Task ValuesNeverAppearInToStringOrExceptions()
    {
        _source.Put(Ns, FakeSecretSource.Credential("site", tenants: "t1"));
        var broker = Broker();

        var cred = await broker.ResolveAsync("t1", "site");
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => Task.FromResult(cred.Require("token")));

        Assert.DoesNotContain("secret-site", cred.ToString());
        Assert.DoesNotContain("secret-site", missing.Message);
        Assert.DoesNotContain("secret-site", _source.Find(Ns, "site")!.ToString());
    }

    [Fact]
    public void ANamespaceIsRequired()
    {
        Assert.Throws<InvalidOperationException>(() => new KubernetesSecretsCredentialBroker(
            _source, Options.Create(new KubernetesCredentialBrokerOptions()),
            _logs.CreateFactory().CreateLogger<KubernetesSecretsCredentialBroker>()));
    }
}
