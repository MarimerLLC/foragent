# Credential Broker Pattern

Foragent never exposes credential values in tool arguments, results,
progress, logs or prompts. Callers pass a **credential id** (an opaque
string); Foragent resolves it inside its own process (spec §6).

## How it works

1. The caller reads the `foragent://credentials` resource to see which
   ids exist for it (ids and kinds only).
2. It passes one as the tool's `credentialId` argument.
3. `ICredentialBroker.ResolveAsync` runs inside Foragent, for the caller's
   tenant, and fetches the value from the secret store.
4. The browser session uses the value directly; it is never serialized
   or logged. An unknown id is a plain error naming only the id. In
   `browser_task` the planner types a field with `fill_credential(ref,
   field)` by name and never sees the value (spec §6.6).

## Interfaces

```csharp
public interface ICredentialBroker
{
    Task<CredentialReference> ResolveAsync(
        string tenantId,
        string credentialId,
        CancellationToken cancellationToken = default);
}

public interface ICredentialCatalog
{
    // The tenant's ids and kinds, never values.
    Task<IReadOnlyList<CredentialDescriptor>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default);
}
```

`CredentialReference.Values` is byte-shaped
(`IReadOnlyDictionary<string, ReadOnlyMemory<byte>>`), and its
`ToString()` shows only the id and kind.

## Tenants

A credential belongs to the tenants the operator bound it to (spec §7.5).
The tenant is the API key's `TenantId`, or its `CallerId` when unset; it
comes from authentication, never from a tool argument.

- Only those tenants can resolve the credential or see it in
  `foragent://credentials`. For any other caller its id reads exactly
  like an id that isn't configured, in every tool.
- A credential with no tenants belongs to no one.
- The match is exact: `tenant-a`, `Tenant-A` and `tenant_a` are three
  tenants. `*` is not a wildcard.
- Ids are global: two tenants that each need a Bluesky credential use two
  ids.

## Choosing a broker

`ForagentCredentials:Broker` picks it: `InMemory` (the default) or
`Kubernetes`.

### In-memory broker (dev/test)

Bound to the `Credentials` section:

```
Credentials:{id}:Kind              = username-password
Credentials:{id}:Values:{field}    = value
Credentials:{id}:Tenants           = tenant-a,tenant-b           (or Tenants:0, Tenants:1…)
Credentials:{id}:Hosts             = example.com,*.example.com   (or Hosts:0, Hosts:1…)
```

`Tenants` is required (see above). `Hosts` is where `fill_credential` may
type the credential (never `*`); without it `fill_credential` isn't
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
dotnet user-secrets set "Credentials:bluesky-rocky:Tenants" <your API key's caller id> --project src/Foragent.Agent
dotnet user-secrets set "Credentials:bluesky-rocky:Hosts" "bsky.app,*.bsky.app,bsky.social" --project src/Foragent.Agent
```

Through environment variables (docker-compose), `__` separates segments,
so ids must be single-segment: `Credentials__bluesky-rocky__Kind`.

### Kubernetes broker (deployments)

`Foragent.Credentials.Kubernetes` reads Secrets in
`ForagentCredentials:Kubernetes:Namespace` labelled
`foragent.dev/credential=true`. It needs only `get` and `list` there.

```yaml
apiVersion: v1
kind: Secret
metadata:
  name: bluesky-rocky
  namespace: foragent-credentials
  labels:
    foragent.dev/credential: "true"
  annotations:
    foragent.dev/id: rockbot/social/bluesky-rocky   # optional; defaults to the name
    foragent.dev/kind: username-password            # optional
    foragent.dev/tenants: RockBot                   # required
    foragent.dev/hosts: bsky.app,*.bsky.app         # for fill_credential
type: Opaque
stringData:
  identifier: rocky.bsky.social
  password: <app-password>
```

The `data` keys are the fields, passed through as bytes. The list is
cached for `ForagentCredentials:Kubernetes:RefreshInterval` (30 s), so a
new or rotated Secret is picked up without a restart; if a refresh fails,
the previous list is kept. Two Secrets with the same id: the first by
name wins, and a warning names both. Outside a cluster the broker uses the
default kubeconfig. See `deploy/k8s/` for the namespaces, RBAC and an
example.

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

`ForagentSessions:Store` picks the store:

- **`File`** (the default when `ForagentSessions:Path` is set; appsettings
  sets `data/sessions`): each session is a Data Protection-encrypted file
  named by a hash of tenant and id, with the key ring at
  `ForagentSessions:KeysPath` (default `data/keys`, unencrypted at rest
  on Linux, so protect the volume). To force a fresh login, delete the
  files.
- **`Memory`** (the default without a path): a restart forgets them.
- **`Kubernetes`**: one Secret per tenant and id in
  `ForagentSessions:Kubernetes:Namespace`, named `session-<hash>` and
  labelled `foragent.dev/session=true`. Its annotations name the tenant and
  id, and a load checks them. Give it a namespace of its own (Foragent
  needs write access there) and enable encryption at rest for Secrets. A
  session over about 900 KiB isn't saved. To force a fresh login,
  `kubectl delete secret -n <ns> -l foragent.dev/session=true`.

In every store, entries older than `ForagentSessions:MaxAge` (7 days) are
ignored.
