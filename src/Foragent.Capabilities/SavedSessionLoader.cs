using Foragent.Credentials;
using Microsoft.Extensions.Logging;

namespace Foragent.Capabilities;

/// <summary>Loads a saved session for the form tools, fail-soft.</summary>
internal static class SavedSessionLoader
{
    /// <summary>
    /// The storage state saved for <paramref name="caller"/>'s tenant and
    /// <paramref name="credentialId"/>, or null when there is none or it can't
    /// be read (logged; the tool then runs signed out).
    /// </summary>
    public static async Task<string?> TryLoadAsync(
        IStorageStateStore store, ICallerContext caller, string credentialId, ILogger logger, CancellationToken ct)
    {
        try
        {
            var saved = await store.LoadAsync(caller.TenantId, credentialId, ct);
            if (saved is not null)
                logger.LogInformation("Reusing the saved session for credential {CredentialId}", credentialId);
            return saved?.Json;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not load the saved session for credential {CredentialId}; running signed out",
                credentialId);
            return null;
        }
    }
}
