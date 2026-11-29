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
   or logged. An unknown id is a plain error naming only the id. In
   `browser_task` the planner types a field with `fill_credential(ref,
   field)` by name and never sees the value (spec §6.6).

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
Credentials:{id}:Hosts             = example.com,*.example.com   (or Hosts:0, Hosts:1…)
Credentials:{id}:Tenants           = tenant-a,tenant-b           (or Tenants:0, Tenants:1…)
```

`Hosts` and `Tenants` are the operator's bindings for `fill_credential`:
the hosts the credential may be typed on (never `*`), and the tenants
(the API key's `TenantId`, or its `CallerId` when unset) allowed to have
it typed. Both are required: without them `fill_credential` isn't
offered, and the planner signs in through a takeover instead. A caller's
`allowedHosts` never stand in for `Hosts`, since the caller would then
choose where the secret goes. A password (any field other than an
identifier such as `identifier`, `username` or `email`) only goes into a
`type=password` input.

Populate it with user-secrets, never `appsettings.json`:

```
dotnet user-secrets set "Credentials:bluesky-rocky:Kind" username-password --project src/Foragent.Agent
dotnet user-secrets set "Credentials:bluesky-rocky:Values:identifier" rocky.bsky.social --project src/Foragent.Agent
dotnet user-secrets set "Credentials:bluesky-rocky:Values:password" <app-password> --project src/Foragent.Agent
```

Through environment variables (docker-compose), `__` separates segments,
so ids must be single-segment: `Credentials__bluesky-rocky__Kind`.

## Saved sessions

After a takeover completes, and when a `browser_task` with a
`credentialId` ends `done`, the browser's cookies and storage are saved
for the caller's tenant and that id (spec §6.5). The next call with the
same id, from any of the three tools, starts signed in. They live in
`IStorageStateStore`, separate from the read-only broker:

```csharp
public interface IStorageStateStore
{
    Task<StoredSession?> LoadAsync(string tenantId, string credentialId, CancellationToken ct = default);
    Task SaveAsync(string tenantId, string credentialId, string storageStateJson, CancellationToken ct = default);
    Task DeleteAsync(string tenantId, string credentialId, CancellationToken ct = default);
}
```

Without `ForagentSessions:Path` they are kept in memory. With it
(appsettings default `data/sessions`), each is a Data Protection-encrypted
file named by a hash of tenant and id, with the key ring at
`ForagentSessions:KeysPath` (default `data/keys`, unencrypted at rest on
Linux, so protect the volume). Entries older than
`ForagentSessions:MaxAge` (7 days) are ignored. To force a fresh login,
delete the `data/sessions` files (or the volume).

## Planned

- Kubernetes-secrets broker for production (spec §6.3, step 13), and a
  Secret-backed saved-session store.
- Per-tenant credential namespaces (spec §7.5, MarimerLLC/foragent#20).
