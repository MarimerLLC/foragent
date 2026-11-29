using Foragent.Agent.Sessions;
using Foragent.Credentials;
using Foragent.Credentials.Kubernetes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Foragent.Agent.Tests.Sessions;

public class StoreSelectionTests
{
    [Theory]
    [InlineData(null, null, "Memory")]
    [InlineData(null, "data/sessions", "File")]
    [InlineData("", "data/sessions", "File")]
    [InlineData("memory", "data/sessions", "Memory")]
    [InlineData("KUBERNETES", null, "Kubernetes")]
    [InlineData(" File ", "data/sessions", "File")]
    public void SessionStoreKind_DefaultsFromThePath_AndIgnoresCase(string? configured, string? path, string expected) =>
        Assert.Equal(expected, ForagentSessionsServiceCollectionExtensions.SessionStoreKind(configured, path));

    [Fact]
    public void AnUnknownStore_FailsAtStartup() =>
        Assert.Throws<InvalidOperationException>(() => ForagentSessionsServiceCollectionExtensions.SessionStoreKind("redis", null));

    [Fact]
    public void TheFileStore_NeedsAPath() =>
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddForagentSessions(Config(new()
        {
            ["ForagentSessions:Store"] = "File",
        })));

    [Fact]
    public void TheKubernetesStore_ReplacesTheInMemoryStore()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IStorageStateStore>(_ => throw new InvalidOperationException("replaced"));
        services.AddForagentSessions(Config(new()
        {
            ["ForagentSessions:Store"] = "Kubernetes",
            ["ForagentSessions:Path"] = "data/sessions",
            ["ForagentSessions:Kubernetes:Namespace"] = "foragent-sessions",
        }));

        Assert.Single(services, d => d.ServiceType == typeof(IStorageStateStore));
        using var provider = services.AddSingleton<k8s.IKubernetes>(new k8s.Kubernetes(new k8s.KubernetesClientConfiguration { Host = "http://127.0.0.1:9" }))
            .BuildServiceProvider();
        Assert.IsType<KubernetesSecretStorageStateStore>(provider.GetRequiredService<IStorageStateStore>());
    }

    [Theory]
    [InlineData(null, "InMemory")]
    [InlineData("", "InMemory")]
    [InlineData("inmemory", "InMemory")]
    [InlineData("Kubernetes", "Kubernetes")]
    public void BrokerKind_DefaultsToInMemory(string? configured, string expected) =>
        Assert.Equal(expected, ForagentCredentialBrokerSelection.BrokerKind(configured));

    [Fact]
    public void AnUnknownBroker_FailsAtStartup() =>
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddForagentCredentialBroker(Config(new()
        {
            ["ForagentCredentials:Broker"] = "vault",
        })));

    [Fact]
    public void TheKubernetesBroker_NeedsANamespace() =>
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddForagentCredentialBroker(Config(new()
        {
            ["ForagentCredentials:Broker"] = "Kubernetes",
        })));

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
