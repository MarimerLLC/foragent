# Architecture

The governing design is [`foragent-specification.md`](foragent-specification.md)
(v0.3). This page is the short map.

## Layers

```
MCP callers (RockBot, Claude Code, the MCP aggregator, …)
    │  streamable HTTP /mcp — tools, resources, Tasks, progress
    ▼
┌──────────────────────────┐
│     Foragent.Agent       │  MCP server host: API-key auth, ForagentTools,
│                          │  ForagentResources, Tasks extension, RockBot
│                          │  host (LLM tiers, skills, memory, dreams)
└────────────┬─────────────┘
             │ typed input → CapabilityOutcome<T>, ITaskInteraction
      ┌──────┴────────┐
      ▼               ▼
┌──────────────┐  ┌──────────────────┐
│  Foragent.   │  │  Foragent.       │  ICredentialBroker (resolve by tenant + id),
│  Capabilities│  │  Credentials     │  ICredentialCatalog (a tenant's ids only);
└──────┬───────┘  │  (+ .Kubernetes) │  Secrets broker + session store
                  └──────────────────┘
       │
       ▼
┌──────────────┐
│  Foragent.   │  Playwright wrapper — one shared Chromium, an isolated
│  Browser     │  BrowserContext per tool call, allowlist routing
└──────────────┘
```

- **Foragent.Agent** maps each capability to an MCP tool. It owns the
  transport concerns: authentication (the caller and tenant come from the
  API key), annotations, structured results, progress, task mode and
  cancellation.
- **Foragent.Capabilities** holds the product logic with no transport
  types. Each capability takes a validated input record, reports through
  `ITaskInteraction`, and returns `CapabilityOutcome<T>` — a typed value
  or a caller-facing error.
- **Foragent.Browser** wraps Playwright. Capabilities never touch
  Playwright types directly.
- **Foragent.Credentials** resolves credential ids inside the process,
  scoped to the caller's tenant (spec §7.5), and holds saved browser
  sessions. **Foragent.Credentials.Kubernetes** adds the Kubernetes-Secrets
  broker and session store for deployments (`deploy/k8s/`).
- **Foragent.Credentials** resolves credential ids inside the process.

## Request flow (`browser_task`)

1. The MCP SDK authenticates the request and binds the arguments.
2. `ForagentTools` validates them with `BrowserTaskInput.Create`
   (allowlist, URL, budgets); a bad call returns an `isError` result.
3. `BrowserTaskCapability` resolves any credential id, opens an
   allowlist-scoped context, primes the planner from skills and memory,
   and runs the model ↔ tool loop until `done`, `fail` or the budget.
4. Each planner step reports progress (action and target only).
5. On success it writes a learned skill; the typed result goes back as
   structured content.

## Human in the loop

Steps 11–12 add Foragent-side confirmation before consequential steps
and a takeover view for login, captcha and 2FA walls, both through MCP
elicitation and under a bounded context hold. See spec §3.5 and §5.7.
