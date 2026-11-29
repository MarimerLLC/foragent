using Foragent.Credentials;
using Foragent.Credentials.Kubernetes;

namespace Foragent.Agent;

public static class ForagentCredentialBrokerSelection
{
    public const string SectionName = "ForagentCredentials";

    /// <summary>
    /// Registers the credential broker named by <c>ForagentCredentials:Broker</c>:
    /// <c>InMemory</c> (the default; the <c>Credentials</c> section, dev/test
    /// only per spec §6.3) or <c>Kubernetes</c> (Secrets in
    /// <c>ForagentCredentials:Kubernetes:Namespace</c>). The setting lives
    /// outside <c>Credentials</c> because that section's children are
    /// credential ids. Throws on an unknown name or missing settings.
    /// </summary>
    public static IServiceCollection AddForagentCredentialBroker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddForagentCredentials(configuration);
        if (BrokerKind(configuration[$"{SectionName}:Broker"]) == "Kubernetes")
            services.AddForagentKubernetesCredentials(configuration);
        return services;
    }

    /// <summary>The broker <see cref="AddForagentCredentialBroker"/> picks for this setting.</summary>
    internal static string BrokerKind(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return "InMemory";
        foreach (var known in (string[])["InMemory", "Kubernetes"])
        {
            if (string.Equals(configured.Trim(), known, StringComparison.OrdinalIgnoreCase))
                return known;
        }
        throw new InvalidOperationException($"{SectionName}:Broker '{configured}' is not one of InMemory, Kubernetes.");
    }
}
