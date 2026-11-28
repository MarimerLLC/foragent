# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Status

Foragent is implementing **spec v0.3** (`docs/foragent-specification.md`; v0.2 archived under `docs/archive/`), tracked in MarimerLLC/foragent#16 as four steps, one PR each. **Step 10 shipped: Foragent is an MCP server**, not an A2A agent. Three task-level tools — `browser_task`, `learn_form_schema`, `execute_form_batch` — are served over streamable HTTP at `/mcp` (ModelContextProtocol C# SDK 2.4, stateless, with the Tasks extension so every tool can run as an MCP task), plus resources for the credential-id catalog (`foragent://credentials`) and learned site knowledge (`foragent://skills`, `foragent://skills/{+name}`, `foragent://schemas/{+name}`). Callers authenticate with an API key (`X-Api-Key` or `Authorization: Bearer`); the key maps to a caller/tenant id. The A2A gateway, the RabbitMQ bus subscription, the A2A cancel registry and the DataPart input parsing are gone; RockBot framework refs float on `0.19.*`. Still to come: **step 11** — Foragent-side confirmation elicitation before consequential steps (`confirm` policy) and the bounded context hold (`HoldTimeout`, `MaxHeldContexts`); **step 12** — URL-mode takeover to a live view of Foragent's browser for login/captcha/2FA, with `storageState` persisted through the broker; **step 13** — the k8s-secrets broker, deploy manifests with NetworkPolicy, and a secret-leak test sweep. Per-tenant credential namespaces remain deferred. Earlier milestones (v0.1–v0.2: the generalist planner over aria snapshots, skills + memory priming, the dream loop, the learn → execute form pair, removal of the subsumed specialists) are recorded in spec §9.1, and framework-level observations from every step are in `docs/framework-feedback.md`.

## Build / test

Solution file is `Foragent.slnx` (the newer XML format — `dotnet` CLI handles it, but older tooling may not).

```
dotnet restore
dotnet build --configuration Release
dotnet test  --configuration Release
```

Single test project / single test:

```
dotnet test tests/Foragent.Agent.Tests/Foragent.Agent.Tests.csproj
dotnet test --filter "FullyQualifiedName~BrowserTaskCapabilityTests"
```

`Foragent.Browser.Tests` spins up real Chromium against an in-process Kestrel host — **unit tests mock `IBrowserSessionFactory`, integration tests use it for real.** It also holds `ForagentHostSmokeTests`, which boots the real `Program` (via `WebApplicationFactory`, config through environment variables because `Program` reads config before the factory's hooks run) with an unreachable LLM and drives it over MCP. `Foragent.Agent.Tests/Mcp/` hosts the real MCP surface on Kestrel against test doubles. The three LLM benchmarks in `BrowserTaskIntegrationTests` skip unless `FORAGENT_LLM_*` env vars are set. First run downloads Chromium (~130 MB) into `~/.cache/ms-playwright`; subsequent runs reuse the cache and take ~1 s.

`Directory.Build.props` sets `TreatWarningsAsErrors=true` and `Nullable=enable` for every project — a warning will break the build. `Directory.Packages.props` enables central package management with **floating versions** (`CentralPackageFloatingVersionsEnabled=true`); RockBot packages float on `0.19.*`. Add new deps as `<PackageVersion>` there, then reference them from the csproj without a version.

Target framework is **.NET 10** across the whole solution.

## Running locally

`dotnet run --project src/Foragent.Agent` serves MCP at `http://localhost:5203/mcp` (launch profile). It needs `ForagentLlm:*` and at least one `ApiKeys:{key}:CallerId` (user-secrets or env vars). `samples/Foragent.Sample.Console` is a minimal MCP client: `FORAGENT_API_KEY=<key> dotnet run --project samples/Foragent.Sample.Console -- http://localhost:5203/mcp` lists the tools, reads the credential catalog and runs one `browser_task` as an MCP task.

End-to-end dev harness is `docker-compose.yml` at the repo root:

```
docker compose up --build
```

That brings up Foragent (MCP at `http://localhost:5210/mcp`, header `X-Api-Key: rockbot-calls-foragent`), a RockBot agent (`rockylhotka/rockbot-agent:0.19.0`) with Foragent registered as an MCP server, RabbitMQ (RockBot's bus; Foragent doesn't use it) and RockBot's Blazor UI at `http://localhost:8080`. See the comment block at the top of `docker-compose.yml` for a curl smoke test.

The RockBot seed files live in `deploy/rockbot-seed/` — `mcp.json` registers Foragent (`type: streamable-http`, `headers`, `tasks: true`) and is copied by `rockbot-init` only when `/data/agent/mcp.json` is missing or lists no servers (which also upgrades the old pre-MCP `{"mcpServers":{}}` placeholder). A file that already lists servers is never overwritten; if it lacks Foragent, init prints how to add it or to `docker compose down -v`. Edit it there, not in the running container.

## Architecture

Four library/host projects with a strict layering:

```
Foragent.Agent          (executable, MCP server host, DI composition root)
  ├─ Foragent.Capabilities   (task-level verbs: browser_task, learn_form_schema, execute_form_batch)
  │    └─ Foragent.Browser   (Playwright wrapper; owns browser + per-task BrowserContext)
  └─ Foragent.Credentials    (ICredentialBroker abstraction + built-in brokers)
```

Key invariants that should not be violated when adding code:

- **One shared browser instance per process; a fresh `BrowserContext` per tool call.** Isolation guarantees come from the context, not from spawning browsers. See spec §3.5.
- **Capabilities are task-level, not action-level.** "Post to site" is a capability; "click button" is not. Action-level primitives belong inside `Foragent.Browser`, never on the MCP surface — Foragent is not a Playwright MCP server.
- **Credentials are referenced by ID, never passed by value across the MCP boundary.** `ICredentialBroker.ResolveAsync` runs inside the Foragent process. Do not add APIs that accept raw credential values from callers, and do not log credential contents or password-field form values.
- **Multi-tenant from day one.** Tenant identity comes from the authenticated MCP caller (the API key's `CallerId`/`TenantId`), not from tool arguments. Per-tenant credential namespaces and audit logs.
- **Prohibited capabilities (project-level, regardless of how easy they'd be):** account creation, financial transactions, modifying security permissions. See spec §7.3.

## Relationship to RockBot

Foragent depends on the **RockBot framework** (NuGet packages from `MarimerLLC/rockbot`) — not on RockBot the agent. When Foragent needs a framework change, that change ships as a new RockBot NuGet version and Foragent bumps its reference. **Do not monkey-patch framework types inside this repo** — it defeats the point of validating the framework boundary (spec §8.4).

Key framework pieces Foragent uses today (RockBot `0.19.*`):
- `RockBot.Host.AddRockBotHost` + `RockBot.Messaging.InProcess.AddRockBotInProcessMessaging` — the agent host with an in-process bus (it still wants one; nothing outside the process listens). This is the shape RockBot's own `RockBot.ResearchAgent` MCP server uses — copy patterns from there.
- `agent.WithWorkingMemory()` — **required**: since the framework upgrade, `AddRockBotTieredChatClients` resolves `IWorkingMemory` on the first tool call. Without it the host starts and serves `tools/list`, then every `browser_task` fails. `Foragent.Browser.Tests/ForagentHostSmokeTests` boots the real `Program` to catch this kind of break.
- `RockBot.Host.AgentMemoryExtensions.WithSkills` / `WithLongTermMemory` — file-backed `ISkillStore` + `ILongTermMemory`. `ISkillStore.SearchAsync` takes an explicit `float[]? queryEmbedding`; callers compute the embedding. `Skill` record is lean (`Name, Summary, Content, CreatedAt, UpdatedAt?, LastUsedAt?, SeeAlso, Manifest?, SurfaceBaseline?, CodeOwned`). Multi-file skills: `ISkillStore.SaveAsync(skill, resources)` writes a bundle atomically, `GetResourceAsync(skillName, filename)` reads a resource's text. `Skill.Manifest` is an `IReadOnlyList<SkillResource>?` describing attached files (`SkillResourceType.JsonSchema`, `Python`, `Wisp`, `Markdown`, `Text`, `Other`). **A plain `SaveAsync(skill)` preserves the existing manifest**, so dream-loop skill-optimize rewriting markdown content won't drop Foragent's attached schemas.
- **Three framework quirks `Program.cs` works around** (each commented there and recorded in `docs/framework-feedback.md` step 10): (1) `RockBotFunctionInvokingChatClient` logs tool arguments and results verbatim at Information, which would put the planner's typed text (possibly a password) and page content in logs — its category is filtered to Warning; (2) the host registers services whose dependencies only exist in the full RockBot agent (`IToolRegistry`, `ProfileHolder`), so Development's `ValidateOnBuild` is turned off (scope validation stays on); (3) `FileToolCallLog` would create its directory under the binary folder, so `ToolCallLogOptions.BasePath` points at `ForagentMemory:ToolCallLogPath` (default `data/tool-call-log`). Don't remove these without checking the framework fixed the underlying issue.

The MCP server itself is the ModelContextProtocol C# SDK (`ModelContextProtocol.AspNetCore` + `ModelContextProtocol.Extensions.Tasks`, `2.4.*`), not a RockBot package. RockBot pins the SDK at 2.2.0 internally; no conflict, since RockBot.Host doesn't reference it.

Foragent requires an LLM. Config lives under `ForagentLlm` — separate from any caller's `LLM` config so the two can point at different models. Program.cs fails fast at startup if `ForagentLlm:Endpoint`/`ModelId`/`ApiKey` are missing. The single configured model is wired via `AddRockBotTieredChatClients(low, balanced, high)` aliased to the same inner `IChatClient`; that one call registers both `IChatClient` (wrapped with `RockBotFunctionInvokingChatClient` for automatic tool invocation) and `TieredChatClientRegistry` (per spec §3.7). Don't also call `AddRockBotChatClient` — it would swap out the wrapped registration. Capabilities that want to escalate/de-escalate per request can resolve `TieredChatClientRegistry` and call `GetClient(ModelTier.Low|Balanced|High)`; none do today.

## Browser

`Foragent.Browser` wraps Playwright. `AddForagentBrowser()` in `Foragent.Agent/Program.cs` registers `PlaywrightBrowserHost` (`IHostedService` owning one shared Chromium per process) and `IBrowserSessionFactory` (hands out a fresh `IBrowserContext` per tool call — isolation guarantee from spec §3.5). `IBrowserSession` exposes `OpenPageAsync` → `IBrowserPage` (navigate / fill / click / wait / read / `SelectOptionAsync` / `SetCheckedAsync` / `ScanFormAsync`) for multi-step flows like login + post and form submission, and `OpenAgentPageAsync` → `IBrowserAgentPage` for LLM-in-the-loop planners (ref-annotated aria snapshots + `aria-ref=eN` locator resolution). The one-shot `FetchPageTitleAsync` / `CapturePageSnapshotAsync` + `PageSnapshot` record were removed in step 9 along with the specialists that used them — `browser_task`'s `snapshot` tool covers the same ground. `ScanFormAsync` (added in step 8) runs a single JS pass in the page to collect inputs/selects/textareas with labels, validation attributes, and select/radio options — returns a typed `FormScan` that the form capabilities lift into `FormSchema`. The snapshot uses Chromium's aria-snapshot (via `Locator.AriaSnapshotAsync`; `Mode = AriaSnapshotMode.Ai` gets the ref-annotated form) and falls back to `<body>` inner text when the tree is empty. Selectors passed to `IBrowserPage` use Playwright's string-selector dialect (CSS + `role=role[name="..."]`); **regex is not accepted in string form**, use exact attribute matches. `Foragent.Browser` has `InternalsVisibleTo("Foragent.Browser.Tests")` so tests drive the real `PlaywrightBrowserSessionFactory` without promoting its implementation types to public.

`CreateSessionAsync(Func<Uri,bool> allowedHost, ...)` is the step-6 entry point for allowlist-scoped sessions. The factory installs a context-wide `RouteAsync("**/*", ...)` that aborts off-list document/subframe navigations before Playwright issues the request (spec §7.1). The no-argument overload accepts any host and stays available for specialists that enforce narrower rules elsewhere.

## Capabilities

`Foragent.Capabilities` is the product surface; `Foragent.Agent/Mcp/` maps it to MCP. The pattern:

- **Capabilities are transport-neutral.** Each is a plain class (`BrowserTaskCapability`, `LearnFormSchemaCapability`, `ExecuteFormBatchCapability`) with `ExecuteAsync(input, ITaskInteraction, CancellationToken) → CapabilityOutcome<TResult>`. No MCP or A2A types. `CapabilityOutcome<T>` is a typed value or a caller-facing error string (bad input, unknown credential, form not found) — expected per-request problems are errors, not exceptions. Results are typed records with `JsonPropertyName`s (`BrowserTaskResult`, `LearnFormSchemaResult`, `FormBatchResult`).
- **Inputs validate themselves.** `BrowserTaskInput.Create(...)`, `LearnFormSchemaInput.Create(...)` and `ExecuteFormBatchInput.Create(...)` take the raw typed arguments and return `(input, error)`. All the rules live there — mandatory non-empty allowlist (§7.1), start URL inside it, budget clamps, exactly one of `schemaRef`/`schema`, row normalisation — so every transport gets the same rules. Inline schemas are `JsonElement` deserialised with `FormSchema.SerializerOptions` (camelCase enums), not by the SDK's binder.
- **`ITaskInteraction`** is the capability's channel back to the caller: `ReportProgressAsync(message, progress?, total?)` today; step 11 adds confirmation, step 12 takeover. `McpTaskInteraction` adapts it to the tool's `IProgress<ProgressNotificationValue>` and enforces MCP's strictly-increasing progress. **Progress messages never carry typed text or field values** — `browser_task` reports `Step N: click e12` / `type into e7`; `execute_form_batch` reports `Submitting row N of M` and `Row N of M: <status>`.
- **`ForagentTools`** (`[McpServerToolType]`) holds the three tools: it builds the caller context from `RequestContext.User` (`ClaimsCallerContext`, which survives into task-mode runs), validates via `*Input.Create`, writes one audit log line (allowlist, start host, credential id, budgets, row count — never intent text or field values), runs the capability, and returns `CallToolResult` with `StructuredContent` plus the same JSON as text (`OutputSchemaType` advertises the result shape). Errors are `IsError = true` results. **Annotations are load-bearing:** RockBot's bridge treats any tool without `readOnlyHint: true` as side-effecting and gates it, so `browser_task` and `execute_form_batch` are `ReadOnly = false, Destructive = true`; only `learn_form_schema` is `ReadOnly = true`. Don't change these casually (spec Appendix A #22).
- **`ForagentResources`** serves the credential-id catalog (`ICredentialCatalog`, ids + kinds only) and site skills under `sites/` only — anything else in the skill store stays private.
- **`AddForagentMcpServer(configuration, taskStore?)`** (in `Mcp/ForagentMcpServiceCollectionExtensions.cs`) wires API-key auth (reloadable — key rotation needs no restart), authorization, the MCP server (stateless HTTP, Tasks with execution mode `Optional`, tools with `ForagentTools.ToolJsonOptions`, resources); `MapForagentMcp()` maps `/mcp` behind `RequireAuthorization()`. **Tasks are tenant-scoped**: `TenantScopedMcpTaskStore` records the creating tenant (read through `IHttpContextAccessor`, which must stay registered — without it ASP.NET never populates the ambient context and the store fails open), and an incoming message filter rejects `tasks/get|update|cancel` for another tenant's task before the SDK's handlers run, because the SDK's `tasks/cancel` cancels the execution without consulting the store. `ToolJsonOptions` is the single option set for schemas and `structuredContent` (camelCase enums, nulls written), so `outputSchema` and payload can't drift; don't serialize results with other options. Kept out of `Program.cs` so `Foragent.Agent.Tests/Mcp/ForagentServerHarness` can host the real MCP surface over Kestrel against test doubles.
- **Cancellation** is the tool method's `CancellationToken`: MCP `notifications/cancelled` for plain calls, task cancel for tasks. There is no cancel registry any more.
- `browser_task` (in `BrowserTask/`) is the generalist planner (spec §5.2): intent + mandatory `allowedHosts` + optional `url` / `credentialId` / `maxSteps` (default 60, ceiling 150) / `maxSeconds` (default 120, ceiling 600). `BrowserTaskTools` wraps `snapshot` / `navigate` / `click` / `type` / `wait_for` / `done` / `fail` as `AIFunction`s via `AIFunctionFactory.Create` and passes them in `ChatOptions.Tools`; the RockBot-wrapped function-invoking `IChatClient` runs the full model ↔ tool loop inside one `GetResponseAsync` call. Budget is enforced tool-side (each tool checks `BrowserTaskState.BudgetExhausted`) because Microsoft.Extensions.AI does not surface per-request iteration caps through `ChatOptions`; wall-clock is a linked `CancellationTokenSource`. **Never log tool arguments verbatim** — `type` carries user-supplied values that may be sensitive (log length only). Refs from a snapshot are valid only until the next mutating call; the system prompt and tool descriptions both state this, but don't code anything that assumes cross-snapshot ref stability.
- `learn_form_schema` and `execute_form_batch` (both in `Forms/`) are the phase-1 / phase-3 pair (spec §5.5). `FormSchema` / `FormField` are the wire contract — stable JSON shape, stored via `FormSchema.SerializerOptions`. `LearnFormSchemaCapability` navigates, calls `IBrowserPage.ScanFormAsync`, maps the raw scan to `FormSchema` via the deterministic `FormSchemaMapper` (pure — no LLM), then runs `FormSchemaEnricher` for one LLM turn to infer `dependsOn` and a note (skipped when there are no select/radio fields). The schema is persisted as a `Skill` bundle at `sites/{host}/forms/{slug}` with a `SkillResourceType.JsonSchema` resource named `schema.json`. Only the enricher can add `dependsOn` / `notes` — structural fields (type, selector, required, options) come only from the DOM scan, so the LLM cannot fabricate fields or rewrite selectors. `ExecuteFormBatchCapability` accepts `schemaRef` (resolves via `ISkillStore.GetResourceAsync(name, "schema.json")`) or an inline `schema`, and submits each row with `FillAsync` / `SelectOptionAsync` / `SetCheckedAsync` per field type. Default `mode` is `"abort-on-first"` (spec open-question #8 resolution: a failed submit on a mutating form usually indicates a real problem, so continuing would just generate more bad submissions); callers opt into `"continue"` for known-messy batches. Success detection: an optional `successIndicator` CSS selector is the preferred signal; the fallback is URL change after submit, which fails (correctly) for forms that submit in place. File uploads and multi-step wizards are **out of scope** — `ScanFormAsync` explicitly skips `type=file`, and there's no flow control for wizards.

## Learning substrate (step 7)

Two RockBot framework stores are wired into the host via `AgentHostBuilder`:

- `ISkillStore` (`agent.WithSkills(opts => opts.BasePath = …)`) — file-backed skill store for markdown site primers. Content root defaults to `ForagentMemory:SkillsPath` or `data/skills`.
- `ILongTermMemory` (`agent.WithLongTermMemory(opts => opts.BasePath = …)`) — file-backed memory for declarative observations. `ForagentMemory:MemoryPath` or `data/memory`.

`BrowserTaskPriming` (DI-scoped) runs before each `browser_task` planner call: it derives a query from intent + primary allowlist host, optionally computes an embedding via `IEmbeddingGenerator<string, Embedding<float>>`, and calls `ISkillStore.SearchAsync` + `ILongTermMemory.SearchAsync` in parallel. Retrieved content is injected as a "Known site knowledge" section in the user prompt. Fail-soft: either store throwing is logged at debug and skipped, so a broken priming path never fails a task.

Embeddings are optional. `ForagentEmbeddings:Endpoint` / `ModelId` / `ApiKey` are all-or-nothing; missing any one drops back to BM25-only with a startup warning. The embeddings config is a separate section from `ForagentLlm` because the user's subscription for embeddings lives elsewhere from the chat deployment — keep them split.

On successful completion (`state.IsDone`), `BrowserTaskCapability.TryWriteLearnedSkillAsync` runs one extra synthesizer LLM turn (same `IChatClient`, no tools) to author a reusable skill at `sites/{primaryHost}/learned/{intent-slug}`. The synthesizer prompt forbids including credential values or typed field contents. Writes are skipped when the task was trivial (≤1 navigation) or the primary host can't be determined. Errors are logged but never fail the completed task.

`BskySeedSkillService` (IHostedService) seeds `sites/bsky-app/login` on first start by calling `ISkillStore.GetAsync` and only writing if absent — docker volume recreation reseeds cleanly; operator edits to the skill through other channels are preserved. **Skill names sanitize host segments via `SkillNaming.SanitizeHost` (replace `.` with `-`) because RockBot 0.9's `FileSkillStore.ValidateName` rejects dots.** `bsky.app` → `bsky-app`, `apple.com` → `apple-com`. Allowlist patterns and memory categories stay unsanitized — only skill names need this.

Skill naming follows spec §5.6: `sites/{host}/{intent}` for human-authored primers, `sites/{host}/learned/{slug}` for agent-generated, `sites/{host}/forms/{slug}` for learned form schemas (step 8). `Skill.SeeAlso` cross-references related skills to surface clusters rather than single entries. **Note:** `Skill` (from `RockBot.Host 0.9.x`) carries `Manifest: IReadOnlyList<SkillResource>?` for multi-file bundles but still doesn't carry tags, metadata, or importance — the `agent-learned` vs `human-authored` vs `form-schema` distinction is encoded in the name prefix only. The dream loop (below) keeps the distinction from mattering at retrieval time: skills get improved, merged, and deduped across origins on a daily cadence; `SaveAsync(skill)` with null resources preserves the existing manifest so dream-loop markdown edits don't orphan attached resource files.

## Dream loop (step 7.5)

Foragent runs a daily RockBot dream pass to consolidate accumulated skills and memory. Wired via `agent.AddScheduling()` + `agent.WithDreaming(opts)` inside `AddRockBotHost`. Five subtypes are enabled, eight are off:

- **Enabled:** main orchestrator (`dream.md`), skill-optimize (merge/dedup), skill-gap (detect missing coverage), sequence-skill (detect repeated tool patterns), memory-mining (promote durable observations to `ILongTermMemory`).
- **Disabled:** preference inference, episode extraction, tier-routing review, entity extraction, graph consolidation, identity reflection, DLQ review, Wisp failure analysis. All personality-agent territory.

No skills are protected from the dream: RockBot 0.10.45 removed `DreamOptions.ProtectedSkillPrefixes` (Foragent had it empty anyway), so don't look for it in `Program.cs`. Operator primers like `sites/bsky-app/login` are *improved in place* by the dream, not frozen; the seed service only writes on a cold boot, so later dream-authored improvements survive restarts. Operators who need to reset a primer can delete the stored skill file and bounce the host.

Directive files live at `src/Foragent.Agent/directives/*.md` and ship with the binary via `<Content Include="directives/*.md" CopyToOutputDirectory="PreserveNewest" />`. `DreamService` resolves each `DreamOptions.*DirectivePath` relative to `AgentProfileOptions.BasePath` (confirmed by IL inspection — relative base paths combine against `AppContext.BaseDirectory`, which is the binary output dir). Program.cs configures `AgentProfileOptions.BasePath = "directives"`; no `WithProfile()` call, Foragent doesn't need the personality-profile doc set.

Dreams are **opt-in** via `ForagentDreams:Enabled`. `appsettings.json` defaults false so `dotnet run` smoke tests don't trigger scheduled LLM calls; `docker-compose.yml` sets `ForagentDreams__Enabled=true` because that's the "full operating mode" shape. `CronSchedule` defaults to `0 3 * * *` (03:00 UTC daily) — the framework default of every 12 hours is too frequent for a browser worker. `InitialDelay` is the framework default (5 minutes from start), which is fine in prod but worth noting if someone spins up the compose harness for a 10-minute smoke session.

**Don't add directive content to the RockBot agent's `deploy/rockbot-seed/` set.** Foragent's directives are task-shaped (browser outcomes, site knowledge); RockBot's are personality-shaped (identity, preferences). Mixing them defeats the reason Foragent authored its own.

## Credentials

`Foragent.Credentials` ships `ICredentialBroker` + `CredentialReference(Id, Kind, Values)`. `AddForagentCredentials(configuration, "Credentials")` wires an `InMemoryCredentialBroker` (as both `ICredentialBroker` and `ICredentialCatalog`) bound to the config section — dev/test only per spec §6.3. The section's children are the credentials, so it binds into `InMemoryCredentialBrokerOptions.Credentials` (binding onto the options object would expect `Credentials:Credentials:{id}` and silently find nothing — fixed in step 10, with a test). `ICredentialCatalog.ListAsync` returns ids + kinds only; it backs the `foragent://credentials` resource. Populate via user-secrets (`dotnet user-secrets set "Credentials:bluesky-rocky:Kind" username-password`, etc.), never appsettings.json. **Never log `CredentialReference.Values`**, never include them in tool results or progress, never embed them in exception messages. `CredentialReference.ToString()` deliberately does not expose values. Missing credentials throw `CredentialNotFoundException` carrying only the id.

`CredentialReference.Values` is `IReadOnlyDictionary<string, ReadOnlyMemory<byte>>` — byte-shaped so backends like k8s Secrets (byte-native), cert stores, and storage-state blobs pass through without lossy text conversion. Text-origin credentials go in via `CredentialReference.FromText(id, kind, stringDict)` (UTF-8 encodes at the boundary); text-shaped fields come out via `cred.RequireText(key)` (UTF-8 decodes). Use `cred.Require(key)` for raw bytes. `InMemoryCredentialBroker`'s config binding stays text (user-secrets / env vars are string-native); UTF-8 encoding happens at the broker boundary, not at config time.

Credential ids are free-form via user-secrets/appsettings (slashes are fine — `rockbot/social/bluesky-rocky` matches spec §6.2's example). Via env vars / docker-compose, ids must be single-segment: `__` separates config-path segments, so `Credentials__rockbot__social__bluesky-rocky__Kind` becomes the config path `Credentials:rockbot:social:bluesky-rocky:Kind` and fails to bind as an id. Stick with flat ids (`bluesky-rocky`) in the compose harness.

## Conventions

- Contributions are not yet open externally (`CONTRIBUTING.md`). Internal changes are fine.
- APIs are explicitly unstable — the README warns "APIs will change without notice." Backwards-compat shims and deprecation paths are not expected at this stage; prefer clean replacements.
- **Version scheme.** `Directory.Build.props` sets `<Version>` for every assembly/package in the solution. Format: `{spec-major}.{spec-minor}.0-alpha.{step}` while the spec is pre-1.0 — e.g. `0.2.0-alpha.8` = implementing spec v0.2, step 8 has shipped. Bump the `alpha.N` segment when a step's PR merges to `main`; bump the spec major/minor when a new spec revision is adopted. Drop `-alpha.N` only when the spec version is declared stable and Foragent actually ships NuGet/Docker artifacts (spec §10.3 — "published once the project actually works end-to-end. No placeholder packages."). No git tags yet; add them when the first artifact is published.
