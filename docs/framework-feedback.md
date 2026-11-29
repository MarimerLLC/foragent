# Framework feedback

Observations collected while building Foragent on the RockBot framework. The Foragent project
specification (§9.1) calls this out as a deliverable: "Each milestone produces framework
feedback. Capture it."

## Step 1 — Empty agent on RockBot framework

### Resolved

- **Gateway was not on NuGet.** `RockBot.A2A.Gateway` was marked `IsPackable=false` and its
  load-bearing types were `internal`, which meant a new agent had no supported path to an
  in-process HTTP A2A surface without running the Gateway as a separate container. Filed as
  [rockbot#279](https://github.com/MarimerLLC/rockbot/issues/279). **Resolved** in RockBot 0.8.4
  via commit `476f0bb` — Gateway is now a packable library exposing
  `AddA2AHttpGateway`, `AddA2AApiKeyAuthentication`, and `MapA2AHttpGateway` extension methods,
  with a thin `RockBot.A2A.Gateway.Host` executable for container-only deployments. Foragent
  consumes the NuGet directly.

### Open

- **`IChatClient` is mandatory even for non-LLM agents.** `AddRockBotChatClient` must be called
  or the host fails to resolve services. Foragent v1 does zero LLM work; it ships an
  `EchoChatClient` stub solely to satisfy the registration contract. The framework should let an
  agent opt out of the chat-client dependency (e.g. an `AddRockBotHost(..., skipChat: true)` or
  a null-object registration the framework installs when no real client is provided).
- **One `IAgentTaskHandler` per agent forces skill dispatch into user code.** Foragent has one
  capability today (`fetch-page-title`), but the design calls for five in v1. The handler now
  does `switch (request.Skill)` to route, which duplicates what `AgentSkill` registration
  already expresses. A framework-level "register a handler per skill" API would remove that
  duplication (and make per-skill DI scoping / cancellation / metrics cleaner).
- **`AgentCard` and `AgentSkill` are declared twice.** Once in `AddA2A(opts => opts.Card = …)`
  for bus-side discovery, and again in `Gateway:Skills` in `appsettings.json` for the HTTP
  agent-card endpoint. They must stay in sync by hand. The two surfaces should share one
  source of truth — either the gateway reads the `A2AOptions.Card` out of DI, or both paths
  bind from the same config section.
- **`agentcard.json` discovery wiring lives in Gateway, not `AddA2A`.** A pure bus-worker agent
  (no HTTP surface) can't advertise itself to an HTTP-native A2A client. Today the only way
  to get the `/.well-known/agent-card.json` endpoint is to also wire the gateway. This is fine
  for Foragent (which wants HTTP anyway), but worth flagging — separating "advertise a card"
  from "host a JSON-RPC bridge" would help bus-only deployments.

## Step 2 — Playwright integration

- **`PlaywrightBrowserHost` as `IHostedService` composes cleanly with `AddRockBotHost`.** No
  lifecycle conflict; `StartAsync` runs alongside RockBot's hosted services and `StopAsync`
  disposes Chromium before the message bus is closed. Nothing to change.
- **Playwright's runtime base image choice is worth calling out.** The spec (§3.4) directs
  agents to use `mcr.microsoft.com/playwright/dotnet`. We pinned `v1.50.0-noble` to match the
  `Microsoft.Playwright` NuGet version. Keeping those two version numbers in sync is manual
  today — would be a nice framework-level helper (e.g. a `RockBot.Browser` package that brings
  both the NuGet and a dockerfile snippet / base-image recommendation). Not blocking for v1.
- **Still no resolution on the single-handler-per-agent shape** (flagged in step 1). Growing
  beyond step 2 will make this more painful; the `switch (request.Skill)` in
  `ForagentTaskHandler` is already starting to accumulate per-skill setup.

## Step 4 — Credentials + first credentialed capability (post-to-site / Bluesky)

### Framework observations

- **`ICredentialBroker` is Foragent-local, not framework.** We deliberately did
  not propose this for RockBot yet — spec §6.2 treats the broker as a Foragent
  concept, and no second consumer exists. If future agents (RockBot or
  third-party) grow similar needs, consider lifting a broker abstraction
  upstream with the same value-dictionary shape (see below).
- **`ISitePoster` dispatch is a repeat of the step-3 pattern.** We added a
  small in-capability dispatcher (`PostToSiteCapability` → keyed
  `IReadOnlyDictionary<string, ISitePoster>`) to route a single A2A skill to
  a family of site-specific implementations. Together with the step-3
  `ICapability` dispatcher, this is now the second hand-rolled skill-to-impl
  dispatch inside Foragent. A framework helper (e.g. `AddRockBotCapability<T>`,
  `AddRockBotCapabilityVariant<T>`) would fold both patterns down.
- **No framework hook for per-tenant broker scoping.** Spec §7.5 calls for
  tenant identity from A2A caller, not request payload. The RockBot framework
  exposes the caller identity on `AgentTaskContext.MessageContext.Agent`, but
  there's no established pattern for a broker to receive it. Today Foragent's
  broker ignores tenancy; see "Deferred" below.
- **Playwright string-selector dialect is regex-free.** The first cut of
  `BlueskySitePoster` used `role=button[name=/sign in/i]`-style selectors;
  Playwright's string parser does not accept regex. `getByRole(…, new() { NameRegex = … })`
  works on `IPage` but not in `WaitForSelectorAsync` string form. Switched to
  exact attribute matches. Worth a note in a future `RockBot.Browser` helper if
  one materialises, so consumers don't repeat the mistake.
- **`contenteditable` + Playwright `FillAsync` works for text but not rich
  content.** Bluesky's real composer uses a ProseMirror editor that rejects
  naive `FillAsync`. Our selector targets the contenteditable host, which the
  test fake also uses. Real-world posting may require typing or scripting the
  editor — when we exercise against real bsky.app we'll learn whether this
  path holds. Flagged here so the next session doesn't chase it as a new bug.

### Credential abstraction — backend generality check

Before finalizing step 4 we sanity-checked whether
`ICredentialBroker.ResolveAsync(id) → CredentialReference(Id, Kind, Values)`
is general enough to back alternative secret stores beyond in-memory and
k8s. The shape bends:

- **k8s Secrets** — Secret name → `Id`. `data` map (base64-decoded) → `Values`. Clean fit.
- **Azure Key Vault** — One vault secret per credential holding a JSON blob, deserialized into `Values`. Or naming convention (`bluesky-rocky-identifier`, `bluesky-rocky-password`); broker collates. Both work.
- **AWS Secrets Manager** — Native JSON `SecretString` maps directly to `Values`.
- **HashiCorp Vault (KV v2)** — `secret/data/<id>` → string map → `Values`. Direct fit.
- **File-based dev broker** — Gitignored JSON file, one-to-one with `Values`.

`Values` was switched from `IReadOnlyDictionary<string, string>` to
`IReadOnlyDictionary<string, ReadOnlyMemory<byte>>` pre-emptively. Most real
backends (k8s Secrets, cert stores, storage-state blobs) are byte-native;
text is the common case but not the *only* case. `CredentialReference.FromText`
+ `RequireText` cover the UTF-8 path at the edges without forcing every
broker / consumer to care.

### Known gaps in the credential interface (not yet fixed)

These are not blocking step 4 but will force changes as the spec is filled
in. Captured here so they aren't rediscovered:

1. **No catalog / list.** Spec §6.4 calls for advertising which credential
   ids exist (without values) so a caller can say "I'd need a Bluesky
   credential, none is configured." Today's interface is `Resolve` only.
   Every non-toy backend supports listing. Will need
   `IAsyncEnumerable<string> ListAsync(CancellationToken)` or equivalent.
2. **No write path for storage state (§6.5).** Storage-state-as-credential
   requires the broker to *persist* post-login session bytes. Will need a
   `Task WriteAsync(CredentialReference)` — and some backends are read-only
   (Key Vault read role), so the interface should signal write capability
   (either a feature flag or a separate `IWritableCredentialBroker`).
   **Solved in step 12, differently:** saved sessions went into a
   separate writable store, `IStorageStateStore` (keyed by tenant and
   credential id), and the broker stays read-only. A read-only secret
   backend therefore needs no write-capability flag, and session storage
   can live somewhere else (a file, a Secret) than the passwords.
3. **Tenancy isn't on the interface.** `ResolveAsync(string id)` has no
   tenant parameter. Production backends need to scope lookups to the A2A
   caller's tenant id. Either `ResolveAsync(TenantId, string id)` or
   per-tenant broker scoping. Blocked on the spec-level tenant-identity
   decision (spec §12 open question 5).
   **Solved in step 13:** `ResolveAsync(tenantId, credentialId)` and
   `ListAsync(tenantId)`. The tenant comes from the authenticated MCP
   caller, and a credential belongs to the tenants its operator binding
   lists (MarimerLLC/foragent#20).

### Deferred (tracked so we don't lose them)

All of these are on the step-4 line in spec §9.1 but intentionally punted to
later iterations to keep the PR reviewable. Each is wired into the current
design in a way that allows adding it without breaking changes:

- **Storage state as a credential (spec §6.5).** `BlueskySitePoster` re-auths
  every post. The fix is to call `IBrowserContext.StorageStateAsync()` after
  successful login, persist it back through the broker under a new `Kind`
  (`storage-state`), and re-apply via `Browser.NewContextAsync(new { StorageState = … })`
  on subsequent runs. Requires either an `IBrowserSessionFactory.CreateSessionAsync(storageState)`
  overload or a session-level "import" method. Keeping the broker
  value-shape as `IReadOnlyDictionary<string,string>` means storage state
  (a JSON blob) just becomes `Values["json"]`. *(Done in step 12, but in a
  separate `IStorageStateStore`, not the broker; see "Step 12" below.)*
- **2FA via A2A `input-required` (spec §6.6).** RockBot's framework exposes
  the `input-required` state on `AgentTaskContext`, but we haven't wired
  BlueskySitePoster to detect a 2FA prompt and suspend. App passwords bypass
  2FA for now, which is why spec §6.6 recommends them — but the input-required
  path is what unlocks non-app-password sites.
- **Kubernetes secrets broker (spec §6.3).** Only `InMemoryCredentialBroker`
  is implemented; prod deploy will need a `KubernetesCredentialBroker` reading
  from a scoped service account. No deployment target exists yet (spec §9.2).
- **Per-tenant credential namespaces (spec §7.5).** `ICredentialBroker.ResolveAsync`
  takes only the credential id. A production broker should also take a tenant
  id derived from `AgentTaskContext.MessageContext.Agent`, and scope its
  lookup. Foragent is currently single-tenant by omission.
- **Audit logging (spec §7.4).** We log capability invocation + credential id
  via `ILogger`, but there's no dedicated audit sink separate from diagnostic
  logging. Spec §7.4 calls for a per-tenant audit log with structured fields;
  current logs are prose.
- **Domain allowlists (spec §7.1).** `post-to-site` hard-codes the Bluesky
  login URL; no request-level or tenant-level allowlist. When we add a second
  poster, promote the URL to config and add an allowlist check around
  `IBrowserSession.OpenPageAsync`.

## Step 5 — RockBot as Foragent's first real user

Validation loop per spec §9.1 step 5. The goal is not new capabilities — it's
to watch the end-to-end A2A path (RockBot → Foragent → response) actually
run, with RockBot the agent standing in for a real caller.

### What was exercised

Ran `docker compose up --build` against pinned `rockylhotka/rockbot-agent:0.8.5`
(latest framework release shipping the metadata pass-through and gateway
packaging fixes from steps 1/3). Directly curled Foragent through the HTTP
A2A gateway for all three skills:

- `fetch-page-title` against `https://example.com` → `"Example Domain"`.
- `extract-structured-data` with JSON body → LLM returned `{"heading":"Example Domain"}`.
- `post-to-site` with unknown site → safe dispatcher error listing known sites.
- `post-to-site` with `bluesky-rocky` id not present in the broker → clean
  `"Credential 'bluesky-rocky' is not configured."` No credential id in the
  response (only the requested id, which the caller already knows), no
  exception surface, no leaked site internals. Warning log in Foragent
  carries the id for operator debugging.

Bluesky posting against the real site is intentionally deferred — this
milestone was scoped to "poster dispatches" (capability → broker lookup →
ISitePoster dispatch). The real-post path will be exercised once the user
populates `FORAGENT_BLUESKY_IDENTIFIER` / `FORAGENT_BLUESKY_APP_PASSWORD`
in `.env`.

### Framework observations

- **RockBot's peer registry shadows the peer's agent-card instead of
  discovering from it.** Filed as
  [rockbot#287](https://github.com/MarimerLLC/rockbot/issues/287). The
  A2A v1 spec defines `/.well-known/agent-card.json` as the authoritative
  skill list, but RockBot's `well-known-agents.json` carries a *full*
  duplicate copy of each peer's skills (id, name, description). This is
  a framework-side flaw, not a Foragent one — Foragent already collapses
  its own internal duplication to a single `ForagentCapabilities.Skills`
  source. Consequence: adding a capability to Foragent requires editing
  the peer's seed file, not just Foragent's code. The registry should
  carry only the peer coordinates (`url`, auth config) and let the A2A
  client fetch + cache the card at first contact.
- **`agent-trust.json` reseed is an all-or-nothing hammer.** The init
  script uses `[ ! -s /data/agent/agent-trust.json ]` to guard against
  overwriting user-curated trust. Reasonable default, but it means
  adding a new Foragent skill requires wiping the `rockbot-data` volume
  — which also wipes memory, conversations, and feedback. Distinct from
  #287: `approvedSkills` is legitimately RockBot-owned local policy and
  shouldn't be auto-discovered, but the reconciliation flow (peer adds
  a skill → operator decides whether to approve) should not require a
  destructive volume wipe.
- **Caller identity flows cleanly on the bus side.** The
  `ApiKeys__rockbot-calls-foragent__AgentId: RockBot` env-var maps the
  HTTP API key to a caller id, and `AgentTaskContext.MessageContext.Agent`
  carries `"RockBot"` through to the capability. When per-tenant credential
  scoping lands (spec §7.5), this is where tenant resolution belongs —
  no changes needed to the A2A wire format.
- **RockBot 0.8.5 started clean on first boot of the step-4 harness** —
  previous milestones had a `mcp.json` deserialization warning on cold
  start that self-resolves; still present but not blocking. Worth
  mentioning so the next session doesn't chase it.

### Not yet exercised in this step

- **RockBot LLM-driven invocation of Foragent via the blazor UI.** The
  direct-curl path validates the A2A server surface end-to-end, but the
  "RockBot reasons its way to `invoke_agent` based on user chat" path was
  not driven in this session. The harness is running (blazor on :8080)
  for ad-hoc validation outside the milestone PR.

## Step 3 — Second capability (extract-structured-data)

- **A2A metadata pass-through.** Filed as [rockbot#281](https://github.com/MarimerLLC/rockbot/issues/281),
  **resolved** in RockBot 0.8.5 (commit `08e86b9`). `AgentMessage.Metadata` and
  `AgentTaskRequest.Metadata` are now `IReadOnlyDictionary<string, string>?`, and the bridge
  maps request- and message-level metadata in both directions (plus non-text parts).
  Foragent's `CapabilityInput.Parse` now reads metadata first and falls back to the JSON /
  bare-URL / embedded-URL paths for back-compat with older callers.
- **Single-handler-per-agent resolved in-repo, not upstream.** We introduced `ICapability`
  inside Foragent and rewrote `ForagentTaskHandler` as a pure dispatcher that resolves
  `IEnumerable<ICapability>` from DI and routes on `SkillId`. It works but it's *Foragent's*
  dispatcher — every RockBot-based agent will reinvent this. Candidate for a
  `RockBot.A2A.Capability` (or similar) helper in the framework: a base class / extension
  method that registers per-skill handlers and auto-wires dispatch. Would also kill the
  duplicate agent-card bookkeeping (we now build `opts.Card.Skills` and `opts.Skills`
  from one static list).
- **`AgentCard` lives in two places on the wire.** `A2AOptions.Card.Skills` (bus-side
  discovery) and `GatewayOptions.Skills` (HTTP agent-card endpoint) are independent. Our
  Program.cs populates both from a single `ForagentCapabilities.Skills` array — a workaround,
  not a fix. The framework should treat one as authoritative and derive the other.

## Step 6 — baseline `browser-task` generalist

### Framework observations

- **`AddRockBotTieredChatClients` obviates `AddRockBotChatClient` but this
  is undocumented.** Calling `AddRockBotTieredChatClients(low, balanced,
  high)` registers an `IChatClient` singleton whose factory already wraps
  the inner client with `RockBotFunctionInvokingChatClient`, plus a
  `TieredChatClientRegistry` singleton. Callers who previously used
  `AddRockBotChatClient(client)` don't need to call both — but that's
  not spelled out anywhere. If both are called, the second registration
  silently wins (standard MEDI behavior), which can swap the wrapped
  client for an unwrapped one depending on order. Docs gap; candidate
  framework fix is either a guard throw or collapsing both methods into
  one overload shape.

- **No per-request iteration cap surface on the function-invoking chat
  client.** `FunctionInvokingChatClient.MaximumIterationsPerRequest` is
  an *instance* property, and the wrapped client is built inside
  `AddRockBotTieredChatClients` — the caller has no hook to set it per
  `GetResponseAsync` invocation. `ChatOptions.AdditionalProperties`
  lookup keys are not honored. `ModelBehavior.MaxToolIterationsOverride`
  exists on the RockBot side but routes through YAML behavior config,
  not per-call. Foragent enforces its step budget tool-side (each tool
  checks `BrowserTaskState.BudgetExhausted`); wall-clock cancellation
  is the real safety net. Framework candidate: either honor a standard
  `ChatOptions.AdditionalProperties["MaximumIterationsPerRequest"]`
  convention or expose the FICC instance via DI so consumers can
  configure it.

- **`Microsoft.Playwright` 1.50 (pinned since step 2) does not expose
  the Ai aria-snapshot mode.** Step 6 requires ref-annotated snapshots
  (`[ref=eN]` + `aria-ref=eN` locator resolution). That gating moved
  from a boolean `Ref` option to `Mode = AriaSnapshotMode.Ai` sometime
  between 1.52 and the current 1.59 C# bindings. Foragent bumped the
  pin to 1.59.0; container base image
  (`mcr.microsoft.com/playwright/dotnet:v1.50.0-noble`) will need the
  matching bump in the first release that ships browser-task. Not a
  framework-issue per se, but relevant to RockBot's "v1 Foragent" story
  and to anyone using the framework + Playwright together.

- **Aria-ref lifetime is a contract the planner must respect.** Refs are
  valid only within the snapshot they came from. The tool surface
  documents this in the `snapshot` description; if the framework ever
  ships a "browser task runner" helper of its own (candidate
  `RockBot.Browser.Planner`?), it should bake the "re-snapshot after
  mutation" rule into a first-class contract rather than leaving it to
  prompt text.

- **`AIFunctionFactory.Create(Delegate, name:, description:, …)`
  descriptions only surface the method-level `[Description]`.** Parameter
  descriptions must be on parameters via `[Description]` — easy to miss
  without the reminder. Worked as expected; noting for anyone building
  similar tool surfaces.

- **RockBot's `RockBotFunctionInvokingChatClient` auto-invokes tools end
  to end in a single `GetResponseAsync` call.** This is exactly what the
  planner wants; no custom loop needed. One quirk: the FICC keeps
  iterating as long as the model emits tool calls, with no public
  step cap (see above). Combined with aria-ref lifetimes, a model that
  thrashes on stale refs can burn budget fast. Step 7's learning
  substrate is the intended mitigation.

### Unaided floor measurement (2026-04-22)

First end-to-end benchmark against the operator's Azure AI Foundry
Balanced model (no learned skills, no priming — the "unaided" floor the
spec §9.1 step 6 calls for):

| Scenario | Result | Wall-clock |
|---|---|---|
| Click-through (home → link → read destination value) | ✅ done | 5 s |
| Form submit (fill name + textarea → submit → read confirmation) | ✅ done | 8 s |
| Multi-page nav (index → intro → chapter-2 → read bolded answer) | ✅ done | 7 s |

3 / 3 passed on first attempt. Establishes the baseline Foragent must
not regress against once step 7 adds priming. Re-run this set whenever
the planner prompt, tool surface, or model pin changes.

### Not yet exercised

- **`TieredChatClientRegistry.GetClient(ModelTier.Low/High)` is wired
  but no capability resolves it yet.** All three tiers currently alias
  to the same model. Tier-aware capability code lands as models diverge.

## Step 7 — skills + memory priming

### Framework observations

- **`Skill` record has no tags, metadata, or importance field.** The
  0.8.5 shape is `(Name, Summary, Content, CreatedAt, UpdatedAt?,
  LastUsedAt?, SeeAlso)`. The "agent-learned vs human-authored"
  distinction Foragent needs (and spec §5.6 calls out) has no first-class
  slot — today it's encoded in the name prefix (`sites/{host}/learned/…`
  vs `sites/{host}/…`). `ILongTermMemory`'s `MemoryEntry` by contrast
  carries `Category`, `Tags`, `Metadata`, and `ImportanceScore`. Skills
  would benefit from at least `Metadata` parity: agent-learned skills
  want a `confidence` score, a `last-verified` timestamp, and a
  `source` tag so the planner can weight them below operator primers.
  Framework candidate: add `IReadOnlyDictionary<string, string>?
  Metadata` on `Skill` without changing the file-backed format's
  tolerance of older shapes.

- **`ISkillStore.SearchAsync` takes an explicit `float[]?
  queryEmbedding`.** Callers compute the embedding (via
  `IEmbeddingGenerator<string, Embedding<float>>` from DI). This is
  the right shape — it lets consumers cache embeddings across stores
  and pick when to spend the embedding call — but it means the store
  can't do any "cheap query → skip embedding" optimisation on its own.
  Fine for Foragent's usage; worth noting for anyone expecting the
  RockBot agent's auto-recall pattern (where the framework does the
  embedding behind the scenes) to carry over.

- **No tests-side mock / in-memory `ISkillStore`.** Foragent's tests
  ship a 12-line `FakeSkillStore` that implements the interface by
  hand. Framework candidate: a `RockBot.Host.Testing` package with
  in-memory implementations of the persistence stores would let
  downstream agents write tests without re-implementing the bag of
  interfaces. Low-priority but trivial to produce.

- **Extension methods hang off `AgentHostBuilder`, not
  `IServiceCollection`.** `WithSkills` / `WithLongTermMemory` must be
  called inside the `AddRockBotHost(agent => …)` callback; calling
  them outside on `builder.Services` isn't possible. This is fine — it
  enforces the "owned by the agent host" model — but the naming
  convention (`With…` on a builder vs `Add…` on services) took a moment
  to discover. No ask; noting for consistency.

- **Embedding generator integration is implicit.** Register an
  `IEmbeddingGenerator<string, Embedding<float>>` in DI; `FileSkillStore`
  and `FileMemoryStore` presumably pick it up for vector persistence on
  `SaveAsync`. There's no explicit handshake in the extension method
  signatures (`WithSkills(opts)` doesn't take an
  `IEmbeddingGenerator` or a `UseEmbeddings(bool)`). Works, but an
  explicit `opts.UseEmbeddings = true/auto/off` would make the behavior
  discoverable from `SkillOptions` alone.

### Config and operator-facing shape

- **Split embedding config from chat config.** Foragent ships two
  separate config sections — `ForagentLlm` and `ForagentEmbeddings` —
  because in practice embedding deployments live on different Azure AI
  Foundry subscriptions than the chat deployment. If RockBot's own
  `EmbeddingOptions` (under `Embedding:*`) later wants to grow this
  flexibility, the Foragent layout is a reasonable reference shape.

### Unaided floor regression check (2026-04-22)

Re-ran the step-6 benchmark with priming wired in but stores empty
(NoopSkillStore / NoopLongTermMemory in the integration harness). All 3
scenarios still pass on first attempt — the priming wiring itself adds
no overhead when the stores return nothing, confirming the fail-soft
contract. A separate benchmark with a populated store is step-8-or-later
work (need a curated skill set worth priming against).

## Step 7.5 — dream loop

### Framework observations

- **Dream directives don't ship with the framework.** `DreamOptions`
  defaults to bare filenames (`dream.md`, `skill-optimize.md`,
  `sequence-skill.md`, etc.) that `DreamService` reads at runtime. The
  `RockBot.Host`/`RockBot.Host.Abstractions` assemblies carry **zero
  embedded resources** — no `.md` defaults, no stub directives. The
  RockBot agent ships its directive set inside its docker image
  (`/app/agent/*.md`), and `docker-compose.yml`'s `rockbot-init` step
  copies them to `/data/agent/`. This is intentional (per operator
  guidance: the framework can't know what any given consumer needs),
  but it means every new framework consumer carries a ~300-line
  directive-authoring cost as a prerequisite to turning on dreams.
  Candidate framework offering (not an ask, since the intentionality
  is real): optional companion packages like
  `RockBot.Host.Directives.Personality` and
  `RockBot.Host.Directives.Task` that ship starter directive sets,
  selectable by `WithDreaming(opts => opts.UsePersonalityDefaults())`
  or similar. Reduces onboarding cost without compromising the
  no-hardcoded-content principle.

- **Directive paths resolve via `AgentProfileOptions.BasePath`.** IL
  inspection of `DreamService`'s `ResolvePath` helper confirms: for
  each directive (e.g. `opts.SkillOptimizeDirectivePath =
  "skill-optimize.md"`), the final path is:
  `Path.Combine(basePath, directive)` where `basePath` comes from
  `IOptions<AgentProfileOptions>.Value.BasePath`. If `basePath` is
  relative, it combines against `AppContext.BaseDirectory` (binary
  output dir). Foragent configures `AgentProfileOptions.BasePath =
  "directives"` and ships markdown files alongside the binary via
  `CopyToOutputDirectory=PreserveNewest` — no `WithProfile()` call
  needed. Worth documenting in RockBot's dream-loop guide: consumers
  that don't load a personality profile still need to Configure the
  options type because that's the single source of truth for directive
  base paths.

- **`DreamService`'s constructor pulls 17 dependencies.** Everything
  the dream subtypes might need (`IConversationLog`, `IDlqSampler`,
  `IWispExecutionLog`, `IKnowledgeGraph`, `TierRoutingLogger`, …) is a
  hard ctor parameter, so the framework registers stub / no-op
  implementations for the ones a given agent doesn't use. Works, but
  consumers who turn off a subtype shouldn't need its stores in DI at
  all. Candidate framework refactor: make the subtype dependencies
  optional (`IEnumerable<IDreamSubtype>` or similar) so
  `DreamService.StartAsync` enumerates whatever's registered and skips
  what isn't. Lower priority than the directives ask.

- **`ProtectedSkillPrefixes` literal-only.** The list is
  `List<string>` and (from the IL) matched via `StartsWith` — no
  wildcard expansion. Foragent ships it empty; operators can add
  specific literals if they need to freeze a skill. Noting because
  wildcard-style patterns (`sites/*/login`) would be a natural
  extension and aren't there today.

### Manual verification plan

Automated tests for the dream loop would require faking the scheduler
and running an end-to-end pass — out of scope. Verified manually via
docker-compose:

- Container starts with `ForagentDreams__Enabled=true` → startup log
  shows `ForagentDreams enabled; daily dream pass on schedule '0 3 * *
  *'`.
- Container starts with dreams disabled → log shows the opposite and
  `DreamService` is not registered.
- Directive files present at `/app/directives/*.md` inside the
  container (verified via `docker compose exec foragent ls
  /app/directives/`).

First live dream pass against a non-empty skill store will be observed
after enough `browser-task` runs accumulate — probably step 8 or when
the operator turns the harness on for a sustained session.

## Step 8 — `learn-form-schema` + `execute-form-batch`

### Framework observations

- **Multi-file skill API (RockBot 0.9) closes spec open-question #6
  cleanly.** Step 8 needed typed JSON schemas alongside the existing
  markdown-shaped skills; we'd sketched three options (fenced JSON in
  the skill body, a parallel Foragent-local typed store, or an upstream
  framework extension). The upstream extension had already landed in
  `rockbot` main — `Skill.Manifest: IReadOnlyList<SkillResource>?` plus
  `ISkillStore.SaveAsync(skill, resources)` and
  `GetResourceAsync(skillName, filename)`. `SkillResourceType.JsonSchema`
  is literally the enum value this use case needed. Foragent consumed it
  directly: `LearnFormSchemaCapability` writes the skill bundle,
  `ExecuteFormBatchCapability` reads `schema.json` back, no parallel
  store. The "framework is the substrate" discipline from spec §8
  actually paid off here — we'd have thrown away a Foragent-local store
  one step later when the framework landed this.

- **`SaveAsync(skill)` preserving the manifest is the important bit.**
  Per commit 2db3775 fix #1, a plain
  `ISkillStore.SaveAsync(skill)` call preserves the existing
  `Manifest` when the incoming skill doesn't carry one. That means the
  daily dream loop's `skill-optimize` subtype (which rewrites
  markdown content) can't accidentally orphan resource files, and
  Foragent's `learn-form-schema` can update a skill's prose primer
  without re-writing the schema resource. Without this property, the
  dream loop would silently delete Foragent's typed schemas over time.
  Worth documenting prominently in RockBot's multi-file-skill guide —
  future framework consumers will trip on "my resources disappeared"
  otherwise.

- **`AgentTaskContext.PublishStatus` works unchanged for per-row
  streaming.** Step 8's `execute-form-batch` publishes
  `AgentTaskStatusUpdate { State = Working, Message = …per-row text… }`
  between row submissions. The surface from 0.8.x is still right for
  this, and matches how `RockBot.ResearchAgent` uses it for its
  iterative research loop. Nothing to change; noting so the next
  step-N capability that wants streaming knows the shape is stable.

- **Credential broker still doesn't know about storage-state or
  per-tenant scoping.** `learn-form-schema` and `execute-form-batch`
  both accept `credentialId` but only resolve-and-discard it for
  audit / fail-fast; the actual authenticated-form flow (storage-state
  reuse from a prior `browser-task` login) is still the step-4 deferred
  item. Not new — noting because step 8's capabilities would naturally
  use this if it existed. When storage-state lands, both form
  capabilities grow `storageStateCredentialId` support in one pass.

- **Foragent-local `FakeSkillStore` still a 40-line hand-rolled
  double.** Step 8 adds more surface area (`SaveAsync(skill, resources)`
  + `GetResourceAsync`) and the fake needs to match `FileSkillStore`'s
  manifest-preservation behavior to be a faithful substitute. Still
  noting from step 7: a `RockBot.Host.Testing` package with in-memory
  implementations would let Foragent delete both `FakeSkillStore` in
  `Foragent.Agent.Tests` and `InMemorySkillStore` in
  `Foragent.Browser.Tests`, and would surface any future-proof gaps
  in the fakes once a framework change lands.

### Spec resolutions

- **Open-question #6 (structured artifacts in `ISkillStore`):
  resolved upstream.** No Foragent-local typed store. `schema.json`
  resources under `SkillResourceType.JsonSchema`, consumed via
  `GetResourceAsync`. Step 8 ships the reference pattern.
- **Open-question #8 (batch retry/failure semantics): resolved as
  abort-on-first default, caller-opt-in continue.** Rationale: forms
  mutate, so a row failure is likely a schema or session issue where
  continuing would generate more bad submissions, not recover. Per-row
  status stays in the final result regardless. Deciding abort-by-default
  aligns with how human operators would handle a failed row during a
  paper-form batch.

### Verification

- Unit tests in `Foragent.Agent.Tests/Forms/` — 14 tests covering input
  validation, schema round-trip through `SkillResource`, abort-on-first
  vs continue semantics, `successIndicator` path, and required-field
  validation. Run time ~3s.
- Integration test `Foragent.Browser.Tests/FormCapabilitiesIntegrationTests`
  — spins up Kestrel with a real HTML form, drives
  `learn-form-schema` + `execute-form-batch` end-to-end against real
  Chromium, verifies two rows actually land in the server's POST
  handler. Not LLM-gated — the enricher short-circuits on forms
  without select/radio, so this runs in CI without
  `FORAGENT_LLM_*`.
- Existing step-6 benchmark still 3/3 — framework bump didn't regress
  anything else.

## Step 9 — Deprecate subsumed specialists

Step 9 is a decision milestone, not a feature ship, so the framework
observations are few. Advertised surface lands at three skills:
`browser-task`, `learn-form-schema`, `execute-form-batch`.

### What was deleted and why

- **`fetch-page-title`** — milestone-1 smoke-test relic. Pure
  specialist wrapping `<title>` reads. `browser-task` with intent
  `"fetch the page title of <url>"` and `done.result` produces the
  same value for ~2× the tokens, which is fine given no deterministic
  high-volume caller actually exists.
- **`extract-structured-data`** — single-turn typed extraction with
  `ResponseFormat = Json`. Two deciding factors on top of the "no
  caller" argument: (1) it was out of spec on §7.1 — it called the
  no-argument `CreateSessionAsync` overload and accepted any host,
  which the generalist refuses by design; (2) bringing it into spec
  would have added mandatory `allowedHosts` to its input shape and
  erased its simplicity advantage.
- **`IBrowserSession.FetchPageTitleAsync` /
  `CapturePageSnapshotAsync` / `PageSnapshot` / `PageSnapshotSource`**
  — orphaned once the two capabilities went. Deleted from the
  `Foragent.Browser` surface rather than left as dead code. The
  `snapshot` tool inside `browser-task` uses `IBrowserAgentPage` and
  never touched this API path.
- **`CapabilityInput.Parse`** — the shared URL+description shim had
  only the deleted specialists as consumers. `BrowserTaskInput`
  handles its own shape; `Forms/*Input.cs` handles theirs. Deleted.
- **Integration test `ExtractStructuredDataIntegrationTests`** — the
  only `[SkippableFact]` in the browser-tests project that needed
  `FORAGENT_LLM_*`. Removed; `BrowserTaskIntegrationTests` remains the
  real-LLM benchmark.

### Framework observations

- **Capability-surface evolution is painless.** Removing
  `ICapability` implementations is a three-line edit to
  `ForagentCapabilitiesServiceCollectionExtensions` + a one-line edit
  to the static `Skills` array. No framework API made the deletion
  harder than it had to be — `IAgentTaskHandler.HandleTaskAsync` +
  DI-resolved capabilities remain the right shape for a fast-moving
  pre-1.0 product surface. Confirms that foragent#5 /
  [rockbot#283](https://github.com/MarimerLLC/rockbot/issues/283) (per-skill
  handler registration) is a quality-of-life improvement, not a
  blocker.
- **`AgentCard` and `Gateway:Skills` share one source of truth now.**
  Post-step-1 refactor landed the `ForagentCapabilities.Skills` static
  that both the A2A card and the HTTP gateway read from — step 9
  touched exactly that one array and both sides updated. That worked
  exactly as intended; the step-1 feedback entry about duplicate card
  declarations is effectively closed on the Foragent side via the
  local static. An upstream generalization — framework reads
  `A2AOptions.Card.Skills` directly in the gateway — would remove the
  small local static but isn't urgent.
- **No spec open-questions closed or opened.** Open items #3, #4, #5,
  #7 remain as written; #6 and #8 closed in step 8; #1 and #2 closed
  in v0.2 spec adoption. v0.2 is the shipped minimum surface.

### Follow-up fixes surfaced while validating step 9

Running RockBot → Foragent end-to-end (MacBook-price search across
apple.com + bestbuy.com) surfaced three pre-existing issues. All fixed
on the step-9 branch since step 9's test plan claims end-to-end
validation that didn't actually work without them.

- **`BrowserTaskPriming` required `IEmbeddingGenerator`** — the
  primary-constructor parameter was already annotated nullable
  (`IEmbeddingGenerator<string, Embedding<float>>?`), but MSDI ignores
  C# nullable annotations; it only honors default parameter values.
  Reordered to put `embeddingGenerator` last with `= null` so MSDI
  treats it as optional. Spec §5.6 says missing embeddings should
  downgrade to BM25-only — this made that claim actually true.
  Framework observation: MSDI's "nullable means optional" footgun is
  well-documented but still catches people; worth a sentence in the
  RockBot host-wiring docs if they exist.
- **Skill names with dotted hosts fail silently** — RockBot 0.9's
  `FileSkillStore.ValidateName` rejects `.` (only alphanumeric,
  hyphens, underscores, `/`). `sites/bsky.app/login`,
  `sites/apple.com/learned/…`, `sites/example.com/forms/…` — all
  common real hosts — threw `ArgumentException` on save, which
  `BskySeedSkillService` swallowed as a warning and
  `TryWriteLearnedSkillAsync` swallowed on the error path. Added
  `SkillNaming.SanitizeHost(host)` that replaces `.` → `-`
  (`bsky.app` → `bsky-app`). Three call sites updated:
  `BskySeedSkillService`, `BrowserTaskCapability.TryWriteLearnedSkillAsync`,
  `LearnFormSchemaCapability.DeriveSkillName`. Framework observation:
  the validator's error is informative but the fact that *every real
  host fails validation* suggests either `.` should be allowed in
  skill names (it's fine on filesystems) or the framework should
  offer a canonical sanitizer so every consumer doesn't reinvent one.
  Allowlist matching and memory-search categories keep the original
  dotted host.
- **Named-volume permissions on fresh compose boot** — the Foragent
  Dockerfile chowns `/data` to the non-root `foragent` user (uid 1655)
  at image-build time, but Docker mounts a fresh named volume
  root-owned and masks the build-time chown. Added a `foragent-init`
  busybox one-shot (mirroring the `rockbot-init` pattern) that
  `chmod -R 777 /data/foragent` on volume creation. Harness issue,
  not framework — noting here because it's the kind of thing that
  could bite any RockBot consumer that mounts persistent state as a
  named volume.
- **Cancel handler override pattern** — RockBot ships a default
  `AgentTaskCancelHandler` inside `AddA2A` that assumes stateless agents
  and always replies `TaskNotCancelable`. Foragent is stateful (browser
  task per request, potentially minutes long), and RockBot's
  wisp/A2A coordination can send cancel messages when a local wisp
  fails after already dispatching an A2A task. Replacing the default
  is simple — call `agent.HandleMessage<AgentTaskCancelRequest,
  ForagentCancelHandler>()` after `AddA2A` and the later `AddScoped`
  wins — but worth calling out as the canonical pattern for any
  long-running agent. Foragent's impl uses a singleton
  `InFlightTaskRegistry` (concurrent dict of taskId → linked CTS);
  the task handler registers on entry and removes in `finally`, the
  cancel handler calls `TryCancel`. Publishing nothing on successful
  cancel is deliberate — the task's own terminal reply is the
  acknowledgment. Framework-level observation: a `WithTaskCancellation()`
  opt-in on `AgentHostBuilder` (or a non-internal registry type the
  framework ships so consumers don't roll their own concurrent dict)
  would save every stateful-agent consumer ~50 lines. Filed as a
  candidate enhancement; non-blocking.
- **Structured A2A input requires a DataPart, not JSON-in-text** —
  running RockBot → Foragent through the Blazor UI, the caller LLM
  kept looping on `"Missing 'allowedHosts'"` rejections. Root cause:
  Foragent's three input parsers (`BrowserTaskInput`,
  `LearnFormSchemaInput`, `ExecuteFormBatchInput`) only consumed the
  first `Kind = "text"` part, requiring JSON-as-a-string. RockBot
  0.9.11's `invoke_agent` tool instead sends structured fields as a
  separate `AgentMessagePart { Kind = "data", Data = <json>,
  MimeType = "application/json" }` when its `data` parameter is
  filled — the proper A2A DataPart shape. But Foragent never
  advertised that it consumed data parts, and `invoke_agent`'s tool
  description steered the LLM away from sending them unless the
  target was "known to consume data." The LLM saw Foragent's skill
  description say "Input: JSON {…}" and interpreted that as
  "stringify the JSON into message," which strict parsers reject,
  which looped. **Fix**: taught all three parsers to read a
  `Kind = "data"` part first; taught the skill descriptions to
  explicitly say "PASS INPUT AS AN A2A DATA PART — populate
  invoke_agent's 'data' parameter with …"; updated the seed card
  identically. Framework-level observation: the A2A protocol cleanly
  supports typed payloads via DataPart, but the interoperability
  chain (sender's tool description ↔ target's skill description ↔
  target's parser) all need to agree that the data part is the
  canonical shape. RockBot's `invoke_agent` tool description was
  softened upstream in 0.9.14 (removing the "most agents only
  understand text" steer) to help with this — consumers should
  upgrade when available.

## Step 10 — MCP transport (spec v0.3)

Foragent moved from A2A to MCP (MarimerLLC/foragent#16) and from RockBot
`0.9.*` to `0.19.*` in the same step. The MCP server is the
ModelContextProtocol C# SDK (`ModelContextProtocol.AspNetCore` +
`ModelContextProtocol.Extensions.Tasks` 2.4), hosted alongside the RockBot
agent host, following RockBot's own `RockBot.ResearchAgent`: stateless
streamable HTTP, an in-memory task store, in-process messaging.

### What was deleted

- `ForagentTaskHandler`, `ForagentCancelHandler`, `InFlightTaskRegistry`
  and the static `ForagentCapabilities.Skills` / `AgentSkill` metadata.
  MCP cancellation (`notifications/cancelled`, task cancel) arrives as the
  tool method's `CancellationToken`, so the step-9 cancel-registry pattern
  above is no longer needed.
- The A2A HTTP gateway, its API-key auth, and the RabbitMQ bus
  subscription. Foragent uses `AddRockBotInProcessMessaging()`.
- The DataPart / JSON-in-text / metadata input parsing. MCP binds typed
  arguments from the tool's input schema, which removes the whole class of
  "caller LLM stringified the JSON" problems from step 9.

### Framework observations (0.9 → 0.19)

- **The upgrade itself was small.** `ISkillStore`, `Skill`,
  `ILongTermMemory`, `MemorySearchCriteria`, `WithSkills`,
  `WithLongTermMemory`, `WithDreaming` and `AddRockBotTieredChatClients`
  all kept compatible signatures. The only compile break was
  `DreamOptions.ProtectedSkillPrefixes`, removed in RockBot 0.10.45
  (#377). Foragent had it set to `[]`, so dropping the line changes
  nothing.
- **`AddRockBotTieredChatClients` now requires `IWorkingMemory`** — it
  resolves it while building the wrapped clients, on the first tool call
  rather than at startup. Without `agent.WithWorkingMemory()` the host
  starts, serves `tools/list`, and then every `browser_task` call fails
  with "No service for type 'RockBot.Host.IWorkingMemory'". Found by a
  live smoke test, not by unit tests (which wire their own chat client).
  Fix: `agent.WithWorkingMemory()`. Foragent now has
  `ForagentHostSmokeTests` (in `Foragent.Browser.Tests`), which boots
  the real `Program` and calls `browser_task` over MCP, so a
  registration that only `Program.cs` makes is under test.
  Framework-level suggestion: have the tiered-client registration fail
  at registration (or document the dependency), or register a working
  memory itself.
- **The host registers services a non-RockBot-agent consumer can't
  satisfy.** `CapabilityClaimVerifier` needs `IToolRegistry`,
  `AgentContextBuilder` needs `ProfileHolder`, `AgentLoopRunner` needs
  `IWorkingMemory`. Foragent never resolves them, but ASP.NET's
  Development-mode `ValidateOnBuild` refuses to start, and `dotnet run`
  uses the Development profile. Foragent turns off `ValidateOnBuild`
  (keeping `ValidateScopes`) with a comment. Framework-level suggestion:
  register those only from the builder methods that bring their
  dependencies (`AddToolHandler`, `WithProfile`, …), so a lean consumer's
  container validates.
- **The function-invoking chat client logs tool arguments verbatim.**
  `RockBotFunctionInvokingChatClient` logs
  `Executing tool {Name}(callId, args={Args})` and
  `Tool {Name} returned …: {Result}` at Information, with
  `AgentLoopRunner.FormatArgsForLog` rendering every argument value. For
  Foragent's planner, `type(ref, text)` carries whatever it types (a
  password, in a credentialed flow), and results carry page content.
  That breaks spec §7.4. Foragent can't patch the framework (§8.4), so
  `Program.cs` filters that category to Warning (its warnings carry no
  arguments). Framework-level suggestion: a redaction hook (per-tool or
  per-parameter "sensitive" marking, or an `IToolArgumentRedactor`) so
  consumers keep the useful log lines without the values. Worth an issue
  on rockbot.
- **`FileToolCallLog` defaults under the binary directory.** Its
  `BasePath` resolves against `AgentProfileOptions.BasePath`, which for
  Foragent is the `directives` folder next to the binary, and it creates
  the directory when the log is first resolved. That works locally but
  not in a container whose app directory isn't writable. It records only
  RockBot agent-loop sessions (`ToolCallSessionContext.SessionId`), which
  Foragent doesn't run, so nothing is written. Foragent points it at
  `ForagentMemory:ToolCallLogPath` (default `data/tool-call-log`).
- **`InboundNotificationService` isn't safe to stop after disposal.** Its
  `StopAsync` calls `_cts.Cancel()` on a token source that `Dispose`
  already disposed. Production stops once, so this is harmless there,
  but under `WebApplicationFactory` (where `app.Run()` stops and
  disposes the host and the factory then stops it again) it throws
  `ObjectDisposedException` on teardown. `ForagentHostSmokeTests`
  tolerates exactly that exception. Framework-level suggestion: guard
  `StopAsync` with a disposed flag.
- **MCP SDK (not RockBot): tasks aren't tenant-scoped.** `IMcpTaskStore`
  has no owner concept and its methods take no principal, and in a
  stateless server any authenticated caller holding a task id could
  `tasks/get` another tenant's result or `tasks/cancel` its run. Worse,
  the SDK's `tasks/cancel` handler cancels the running execution
  directly, so a store wrapper alone can't stop it. Foragent's
  `TenantScopedMcpTaskStore` records the creating tenant (via
  `IHttpContextAccessor`, which must be registered for ASP.NET to
  populate it), and an incoming message filter rejects
  `tasks/get|update|cancel` for other tenants' tasks before the SDK
  handles them. RockBot's ResearchAgent has the same exposure if it ever
  serves more than one caller. Worth raising upstream (an owner hook on
  `IMcpTaskStore`).
- **MCP SDK: output schemas and payloads need the same serializer
  options.** The SDK generates `outputSchema` from the options passed to
  `WithTools`; serializing `structuredContent` with different options
  (camelCase enums, omitted nulls) produced a payload the schema didn't
  describe. Foragent uses one `ToolJsonOptions` for both.
- **Hosting an MCP server on the framework works the way ResearchAgent
  shows.** `AddRockBotHost` + `AddRockBotInProcessMessaging` +
  `AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTasks(…)`
  needed no framework change. RockBot pins the MCP SDK at 2.2.0; Foragent
  is on 2.4, with no conflict, since nothing in RockBot.Host references
  the SDK.

### Found while testing (not framework)

- **`AddForagentCredentials` never bound credentials from
  configuration.** It bound the `Credentials` section onto
  `InMemoryCredentialBrokerOptions`, so the documented shape
  `Credentials:{id}:Kind` would only have bound as
  `Credentials:Credentials:{id}`. Every documented user-secrets and
  docker-compose credential was invisible. v0.2 only resolved ids to fail
  fast, and the broker tests built the options in code, so it never
  showed. Now the section binds into the dictionary, with a test on the
  documented shape.

### Verification

- 81 unit tests in `Foragent.Agent.Tests`, including an in-process MCP
  harness (real Kestrel, real MCP client) covering annotations, 401 on a
  missing or wrong key, Bearer auth, API-key reload, plain and task-mode
  calls, cross-tenant task isolation, progress, structured content that
  matches the output schema, argument binding for rows and inline
  schemas (including non-object rows), resources, cancellation, and
  canary-secret absence.
- `ForagentHostSmokeTests`: the real `Program` with real Chromium and an
  unreachable LLM, driven over MCP.
- A manual run of `samples/Foragent.Sample.Console` against
  `dotnet run`: tools listed with annotations, the credential catalog
  read, and `browser_task` returned a clean error for the unreachable
  model, with the canary secret absent from output and logs.
## Step 11 — Confirmation + bounded hold

Foragent now asks the human before a consequential step (spec §5.7 item
3) and holds the browser context while they answer, within
`HoldTimeout` and `MaxHeldContexts`, with the storage state saved first
(§3.5). Nothing here needed a RockBot framework change; the observations
are about the MCP C# SDK (2.4) and about how the planner loop composes
with a human wait.

### Framework observations

- **MCP SDK: the built-in MRTR continuation needs a stateful
  transport.** In 2.4, a handler that calls `ElicitAsync` during a plain
  call from an MRTR client is suspended and resumed by the SDK
  (`McpServerImpl.WrapHandlerWithMrtr` keeps `_mrtrContinuations` per
  server). That path is skipped when the transport is stateless
  (`HasStatefulTransport`), because each stateless request gets a new
  server instance. Foragent's server is stateless (like RockBot's
  ResearchAgent), so it parks the run itself: `HeldRunRegistry` keeps the
  run going in the background with its own cancellation, the tool throws
  `InputRequiredException` when the run asks, and the retry's
  `requestState` (a Data Protection token bound to tenant, tool and
  arguments) finds the run again. Worth raising upstream: an
  `IMrtrContinuationStore`, or a documented way to keep continuations in
  stateless mode with a sticky single replica.
- **MCP SDK: task-mode elicitation cancels cleanly.** The plan's open
  risk was that cancelling `ElicitAsync` inside a task (the hold timeout)
  might leave the task stuck in `input_required`. It doesn't: the task
  leaves `input_required` and completes with Foragent's `suspended`
  result. `ConfirmationEndToEndTests.TaskMode_HoldTimeout_IsSuspended`
  pins it.
- **MCP SDK: a tool can't tell how it is running.** Same as RockBot's
  ResearchAgent: there's no API that says "this call runs as a task", so
  `McpCallMode` repeats the Tasks filter's own test (protocol revision
  plus the client's tasks opt-in). The end-to-end tests pin both modes,
  so an SDK change that moves the test fails them. Worth raising
  upstream: expose the decision on `RequestContext`.
- **The planner's wall-clock budget must not count a human wait.**
  `browser_task`'s `maxSeconds` (default 120 s) is a linked cancellation
  token over the whole function-invoking loop. A 10-minute hold inside a
  tool call would trip it. The `confirm` tool pauses the budget's
  `CancellationTokenSource` (`CancelAfter(Infinite)`, then the remaining
  time) while it waits. A per-tool "this call is waiting on a human, stop
  the clock" concept would be useful in `RockBotFunctionInvokingChatClient`
  if RockBot's own agent ever asks mid-loop.
- **MCP SDK: the injected `IProgress` is fire-and-forget.** The SDK's
  `TokenProgress.Report` calls `NotifyProgressAsync` without awaiting it,
  so on a fast plain call the last notifications can be written after the
  result and dropped (seen on CI: a one-step `browser_task` delivered no
  progress at all). Foragent now sends plain-call progress itself with an
  awaited `NotifyProgressAsync` on the request's server, which keeps it
  ahead of the result; task mode still uses the SDK's sink. Worth raising
  upstream: an awaitable progress API on `RequestContext`, or a flush
  before the response is written.
- **DI scope of a run that outlives its request.** In stateless HTTP the
  tool's service scope ends with the request. The Tasks extension creates
  its own execution scope for a task run; Foragent's parked run does the
  same (`IServiceScopeFactory.CreateAsyncScope`) rather than reuse
  capabilities resolved from the request.

### Design notes

- **Planner rule first, click-side check second.** The planner calls
  `confirm(ref, action, summary)` before a consequential click. The
  `click` tool backs it up: it describes the element (one
  `EvaluateAsync` on the `aria-ref` locator) and refuses an unapproved
  click whose accessible name has a consequential verb, or that is the
  submit control of a `method=post` form (or a control whose own
  `formmethod` is post). Approvals are one-shot and bound to the
  element's DOM path + name + page rather than the ref, because refs may
  renumber between snapshots; typed values are keyed the same way. Removing the click-side check fails five tests in
  `BrowserTaskConfirmationTests`, so the "no click without approval"
  property is tested, not assumed.
- **Masking happens before the request is built.** Typed values are kept
  in the task state so the human can see what will be posted; password
  and one-time-code fields (by input type or `autocomplete`) are replaced
  with `••••` when the `ConfirmationRequest` is built, so a secret never
  reaches the elicitation, the task store or a log.
- **The `HeldRunToken` key ring is ephemeral on purpose.** It only has to
  outlive one hold, and the registry it points into is in memory too, so
  a restart invalidates both together. This avoids `AddDataProtection`'s
  persisted key ring (and its container warnings) for a token that is
  never meant to survive a restart.

### Verification

- 144 tests in `Foragent.Agent.Tests`: capability tests for approve,
  reject, unavailable, timeout, the click backstop (one-shot approvals,
  typing invalidates, another element's approval doesn't cover a click,
  submit-in-POST-form), masking, policy `never`, the prohibited list,
  `sessionRef` resume and its unknown/expired/other-tenant errors; gate
  tests for the timeout, the per-pod cap and slot release; and MCP
  end-to-end tests over real HTTP for task mode, plain MRTR calls (the
  run parked across requests, no click before the answer), tampered /
  other-tenant / other-arguments `requestState`, a client without
  elicitation, `confirm=never` with and without permission, hold
  timeouts in both modes, and caller cancellation of a parked run.
- **Found while testing:** cancelling a plain call didn't always cancel
  its parked run. The request token's callbacks run in reverse order, so
  the channel read's callback could complete the tool's `catch`/`finally`
  inline and dispose the "cancel the run" registration before it ran.
  The catch now cancels the run itself.
- **Code-review fixes:** a confirmation no longer repeats values an
  approved click already sent; approvals and typed values follow the
  element's DOM path, not the ref; the budget clock starts with the
  budget timer; a call that can't ask anyone is `rejected` without
  holding a slot or saving state; saved states are single-use and capped
  per tenant and per pod; only one request at a time can attach to a
  parked run, and only it can cancel the run; a `click` whose element
  can't be described isn't issued; `formmethod` overrides are read; and
  the registry prunes abandoned runs on a timer.
- `Foragent.Browser.Tests` against real Chromium: `DescribeRefAsync` on
  a POST form (role, name, type, method, autocomplete), a storage-state
  export seeding a new context with the cookie, and the learn → execute
  form test now confirming the batch once.

## Step 12 — Takeover + session persistence

A human can now take over the task's own browser for a login wall,
captcha or 2FA step (spec §5.7 item 2): the planner calls
`request_takeover`, Foragent sends a URL-mode elicitation pointing at a
live view it serves itself, and the human finishes the step there. Signed-in
sessions are saved per tenant and credential id and reused, and the
planner can log in with `fill_credential` without seeing the password.
No RockBot framework change was needed. The observations are about the
MCP C# SDK (2.4), Playwright's CDP access, and RockBot as a caller.

### Framework observations

- **MCP SDK: URL mode is opt-in on the client.** A client that only sets
  `ElicitationHandler` advertises `elicitation: { form: {} }`; the SDK adds
  `form` only when neither `form` nor `url` is set. To get URL-mode
  requests, a client sets
  `McpClientOptions.Capabilities.Elicitation = { Form = new(), Url = new() }`,
  and the same handler then receives requests with `Mode == "url"`, in
  both the session path and the MRTR input path. Foragent's server checks
  `elicitation.url` (session, request context or `_meta`) before offering
  a takeover; the test harness and the sample opt in.
- **MCP SDK: the Tasks extension relays a URL-mode `ElicitAsync`.** The
  plan's open question. The task's input request is mode-agnostic, so a
  URL-mode `ElicitAsync` inside a task goes `input_required` and comes
  back through `tasks/update` like a form. `TakeoverEndToEndTests` pins it
  in task mode and for a parked MRTR run.
- **MCP SDK: the completion notification on a stateless server is best
  effort.** `notifications/elicitation/complete` has to be sent on a
  server that still has a response stream. In task mode the request that
  created the task is long gone; in MRTR the retry that delivered the
  answer is still attached, so that one carries it. Foragent sends it on
  whatever server it has and swallows failures; the real completion signal
  is the tool call finishing. Worth raising upstream: where a stateless
  server should send a notification that belongs to a task.
- **MCP SDK / spec: no keep-alive for a stateless request without a
  progress token.** A plain MRTR call's retry stays open while the human
  works in a takeover. A stateless server sends no response headers until
  its first message, so HttpClient's default 100 s timeout (or a proxy's
  idle timeout) cancels the request, and Foragent's parked run with it
  (`PlainCall_ATakeoverLongerThanTheClientsHttpTimeout_StillFinishes`
  failed before the fix). A request with a progress token can get
  progress; one without has nothing left but `notifications/message`,
  which 2026-07-28 deprecates (MCP9005). Foragent sends that, under a
  pragma. Worth raising upstream: an SSE comment or priming event on
  stateless POST streams, or a non-deprecated keep-alive notification.
- **RockBot (caller): form-only today, by design.** RockBot's bridge
  (`McpElicitationCoordinator`) only sets an elicitation handler, so it
  advertises form mode, and it declines any non-form request. Against
  Foragent that means `CanTakeover` is false and a takeover ends
  `rejected` with guidance, which is correct and safe. Foragent never
  falls back to a form-mode elicitation carrying the link: RockBot's
  default `auto` responder is an LLM, so the link would land in a model's
  context. The fix belongs in RockBot (rockbot#872 item 3: advertise `url`
  and route it to the user's UI, not the model); resuming after a restart
  still needs rockbot#661.
- **Playwright: CDP is reachable and enough.** `page.Context.NewCDPSessionAsync(page)`
  gives a raw CDP session on Chromium. `Page.startScreencast` plus
  `Page.screencastFrameAck` stream JPEG frames with the viewport's CSS
  size in the metadata, and Playwright's own `page.Mouse`/`page.Keyboard`
  replay input, so nothing else is needed. `ICDPSessionEvent.OnEvent`
  hands over a `JsonElement?` that must be cloned before an `await`.
  Acknowledging a frame only after it has been sent to the viewer gives
  backpressure for free.

### Design notes

- **The link is the capability; the first browser to run the page claims
  it.** The token is an ephemeral, time-limited Data Protection token (like
  `HeldRunToken`). Because a token in a URL can leak (screenshots,
  history), the page's script POSTs `/claim` and gets an HttpOnly,
  `SameSite=Strict` cookie scoped to the takeover's path. The socket and
  the completion endpoint require it, and a second browser gets 410. The
  first version claimed on the GET itself; review pointed out that Slack
  unfurls, Outlook Safe Links and chat-app previews fetch the link before
  the human does, which would have locked them out.
- **The screencast runs only while someone watches.** The live view opens
  when the WebSocket connects and closes when it drops or the takeover
  ends, so a takeover nobody has opened yet costs a held context but no
  frames. A reload replaces the previous viewer.
- **Login submit after `fill_credential` skips the confirmation.** A
  login form is usually `method=post`, so the click backstop flagged its
  submit as consequential and an auto-login asked the human every time.
  A "Log in" / "Sign in" control (and nothing with a consequential verb)
  right after `fill_credential` on the same page goes through. Anything
  else still needs `confirm`.
- **Two separate keyed stores.** `ISessionStateStore` (step 11) holds
  single-use, short-lived states for a `sessionRef`.
  `IStorageStateStore` (step 12) holds the long-lived signed-in session
  per credential. They have different lifetimes, keys and trust
  questions, so they stay apart.

### Verification

- `Foragent.Agent.Tests`: gate tests (unavailable without a slot or saved
  state, a full pod, accept then done, a completion before the offer
  answer cancels the offer, decline, cancel in the view, timeout, a host
  with no URL, caller cancellation; the slot is released every time);
  `request_takeover` and `fill_credential` capability tests (the
  credential canary across model messages, the result and progress; the
  host, password-input and unknown-field refusals; masking in a later
  confirmation; offered only with a credential; a login click without a
  filled credential still needs a confirmation); session reuse (a saved
  session seeds the context, a `sessionRef` wins, another tenant's isn't
  loaded, `done` refreshes and `failed` doesn't, and the form tools load
  it); in-memory and file store tests (round trip, tenants kept apart,
  max age, no cookie or ids in the file, a file copied onto another
  tenant's name reads as nothing, another key ring reads as nothing,
  atomic overwrites, a restart with a persisted key ring); and MCP
  end-to-end tests over real HTTP with the test playing the human: task
  mode and a plain MRTR call, the claim cookie (410 for a second browser,
  404 for tampered and ended tokens, a socket without the cookie
  refused), frames and input over the WebSocket, a declined offer, cancel
  in the view, a form-only client, no `PublicBaseUrl`, a hold timeout that
  closes the live view, and the credential canary across every MCP
  payload.
- `Foragent.Browser.Tests` against real Chromium: the live view emits
  JPEG frames with the viewport size, a mouse click at a button's
  position clicks it, text and keys reach the focused input, a link the
  human clicks to an off-list page is blocked (with a control that the
  same click navigates when allowed), and disposing stops the frames.
  A second Chromium page plays the human on the real takeover page:
  connects under the CSP, clicks and types through the canvas, and
  presses Done.
- **Found in the security review:** `fill_credential` first fell back to
  the task's `allowedHosts` when a credential had no `Hosts`. The caller
  supplies that list, so any API key (or a prompt-injected agent) could
  point a task at its own page and have a configured password typed
  there, and, with ids resolved tenant-unscoped, sign in with another
  tenant's credential. It now needs the operator's `Hosts` (not `*`) and
  `Tenants` bindings and never uses the caller's list. When per-tenant
  credential namespaces land, `ICredentialBroker.ResolveAsync` should take
  the tenant, and the catalog should list only that tenant's ids (done in step 13)
  (MarimerLLC/foragent#20).
- **Found while testing:** the page's mousedown handler focused the
  canvas before reading the pointer position. The canvas is taller than a
  laptop viewport, so the focus scrolled it, and the click landed about
  90 px off. It now reads the position first and focuses with
  `preventScroll`.

## Step 13 — Production readiness

Foragent can now hold real credentials. A Kubernetes-Secrets broker and a
Secret-backed session store (`Foragent.Credentials.Kubernetes`), per-tenant
credential namespaces (MarimerLLC/foragent#20), sample manifests under
`deploy/k8s/` with NetworkPolicy, and a secret-leak test sweep. No RockBot
framework change was needed; one framework default had to be worked around.

### Framework observations

- **RockBot writes its state under the profile directory, which defaults
  into the binary folder.** Every relative store path (working-memory
  snapshots, skill usage, conversation logs, feedback, telemetry, and the
  skill and memory stores themselves) resolves against
  `AgentProfileOptions.BasePath`, which in turn resolves against
  `AppContext.BaseDirectory`. Foragent had pointed that base at its shipped
  `directives/` folder, so a container with a read-only root filesystem
  failed at startup (`Read-only file system: '/app/directives/working-memory'`,
  then `.../skill-usage`), and relative skill and memory paths had been
  landing under `bin/directives/data/...` in local runs. Foragent now sets
  `AgentProfileOptions.BasePath` to a writable data directory
  (`ForagentMemory:AgentDataPath`, default `data/agent`), passes absolute
  paths for its five dream directives (`DreamService` takes a rooted path
  as is), and makes every store path absolute against the working
  directory. Suggestion: a framework-level split between the read-only
  profile/directive location and a writable state root (one option, e.g.
  `AgentDataOptions.BasePath`), so a hardened container needs one setting
  and future stores land in the right place by default.

### Design notes

- **Tenancy is the operator binding, not a config shape.** The step-12
  `Credentials:{id}:Tenants` binding (now also the `foragent.dev/tenants`
  annotation) became the namespace rule: brokers resolve and list a
  credential only for its tenants, an out-of-namespace id answers like an
  unknown one, an empty list means no one, and `*` is not a wildcard. Ids
  stay global and env-var ids stay single-segment. `CanBeTypedFor` still
  checks the tenant as defense in depth.
- **The Kubernetes broker lists, then caches.** One `list` with the
  `foragent.dev/credential=true` selector per `RefreshInterval` (30 s), so a
  rotated Secret needs no restart and a resolve needs no API call; a failed
  refresh keeps the previous list. A watch would be fresher but adds
  reconnect logic for little gain at this scale.
- **Kubernetes client exceptions carry the request.** `HttpOperationException`
  holds the request, whose body for a create or replace is the Secret with
  its data. The secret source rethrows its own exception naming only the
  namespace, the Secret and the HTTP status, never with the client's
  exception as the inner one, because capabilities log exceptions.
- **Sessions get their own namespace.** RBAC can't scope Secret writes by
  label, and `list` returns data, so least privilege needs three namespaces
  (pod, read-only credentials, read-write sessions; spec Appendix A #27).

### Tests

- The secret-leak sweep in `Foragent.Agent.Tests/Mcp/SecretLeakSweepTests`
  runs `browser_task` (task mode and a plain MRTR call: `fill_credential`,
  a planner-typed password, a confirmation and a post), `execute_form_batch`
  with a password field, `learn_form_schema` with a saved session, and the
  credential catalog for two tenants. Every log record at every level
  (with structured state, scopes and exceptions), every activity from every
  `ActivitySource` (tags, events, links, baggage, status) and every MCP body
  is searched for four canaries: the credential value, the typed password,
  the form's password value and the session cookie. The form value is
  allowed only in the caller's own request.
- `Foragent.Browser.Tests/SecretLeakHostTests` does the same through the
  real `Program` with real Chromium and a fake OpenAI-compatible endpoint
  that signs in with `fill_credential`. It also reads back every file
  Foragent wrote and everything sent to the model provider. It is the only
  test that covers RockBot's function-invoking client and the log filter in
  `Program.cs`: with the filter removed, it fails on the planner's typed
  text in the logs.
- Both sweeps were checked against injected leaks (a value logged at Trace,
  a value set as an activity tag). The first run missed the Trace one: the
  test bin carries the Agent's `appsettings.json` (`Default=Information`),
  which overrides a plain minimum level, so the harness now adds a
  provider-specific Trace rule.
- Broker and store tests run against a fake secret source (tenant scoping,
  annotation parsing, duplicates, caching, failed refresh, conflicts,
  oversize state, copied Secrets) and one fake API server (paths, label
  selector, base64 wire shape, no data in exceptions).