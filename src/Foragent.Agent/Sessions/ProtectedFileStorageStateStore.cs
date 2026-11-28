using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Foragent.Credentials;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Foragent.Agent.Sessions;

/// <summary>
/// An <see cref="IStorageStateStore"/> that survives a restart: one file per
/// (tenant, credential id) under <see cref="StorageStateOptions.Path"/>,
/// encrypted and authenticated with ASP.NET Core Data Protection (spec §6.5).
/// </summary>
/// <remarks>
/// <para>
/// The file name is the hex SHA-256 of the tenant and credential id, so
/// neither appears on disk. The content is a protected JSON envelope
/// (<c>tenant</c>, <c>credentialId</c>, <c>savedAt</c>, <c>state</c>); a load
/// checks that the envelope names the same tenant and id, so a file can't be
/// copied onto another tenant's name. Writes go to a temp file and are moved
/// into place, so a crash mid-write never leaves a partial file.
/// </para>
/// <para>
/// The Data Protection key ring sits on the same volume and, on Linux, is not
/// encrypted at rest: the files are only as safe as the volume. Step 13 moves
/// saved sessions to Kubernetes Secrets.
/// </para>
/// </remarks>
public sealed class ProtectedFileStorageStateStore : IStorageStateStore
{
    /// <summary>The Data Protection purpose; bump the version to make old files unreadable.</summary>
    public const string Purpose = "Foragent.storage-state.v1";

    private readonly IDataProtector _protector;
    private readonly string _directory;
    private readonly TimeSpan _maxAge;
    private readonly TimeProvider _time;
    private readonly ILogger<ProtectedFileStorageStateStore> _logger;

    public ProtectedFileStorageStateStore(
        IDataProtectionProvider provider,
        IOptions<StorageStateOptions> options,
        ILogger<ProtectedFileStorageStateStore> logger,
        TimeProvider? time = null)
    {
        var path = options.Value.Path;
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException($"{StorageStateOptions.SectionName}:Path must be set for the file store.");
        _protector = provider.CreateProtector(Purpose);
        _directory = System.IO.Path.GetFullPath(path);
        _maxAge = options.Value.MaxAge;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    public async Task<StoredSession?> LoadAsync(string tenantId, string credentialId, CancellationToken cancellationToken = default)
    {
        var file = FileFor(tenantId, credentialId);
        if (!File.Exists(file))
            return null;

        Envelope? envelope;
        try
        {
            var protectedText = await File.ReadAllTextAsync(file, cancellationToken);
            envelope = JsonSerializer.Deserialize<Envelope>(_protector.Unprotect(protectedText));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or FormatException)
        {
            // A file from another key ring, a corrupt one, or one being
            // replaced: treat it as absent. The id and path are not secret.
            _logger.LogWarning("Saved session for credential {CredentialId} could not be read ({Error}); ignoring it",
                credentialId, ex.GetType().Name);
            return null;
        }

        if (envelope?.State is null
            || !string.Equals(envelope.Tenant, tenantId, StringComparison.Ordinal)
            || !string.Equals(envelope.CredentialId, credentialId, StringComparison.Ordinal))
            return null;

        if (envelope.SavedAt + _maxAge <= _time.GetUtcNow())
        {
            TryDelete(file);
            return null;
        }

        return new StoredSession(envelope.State, envelope.SavedAt);
    }

    public async Task SaveAsync(string tenantId, string credentialId, string storageStateJson, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        ArgumentException.ThrowIfNullOrEmpty(credentialId);
        ArgumentNullException.ThrowIfNull(storageStateJson);

        OwnerOnly.CreateDirectory(_directory);
        var file = FileFor(tenantId, credentialId);
        var payload = _protector.Protect(JsonSerializer.Serialize(new Envelope
        {
            Tenant = tenantId,
            CredentialId = credentialId,
            SavedAt = _time.GetUtcNow(),
            State = storageStateJson,
        }));

        // Temp file in the same directory, then an atomic replace.
        var temp = file + "." + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant() + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, OwnerOnly.NewFile()))
            await using (var writer = new StreamWriter(stream))
                await writer.WriteAsync(payload.AsMemory(), cancellationToken);
            File.Move(temp, file, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    public Task DeleteAsync(string tenantId, string credentialId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TryDelete(FileFor(tenantId, credentialId));
        return Task.CompletedTask;
    }

    /// <summary>
    /// The file for a tenant and credential: SHA-256 over both, with lengths
    /// so different splits of the same characters can't collide.
    /// </summary>
    internal string FileFor(string tenantId, string credentialId)
    {
        var key = $"{tenantId.Length}:{tenantId}|{credentialId.Length}:{credentialId}";
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return System.IO.Path.Combine(_directory, name + ".session");
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class Envelope
    {
        public string? Tenant { get; set; }
        public string? CredentialId { get; set; }
        public DateTimeOffset SavedAt { get; set; }
        public string? State { get; set; }
    }
}

/// <summary>
/// Owner-only permissions on Unix (0700 directories, 0600 files) for saved
/// sessions and their key ring, so another user in the container can't read
/// them. A no-op on Windows, where the directory's ACL applies.
/// </summary>
internal static class OwnerOnly
{
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }
        // Creating with the mode covers a new directory; an existing one we
        // own is narrowed too. One owned by someone else (an older init
        // container's, as root) can't be: leave it rather than fail startup.
        Directory.CreateDirectory(path, DirectoryMode);
        try
        {
            File.SetUnixFileMode(path, DirectoryMode);
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static FileStreamOptions NewFile()
    {
        var options = new FileStreamOptions { Mode = System.IO.FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = FileMode;
        return options;
    }
}
