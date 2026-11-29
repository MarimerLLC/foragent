using Foragent.Credentials;
using Foragent.Credentials.Kubernetes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Foragent.Agent.Sessions;

public static class ForagentSessionsServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="StorageStateOptions"/> (section <c>ForagentSessions</c>)
    /// and picks the saved-session store from <c>ForagentSessions:Store</c>:
    /// <list type="bullet">
    ///   <item><c>File</c> (the default when <see cref="StorageStateOptions.Path"/>
    ///   is set): <see cref="ProtectedFileStorageStateStore"/> with a Data
    ///   Protection key ring at <see cref="StorageStateOptions.KeysPath"/>.</item>
    ///   <item><c>Memory</c> (the default without a path): the capabilities'
    ///   in-memory store; a restart forgets every session.</item>
    ///   <item><c>Kubernetes</c>: Secrets in <c>ForagentSessions:Kubernetes:Namespace</c>
    ///   (<see cref="KubernetesSecretStorageStateStore"/>).</item>
    /// </list>
    /// Replaces any store registered before it. Throws on an unknown store
    /// name or missing settings, so a misconfigured pod fails at startup.
    /// </summary>
    /// <remarks>
    /// The held-run and takeover tokens keep their own ephemeral key rings:
    /// they only need to outlive one hold, and a restart should void them.
    /// </remarks>
    public static IServiceCollection AddForagentSessions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(StorageStateOptions.SectionName);
        services.AddOptions<StorageStateOptions>().Bind(section);

        var path = section["Path"];
        switch (SessionStoreKind(section["Store"], path))
        {
            case "Memory":
                return services;
            case "Kubernetes":
                return services.AddForagentKubernetesSessions(configuration);
        }

        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException($"{StorageStateOptions.SectionName}:Path is required when {StorageStateOptions.SectionName}:Store is File.");

        var keysPath = Path.GetFullPath(section["KeysPath"] is { Length: > 0 } k ? k : new StorageStateOptions().KeysPath);
        // Owner-only before the key ring writes its first key (Data
        // Protection creates the files with the default umask).
        OwnerOnly.CreateDirectory(keysPath);
        services.AddDataProtection()
            .SetApplicationName("Foragent")
            .PersistKeysToFileSystem(new DirectoryInfo(keysPath));

        services.RemoveAll<IStorageStateStore>();
        services.AddSingleton<IStorageStateStore, ProtectedFileStorageStateStore>();
        return services;
    }

    /// <summary>The store <see cref="AddForagentSessions"/> picks for these settings.</summary>
    internal static string SessionStoreKind(string? configured, string? path)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return string.IsNullOrWhiteSpace(path) ? "Memory" : "File";
        foreach (var known in (string[])["File", "Memory", "Kubernetes"])
        {
            if (string.Equals(configured.Trim(), known, StringComparison.OrdinalIgnoreCase))
                return known;
        }
        throw new InvalidOperationException(
            $"{StorageStateOptions.SectionName}:Store '{configured}' is not one of File, Memory, Kubernetes.");
    }
}
