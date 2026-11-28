# Credential Broker Pattern

Foragent never exposes credential values in tool arguments, results,
progress, logs or prompts. Callers pass a **credential id** (an opaque
string); Foragent resolves it inside its own process (spec §6).

## How it works

1. The caller reads the `foragent://credentials` resource to see which
   ids exist (ids and kinds only).
2. It passes one as the tool's `credentialId` argument.
3. `ICredentialBroker.ResolveAsync` runs inside Foragent and fetches the
   value from the secret store.
4. The browser session uses the value directly; it is never serialized
   or logged. An unknown id is a plain error naming only the id.

## Interfaces

```csharp
public interface ICredentialBroker
{
    Task<CredentialReference> ResolveAsync(
        string credentialId,
        CancellationToken cancellationToken = default);
}

public interface ICredentialCatalog
{
    // Ids and kinds, never values.
    Task<IReadOnlyList<CredentialDescriptor>> ListAsync(
        CancellationToken cancellationToken = default);
}
```

`CredentialReference.Values` is byte-shaped
(`IReadOnlyDictionary<string, ReadOnlyMemory<byte>>`), and its
`ToString()` shows only the id and kind.

## Built-in broker (dev/test)

`AddForagentCredentials(configuration)` registers the in-memory broker
(both interfaces) bound to the `Credentials` section:

```
Credentials:{id}:Kind              = username-password
Credentials:{id}:Values:{field}    = value
```

Populate it with user-secrets, never `appsettings.json`:

```
dotnet user-secrets set "Credentials:bluesky-rocky:Kind" username-password --project src/Foragent.Agent
dotnet user-secrets set "Credentials:bluesky-rocky:Values:identifier" rocky.bsky.social --project src/Foragent.Agent
dotnet user-secrets set "Credentials:bluesky-rocky:Values:password" <app-password> --project src/Foragent.Agent
```

Through environment variables (docker-compose), `__` separates segments,
so ids must be single-segment: `Credentials__bluesky-rocky__Kind`.

## Planned

- Kubernetes-secrets broker for production (spec §6.3, step 13).
- `storageState` persisted as a credential-class secret after a login or
  takeover (spec §6.5, step 12).
- Per-tenant credential namespaces (spec §7.5).
