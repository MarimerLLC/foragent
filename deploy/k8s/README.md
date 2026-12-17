# Kubernetes sample manifests

Sample manifests for running Foragent in its own namespace with credentials
from Kubernetes Secrets (spec §6.3, §7.2). They are plain YAML for
`kubectl apply`; there is no Helm chart (spec §9.2). Adjust them to your
cluster before you use them.

| File | What it is |
|---|---|
| `00-namespaces.yaml` | `foragent` (the pod), `foragent-credentials` (credential Secrets), `foragent-sessions` (saved sessions) |
| `10-rbac.yaml` | Service account; read-only on `foragent-credentials`, read-write on `foragent-sessions`, nothing else |
| `20-pvc.yaml` | Data volume for skills, memory and the tool-call log |
| `30-deployment.yaml` | One replica, `Recreate`, non-root, read-only root filesystem |
| `40-service.yaml` | `http://foragent.foragent.svc.cluster.local:8080/mcp` |
| `50-networkpolicy.yaml` | Default deny; ingress from callers and the takeover proxy; egress to DNS, the API server and the public web only |
| `60-takeover-ingress.yaml` | The takeover view on the tailnet (Tailscale operator) |
| `config.secret.yaml.example` | LLM settings and API keys; copy and fill in |
| `credential.yaml.example` | The credential Secret format; copy and fill in |

## Why three namespaces

Kubernetes RBAC grants access to Secrets per namespace, not per label, and
`list` returns the Secrets' data. So each namespace holds one kind of Secret:

- **`foragent-credentials`**: Foragent can `get` and `list`, never write. A
  compromised or buggy Foragent can't change a credential.
- **`foragent-sessions`**: saved browser sessions (spec §6.5). Foragent
  reads and writes them, and nothing else lives here.
- **`foragent`**: the pod, its config Secret and the data volume. Foragent
  has no API access to it, so it can't rewrite its own API keys.

## Install

1. Edit the placeholders:
   - `30-deployment.yaml`: the image tag, and `Takeover__PublicBaseUrl`
     (your tailnet name).
   - `50-networkpolicy.yaml`: the API server's address
     (`kubectl get endpointslice -n default -l kubernetes.io/service-name=kubernetes`)
     and the namespaces your MCP callers run in.
2. Apply the manifests (the numbered files, in order; the `.example` files
   are skipped):

   ```
   kubectl apply -f deploy/k8s/
   ```

3. Create the config Secret from the example, then restart the pod:

   ```
   cp deploy/k8s/config.secret.yaml.example deploy/k8s/config.secret.yaml   # gitignored
   # fill it in
   kubectl apply -f deploy/k8s/config.secret.yaml
   kubectl rollout restart deployment/foragent -n foragent
   ```

4. Add credentials (below), and register Foragent with its callers.

## Credentials

Credentials are added out of band (spec §6.4), with whatever secrets
workflow you already use. A credential is a Secret in `foragent-credentials`
labelled `foragent.dev/credential=true`:

| Field | Meaning |
|---|---|
| `data` keys | The credential's fields (`identifier`, `password`, …). `fill_credential` types them by name. |
| `foragent.dev/id` | The `credentialId` callers pass. Optional; defaults to the Secret's name. Slashes are allowed. |
| `foragent.dev/kind` | Optional; default `username-password`. |
| `foragent.dev/tenants` | **Required.** The tenants it belongs to (comma-separated). Only callers whose API key maps to one of them can see or use it (spec §7.5). An exact match; `*` is not a wildcard. |
| `foragent.dev/hosts` | Where `fill_credential` may type it (comma-separated, never `*`). Without it, the planner signs in through a takeover instead. |

See `credential.yaml.example`. From the command line:

```
kubectl create secret generic bluesky-rocky -n foragent-credentials \
  --from-literal=identifier=you.bsky.social --from-literal=password=<app-password>
kubectl label secret bluesky-rocky -n foragent-credentials foragent.dev/credential=true
kubectl annotate secret bluesky-rocky -n foragent-credentials \
  foragent.dev/tenants=RockBot foragent.dev/hosts=bsky.app,*.bsky.app,bsky.social
```

Foragent lists the Secrets again every 30 seconds
(`ForagentCredentials:Kubernetes:RefreshInterval`), so a new or rotated
credential needs no restart.

## Saved sessions

After a signed-in task, the browser's cookies and storage are saved as a
Secret in `foragent-sessions`, named `session-<hash>` (the hash of the tenant
and credential id), and reused for 7 days (`ForagentSessions:MaxAge`). They
are as sensitive as the credentials. They are not encrypted beyond what the
cluster does for Secrets, so turn on encryption at rest for Secrets in etcd
if your cluster supports it. To force a fresh login, delete the Secret:

```
kubectl delete secret -n foragent-sessions -l foragent.dev/session=true
```

A session larger than about 900 KiB (the Secret limit is 1 MiB) isn't
saved; the planner signs in again next time.

## Network policy

`50-networkpolicy.yaml` denies all traffic not listed. NetworkPolicy works on
IP addresses and ports, not host names, so it can't limit Foragent to the
sites a task names. It keeps the pod off private networks, cloud metadata
endpoints (169.254.0.0/16) and the tailnet's CGNAT range, and leaves 80/443 to
the public internet open. For per-site egress, use an FQDN-aware CNI policy
(Cilium, Calico Enterprise). Either way, the mandatory `allowedHosts` list on
every task (spec §7.1) is enforced inside Foragent before any request is made.

Kubelet health probes come from the node, which most CNIs allow regardless
of the policy.

## Takeover

A takeover (spec §5.7) sends the human a link to
`{Takeover__PublicBaseUrl}/takeover/{token}`, which their own browser opens.
So that address must be reachable from the human's devices, over HTTPS, with
WebSocket upgrades. `60-takeover-ingress.yaml` exposes only `/takeover` on
the tailnet through the Tailscale operator, with Funnel off. Any other
HTTPS ingress that passes WebSockets works too.

If the ingress never gets an address, check the operator's log. A tailnet
policy that doesn't let the operator own its default tag (`tag:k8s`) fails
with "requested tags [tag:k8s] are invalid or not permitted"; set the
`tailscale.com/tags` annotation to a tag it may use (commented in the file).
The first request after the proxy starts can take half a minute while it
gets its TLS certificate.

## Registering with RockBot

Add the API key from `config.secret.yaml` to the RockBot agent's Secret as
`FORAGENT_API_KEY` (it loads that Secret with `envFrom`, so restart the agent
afterwards), then add this entry to RockBot's `mcp.json` on its data volume
(see RockBot's `docs/foragent-browser.md`):

```json
{
  "mcpServers": {
    "foragent": {
      "type": "http",
      "url": "http://foragent.foragent.svc.cluster.local:8080/mcp",
      "transportMode": "streamable-http",
      "headers": { "X-Api-Key": "${FORAGENT_API_KEY}" },
      "tasks": true,
      "toolTimeoutMs": 120000,
      "elicitation": { "mode": "auto", "url": true }
    }
  }
}
```

`${FORAGENT_API_KEY}` is read from the agent's environment, so the key never
sits in `mcp.json`. `elicitation.url: true` lets Foragent send takeover links;
without it RockBot declines them and a login that needs the user can't finish.
The bridge reloads `mcp.json` on its own and logs `Connected to MCP server
foragent (impl=Foragent v…) with 3 tools`.

RockBot's namespace must be allowed in `50-networkpolicy.yaml` (`rockbot` is
the default).

## Registering with mini-rockbot

mini-rockbot (MarimerLLC/mini-rockbot) calls Foragent from its bridge pod in
the `minirockbot` namespace, which `50-networkpolicy.yaml` allows. Give it a
key of its own in `config.secret.yaml` (`ApiKeys__<key>__CallerId:
MiniRockBot`), restart Foragent, and add the server to the bridge's
`bridge.json`:

```json
"foragent": {
  "Url": "http://foragent.foragent.svc.cluster.local:8080/mcp",
  "Headers": { "X-Api-Key": "<the key>" },
  "Tasks": true,
  "Elicitation": "ask-user",
  "TimeoutSeconds": 900
}
```

`MiniRockBot` is its own tenant: add it to a credential's
`foragent.dev/tenants` (for example `RockBot,MiniRockBot`) to let mini use it.
