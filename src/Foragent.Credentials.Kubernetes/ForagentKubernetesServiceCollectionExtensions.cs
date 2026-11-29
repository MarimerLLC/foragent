using k8s;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Foragent.Credentials.Kubernetes;

public static class ForagentKubernetesServiceCollectionExtensions
{
    /// <summary>
    /// Replaces the credential broker and catalog with
    /// <see cref="KubernetesSecretsCredentialBroker"/>, bound to
    /// <c>ForagentCredentials:Kubernetes</c>. Throws at once when its
    /// <c>Namespace</c> is missing.
    /// </summary>
    public static IServiceCollection AddForagentKubernetesCredentials(
        this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(KubernetesCredentialBrokerOptions.SectionName);
        if (string.IsNullOrWhiteSpace(section["Namespace"]))
            throw new InvalidOperationException(
                $"{KubernetesCredentialBrokerOptions.SectionName}:Namespace is required when ForagentCredentials:Broker is Kubernetes.");
        services.AddOptions<KubernetesCredentialBrokerOptions>().Bind(section);
        AddSecretSource(services);

        services.RemoveAll<ICredentialBroker>();
        services.RemoveAll<ICredentialCatalog>();
        services.TryAddSingleton(sp => new KubernetesSecretsCredentialBroker(
            sp.GetRequiredService<ISecretSource>(),
            sp.GetRequiredService<IOptions<KubernetesCredentialBrokerOptions>>(),
            sp.GetRequiredService<ILogger<KubernetesSecretsCredentialBroker>>(),
            sp.GetService<TimeProvider>()));
        services.AddSingleton<ICredentialBroker>(sp => sp.GetRequiredService<KubernetesSecretsCredentialBroker>());
        services.AddSingleton<ICredentialCatalog>(sp => sp.GetRequiredService<KubernetesSecretsCredentialBroker>());
        return services;
    }

    /// <summary>
    /// Replaces the saved-session store with
    /// <see cref="KubernetesSecretStorageStateStore"/>, bound to
    /// <c>ForagentSessions:Kubernetes</c>. Throws at once when its
    /// <c>Namespace</c> is missing.
    /// </summary>
    public static IServiceCollection AddForagentKubernetesSessions(
        this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(KubernetesSessionStoreOptions.SectionName);
        if (string.IsNullOrWhiteSpace(section["Namespace"]))
            throw new InvalidOperationException(
                $"{KubernetesSessionStoreOptions.SectionName}:Namespace is required when ForagentSessions:Store is Kubernetes.");
        services.AddOptions<KubernetesSessionStoreOptions>().Bind(section);
        AddSecretSource(services);

        services.RemoveAll<IStorageStateStore>();
        services.AddSingleton<IStorageStateStore>(sp => new KubernetesSecretStorageStateStore(
            sp.GetRequiredService<ISecretSource>(),
            sp.GetRequiredService<IOptions<KubernetesSessionStoreOptions>>(),
            sp.GetRequiredService<IOptions<StorageStateOptions>>(),
            sp.GetRequiredService<ILogger<KubernetesSecretStorageStateStore>>(),
            sp.GetService<TimeProvider>()));
        return services;
    }

    /// <summary>
    /// The API client: the pod's service account in a cluster, otherwise the
    /// default kubeconfig (local development against a cluster). Built on
    /// first use, not at startup.
    /// </summary>
    private static void AddSecretSource(IServiceCollection services)
    {
        services.TryAddSingleton<IKubernetes>(_ => new k8s.Kubernetes(
            KubernetesClientConfiguration.IsInCluster()
                ? KubernetesClientConfiguration.InClusterConfig()
                : KubernetesClientConfiguration.BuildConfigFromConfigFile()));
        services.TryAddSingleton<ISecretSource>(sp => new KubernetesSecretSource(sp.GetRequiredService<IKubernetes>()));
    }
}
