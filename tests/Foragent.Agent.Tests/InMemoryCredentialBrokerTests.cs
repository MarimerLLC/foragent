using Foragent.Credentials;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Foragent.Agent.Tests;

public class InMemoryCredentialBrokerTests
{
    [Fact]
    public async Task ResolvesConfiguredCredential()
    {
        var options = Options.Create(new InMemoryCredentialBrokerOptions
        {
            Credentials = new()
            {
                ["rockbot/social/bluesky-rocky"] = new InMemoryCredentialEntry
                {
                    Kind = "username-password",
                    Tenants = ["rockbot"],
                    Values = new()
                    {
                        ["identifier"] = "rocky.bsky.social",
                        ["password"] = "app-pass-xyz"
                    }
                }
            }
        });
        var broker = new InMemoryCredentialBroker(Monitor(options));

        var cred = await broker.ResolveAsync("rockbot", "rockbot/social/bluesky-rocky");

        Assert.Equal("rockbot/social/bluesky-rocky", cred.Id);
        Assert.Equal("username-password", cred.Kind);
        Assert.Equal("rocky.bsky.social", cred.RequireText("identifier"));
        Assert.Equal("app-pass-xyz", cred.RequireText("password"));
    }

    [Fact]
    public async Task Hosts_BindFromACommaSeparatedValue_OrAnArray()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Credentials:comma:Values:password"] = "p1",
            ["Credentials:comma:Hosts"] = "a.example, *.b.example",
            ["Credentials:array:Values:password"] = "p2",
            ["Credentials:array:Hosts:0"] = "c.example",
            ["Credentials:array:Hosts:1"] = "d.example",
            ["Credentials:none:Values:password"] = "p3",
            ["Credentials:comma:Tenants"] = "tenant-a, tenant-b",
            ["Credentials:array:Tenants:0"] = "tenant-c",
        }).Build();
        var broker = new ServiceCollection().AddForagentCredentials(configuration)
            .BuildServiceProvider().GetRequiredService<ICredentialBroker>();

        Assert.Equal(["a.example", "*.b.example"], (await broker.ResolveAsync("tenant-a", "comma")).AllowedHosts);
        Assert.Equal(["c.example", "d.example"], (await broker.ResolveAsync("tenant-c", "array")).AllowedHosts);
        Assert.Equal(["tenant-a", "tenant-b"], (await broker.ResolveAsync("tenant-a", "comma")).AllowedTenants);
        Assert.Equal(["tenant-a", "tenant-b"], (await broker.ResolveAsync("tenant-b", "comma")).AllowedTenants);
        Assert.Equal(["tenant-c"], (await broker.ResolveAsync("tenant-c", "array")).AllowedTenants);
        // No tenants: it belongs to no one, so no one can resolve it.
        await Assert.ThrowsAsync<CredentialNotFoundException>(() => broker.ResolveAsync("tenant-a", "none"));
    }

    [Fact]
    public async Task AnotherTenantsCredential_ReadsExactlyLikeAnUnknownId()
    {
        var broker = TenantBroker();

        var foreign = await Assert.ThrowsAsync<CredentialNotFoundException>(() => broker.ResolveAsync("tenant-b", "a-site"));
        var unknown = await Assert.ThrowsAsync<CredentialNotFoundException>(() => broker.ResolveAsync("tenant-b", "no-such-id"));

        Assert.Equal("a-site", foreign.CredentialId);
        Assert.Equal(unknown.Message.Replace("no-such-id", "a-site"), foreign.Message);
        Assert.DoesNotContain("tenant", foreign.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("a-site", (await broker.ResolveAsync("tenant-a", "a-site")).Id);
    }

    [Fact]
    public async Task Catalog_ListsOnlyTheCallersNamespace()
    {
        var broker = TenantBroker();

        Assert.Equal(["a-site", "shared"], (await broker.ListAsync("tenant-a")).Select(c => c.Id));
        Assert.Equal(["b-site", "shared"], (await broker.ListAsync("tenant-b")).Select(c => c.Id));
        Assert.Empty(await broker.ListAsync("tenant-c"));
    }

    [Theory]
    [InlineData("Tenant-A")] // case
    [InlineData("tenant_a")] // separator
    [InlineData("tenant-a ")] // trailing space
    [InlineData("tenanta")]
    [InlineData("")]
    [InlineData("*")]
    public async Task TenantsDifferingByCaseOrSeparators_DoNotCollide(string tenant)
    {
        var broker = TenantBroker();

        await Assert.ThrowsAsync<CredentialNotFoundException>(() => broker.ResolveAsync(tenant, "a-site"));
        Assert.DoesNotContain(await broker.ListAsync(tenant), c => c.Id == "a-site");
    }

    [Fact]
    public async Task StarTenant_IsNotAWildcard()
    {
        var broker = TenantBroker();

        await Assert.ThrowsAsync<CredentialNotFoundException>(() => broker.ResolveAsync("tenant-a", "star"));
        Assert.DoesNotContain(await broker.ListAsync("tenant-a"), c => c.Id == "star");
    }

    private static InMemoryCredentialBroker TenantBroker()
    {
        static InMemoryCredentialEntry Entry(params string[] tenants) =>
            new() { Values = new() { ["password"] = "secret-value" }, Tenants = [.. tenants] };
        return new InMemoryCredentialBroker(Monitor(Options.Create(new InMemoryCredentialBrokerOptions
        {
            Credentials = new()
            {
                ["a-site"] = Entry("tenant-a"),
                ["b-site"] = Entry("tenant-b"),
                ["shared"] = Entry("tenant-a, tenant-b"),
                ["star"] = Entry("*"),
                ["orphan"] = Entry(),
            },
        })));
    }

    [Theory]
    [InlineData(new[] { "a.example" }, new[] { "t1" }, "t1", true)]
    [InlineData(new string[0], new[] { "t1" }, "t1", false)]
    [InlineData(new[] { "*" }, new[] { "t1" }, "t1", false)]
    [InlineData(new[] { "a.example" }, new string[0], "t1", false)]
    [InlineData(new[] { "a.example" }, new[] { "t1" }, "t2", false)]
    public void CanBeTypedFor_NeedsTheOperatorsHostAndTenantBindings(string[] hosts, string[] tenants, string tenant, bool expected)
    {
        var cred = CredentialReference.FromText(
            "id", "username-password", new Dictionary<string, string> { ["password"] = "secret-value" }, hosts, tenants);

        Assert.Equal(expected, cred.CanBeTypedFor(tenant, out var reason));
        Assert.Equal(expected, reason is null);
        Assert.DoesNotContain("secret-value", reason ?? "");
    }
    [Fact]
    public async Task Throws_WhenCredentialMissing()
    {
        var broker = new InMemoryCredentialBroker(Monitor(Options.Create(new InMemoryCredentialBrokerOptions())));

        var ex = await Assert.ThrowsAsync<CredentialNotFoundException>(
            () => broker.ResolveAsync("rockbot", "missing/id"));

        Assert.Equal("missing/id", ex.CredentialId);
        Assert.DoesNotContain("password", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToString_DoesNotExposeValues()
    {
        var cred = CredentialReference.FromText(
            "rockbot/social/bluesky-rocky",
            "username-password",
            new Dictionary<string, string> { ["password"] = "super-secret-123" });

        var rendered = cred.ToString();

        Assert.Contains("rockbot/social/bluesky-rocky", rendered);
        Assert.DoesNotContain("super-secret-123", rendered);
    }

    [Fact]
    public void Require_Throws_WhenFieldMissing()
    {
        var cred = CredentialReference.FromText(
            "id", "username-password",
            new Dictionary<string, string> { ["identifier"] = "u" });

        var ex = Assert.Throws<InvalidOperationException>(() => cred.Require("password"));
        Assert.Contains("password", ex.Message);
        // The exception is about a missing field, so it can safely name the key
        // — but it must never echo any existing value.
        Assert.DoesNotContain("u", ex.Message.Split('\'')[^1]);
    }

    [Fact]
    public void FromText_RoundTripsThroughUtf8()
    {
        var cred = CredentialReference.FromText(
            "id", "username-password",
            new Dictionary<string, string>
            {
                ["identifier"] = "röcky@例え.test",
                ["password"] = "\u00a0secret\u2603"
            });

        // UTF-8 round trip through RequireText should reproduce the original
        // strings exactly — confirms we don't lose non-ASCII content at the
        // encoding boundary.
        Assert.Equal("röcky@例え.test", cred.RequireText("identifier"));
        Assert.Equal("\u00a0secret\u2603", cred.RequireText("password"));
    }

    [Fact]
    public void Values_AreReadOnlyMemoryBytes()
    {
        // Sanity check: binary-origin credentials (cert material, storage
        // state blobs) go through the direct ctor without double-encoding.
        var bytes = new byte[] { 0x30, 0x82, 0x01, 0x00 };
        var cred = new CredentialReference(
            "id", "certificate",
            new Dictionary<string, ReadOnlyMemory<byte>> { ["der"] = bytes });

        Assert.True(cred.Require("der").Span.SequenceEqual(bytes));
    }

    [Fact]
    public async Task AddForagentCredentials_BindsTheDocumentedConfigShape()
    {
        // Credentials:{id}:Kind / Credentials:{id}:Values:{field} — the shape
        // user-secrets and env vars (Credentials__{id}__Kind) produce.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Credentials:rockbot/social/bluesky-rocky:Kind"] = "username-password",
                ["Credentials:rockbot/social/bluesky-rocky:Values:identifier"] = "rocky.bsky.social",
                ["Credentials:rockbot/social/bluesky-rocky:Values:password"] = "app-pass-xyz",
                ["Credentials:flat-id:Kind"] = "api-token",
                ["Credentials:flat-id:Values:token"] = "tok",
                ["Credentials:rockbot/social/bluesky-rocky:Tenants"] = "rockbot",
                ["Credentials:flat-id:Tenants:0"] = "rockbot",
            })
            .Build();
        using var services = new ServiceCollection()
            .AddForagentCredentials(config)
            .BuildServiceProvider();

        var broker = services.GetRequiredService<ICredentialBroker>();
        var cred = await broker.ResolveAsync("rockbot", "rockbot/social/bluesky-rocky");
        Assert.Equal("username-password", cred.Kind);
        Assert.Equal("app-pass-xyz", cred.RequireText("password"));

        var catalog = services.GetRequiredService<ICredentialCatalog>();
        Assert.Same(broker, catalog);
        var list = await catalog.ListAsync("rockbot");
        Assert.Equal(
            [new CredentialDescriptor("flat-id", "api-token"), new CredentialDescriptor("rockbot/social/bluesky-rocky", "username-password")],
            list);
    }

    [Fact]
    public async Task EntryWithOnlyEmptyValues_IsNotConfigured()
    {
        // What docker-compose produces when the operator leaves
        // FORAGENT_BLUESKY_* unset: the Kind is set, the values are empty.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Credentials:bluesky-rocky:Kind"] = "username-password",
                ["Credentials:bluesky-rocky:Values:identifier"] = "",
                ["Credentials:bluesky-rocky:Values:password"] = "",
                ["Credentials:bluesky-rocky:Tenants"] = "rockbot",
            })
            .Build();
        using var services = new ServiceCollection()
            .AddForagentCredentials(config)
            .BuildServiceProvider();

        Assert.Empty(await services.GetRequiredService<ICredentialCatalog>().ListAsync("rockbot"));
        await Assert.ThrowsAsync<CredentialNotFoundException>(
            () => services.GetRequiredService<ICredentialBroker>().ResolveAsync("rockbot", "bluesky-rocky"));
    }

    private static IOptionsMonitor<T> Monitor<T>(IOptions<T> options) where T : class =>
        new StaticOptionsMonitor<T>(options.Value);

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
