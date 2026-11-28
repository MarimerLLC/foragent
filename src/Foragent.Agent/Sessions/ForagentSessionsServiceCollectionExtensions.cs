using Foragent.Credentials;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Foragent.Agent.Sessions;

public static class ForagentSessionsServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="StorageStateOptions"/> (section <c>ForagentSessions</c>)
    /// and, when <see cref="StorageStateOptions.Path"/> is set, persists saved
    /// sessions in <see cref="ProtectedFileStorageStateStore"/> with a Data
    /// Protection key ring at <see cref="StorageStateOptions.KeysPath"/>.
    /// Without a path, the capabilities' in-memory store stays in place.
    /// Replaces any store registered before it.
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
        if (string.IsNullOrWhiteSpace(path))
            return services;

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
}
