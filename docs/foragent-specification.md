# Foragent — Project Specification

> **Status:** Governing specification, v0.3.
> **Date:** November 2026 (v0.2: April 2026, archived at `docs/archive/foragent-specification-v0.2.md`)
> **Author:** Rocky Lhotka, Marimer LLC
> **Repository:** https://github.com/MarimerLLC/foragent

**What changed in v0.3** (MarimerLLC/foragent#16): Foragent is served as
an **MCP server** instead of an A2A agent (§3.3), keeping the task-level
tools; the browser becomes **interactive** — a human can take over for a
login, captcha or 2FA step in Foragent's own browser (§5.7, §6.6), and
Foragent confirms consequential steps itself before taking them (§5.7);
and the "no held contexts across human waits" rule (Appendix A #20)
becomes a **bounded hold** (§3.5). Step 13 makes it deployable: a
Kubernetes-Secrets credential broker and session store (§6.3, §6.5),
per-tenant credential namespaces (§7.5), and sample manifests with
NetworkPolicy (§7.2).

---

## 1. Summary

**Foragent** is an MCP-native, self-hosted **agentic browser agent** for
.NET. Callers delegate free-form browser intent to Foragent — "submit
these rows to this form," "post this content on this site," "extract
this data from these pages" — and Foragent plans and drives the browser
to fulfill it, using internal LLM reasoning to resolve selectors,
interpret dynamic form structure, and recover from failure. Callers
do not reason about DOM, selectors, session state, or 2FA.

Foragent is built on the **RockBot framework** (the NuGet packages
maintained at https://github.com/MarimerLLC/rockbot) and uses the
official **Microsoft.Playwright** NuGet package for browser automation,
driven directly in-process (no Playwright MCP sidecar, no Stagehand port —
see Appendix A decision #16). It is the second consumer of the RockBot
framework, after the RockBot personal agent itself.

Foragent's product is **one generalist capability** (`browser_task`)
that handles the long tail of browser work, complemented by a small set
of narrow fast-path specialists where a structured typed interface pays
for itself. Site-specific code is the exception, not the scaling path
(see §5).

Foragent is a standalone open-source project under Marimer LLC. RockBot
is its first user, but the project is designed to be generally useful
to anyone building agentic systems on .NET that need a self-hosted
browser worker.

---

## 2. Problem statement

Agents that need to interact with the web today have several poor options:

1. **Use a browser MCP server** (e.g. Microsoft's `playwright/mcp`) — works,
   but operates at the level of individual browser primitives (click,
   navigate, extract). The calling agent ends up doing all the
   selector-resolution, retry, and session-management reasoning itself,
   which is expensive in tokens and brittle in practice.

2. **Use a SaaS browser-agent service** (Browserbase, Skyvern, Browser Use)
   — turnkey but cloud-only, opinionated, often Python or Node, and
   requires sending credentials and session data to a third party.

3. **Build browser automation directly into the primary agent** —
   couples DOM-level reasoning to the primary agent's context window,
   forces every retry loop through expensive reasoning tiers, and creates
   a much wider blast radius for prompt-injection attacks.

There is a gap in the ecosystem for a **self-hosted, .NET-native browser
agent that any MCP client can call** and that operates at the right abstraction level (task-level
capabilities, not raw browser primitives) while handling credentials,
sessions, retries, and 2FA properly.

Foragent fills that gap.

---

## 3. Architecture

### 3.1 High-level shape

```
┌─────────────────────┐  MCP (streamable  ┌──────────────────────────────────┐
│ Calling agent       │  HTTP, /mcp)      │ Foragent                         │
│ (RockBot, Claude    │◄────────────────►│  tools: browser_task,            │
│  Code, aggregator…) │  tools/call,      │   learn_form_schema,             │
└──────────┬──────────┘  tasks, progress, │   execute_form_batch             │
           │             elicitation      │  ┌────────────────────────────┐  │
           │                              │  │ Microsoft.Playwright NuGet │  │
           │ takeover URL                 │  └─────────────┬──────────────┘  │
           ▼ (URL elicitation)            │                ▼                 │
┌─────────────────────┐   live view /    │  ┌────────────────────────────┐  │
│ Human, in a browser │◄────────────────►│  │ Chromium (subprocess)      │  │
│                     │   input (§5.7)    │  └────────────────────────────┘  │
└─────────────────────┘                   └──────────────────────────────────┘
                                                   │
                                                   ▼
                                          ┌──────────────────┐
                                          │ Credential broker│
                                          │ (pluggable: k8s  │
                                          │  secrets, Vault, │
                                          │  Azure KV, etc.) │
                                          └──────────────────┘
```

A calling agent (any MCP client; RockBot is the first one) calls one of
Foragent's tools. Foragent's planner interprets the call, spins up an
isolated browser context, executes the work using Microsoft.Playwright,
and returns a structured result. Long calls run as MCP tasks with
progress notifications. Credentials are resolved by reference through a
pluggable broker — the calling agent never sees credential values. When
a step needs a human (a login, captcha or 2FA challenge, or approval of
a consequential action), Foragent asks through MCP elicitation; for a
takeover, the elicitation is a URL to a live view of Foragent's own
browser, so the human's password never passes through the caller. The
live view is served by Foragent itself, next to `/mcp`, at
`/takeover/{token}` (a page, a WebSocket for frames and input, and a
completion endpoint), on the public base URL the operator configures.

### 3.2 Why a dedicated agent rather than direct MCP usage

**Rejected approach:** Have RockBot's primary agent call Microsoft's
`playwright/mcp` container directly.

**Reasons rejected:**

- Operates at the wrong abstraction level. RockBot wants to say "post to
  Bluesky"; MCP exposes "click selector X." The translation work is
  itself agentic and shouldn't burn primary-agent reasoning tokens.
- Couples the primary agent's context to verbose accessibility trees.
- Forces every retry/recovery loop through the primary agent's expensive
  reasoning model.
- No clean home for credential brokering, session persistence, or
  human-in-the-loop 2FA.

**Chosen approach:** A dedicated browser agent that owns the "how" of
browser automation, exposing task-level tools ("do this browser task,"
"learn this form," "submit these rows") to its callers. The calling agent
reasons about *what* it wants done; Foragent reasons about *how* to do
it.

This still holds in v0.3. Foragent is served over MCP (§3.3), but it is
**not** a Playwright MCP server: the tools stay task-level, and the page
loop, aria snapshots and credentials stay inside Foragent. Only the
transport changed.

### 3.3 Why MCP (and why no longer A2A)

v0.1–v0.2 chose A2A because it offered things MCP then lacked. Each of
those reasons now has an MCP equivalent:

| v0.2 reason for A2A | MCP equivalent |
|---|---|
| Task lifecycle for long-running jobs | MCP tasks (the Tasks extension): a call runs in the background and the caller polls or is notified. RockBot runs them as background tasks. |
| Asynchronous progress updates | Progress notifications on the call's progress token. |
| `input-required` for 2FA (§6.6) | Elicitation: form mode for a confirmation, URL mode for a takeover; MRTR for plain calls. RockBot renders elicitations as user forms. |
| Negotiation ("no Bluesky credential — try Mastodon?") | A structured tool result or an elicitation. |
| Capability advertisement via agent cards | `tools/list` with input/output schemas and annotations; the credential-id catalog (§6.4) as an MCP resource. |
| Tenant identity (open question #5) | MCP authorization: an API key now, MCP OAuth later (§7.5). |

MCP also brings two things A2A didn't:

- **A richer caller.** RockBot's MCP bridge has lazy typed tools,
  elicitation hand-back, background tasks, resource watches, argument
  guards and a consequential-action gate. Its A2A path has none of these.
- **More callers.** Claude Code, the MCP aggregator and any other MCP
  client can use Foragent without a bespoke integration.

**Annotations drive the caller's gate.** RockBot's bridge treats every
tool without `readOnlyHint: true` as side-effecting and routes it through
its consequential-action gate. So `browser_task` and `execute_form_batch`
are annotated `readOnlyHint: false, destructiveHint: true`, and only
`learn_form_schema`, which navigates and scans but never submits, claims
`readOnlyHint: true`.

**A2A is dropped**, not kept alongside. One transport means one surface
to secure and test. RockBot's A2A path keeps its live coverage through
SocialAgent, so nothing is lost there.

### 3.4 Why Microsoft.Playwright (NuGet) rather than a separate Playwright MCP container

**Rejected approach:** Have Foragent invoke `mcr.microsoft.com/playwright/mcp`
as a sidecar container per task.

**Reasons rejected:**

- Adds a layer (MCP marshaling, container orchestration) between Foragent
  and the browser for no benefit, since Foragent is the only consumer.
- Higher latency per browser action (JSON over MCP transport vs.
  in-process method calls).
- More moving parts to deploy and debug.
- MCP exposes a curated subset of Playwright's API; direct library access
  gives full surface (network interception, fine-grained sync,
  storage state export).
- No native .NET ergonomics — string-bag JSON instead of typed APIs.

**Chosen approach:** Foragent's container ships with both the agent code
and the Playwright browser binaries, using `mcr.microsoft.com/playwright/dotnet`
as the base image. The agent process calls Microsoft.Playwright directly.

### 3.5 Browser instance model

- **One shared browser instance per Foragent process**, with a fresh
  `BrowserContext` per tool call.
- Browser contexts are isolated: each gets its own cookies, storage,
  cache, and origin. Cross-task contamination is impossible.
- Contexts are disposed aggressively when tasks complete.
- For session reuse (avoiding repeated logins), `storageState` is
  exported, persisted as a credential-class secret via the broker, and
  re-imported on subsequent tasks.

**Bounded hold (v0.3, replaces decision #20).** A takeover (§6.6) or a
confirmation (§5.7) means holding a `BrowserContext` open while a human
responds. That is allowed, within bounds:

- **Hold timeout.** A context waits at most `HoldTimeout` (default 10
  minutes, configurable). On timeout the task fails with a *resumable*
  result rather than a bare error.
- **State saved first.** Before waiting, Foragent exports the context's
  `storageState`, so a context that times out or is evicted can be
  resumed from it by a later call.
- **Cap per pod.** At most `MaxHeldContexts` contexts are held at once
  (Chromium memory, §3.6). A hold over the cap is refused with the same
  resumable result.
- **Short waits only.** The bounded hold covers in-task waits of minutes.
  Learn → review → execute (§5.5) stays as separate tool calls, because
  a review can take days.

**Resuming (step 11).** A timed-out or refused hold returns status
`suspended` (not an error) with a `sessionRef`: an opaque, 128-bit
random handle to the saved `storageState`. The caller passes it back as
the `sessionRef` argument of the same tool, and Foragent seeds the new
context with that state (cookies and local storage, not the open page),
so the planner starts again from the intent without logging in again.
Refs are tenant-scoped (another tenant's ref reads as unknown, the same
as an expired one), single-use (a resume consumes the ref), and live for
`SessionStateLifetime` (default 1 hour). The store is also capped by
count, per tenant (`MaxSessionStatesPerTenant`, default 8) and per pod
(`MaxSessionStates`, default 64); saving beyond a cap evicts the oldest.
The saved state is credential-class: never logged, never returned, only
its ref. It stays in an in-memory store, so a pod restart drops it like
an in-flight task (§3.6). The long-lived signed-in session per
credential is a separate, persistent store (§6.5). All of these are the `ForagentHold` config section. A call that
has no way to ask a human at all is answered `rejected` at once: it
takes no hold slot and saves no state, since a "retry later" could never
succeed.

### 3.6 Concurrency

- Foragent processes tool calls with one context each; the default
  deployment is one replica.
- The MCP task store is in memory, so a pod restart loses in-flight
  tasks; the caller sees a lost task and can retry. Running more than one
  replica needs a durable, shared task store.
- Horizontal scaling is by replica count, not in-pod concurrency.
  Browser contexts are isolated, but Chromium memory grows fast under
  concurrent load, and per-pod simplicity is worth more than in-pod
  parallelism for v1. Held contexts (§3.5) are capped per pod for the
  same reason.

### 3.7 LLM tier routing

Foragent uses the RockBot framework's `TieredChatClientRegistry`
(`RockBot.Llm`, exposed via `AddRockBotTieredChatClients`). The registry
provides three `IChatClient` instances — `Low`, `Balanced`, `High` —
and registers the `Balanced` client as the default `IChatClient`
singleton for consumers that inject without a tier hint.

- **Capabilities request a tier appropriate to the work.** The generalist
  planner loop (§5.2) targets `Balanced` for planning steps and may
  request `High` for recovery from ambiguous states or complex reasoning.
  Cheap structural operations (aria-snapshot summarization, extraction
  shaping) target `Low` when a Low model is meaningfully cheaper.
- **For v0.2 Foragent ships with one configured model.** Operators wire
  the same `IChatClient` into all three tiers; future cost-optimization
  upgrades swap models per-tier without touching capability code.
- **Consumers that inject `IChatClient` directly continue to work.** They
  transparently receive the `Balanced` client — the framework guarantees
  this. No capability is required to be tier-aware; it's an opt-in
  optimization surface.

Direct injection of a single `IChatClient` (as used by v0.1's
`ExtractStructuredDataCapability`) remains supported and backwards-
compatible with the tiered registration.

---

## 4. Project structure

Standalone open-source project under Marimer LLC. Independent of RockBot
(neither agent nor framework lives inside Foragent's repo), but depends on
the RockBot framework as a NuGet package.

### 4.1 Repository layout

```
Foragent/
├── .github/
│   ├── workflows/
│   │   └── ci.yml
│   └── copilot-instructions.md
├── src/
│   ├── Foragent.Agent/              -- MCP server host (executable)
│   ├── Foragent.Browser/            -- Playwright wrapper
│   ├── Foragent.Capabilities/       -- Task-level capability definitions
│   ├── Foragent.Credentials/        -- ICredentialBroker abstraction + in-memory broker
│   └── Foragent.Credentials.Kubernetes/ -- Kubernetes-Secrets broker + session store
├── tests/
│   ├── Foragent.Agent.Tests/
│   ├── Foragent.Browser.Tests/
│   └── Foragent.Integration.Tests/
├── samples/
│   └── Foragent.Sample.Console/     -- Minimal MCP client
├── docs/
│   ├── architecture.md
│   ├── capabilities.md
│   └── credentials.md
├── deploy/
│   ├── k8s/                         -- Sample manifests (namespaces, RBAC, NetworkPolicy)
│   └── rockbot-seed/                -- RockBot registration for the compose harness
├── Dockerfile
├── .gitignore
├── Foragent.sln
├── Directory.Build.props
├── Directory.Packages.props
├── LICENSE                           -- MIT
└── README.md
```

### 4.2 Project responsibilities

- **Foragent.Agent** — entry point. Hosts the MCP server (tools,
  resources, Tasks extension, API-key auth). Owns DI wiring,
  configuration and logging. Depends on RockBot framework NuGets for
  agent infrastructure (LLM tiers, skills, memory, dreams).
- **Foragent.Browser** — wraps Microsoft.Playwright. Owns browser and
  context lifecycle. Exposes a clean .NET API to the rest of the project
  so Playwright could theoretically be swapped later without rewriting
  the agent loop.
- **Foragent.Capabilities** — the task-level operations behind the MCP
  tools. Each capability is a small focused class with a typed input,
  a typed result and no transport types; the host maps it to a tool.
  This is the *product surface* of Foragent.
- **Foragent.Credentials** — `ICredentialBroker` abstraction plus a
  small set of built-in implementations (in-memory for dev, k8s secrets
  for prod). External users bring their own implementations for other
  secret stores.

### 4.3 Tech stack

- **.NET 10** (latest stable as of project start; track current LTS/STS)
- **C# latest language version**
- **Microsoft.Playwright** — browser automation
- **Microsoft.Extensions.AI** — LLM abstraction for internal agent reasoning
- **Microsoft.Extensions.Hosting** — host model
- **xUnit** — testing
- **ModelContextProtocol C# SDK** — MCP server (streamable HTTP) plus the
  Tasks extension
- **RockBot framework** — tier routing, skills, memory, dream loop
- **Base container image:** `mcr.microsoft.com/playwright/dotnet` (ships
  Chromium and dependencies)

### 4.4 Licensing

MIT license. Matches CSLA and the broader .NET OSS ecosystem.

---

## 5. Capability surface

The capability list is the product. Foragent's value is what verbs it
exposes as MCP tools, not what's inside.

### 5.1 Capability model

Foragent exposes capabilities at two tiers:

1. **Generalist.** One capability — `browser_task` — that accepts
   free-form intent plus optional URL and credential hints. Runs an
   LLM-in-the-loop planner over the browser primitives, using any
   learned site knowledge from the skills and memory stores (§5.6) as
   priming. This is the default surface — the thing most callers should
   invoke.
2. **Fast-path specialists.** A small set of narrow, structured
   capabilities that do one well-defined thing cheaply and
   deterministically. `learn_form_schema` and `execute_form_batch` are
   the specialists today. New specialists are added only when usage shows a
   consistent, high-volume pattern that benefits from a typed interface.

Most real callers are themselves LLM agents. They default to the
generalist. Specialists exist to keep deterministic, programmatic
callers cheap — not to proliferate.

### 5.2 Capability set (v0.3)

The three capabilities are MCP tools. Tool names use underscores (the
v0.2 A2A skill ids used hyphens).

| Tool | Tier | Annotations | Description |
|------|------|-------------|-------------|
| `browser_task` | Generalist | `readOnly: false`, `destructive: true`, `openWorld: true` | Given intent, allowed-hosts list and optional URL, credential id and budgets (`maxSteps` default 60/max 150, `maxSeconds` default 120/max 600; time waiting for a confirmation doesn't count), plan and drive the browser to fulfill the intent. Uses RockBot skills + memory as priming. Optional `confirm` (`always` default / `never`, §5.7) and `sessionRef` (resume a suspended run, §3.5). Returns `status` (`done` / `failed` / `incomplete` / `rejected` / `suspended`), `summary`, optional `result`, `steps`, `navigations` and `sessionRef` (set when suspended). |
| `learn_form_schema` | Specialist (phase 1) | `readOnly: true`, `destructive: false`, `idempotent: true`, `openWorld: true` | Given a URL, allowed hosts and optional form selector, introspect a form and return its schema — fields, types, dropdown dependencies, validation rules. Never submits. Persists the schema as a skill (§5.6) and returns it with the skill name. |
| `execute_form_batch` | Specialist (phase 3) | `readOnly: false`, `destructive: true`, `openWorld: true` | Given a learned schema (`schemaRef` or inline `schema`), rows and allowed hosts, submit the form once per row. Reports per-row progress, carrying each row's outcome. Default mode `abort-on-first`; `continue` attempts every row. Handles partial failure. Confirms once per batch before the first submission; optional `confirm` and `sessionRef` as for `browser_task`. Status `rejected` or `suspended` means no row was submitted (`pending` = every row). |

**Every tool:**

- validates its arguments against the same rules regardless of caller
  (mandatory allowlist §7.1, URL inside the allowlist, budget clamps);
- returns its typed result as both `structuredContent` (with an advertised
  `outputSchema`) and the same JSON as text, and reports caller-facing
  failures (bad input, unknown credential, form not found) as
  `isError: true` results rather than protocol errors;
- runs as an **MCP task** when the caller opts in (execution mode
  `optional`), and as a plain call otherwise;
- reports **progress notifications** — one per planner step for
  `browser_task` (action and target only, never typed text), and before
  and after each row for `execute_form_batch`;
- honours **cancellation** (`notifications/cancelled` for a plain call,
  task cancel for a task) through the call's cancellation token.

**Resources:**

| URI | Content |
|-----|---------|
| `foragent://credentials` | The credential-id catalog (§6.4): ids and kinds, never values. |
| `foragent://skills` | Site knowledge under `sites/`: primers, learned skills and form schemas, with `hasSchema` marking those usable as `schemaRef`. |
| `foragent://skills/{+name}` | One site skill's markdown content. |
| `foragent://schemas/{+name}` | A form schema saved by `learn_form_schema`. |

The v0.2 surface was the same three capabilities as A2A skills
(`browser-task`, `learn-form-schema`, `execute-form-batch`). The v0.1 `post-to-site`
capability was removed in step 7 once the seeded `bsky.app` skill +
`browser-task` covered it; the v0.1 `fetch-page-title` and v0.1
`extract-structured-data` specialists were removed in step 9 — the
generalist subsumes both at the cost of 2–3× tokens per call, which
is acceptable given zero deterministic high-volume callers today. The
v0.1 `monitor-page` and `fill-form` capabilities fold into `browser-task`
and do not ship as separate advertised skills either.

### 5.3 Capabilities explicitly out of scope (v1)

- Test automation (Playwright already does this).
- Raw browser primitive exposure (Microsoft's `@playwright/mcp` does
  this; Foragent operates one level up — task-shaped, not tool-shaped).
- Visual regression testing.
- Form-filling for sensitive financial transactions, account creation,
  or modifying security permissions (see §7.3).
- Multi-tab orchestration as a primary feature (may be used internally
  but not advertised).
- Code generation from browser traces (e.g. "generate a Playwright
  script that reproduces this"). Traces stay inside the learning
  substrate.

### 5.4 Capability design principles

- **Task-level, not action-level.** "Submit these rows to that form"
  is a capability; "click button" is not.
- **Clear contracts even for the generalist.** `browser_task`'s input
  shape is typed (intent, url?, credentialId?, allowedHosts, maxSteps?);
  only the *plan* inside is LLM-generated.
- **Return structured state, not narrative, when the caller needs to
  act on it.** A learned form schema is typed JSON, not prose. A
  submit-batch progress report is a typed status update, not a sentence.
- **Delegate to the learning substrate, don't reinvent it.** Site
  knowledge lives in RockBot skills + memory; the capability reads and
  writes, it does not own its own cache.
- **Credentials by reference.** Capabilities receive a credential id;
  the broker (§6) resolves inside the Foragent process.

### 5.5 Multi-phase flows

Many real browser tasks are multi-phase with human or caller-side
review between phases. The motivating example:

1. **Phase 1 — Learn.** Navigate to a form; introspect its fields and
   dynamic dependencies; return a schema to the caller.
2. **Review.** The caller (human via their own UI, or another agent)
   inspects the schema, decides whether to proceed, assembles input
   data, validates.
3. **Phase 2 — Execute.** Submit the form N times against the learned
   schema, streaming progress.

Foragent's role is Phase 1 and Phase 3. Phase 2 (review) is the
caller's responsibility — Foragent is not in the review loop.

To make this work:

- Phase-1 capabilities **return structured artifacts** (form schemas,
  extracted data, observed flow traces), not just status text.
- Phase-1 artifacts are **persisted in the learning substrate** (§5.6)
  and get an id the caller can reference in Phase 3.
- Phase-3 capabilities **accept a learned-artifact reference or inline
  artifact** as input, alongside per-invocation data.
- Phase-3 capabilities **report progress and handle partial failure** —
  not batch-atomic.

Over MCP these map to structured tool results (`structuredContent` with
an output schema), progress notifications, and the persisted skill name
the phase-1 result returns, which the caller passes back as `schemaRef`.

### 5.6 Learning substrate

Foragent uses the RockBot framework's existing persistence for learned
site knowledge, rather than building a Foragent-local store.

**What's used:**

- **`ISkillStore`** (file-backed, BM25 + optional semantic retrieval —
  `RockBot.Host.Abstractions` + `RockBot.Host.AgentMemoryExtensions.WithSkills()`).
  Stores site knowledge as markdown skills. Two origin categories:
  - **Human-authored skills** — operator-written primers for a site
    (e.g. `sites/bsky-app/overview`). Treated as priming hints for the
    generalist planner.
  - **Agent-learned skills** — written by the generalist on successful
    task completion (e.g. `sites/bsky-app/learned/login-flow`). Tagged
    with `metadata.source = "agent-learned"` and an importance score.
- **`ILongTermMemory`** (file-backed, BM25 + semantic —
  `WithLongTermMemory()`). Declarative observations that don't fit the
  procedural skill shape: failed attempts, site-version notes, ambient
  facts.

**Skill naming:** `sites/{host}/{phase-or-intent}` — e.g.
`sites/bsky-app/login`, `sites/bsky-app/compose-post`. Host segments are
sanitized (`.` → `-`) because RockBot 0.9's `FileSkillStore.ValidateName`
rejects dots; `bsky.app` becomes `bsky-app`. Allowlists and memory
categories keep the original dotted host. Hierarchical `/`
nesting is supported by the store. `seeAlso` links cross-reference
skills for the same site so retrieval surfaces a small knowledge
cluster, not one skill at a time.

**Retrieval at plan time:**

1. Capability computes a search query from task intent + target URL host.
2. Queries skill store and memory store in parallel, top-K by relevance.
3. Retrieved content becomes priming context for the LLM planner.
4. New observations surface as writes after the task completes.

**Structured artifacts (the form-schema case):**

Learned form schemas are typed JSON, not markdown. Skill store holds
markdown content. Resolution deferred to step 8; current options are
(A) embed JSON in a fenced code block inside a skill, re-parse on
retrieval, or (B) add a parallel Foragent-local typed store keyed by
skill id. Framework-feedback tracks this as a candidate
`ISkillStore.AttachedArtifacts` extension if the shape recurs.

### 5.7 Human-in-the-loop

There are three kinds of human involvement, and they are handled
differently.

**1. Review between phases — the caller's job.** Foragent returns
structured state at phase boundaries (§5.5) and does not wait for
review. The caller decides whether to proceed (human callers use their
own UI; agent callers decide programmatically), and each phase is a
separate tool call.

**2. Takeover — Foragent asks, in its own browser.** When the planner
hits a login wall, captcha, 2FA prompt, or anything else it can't safely
pass, it asks for a **human takeover**:

- Foragent raises a **URL-mode elicitation** whose URL is a live view of
  that task's browser context, served by Foragent (a CDP screencast with
  input forwarding).
- The human completes the step there, in Foragent's browser. The
  password, code or captcha answer is never typed into the caller, a
  model or a tool argument.
- The URL is **one-time, short-lived, and bound to the task and the
  caller**. It can't be reused or opened by another caller.
- On success Foragent exports `storageState` and saves it as a
  credential-class secret under the task's `credentialId` (§6.5), so later
  tasks with the same `credentialId` skip the login. The planner then
  re-snapshots and carries on.

**How the takeover works (step 12).** The planner has a
`request_takeover(reason)` tool. Its prompt says to call it for a
captcha, a 2FA prompt, a login wall it has no credential for, or anything
else it can't or shouldn't do itself, and never to ask for a password or
code. The call pauses the `maxSeconds` budget, like `confirm`, and goes
through the takeover gate, the confirmation gate's twin: it takes a hold
slot, saves `storageState`, and registers the takeover.

- **The link.** `{Takeover:PublicBaseUrl}/takeover/{token}`. The token is
  a Data Protection token from an ephemeral key ring, time-limited to the
  hold timeout, that names the takeover and its tenant and caller. A
  restart voids every link along with the takeovers they point to. The
  link goes only into the elicitation's `url`, never into its message, a
  tool result, progress or a log.
- **The claim.** The first browser to *run the page* claims it: the
  page's script POSTs `/claim` (same-origin, JSON) and gets an HttpOnly,
  `SameSite=Strict` cookie (`Secure` on https), scoped to the takeover's
  path, that holds a 128-bit secret. Serving the page claims nothing, so a
  link-preview or safe-link scanner that fetches the URL first doesn't
  lock the human out. The WebSocket and the completion endpoint require
  the cookie and a same-origin `Origin`. Once claimed, a second browser
  gets 410, and a tampered, expired, unknown or ended token gets 404 with
  no detail.
  Responses carry `Cache-Control: no-store`, `Referrer-Policy: no-referrer`
  (the token is in the URL), `X-Frame-Options: DENY` and a nonce-based
  CSP.
- **The view.** A self-contained page: a canvas, the reason, the page's
  host, and two buttons, "Done" and "I can't do this". Over the WebSocket
  the server sends JPEG frames from a CDP screencast of the task's own
  page, acknowledged one at a time so a slow viewer gets fewer frames, not
  a backlog. The client sends mouse, wheel, key and text events, which
  Foragent replays with Playwright's mouse and keyboard. Navigation the
  human starts still goes through the context's allowlist route handler
  (§7.1), so they can't browse off-list. The screencast runs only while a
  viewer is connected. Input content is never logged. The frames show what
  the page shows, so a masked password field stays masked.
- **Completion.** The URL elicitation's answer is the human's consent to
  open the link, not the end of the takeover. "Done" or "I can't do this"
  in the page ends it. The two race: a task-mode human may open the link
  before their client reports the answer, so whichever comes first
  decides. After "Done" Foragent sends `notifications/elicitation/complete`
  on a best-effort basis, without waiting for it (on a stateless server it
  only reaches a client whose request stream is still open); the real
  signal is the tool call continuing.
- **Keep-alive.** On a plain MRTR call, the retry that brought the
  human's "accept" stays open until the takeover ends. Until a stateless
  server sends something on a request it sends no response headers, so an
  HTTP client's timeout (100 s by default) or a proxy's idle timeout would
  cancel it and the run with it. While the human works, Foragent sends a
  keep-alive on that request every `ForagentHold:KeepAliveInterval`
  (default 15 s): a progress notification when the request has a progress
  token, otherwise an info `notifications/message`.
- **Outcomes.** "Done" clears the planner's typed values and approvals,
  saves the session under the `credentialId` if there is one, and tells
  the planner to re-snapshot. A declined offer or "I can't do this" ends
  the task `rejected`. A client without URL-mode elicitation, or a server
  without `Takeover:PublicBaseUrl`, also ends it `rejected`, with a
  summary saying which. A timeout or a full pod ends it `suspended`, with a
  `sessionRef`, as for a confirmation. The live view closes and the link
  stops working on every path.
- **No fallback to a form.** A client that advertises form mode only
  (RockBot's bridge today) never gets the link in a form-mode
  elicitation. A form answer may come from a model, and the link would
  land in its context and logs. The one-time claim only helps if the human
  opens the link first.

**3. Confirmation before a consequential step — Foragent asks.** The
caller's gate (for RockBot, its consequential-action gate) only sees the
`browser_task` call, so it approves the *intent*. The irreversible
click — post, send, submit, delete — happens inside Foragent's loop,
after the caller has stopped looking. So Foragent asks itself before
that step:

- It raises a **form-mode elicitation** showing the concrete payload:
  the action, the target URL, and the text or form values, with secret
  values masked.
- **Approve** continues the step. **Reject**, decline, or a client that
  can't answer fails the task cleanly *without acting*.
- A per-call `confirm` policy controls this: `always` (the default) or
  `never`. `never` is honoured only for a caller whose authentication
  explicitly allows it (an `AllowConfirmNever` flag on its API-key
  entry); otherwise it is treated as `always`.
- `execute_form_batch` confirms once per batch (the first row plus the
  row count), not once per row.
- The prohibited list (§7.3) is absolute. Approval never unlocks a
  prohibited action.

**How `browser_task` decides what to confirm (step 11).** The planner has
a `confirm(ref, action, summary)` tool, and its system prompt tells it to
call it immediately before clicking anything that posts, sends, submits,
deletes or publishes. That rule is the primary control. `click` enforces
it as a backstop: it describes the target element (role, accessible name,
type, the form's method) and refuses a click that looks consequential —
a consequential verb in its name, or the submit control of a
`method=post` form — unless a matching approval exists. An approval is
one-shot and bound to the element's DOM identity (its `id`, or its
tag/position path), its name and the page, not to the ref, which may
name another element after a re-snapshot. Typing, navigating or any
other click cancels it, and an element that can't be inspected isn't
clicked. The payload the human sees is the action, the planner's
summary, the URL and the values typed on that page since the last
approved click, under their labels, with password and one-time-code
fields masked. A
narrow prohibited-name list (create account, sign up, buy, purchase,
pay, checkout, place order, transfer) is refused outright. The
heuristic is a backstop, not a guarantee: a false positive costs one
extra confirmation, a false negative falls back to the planner rule.

**How the elicitation travels.** In task mode, elicitation goes through
the task store (status `input_required`, answered with a task update) —
the path RockBot uses. A plain call on a client that supports MRTR gets
an `input_required` result with a sealed `requestState` and resumes when
retried with the answer. A client with neither gets a clean failure
(status `rejected`, with a summary saying how to call it instead).
Both takeover and confirmation hold a browser context while the human
responds, under the bounded hold of §3.5.

For the MRTR path, Foragent's server is stateless and the SDK's own MRTR
continuation needs a stateful transport, so Foragent parks the run
itself: it keeps running in the background, independent of the HTTP
request, and the `requestState` is a Data Protection token, time-limited
to the hold timeout plus a margin, that names the run and question and is
bound to the caller's tenant and the call's arguments. A tampered,
expired, other-tenant or other-arguments token gets an error and nothing
is done. A caller cancelling during a round cancels the run; between
rounds only the hold timeout applies.

---

## 6. Credential handling

### 6.1 Threat model

Browser automation has a much wider blast radius than other forms of
agent action:

- A browser session can authenticate to accounts, post publicly, make
  purchases.
- Credentials passed in plaintext to an agent end up in: the calling
  agent's LLM context (and thus model provider logs), tool-call
  arguments, structured logs, tracing spans.
- A prompt-injection attack on the calling agent (via, say, a malicious
  page scraped earlier) could exfiltrate any credentials that agent
  has been given.

The credential design must minimize the blast radius and ensure that
**the calling agent never sees credential values**.

### 6.2 Design

`ICredentialBroker` is the contract:

```csharp
public interface ICredentialBroker
{
    Task<CredentialReference> ResolveAsync(
        string tenantId,
        string credentialId,
        CancellationToken cancellationToken = default);
}
```

The calling agent passes a credential **identifier** (e.g.
`rockbot/social/bluesky-rocky`) as the tool's `credentialId` argument. Foragent's
broker resolves the identifier to actual credential values inside the
Foragent process. The values are used to authenticate the browser
session and never leave the process.

The `tenantId` is the authenticated caller's tenant, never a tool
argument. A broker resolves a credential only for the tenants it belongs
to (§7.5); for anyone else the id reads exactly like one that isn't
configured. The catalog (§6.4) is scoped the same way.

### 6.3 Built-in implementations

Ship at least two:

1. **In-memory broker** for development and testing. Loads from a local
   YAML or JSON file. Never used in production.
2. **Kubernetes secrets broker** for production homelab/cloud
   deployments. Uses a service account with read access to a specific
   namespace's secrets.

Out-of-the-box support for additional stores (Azure Key Vault, HashiCorp
Vault, AWS Secrets Manager) may be added but is not a v1 requirement.
External users implement `ICredentialBroker` for their own stores.

**As built (step 13).** `ForagentCredentials:Broker` picks the broker:
`InMemory` (the default; the `Credentials` config section) or
`Kubernetes`. The Kubernetes broker (`Foragent.Credentials.Kubernetes`)
reads every Secret labelled `foragent.dev/credential=true` in
`ForagentCredentials:Kubernetes:Namespace`. The Secret's `data` keys are
the credential's fields, kept as bytes; annotations carry the rest:
`foragent.dev/id` (defaults to the Secret's name, and may contain
slashes), `foragent.dev/kind` (default `username-password`),
`foragent.dev/tenants` and `foragent.dev/hosts` (comma-separated, the same
bindings as `Credentials:{id}:Tenants` and `:Hosts`). It needs only `get`
and `list` on that namespace. The list is cached for
`RefreshInterval` (30 s), so a new or rotated Secret needs no restart; a
failed refresh keeps the previous list. API errors name the namespace,
the Secret and the HTTP status only, since the client's own exception
carries the request body.

### 6.4 Credential bootstrapping

Foragent does not provide a UI or API for *adding* credentials. That is
out-of-band, handled through the user's normal secrets workflow
(kubectl, sealed-secrets, ArgoCD reconciliation, Vault UI, etc.).
Foragent only resolves credentials that already exist.

The agent can however report a *catalog of credential identifiers* it
has access to (without values), so a calling agent can say "I'd need
a Bluesky credential to do this and I don't see one configured — please
add one." In v0.3 the catalog is the MCP resource `foragent://credentials`
(ids and kinds only), backed by `ICredentialCatalog`.

### 6.5 Storage state and session persistence

Browser session state (cookies, localStorage, etc.) is treated as a
credential. After successful login — including a login the human
completed in a takeover (§5.7) — `storageState` is exported and saved
under the tenant and the task's `credentialId`. Subsequent
tasks load the stored session rather than re-authenticating, reducing
2FA challenges and login latency. A context held for a human (§3.5)
exports its `storageState` before waiting, so it can be resumed.

**As built (step 12).** Saved sessions live in an `IStorageStateStore`,
separate from the read-only `ICredentialBroker`:

- `browser_task` with a `credentialId` and no `sessionRef` loads the
  saved session for that tenant and id and seeds the new context with it.
  The planner is told so and checks whether it is already signed in. A
  `sessionRef` wins, because it is newer.
- The session is saved after a takeover completes and again when the task
  ends `done`, so an auto-login or a takeover isn't repeated next time.
  It is never saved after a failed or ended run.
- `learn_form_schema` and `execute_form_batch` load it too (read-only:
  they never log in, hand over the browser or save). A form behind a
  login is reached by signing in first with `browser_task` under the same
  `credentialId`.
- Two stores ship. The in-memory store is the default and the one tests
  use. The file store (`ForagentSessions:Path`, default `data/sessions`)
  keeps one file per tenant and id. The file name is the SHA-256 of both,
  so neither appears on disk. The content is a Data Protection-encrypted
  envelope whose tenant and id are checked on load, so a file copied onto
  another tenant's name reads as nothing. Writes go to a temp file and are
  moved into place. The key ring is at `ForagentSessions:KeysPath`
  (default `data/keys`). On Linux it is not encrypted at rest, so the
  files are only as safe as the volume.
- **Step 13** adds a Kubernetes store (`ForagentSessions:Store=Kubernetes`):
  one Secret per tenant and id in `ForagentSessions:Kubernetes:Namespace`,
  named `session-` plus the same hash, labelled
  `foragent.dev/session=true`, with the state in `data.state` and the
  tenant, id and save time in annotations that a load checks. It is not
  encrypted beyond what the cluster does for Secrets (enable encryption
  at rest in etcd). A state over about 900 KiB (a Secret holds 1 MiB) is
  not saved. The sample manifests (§7.2) give it a namespace of its own,
  so Foragent's write access there never reaches the credentials.
  `ForagentSessions:Store` is `File` by default when `Path` is set,
  `Memory` otherwise.
- An entry older than `ForagentSessions:MaxAge` (default 7 days) loads as
  nothing, so the planner logs in again. There is no proactive refresh.

### 6.6 Two-factor authentication

App passwords are preferred where available (Bluesky, Google).

When a real 2FA challenge occurs (v0.3):

- The planner asks for a **takeover** (§5.7): Foragent raises a URL-mode
  elicitation pointing at the live view of the task's browser.
- The calling agent shows the URL to the human, through whatever
  notification channel it uses.
- The human enters the code **in Foragent's browser**, not through the
  caller, so the code never passes through the caller's model or logs.
- Foragent persists the resulting session (§6.5) and resumes the task.

(v0.2 planned to carry the code back through A2A `input-required`. The
takeover keeps the code out of the caller entirely.)

**Logging in with a credential (step 12).** With a `credentialId`, the
planner gets a `fill_credential(ref, field)` tool, and its prompt lists
the credential's field names (never values). The tool types one field
into an input without the model seeing it: the value never appears in a
model message, a tool result, progress, the task result or a log (the
ref and field name are logged).

The tool is offered only when the **operator** has bound the credential
to where and for whom it may be typed: `Credentials:{id}:Hosts` (not
`*`) and `Credentials:{id}:Tenants`, each comma-separated or an array,
with the caller's tenant in the list. Neither comes from the caller. A
caller's own `allowedHosts` never decide where a secret is typed, or a
caller (or a prompt-injected agent driving it) could point the task at a
page it controls and have the value typed there. Since step 13 the
tenant binding is also the credential's namespace (§7.5), so another
tenant can't even resolve it; the check here stays as defense in depth.
Without both bindings the
planner is told the credential can't be typed, and signs in through a
takeover instead. Once offered, it refuses when:

- the page's host isn't in the credential's `Hosts`;
- the same holds for the field's own document: refs reach into iframes,
  so a field in a frame from another host (or an `about:` frame) is
  refused even on an allowed page;
- a non-identifier field (anything but `identifier`, `username`, `email`,
  `login`, `handle` and the like; so `password`, a PIN or a token) would
  go into an input whose type isn't `password`;
- the field is unknown (the message lists the valid names), or the
  element can't be inspected.

A filled field is recorded as a masked value for any later confirmation.
A "Log in" / "Sign in" submit on the page `fill_credential` just typed
into needs no confirmation, since signing in sends nothing on the user's
behalf. Any other consequential click still does. These are guards, not
guarantees: a hostile page on an allowed host could still steer the
planner to the wrong password field, which is why the host binding and
the password-only rule exist. Takeover is the fallback for a captcha, 2FA
or a login the credential can't complete.

TOTP secrets are **not** stored alongside passwords. Doing so defeats the
purpose of 2FA (a single-store breach exposes both factors). TOTP via the
broker is not implemented (§12); the takeover is the pattern for a code.

---

## 7. Security and safety

### 7.1 Domain allowlists

Every capability invocation — especially the generalist `browser_task`
(§5.2) — **must** carry an explicit allowed-hosts list. Empty list
**rejects** the task; there is no default-permissive mode.

Wildcards are supported to keep callers from having to enumerate every
subdomain:

- Exact host: `bsky.app`
- Subdomain wildcard: `*.example.com` (matches `foo.example.com`,
  `foo.bar.example.com`; does not match `example.com` itself — list
  both if both are desired).
- Fully unrestricted: `*` (explicit only; still callable, still logged).

Foragent refuses any navigation, fetch, or subframe load outside the
list before Playwright sees the URL. Per-tenant defaults (future, §7.5)
will let individual tasks inherit rather than list everything on every
call. Ad-hoc "navigate to whatever looks relevant" is explicitly not
supported — the generalist is powerful but bounded.

### 7.2 Network egress policies

In Kubernetes deployments, NetworkPolicy at the pod level should
restrict egress to allowlisted destinations. Foragent does not enforce
this itself but ships sample manifests demonstrating the pattern.

**As built (step 13).** `deploy/k8s/` holds plain manifests for
`kubectl apply`: three namespaces (`foragent` for the pod, its config
Secret and data volume; `foragent-credentials`, read-only to Foragent;
`foragent-sessions`, read-write), a service account with one Role in each
Secret namespace and none in its own, a one-replica `Recreate` deployment
(non-root, read-only root filesystem, a memory-backed `/dev/shm` for
Chromium), and a default-deny NetworkPolicy. Ingress is allowed from the
callers' namespaces and from the takeover proxy; egress to DNS, the API
server and ports 80/443 on the public internet, excluding private,
link-local (cloud metadata) and CGNAT ranges. NetworkPolicy matches IPs,
not host names, so it can't narrow egress to a task's sites; that needs an
FQDN-aware CNI policy, and the per-task allowlist (§7.1) remains the real
boundary. The takeover view (§5.7) is exposed on the tailnet only, at
`/takeover`, through the Tailscale operator.

### 7.3 Prohibited capabilities

Some browser actions are out of scope at the project level, regardless
of capability surface design:

- **Account creation on the user's behalf.** Users create accounts
  themselves.
- **Financial transactions** (purchases, transfers, trading).
- **Modifying security permissions or access controls** on accounts.

These align with broader agent-safety norms and avoid creating tools
that can do irreversible high-stakes actions without human confirmation.

### 7.4 Audit logging

Every task records:

- Caller identity (from MCP authentication)
- Capability invoked and parameters (allowlist, start host, credential
  id, budgets, row count — not free-text intent or field values)
- Domains navigated to
- Form submissions (with field names but not sensitive values)
- Completion status

Sensitive values (credential contents, form values for password fields)
are never logged. That includes the planner's own tool arguments: the
text it types and the page content it reads stay out of logs, including
the framework's tool-call logging.

### 7.5 Multi-tenant isolation

Tenant identity comes from the authenticated MCP caller, not from
request payloads. v0.3 authenticates with an API key (`X-Api-Key` or
`Authorization: Bearer`) that maps to a caller id and tenant id; MCP
OAuth replaces it later, with the same claims.

- MCP tasks are owned by the tenant that created them. Another tenant's
  `tasks/get`, `tasks/update` or `tasks/cancel` is answered as if the
  task didn't exist, so a task id is not a bearer secret.

- Browser contexts are per-task; cross-task contamination is impossible.
- Credential namespaces are per-tenant. A tenant's broker queries are
  scoped to its own credential namespace. **As built (step 13):** a
  credential's namespace is the list of tenants the operator bound it to
  (`Credentials:{id}:Tenants`, or the `foragent.dev/tenants` annotation).
  `ResolveAsync(tenantId, id)` and the catalog see only the caller's
  credentials, and another tenant's id reads exactly like an unknown one
  in every tool and in `foragent://credentials`. The match is exact
  (tenants that differ by case or separators are different tenants), a
  credential with no tenants belongs to no one, and `*` is not a
  wildcard. Credential ids stay global, so two tenants each needing a
  Bluesky credential use two ids. Saved sessions are keyed by tenant
  too (§6.5).
- Audit logs are per-tenant.

Multi-tenant from day one even if RockBot is the only initial tenant.
Designing for multi-tenant later is painful; designing for it and having
one tenant is easy.

---

## 8. Relationship to RockBot

### 8.1 RockBot is two things

- **RockBot the agent** — Rocky's personal AI agent (the running djinn
  instance).
- **RockBot the framework** — NuGet packages providing agent infrastructure
  (agent loop, tier routing, skills, memory, dream loop,
  Microsoft.Extensions.AI integration patterns).

Foragent depends on RockBot **the framework**, not RockBot **the agent**.
The dependency is a versioned NuGet reference.

### 8.2 Foragent as second framework consumer

Until Foragent, RockBot the agent has been the only consumer of the
RockBot framework. Foragent is the second.

This is valuable in itself:

- **Tests the framework's framework-ness.** Surfaces assumptions baked
  into the framework that aren't actually general — places where
  RockBot the agent's needs leaked into the framework abstractions.
- **Validates the value proposition.** If building Foragent on the
  framework is meaningfully easier than building it from scratch, the
  framework is doing its job.
- **Enables versioning discipline.** With one consumer, the framework
  can change anything. With two, breaking changes have real cost.
  Better to feel that pain at two consumers than at twenty.
- **Strengthens the "this is a framework" perception.** A framework with
  two diverse consumers reads more clearly as a framework than one with
  a single consumer.

### 8.3 Where Foragent will likely push on the framework

Areas where Foragent's needs will probably surface framework gaps:

- **Server-side primitives** — RockBot the agent has been more client
  than server. (v0.1–v0.2 pushed on A2A server primitives; v0.3 hosts an
  MCP server on the framework, as RockBot's own ResearchAgent does.)
- **Capability/skill declaration patterns** for agents with narrow,
  well-defined surfaces (vs. RockBot's broad personality-driven model).
- **Stateless or near-stateless agent topology** (vs. RockBot's rich
  per-user memory model).
- **Reactive task processing** (vs. RockBot's heartbeat/proactive patrol
  pattern). Foragent should be able to opt out of heartbeat cleanly.
- **Configuration and bootstrapping cost** for new agents on the
  framework — should be `AddRockBotAgent()` with sensible defaults, not
  hundreds of lines of DI wiring.

### 8.4 Discipline

When Foragent needs a framework feature that requires a framework change,
that change happens **in the framework repo**, ships as a new NuGet
version, and Foragent updates its dependency. Framework changes do not
happen as monkey-patches inside Foragent.

This is harder than the alternative but is the only way to actually
validate (rather than circumvent) the framework boundary.

---

## 9. Sequencing

Build order optimized to surface framework feedback early and to defer
hard design questions until usage forces them.

### 9.1 Milestones

**Steps 1–5 — shipped (v0.1):**

1. **Empty agent on RockBot framework.** `fetch-page-title` with no
   Playwright.
2. **Real Playwright integration for that capability.**
3. **Second capability** — `extract-structured-data` (Playwright + LLM).
4. **Credentials and `post-to-site` for Bluesky.** `ICredentialBroker`
   + `InMemoryCredentialBroker` + `BlueskySitePoster`.
5. **RockBot wired to Foragent via A2A.** Validation loop; RockBot
   becomes Foragent's first real user.

**Steps 6–9 — v0.2 sequence:**

6. **Baseline `browser-task` generalist.** LLM-in-the-loop planner built
   directly on `Microsoft.Playwright` NuGet (no MCP sidecar, no
   Stagehand — see Appendix A #16). Exposes a small `[AIFunction]`
   tool set — `snapshot`, `click`, `type`, `navigate`, `wait_for`,
   `done`, `fail` — through `IChatClient`. Uses `Page.AriaSnapshotAsync()`
   ref-annotated snapshots and `Page.Locator("aria-ref=eN")` for ref
   resolution. No learning substrate yet. Measure unaided success rate
   on a small curated benchmark. Goal: establish the floor before
   investing in priming.

7. **Wire RockBot skills + memory as priming.** Register `ISkillStore`
   + `ILongTermMemory` in Foragent's host. Retrieve relevant skills
   into planner context; write agent-learned skills on success. Seed
   one human-authored skill for `bsky.app`. Wire `IEmbeddingGenerator`
   for semantic retrieval. Remove `post-to-site` from the advertised
   skill list once `browser-task` + the learned bsky skill cover it.
   Goal: prove the framework's persistence is the right substrate;
   file issues if it isn't.

8. **`learn-form-schema` + `execute-form-batch`.** First explicit
   multi-phase capability pair. Structured JSON schema returned from
   phase 1, batch execution with streaming per-row progress in phase 2.
   Resolve open question #6 (how to persist typed JSON alongside
   markdown skills) in the deliverable.

9. **Deprecate subsumed specialists.** Reviewed whether `fetch-page-title`
   / `extract-structured-data` still paid their way vs. `browser-task` at
   equivalent cost. Both removed: `fetch-page-title` was a milestone-1
   smoke-test relic that `browser-task` subsumes trivially;
   `extract-structured-data` was functionally equivalent to a `browser-task`
   intent that asks for JSON in the `done.result` channel (cost delta
   ~2–3× tokens per call, zero deterministic high-volume callers today),
   and was out of spec on §7.1 mandatory allowlists. Advertised surface
   lands at `browser-task` + `learn-form-schema` + `execute-form-batch`.

**Steps 10–13 — v0.3 sequence (MarimerLLC/foragent#16):**

10. **MCP transport.** Serve the three capabilities as MCP tools
    (streamable HTTP at `/mcp`, Tasks extension, progress, annotations,
    structured output) with the credential catalog and site skills as
    resources and API-key auth. Capabilities become transport-neutral
    (typed input, `CapabilityOutcome<T>` result, `ITaskInteraction` for
    progress). Drop the A2A gateway, the RabbitMQ bus subscription and
    the A2A cancel registry; MCP cancellation replaces the registry.
    Upgrade to the current RockBot framework (0.19). Spec v0.3.
11. **Confirmation + bounded hold — shipped.** Foragent-side confirmation
    elicitation before consequential steps, with the `confirm` policy
    (§5.7): the planner's `confirm` tool with a click-side backstop in
    `browser_task`, one confirmation per batch in `execute_form_batch`.
    `HoldTimeout` / `MaxHeldContexts` and storage-state export before
    waits, with `suspended` results resumable by `sessionRef` (§3.5).
    Elicitation through the task store for tasks, and MRTR with a parked
    run for plain calls.
12. **Takeover + session persistence — shipped.** The planner's
    `request_takeover` tool opens a live view of the task's own browser
    (CDP screencast plus input forwarding) at `/takeover/{token}`, offered
    through a URL-mode elicitation and claimed by the first browser that
    runs the page (§5.7). Saved sessions per tenant and `credentialId` in a
    writable `IStorageStateStore` (in memory, or Data Protection-encrypted
    files), loaded by all three tools and refreshed after a takeover or a
    `done` run (§6.5). A `fill_credential(ref, field)` tool for auto-login,
    bound to the credential's hosts and to password inputs, with takeover
    as the fallback (§6.6). A client without URL-mode elicitation gets a
    clean `rejected`.
13. **Production readiness — shipped.** The Kubernetes-Secrets broker
    (§6.3) and a Secret-backed session store (§6.5), per-tenant
    credential namespaces (§7.5, MarimerLLC/foragent#20), sample deploy
    manifests with NetworkPolicy egress limits (§7.2), and a secret-leak
    test sweep: credential values, typed secrets, form secret values and
    session cookies are searched for in every MCP body, log record (all
    levels), trace and file Foragent writes, over the MCP test harness
    and over the real host with real Chromium and a fake model.

Each milestone produces framework feedback. Capture it in
`docs/framework-feedback.md` — some will be small ergonomic fixes; some
may be "the framework should really have a concept of X."

### 9.2 What is explicitly out of scope for v1

- Container packaging beyond a single working Dockerfile.
- Helm charts and production k8s manifests (step 13 ships *sample*
  manifests, §7.2).
- KEDA autoscaling integration.
- Multi-tenant credential broker UIs.
- Browser pool management (single shared Chromium per pod — §3.5).
- Non-browser automation (desktop, mobile, API-only flows).

(The v0.1 "no Stagehand-style natural-language-to-action layers" item
is deliberately removed. v0.2's `browser-task` *is* that layer, built
natively on Playwright NuGet — see Appendix A #16.)

---

## 10. Distribution and operating model

### 10.1 Initial mode

Personal infrastructure that happens to be public. Low maintenance
burden, no community obligations, built primarily for RockBot, others
use at their own risk.

### 10.2 Possible future modes

- **Lightweight community project** — accepting issues and PRs, semantic
  versioning, basic docs, no enterprise support promises.
- **Real product** (CSLA-shaped) — community, samples, conference talks,
  stable releases, support obligations.

Decision to advance to the next mode happens after at least six months
of personal usage and is based on actual demand, not aspiration.

### 10.3 Distribution channels

- **GitHub** (https://github.com/MarimerLLC/Foragent) — primary repo,
  issues, releases.
- **NuGet** — `Foragent.*` packages, published once the project actually
  works end-to-end. No placeholder packages.
- **Docker Hub or GHCR** — container images for the deployable agent,
  published alongside NuGet.
- **Project site** — `foragent.dev` (primary) and `foragent.net`
  (secondary). Both should be registered to prevent collision.

---

## 11. Naming rationale

The name **Foragent** is a portmanteau of **forage** and **agent**.

- Captures the verb: an agent that goes out into wild territory to find
  and gather what's needed.
- Self-explaining: developers parse "foraging agent" immediately.
- Distinctive: not a real English word, no collision with existing
  concepts or projects.
- Works as both noun ("the Foragent service") and verb ("send a
  foragent to fetch that page").
- Pairs with RockBot without confusion — different vibe (functional vs.
  personality-driven), different naming family.

Domains `foragent.dev` and `foragent.net` are both available at
reasonable prices; both should be registered. The `.net` TLD has the
useful double meaning of being both a generic TLD and the platform
identifier for .NET.

---

## 12. Open questions

These are real design questions deferred until usage forces an answer.

1. ~~Internal LLM selection and tier routing.~~ **Closed** in v0.2
   §3.7 — Foragent uses RockBot's `TieredChatClientRegistry`; ships
   with one model aliased across tiers; capabilities are tier-aware.
2. ~~Stagehand-equivalent for .NET.~~ **Closed** in v0.2 — built
   natively on `Microsoft.Playwright` NuGet; no Stagehand port, no
   `@playwright/mcp` sidecar. See Appendix A #16.
3. **Storage state encryption at rest.** Storage state is sensitive but
   not as sensitive as raw credentials. Does it need stronger protection
   than the credential broker provides, or is broker-level fine?
   *Step 12:* the file store encrypts each entry with Data Protection, but
   its key ring sits unencrypted on the same volume, so the protection is
   the volume's. *Step 13:* the Kubernetes store keeps sessions as
   Secrets in their own namespace, so they get the cluster's secret
   handling (RBAC, and etcd encryption at rest if enabled), the same as
   credentials. Still open whether that is enough.
4. **Capability versioning.** When a capability's contract changes, how
   is that signalled to callers? In v0.3 the tool's input and output
   schemas are the contract, and MCP clients re-read them through
   `tools/list` (and `notifications/tools/list_changed`). An incompatible
   change gets a new tool name. Defer anything more until a tool actually
   needs to change shape.
5. ~~Tenant identity model.~~ **Closed** in v0.3 §7.5 — tenant identity
   comes from MCP authentication (API key now, MCP OAuth later), never
   from tool arguments.
6. **Structured artifacts in `ISkillStore`.** Learned form schemas
   (§5.6) are typed JSON; skills store markdown. Stretch the skill
   shape (fenced JSON, re-parse on retrieval) or add a parallel
   Foragent-local typed store keyed by skill id? Decide at step 8.
7. **Per-task budget.** How do we cap an LLM-in-the-loop task — max
   steps, max tokens, wall-clock, cost? Proposed defaults:
   `maxSteps=30`, `maxSeconds=120`, caller can raise within bounds.
   Needed by step 6.
8. **Retry and failure semantics for batches.** In `execute-form-batch`,
   is a row failure fatal or per-row? How are partial results streamed?
   Needed by step 8.
9. **TOTP.** Stays unsupported after step 12: a 2FA code is entered by a
   human in a takeover (§6.6). Revisit only if an unattended caller needs
   2FA and accepts the single-store risk.

---

## Appendix A — Decisions log

Brief record of decisions made during design discussion, in case any
need to be revisited.

| # | Decision | Rationale |
|---|----------|-----------|
| 1 | Use Playwright via NuGet, not via MCP server container | Direct library access, native .NET ergonomics, lower latency, fewer moving parts. |
| 2 | Build as a dedicated agent, not as RockBot internals | Right abstraction level, cleaner credential blast radius, reusable beyond RockBot, validates RockBot framework. |
| 3 | ~~Use A2A protocol, not custom protocol~~ **Superseded by #21 (v0.3).** | A2A's task lifecycle (working / input-required / completed) mapped cleanly to long-running browser tasks; RockBot supported A2A 1.0-preview. MCP now covers each reason (§3.3). |
| 4 | One shared browser instance, fresh BrowserContext per task | Faster than browser-per-task, cleaner than persistent contexts, isolation guarantees come from BrowserContext design. |
| 5 | Few concurrent tasks per pod, one replica by default; scale horizontally. (v0.2 wording: "one A2A task per pod".) | Simpler than in-pod concurrency. v0.3's in-memory MCP task store ties tasks to one replica; more replicas need a shared store (§3.6). |
| 6 | Standalone project, separate from RockBot repo | Forces clean API boundary; validates RockBot as a framework rather than a single-app codebase. |
| 7 | Foragent depends on RockBot framework via versioned NuGet | Forces real release discipline on the framework side. |
| 8 | Credentials by reference, never by value | Calling agent never sees credential contents; minimizes blast radius from prompt injection or log exfiltration. |
| 9 | ICredentialBroker is pluggable; ship in-memory + k8s-secrets. **Step 13:** the Kubernetes broker reads labelled Secrets in one namespace, with id, kind, hosts and tenants as annotations, in its own package so the core doesn't take the Kubernetes client. | Most users want different secret stores; abstraction lets them bring their own. |
| 10 | Storage state persisted as credential-class secret. **Step 12:** in a writable `IStorageStateStore` keyed by tenant and `credentialId` (in memory, or Data Protection-encrypted files), not through the read-only broker. **Step 13:** a Kubernetes store keeps each session as a Secret in a namespace of its own. | Avoids repeated logins and 2FA challenges; same security model as raw credentials. A separate store keeps `ICredentialBroker` read-only, so backends that can't be written to still work. |
| 11 | 2FA handled by a human in the loop, not stored TOTP. **Amended in v0.3:** the human completes the step in a takeover of Foragent's browser (#24), not by passing the code through the caller via `input-required`. **Step 12:** passwords are typed by a `fill_credential` tool the model calls by field name, bound to the credential's hosts and to password inputs; takeover is the fallback. | Storing TOTP defeats 2FA; human-in-loop preserves the security property. The takeover also keeps the code out of the caller's model and logs. |
| 12 | Multi-tenant from day one, even with one tenant. **Step 13:** credential resolution and the catalog are tenant-scoped (#26). | Designing for multi-tenant later is painful; designing for it and having one tenant is easy. |
| 13 | MIT license | Matches CSLA and the broader .NET OSS ecosystem. |
| 14 | .NET 10, C# latest | Current stable .NET as of project start. |
| 15 | Name: Foragent | Distinctive, self-explaining, available domains, no dev-tools collision. |
| 16 | Build generalist `browser-task` on Microsoft.Playwright NuGet directly — no Stagehand port, no `@playwright/mcp` sidecar | Ref-annotated aria snapshots and `aria-ref=eN` locator resolution are Playwright features, not MCP-exclusive. `[AIFunction]` tool wrapping over `IChatClient` gives MCP-equivalent function-calling in-process. Keeps credential boundary (§6.1) clean and preserves v0.1 decision #1. |
| 17 | Use RockBot's `TieredChatClientRegistry` (Low/Balanced/High) with Balanced as the injected default | Future cost-optimization can route cheaper classes of work (extraction, snapshot summarization) to Low without capability rewrites. v0.2 ships with one model aliased across tiers. |
| 18 | Allowlists are mandatory per-task with wildcard support (`*.example.com`, `*`) | Generalist LLM-in-the-loop planner has much wider blast radius than fixed-flow specialists; empty list must reject. Wildcards keep callers from enumerating subdomains. |
| 19 | Learned site knowledge lives in RockBot's `ISkillStore` + `ILongTermMemory`, not a Foragent-local store | Framework-owned persistence is already packable, DI-registerable, and has BM25+semantic hybrid retrieval with importance weighting. Building parallel infrastructure would be duplicate work and would miss the framework-validation goal (§8). |
| 20 | Multi-phase flows (learn → review → execute) are expressed as separate tool calls, not one long-running task waiting for input. **Amended in v0.3:** the "never hold a context across a human wait" part is superseded by the bounded hold (#25); separate calls for review still stand. | Review gates are the caller's concern and can take days; holding browser state that long breaks the one-context-per-task model (§3.5). Takeover and confirmation are short in-task waits, bounded by #25. |
| 21 | Serve Foragent over MCP (streamable HTTP + Tasks extension), and drop A2A | Every reason for A2A (#3) now has an MCP equivalent (§3.3). RockBot's MCP bridge is far more capable than its A2A path, and any MCP client can call Foragent. Tools stay task-level (#2, §3.2) — this is a transport change, not a move to a Playwright MCP server. |
| 22 | Tool annotations drive the caller's gate: `browser_task` and `execute_form_batch` never claim `readOnlyHint: true` | RockBot's bridge routes any tool without `readOnlyHint: true` through its consequential-action gate. Claiming read-only on a tool that can post or submit would skip it. |
| 23 | Foragent confirms consequential steps itself, with a per-call `confirm` policy (`always` default; `never` only for callers explicitly allowed). Step 11: the planner calls a `confirm` tool before a consequential click, and `click` refuses one the classifier flags without a fresh approval. | The caller's gate approves the intent of the `browser_task` call; the irreversible click happens later inside Foragent's loop. Only Foragent sees the concrete payload at that moment. The planner rule is the control; the click-side check is a backstop. §7.3 stays absolute. |
| 24 | Login, captcha and 2FA walls are handled by a URL-mode elicitation to a takeover of Foragent's own browser. **Step 12:** the link is claimed by the first browser that runs the page (its script POSTs a claim and gets an HttpOnly, SameSite=Strict cookie; a plain GET, such as a link preview, claims nothing); a client without URL-mode elicitation gets `rejected`, never a form-mode fallback carrying the link. | The human's password or code goes straight into Foragent's browser, never through the caller, a model or a tool argument. The one-time URL is bound to the task and caller. The resulting session is persisted (#10) so the takeover isn't repeated. A form answer may come from a model, so a link in a form would land in its context. |
| 25 | Bounded hold for in-task human waits: `HoldTimeout` (default 10 min), `MaxHeldContexts` per pod, `storageState` exported before waiting, resumable failure on timeout. Step 11: the resumable failure is status `suspended` with a tenant-scoped `sessionRef`, passed back as an argument. | Takeover and confirmation need a live context while a human responds. Bounding the wait keeps Chromium memory and isolation (§3.5–3.6) under control; saved state makes a timeout recoverable instead of lost. |
| 26 | Per-tenant credential namespaces: a credential belongs to the tenants the operator bound it to, and resolution and the catalog are scoped to the caller's tenant. Another tenant's id reads like an unknown id; no tenants means no one; `*` is not a wildcard; ids stay global. (Step 13, MarimerLLC/foragent#20.) | The step-12 tenant binding already said who a credential is for; making it the namespace needs no new config shape (env-var ids stay single-segment) and closes the existence oracle a tenant-unscoped catalog left open. Global ids keep the config flat; a tenant-prefixed shape can come later if tenants need the same id. |
| 27 | Kubernetes deployments use three namespaces: the pod, credential Secrets (read-only to Foragent) and saved-session Secrets (read-write). | Kubernetes RBAC grants Secret access per namespace, not per label, and `list` returns data. Separate namespaces are the only way to let Foragent write sessions without being able to change credentials or its own config. |
