using Foragent.Agent.Sessions;
using Foragent.Credentials;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Foragent.Agent.Tests.Sessions;

/// <summary>
/// Saved sessions (spec §6.5): both stores round-trip, keep tenants apart and
/// expire after the max age; the file store also keeps ids and cookies off
/// disk and writes atomically.
/// </summary>
public sealed class StorageStateStoreTests : IDisposable
{
    private const string State = """{"cookies":[{"name":"sid","value":"COOKIE-9f1e-secret"}],"origins":[]}""";
    private const string CredentialId = "social-login-id";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "foragent-sessions-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _clock = new();

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private ProtectedFileStorageStateStore FileStore(IDataProtectionProvider? provider = null, TimeSpan? maxAge = null) => new(
        provider ?? new EphemeralDataProtectionProvider(),
        Options.Create(new StorageStateOptions { Path = _dir, MaxAge = maxAge ?? TimeSpan.FromDays(7) }),
        NullLogger<ProtectedFileStorageStateStore>.Instance,
        _clock);

    public static TheoryData<string> Kinds => new() { "memory", "file" };

    private IStorageStateStore Create(string kind, TimeSpan? maxAge = null) =>
        kind == "file" ? FileStore(maxAge: maxAge) : TestStores.SavedSessions(maxAge, _clock);

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task RoundTrips_AndReplaces(string kind)
    {
        var store = Create(kind);

        Assert.Null(await store.LoadAsync("tenant-a", CredentialId));
        await store.SaveAsync("tenant-a", CredentialId, State);
        var loaded = await store.LoadAsync("tenant-a", CredentialId);
        Assert.Equal(State, loaded?.Json);
        Assert.Equal(_clock.Now, loaded!.SavedAt);
        Assert.DoesNotContain("COOKIE", loaded.ToString());

        await store.SaveAsync("tenant-a", CredentialId, "{}");
        Assert.Equal("{}", (await store.LoadAsync("tenant-a", CredentialId))?.Json);

        await store.DeleteAsync("tenant-a", CredentialId);
        Assert.Null(await store.LoadAsync("tenant-a", CredentialId));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task KeepsTenantsApart(string kind)
    {
        var store = Create(kind);
        await store.SaveAsync("tenant-a", CredentialId, State);

        Assert.Null(await store.LoadAsync("tenant-b", CredentialId));
        await store.DeleteAsync("tenant-b", CredentialId);
        Assert.NotNull(await store.LoadAsync("tenant-a", CredentialId));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task HonoursMaxAge(string kind)
    {
        var store = Create(kind, TimeSpan.FromDays(7));
        await store.SaveAsync("tenant-a", CredentialId, State);

        _clock.Now += TimeSpan.FromDays(6);
        Assert.NotNull(await store.LoadAsync("tenant-a", CredentialId));
        _clock.Now += TimeSpan.FromDays(2);
        Assert.Null(await store.LoadAsync("tenant-a", CredentialId));
    }

    [Fact]
    public async Task File_HoldsNeitherTheCookieNorTheIds()
    {
        var store = FileStore();
        await store.SaveAsync("tenant-a", CredentialId, State);

        var file = Assert.Single(Directory.GetFiles(_dir));
        Assert.DoesNotContain(CredentialId, Path.GetFileName(file));
        Assert.DoesNotContain("tenant-a", Path.GetFileName(file));
        var content = await File.ReadAllTextAsync(file);
        Assert.DoesNotContain("COOKIE-9f1e-secret", content);
        Assert.DoesNotContain(CredentialId, content);
        Assert.DoesNotContain("tenant-a", content);
    }

    [Fact]
    public async Task File_RenamedOntoAnotherTenant_ReadsAsNull()
    {
        var store = FileStore();
        await store.SaveAsync("tenant-a", CredentialId, State);

        // Copy tenant A's file onto the name tenant B's would have: the
        // envelope still says tenant A, so B gets nothing.
        File.Copy(store.FileFor("tenant-a", CredentialId), store.FileFor("tenant-b", CredentialId));

        Assert.Null(await store.LoadAsync("tenant-b", CredentialId));
        Assert.NotNull(await store.LoadAsync("tenant-a", CredentialId));
    }

    [Fact]
    public async Task File_FromAnotherKeyRing_ReadsAsNull()
    {
        await FileStore().SaveAsync("tenant-a", CredentialId, State);

        Assert.Null(await FileStore(new EphemeralDataProtectionProvider()).LoadAsync("tenant-a", CredentialId));
    }

    [Fact]
    public async Task File_Overwrite_LeavesNoTempFiles()
    {
        var store = FileStore();
        for (var i = 0; i < 5; i++)
            await store.SaveAsync("tenant-a", CredentialId, State + i);

        Assert.Single(Directory.GetFiles(_dir));
        Assert.Equal(State + 4, (await store.LoadAsync("tenant-a", CredentialId))?.Json);
    }

    [Fact]
    public async Task File_SurvivesARestart_WithAPersistedKeyRing()
    {
        var keys = new DirectoryInfo(Path.Combine(_dir, "keys"));
        await FileStore(DataProtectionProvider.Create(keys, b => b.SetApplicationName("Foragent")))
            .SaveAsync("tenant-a", CredentialId, State);

        var restarted = FileStore(DataProtectionProvider.Create(keys, b => b.SetApplicationName("Foragent")));

        Assert.Equal(State, (await restarted.LoadAsync("tenant-a", CredentialId))?.Json);
    }

    [Fact]
    public void AddForagentSessions_UsesTheFileStore_OnlyWhenAPathIsSet()
    {
        static IStorageStateStore Resolve(Dictionary<string, string?> settings)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection().AddLogging();
            Capabilities.ForagentCapabilitiesServiceCollectionExtensions.AddForagentCapabilities(services);
            services.AddForagentSessions(configuration);
            return services.BuildServiceProvider().GetRequiredService<IStorageStateStore>();
        }

        Assert.IsType<InMemoryStorageStateStore>(Resolve([]));
        Assert.IsType<ProtectedFileStorageStateStore>(Resolve(new()
        {
            ["ForagentSessions:Path"] = _dir,
            ["ForagentSessions:KeysPath"] = Path.Combine(_dir, "keys"),
        }));
    }
}
