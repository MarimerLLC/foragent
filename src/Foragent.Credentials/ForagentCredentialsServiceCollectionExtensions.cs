using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Foragent.Credentials;

public static class ForagentCredentialsServiceCollectionExtensions
{
    /// <summary>
    /// Registers the in-memory credential broker as the default
    /// <see cref="ICredentialBroker"/>, bound to the supplied config section
    /// (commonly <c>Credentials</c>). Dev/test only (spec §6.3): deployments
    /// replace it with the Kubernetes broker
    /// (<c>AddForagentKubernetesCredentials</c>, Foragent.Credentials.Kubernetes)
    /// or their own.
    /// </summary>
    public static IServiceCollection AddForagentCredentials(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = "Credentials")
    {
        // The section's children ARE the credentials (Credentials:{id}:Kind,
        // Credentials:{id}:Values:{field}), so bind them into the dictionary,
        // not onto the options object — binding the options would expect
        // Credentials:Credentials:{id} and silently find nothing.
        var section = configuration.GetSection(sectionName);
        services.AddOptions<InMemoryCredentialBrokerOptions>()
            .Configure(opts =>
            {
                section.Bind(opts.Credentials);
                // Hosts and Tenants may each be one comma-separated value
                // ("a.com,b.com"), which the binder can't put into a list;
                // add it by hand.
                foreach (var (id, entry) in opts.Credentials)
                {
                    if (section.GetSection(id).GetSection("Hosts").Value is { Length: > 0 } hosts)
                        entry.Hosts.Add(hosts);
                    if (section.GetSection(id).GetSection("Tenants").Value is { Length: > 0 } tenants)
                        entry.Tenants.Add(tenants);
                }
            });
        services.AddSingleton<Microsoft.Extensions.Options.IOptionsChangeTokenSource<InMemoryCredentialBrokerOptions>>(
            new Microsoft.Extensions.Options.ConfigurationChangeTokenSource<InMemoryCredentialBrokerOptions>(section));

        services.AddSingleton<InMemoryCredentialBroker>();
        services.AddSingleton<ICredentialBroker>(sp => sp.GetRequiredService<InMemoryCredentialBroker>());
        services.AddSingleton<ICredentialCatalog>(sp => sp.GetRequiredService<InMemoryCredentialBroker>());
        return services;
    }
}
