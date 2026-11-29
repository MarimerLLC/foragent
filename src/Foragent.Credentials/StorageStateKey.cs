using System.Security.Cryptography;
using System.Text;

namespace Foragent.Credentials;

/// <summary>
/// The storage key for a saved session: hex SHA-256 over the tenant and
/// credential id, with lengths so different splits of the same characters
/// can't collide. Used for file names and Secret names, so neither the tenant
/// nor the id appears in them.
/// </summary>
public static class StorageStateKey
{
    public static string For(string tenantId, string credentialId)
    {
        ArgumentNullException.ThrowIfNull(tenantId);
        ArgumentNullException.ThrowIfNull(credentialId);
        var key = $"{tenantId.Length}:{tenantId}|{credentialId.Length}:{credentialId}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
    }
}
