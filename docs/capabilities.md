# Capabilities

Foragent exposes browser operations as task-level **MCP tools** (spec
v0.3 §5.2), served over streamable HTTP at `/mcp`. Callers say *what* to
do; Foragent handles the browser mechanics. It is not a Playwright MCP
server: the page loop, aria snapshots and credentials stay inside
Foragent.

## Connecting

- Endpoint: `POST /mcp` (MCP streamable HTTP, stateless).
- Auth: an API key, sent as `X-Api-Key: <key>` or
  `Authorization: Bearer <key>`. Keys are configured as
  `ApiKeys:{key}:CallerId` (optional `ApiKeys:{key}:TenantId`, and
  `ApiKeys:{key}:AllowConfirmNever`, below). The caller identity comes
  from the key, never from tool arguments (§7.5).
- Every tool runs as an **MCP task** when the client opts in (Tasks
  extension, execution mode `optional`), and as a plain call otherwise.
  A task belongs to the tenant whose key created it: `tasks/get`,
  `tasks/update` and `tasks/cancel` from any other key answer "task not
  found", so a leaked task id doesn't expose the result.
- Every tool reports **progress notifications** and honours cancellation.
- Results come back as `structuredContent` (each tool advertises an
  `outputSchema`) plus the same JSON as a text block. Caller-facing
  failures (bad input, unknown credential, no form found) are
  `isError: true` results with a plain-text explanation.

## Tools

| Tool | Annotations | Use for |
|------|-------------|---------|
| `browser_task` | `readOnlyHint: false`, `destructiveHint: true`, `openWorldHint: true` | Anything free-form: read or extract, multi-step navigation, fill and submit, post. |
| `learn_form_schema` | `readOnlyHint: true`, `destructiveHint: false`, `idempotentHint: true`, `openWorldHint: true` | Phase 1 of learn → review → execute: learn a form's structure without submitting. |
| `execute_form_batch` | `readOnlyHint: false`, `destructiveHint: true`, `openWorldHint: true` | Phase 3: submit many rows against a learned schema. |

The annotations are deliberate. RockBot's MCP bridge routes every tool
without `readOnlyHint: true` through its consequential-action gate, so
the two tools that can change the world never claim to be read-only
(spec Appendix A #22).

## Confirmation

The caller's gate approves the *call*. The irreversible step — the click
that posts, sends, submits or deletes, or a batch's first submission —
happens later inside Foragent, so Foragent asks the human itself first
(spec §5.7 item 3), showing the concrete payload: the action, a summary,
the page, and the values that will be sent (passwords and one-time codes
masked). The question is a form-mode elicitation with one required
choice, `decision`: `approve` or `reject`. Only an accepted `approve`
proceeds; reject, decline or cancel stops without acting.

How the question reaches the human depends on how the tool is called:

| Call | Confirmation |
|------|--------------|
| As an MCP task (`CallToolWithPollingAsync`, RockBot's bridge) | Through the task store: the task goes `input_required` and the client answers with a task update. |
| Plain call from a client that supports MRTR and elicitation | An `input_required` result with a sealed `requestState`; the client's retry carries the answer and the same run carries on. The run stays parked in Foragent between the two requests. |
| Anything else | No way to ask, so the step isn't done: status `rejected`, with a summary saying to call it as a task or from an elicitation-capable client. |

`confirm` argument (both consequential tools): `always` (default) or
`never`. `never` is honoured only for keys with
`ApiKeys:{key}:AllowConfirmNever = true`, for trusted callers that
confirm on their own side; for any other key it is logged and treated as
`always`. The prohibited list (§7.3: account creation, purchases,
payments, transfers) is refused regardless, approved or not.

**Bounded hold and resume.** While the human answers, the browser context
stays open, at most `ForagentHold:HoldTimeout` (default 10 minutes) and
for at most `ForagentHold:MaxHeldContexts` (default 4) contexts per pod.
Its cookies and storage are saved first. If nobody answers in time, or
the pod is already full, the result is status `suspended` with a
`sessionRef`: call the tool again with the same arguments plus
`sessionRef` to start again from the saved browser state (not the open
page). A `sessionRef` works once, lives for
`ForagentHold:SessionStateLifetime` (default 1 hour), and only for the
tenant that got it; Foragent keeps at most `MaxSessionStatesPerTenant`
(8) per tenant and `MaxSessionStates` (64) per pod, dropping the oldest.
An unknown, used, expired or other-tenant ref is the error "sessionRef
is unknown or expired; start the task again". The saved state itself is never
returned.

## Takeover

When `browser_task`'s planner hits a captcha, a 2FA prompt, a login wall
it has no credential for, or anything else it can't or shouldn't do, it
hands the browser to the human (spec §5.7 item 2). Foragent sends a
**URL-mode elicitation**: `mode: "url"`, a `url` pointing at
`{Takeover:PublicBaseUrl}/takeover/{token}`, an `elicitationId`, and a
message naming the reason and the page's host. The link is in `url`
only. The human opens it in their own browser and sees a live view of
Foragent's browser (a canvas with the page, mouse and keyboard
forwarded), does the step there, and presses **Done** (or **I can't do
this**).

- **Only clients that advertise URL mode get one.** An MCP SDK client that
  only sets an elicitation handler advertises form mode; ask for URL mode
  with `Capabilities.Elicitation = { Form = new(), Url = new() }` (the
  sample console does). A form-only client gets status `rejected`, with a
  summary saying so. The link is never sent in a form-mode elicitation.
- **Accept means "I'll open it."** The takeover ends when the human
  presses a button in the page, and Foragent then continues. Decline ends
  the task `rejected`; so does "I can't do this".
- **The link is a capability.** The first browser to run the page claims
  it (its script POSTs `/claim` and gets an HttpOnly, `SameSite=Strict`
  cookie, `Secure` on https); a second browser gets 410. A link-preview or
  safe-link scanner that only fetches the URL claims nothing. It expires with the hold, and dies when the takeover
  ends. Don't log it or show it to a model.
- **Same bounds as a confirmation.** It holds a context slot, the time
  doesn't count against `maxSeconds`, and a timeout or a full pod
  returns `suspended` with a `sessionRef`.
- **Long takeovers on a plain call.** The retry that carried "accept"
  stays open until the human is done. Foragent sends a keep-alive on it
  every `ForagentHold:KeepAliveInterval` (15 s): progress if the request
  has a progress token, else an info `notifications/message`, so an HTTP
  client or proxy timeout doesn't cancel it.
- **Form and URL mode are separate.** A client that advertises only
  `elicitation.url` can take over but isn't asked form-mode confirmations;
  those end `rejected` with guidance.
- **Unset `Takeover:PublicBaseUrl`** means no takeover: such a task ends
  `rejected` with a configuration hint, and Foragent logs a warning at
  startup. The URL must be reachable from the human's browser, with
  WebSocket upgrade, e.g. over Tailscale or an ingress.

As with confirmation, the elicitation travels through the task store in
task mode and as an MRTR `input_required` (input key `takeover`) on a
plain call. After **Done** Foragent sends
`notifications/elicitation/complete` best effort.

## Credentials and saved sessions

A `credentialId` does two things in `browser_task` (spec §6.5–6.6):

- **Auto-login.** The planner gets a `fill_credential(ref, field)` tool
  and is told the credential's field names, never its values. The value
  is typed into the page without passing through the model, results,
  progress or logs. It is offered only when the operator bound the
  credential to hosts (`Credentials:{id}:Hosts`, not `*`) and to the
  caller's tenant (`Credentials:{id}:Tenants`); otherwise the planner
  signs in through a takeover. Your `allowedHosts` never widen where it
  may be typed. It is refused on a host outside `Hosts`, checked for the
  page and for the field's own document, so a field in an iframe from
  another host is refused. A password (any field other than an identifier such as
  `identifier`, `username` or `email`) goes only into a `type=password`
  input. A "Log in" / "Sign in" click right after it needs no
  confirmation.
- **Session reuse.** After a takeover completes, and when the task ends
  `done`, the browser's cookies and storage are saved for the tenant and
  that id. The next call with the same id, from any of the three tools,
  starts with them, and the planner checks whether it is already signed
  in. A `sessionRef` takes precedence. `learn_form_schema` and
  `execute_form_batch` only read the saved session; sign in with
  `browser_task` first for a form behind a login.

Saved sessions are kept in memory unless `ForagentSessions:Path` is set
(appsettings defaults it to `data/sessions`). Then they are
Data Protection-encrypted files, keyed by a hash of tenant and id, with
the key ring at `ForagentSessions:KeysPath` (default `data/keys`). An
entry older than `ForagentSessions:MaxAge` (default 7 days) is ignored.

### Configuration

| Key | Default | Meaning |
|-----|---------|---------|
| `Takeover:PublicBaseUrl` | unset | Base URL of the takeover pages, as the human's browser reaches Foragent. Unset disables takeover. |
| `ForagentSessions:Path` | `data/sessions` (appsettings) | Directory for encrypted saved sessions; unset keeps them in memory. |
| `ForagentSessions:KeysPath` | `data/keys` | Data Protection key ring for the session files. Not encrypted at rest on Linux: protect the volume. |
| `ForagentSessions:MaxAge` | `7.00:00:00` | How long a saved session is reused. |
| `Credentials:{id}:Hosts` | unset | Hosts the credential may be typed into (not `*`). Unset: never typed. |
| `Credentials:{id}:Tenants` | unset | Tenants allowed to have it typed. Unset: never typed. |

### `browser_task`

Arguments:

| Name | Required | Notes |
|------|----------|-------|
| `intent` | yes | What to accomplish, in plain language. Include any value you want back. Never put secrets here. |
| `allowedHosts` | yes | Non-empty (§7.1). Exact hosts (`bsky.app`), subdomain wildcards (`*.example.com`, which doesn't match `example.com` itself), or `*`. Off-list navigations are aborted inside the browser context before Playwright issues the request. |
| `url` | no | Absolute http(s) start URL; must be inside `allowedHosts`. |
| `credentialId` | no | A credential **id** from `foragent://credentials`, never a value; another tenant's id is "not configured". Resolved inside Foragent: the planner can type its fields with `fill_credential`, and its saved session is loaded and refreshed. See [Credentials and saved sessions](#credentials-and-saved-sessions). |
| `maxSteps` | no | Default 60, ceiling 150. Enforced tool-side; once exhausted, planner tools return "call done or fail". |
| `maxSeconds` | no | Default 120, ceiling 600. Wall-clock, enforced with a linked cancellation token. Time spent waiting for a confirmation or a takeover doesn't count. |
| `confirm` | no | `always` (default) or `never` (honoured only for keys that allow it). See [Confirmation](#confirmation). |
| `sessionRef` | no | From a `suspended` result: resume from its saved browser state. |

Result:

```json
{
  "status": "done | failed | incomplete | rejected | suspended",
  "summary": "one-sentence human-readable result",
  "result": "optional value the intent asked for (e.g. JSON text)",
  "steps": 7,
  "navigations": ["https://host/path", "..."],
  "sessionRef": null
}
```

`incomplete` means the budget ran out before the planner called `done`
or `fail`. `rejected` means a consequential step or a takeover was
declined, or nobody could be asked; `suspended` means nobody answered or
finished in time, and `sessionRef` is set. For extraction, ask for JSON in the intent — e.g. `"Open
https://shop.example/p/42 and return {\"name\":..., \"price_usd\":...}
as JSON in the result field."` — the planner isn't schema-enforced, so
keep the target shape explicit.

Progress: one notification per planner step, e.g. `Step 3: click e12`,
`Step 4: type into e7`, `Step 5: fill credential into e8` or `Step 6:
request takeover`. Messages name the action and its target (URL host or
element ref), never typed text.

### `learn_form_schema`

Arguments: `url` and `allowedHosts` (required); `formSelector` (when the
page has more than one form), `credentialId` (loads its saved session,
for a form behind a login), `skillName` (defaults to
`sites/{host}/forms/{slug}`), `intent` (stored in the primer).

Navigates, scans the form deterministically (no LLM for structure), and
runs one LLM pass to infer field dependencies and a note — skipped when
the form has no select or radio fields. Never submits. Persists the
schema as a skill with a `schema.json` resource and returns:

```json
{ "status": "done", "skillName": "sites/example-com/forms/contact", "schema": { "version": 1, "url": "...", "fields": [ ... ] } }
```

Field `type`s are camelCase strings (`text`, `email`, `textArea`,
`select`, `radio`, `checkbox`, …) — the same shape `execute_form_batch`
accepts inline.

### `execute_form_batch`

Arguments: `rows` (array of objects keyed by the schema's field names)
and `allowedHosts` (required); exactly one of `schemaRef` (the
`skillName` from `learn_form_schema`) or `schema` (inline); `mode`
(`abort-on-first`, the default, or `continue`); `successIndicator` (a
CSS selector that appears only after a successful submit — the most
reliable success signal; without it, success means the URL changed);
`credentialId` (loads its saved session); `confirm` and `sessionRef` (as
for `browser_task`).

Before the first submission the batch is confirmed **once**: the form
URL, the submit control, the first row's values under the form's labels
(password fields masked) and the row count. If it isn't approved,
nothing is submitted: status `rejected` or `suspended`, `pending` equals
the row count, and `error` says why.

Row values may be strings, numbers or booleans; they are normalised to
strings. Required fields are checked before any navigation.

Result:

```json
{
  "status": "done | partial | failed | rejected | suspended",
  "mode": "abort-on-first",
  "successCount": 2, "failureCount": 0, "pending": 0,
  "rows": [ { "index": 0, "status": "success | validation-error | failed", "error": null } ],
  "error": null,
  "sessionRef": null
}
```

If the browser fails partway through, the result is still a normal
result, not an error: `rows` lists every row attempted, `pending` counts
the rest, and `error` says what stopped the batch. Retry only the pending
rows, because submissions can't be undone. Rows must be JSON objects; a
null or non-object row is rejected up front with its index.

Progress: `Submitting row N of M` before each row and `Row N of M:
<status>` after it, with `progress`/`total` counting rows. A caller that
loses the final result still knows which rows went through. Field values
never appear in progress messages or logs.

File uploads and multi-step wizards are out of scope.

## Resources

| URI | Content |
|-----|---------|
| `foragent://credentials` | `{"credentials":[{"id":"bluesky-rocky","kind":"username-password"}]}` — ids and kinds only, never values (§6.4), and only the calling tenant's credentials (§7.5). |
| `foragent://skills` | Site knowledge under `sites/`: name, summary, `hasSchema` (usable as `schemaRef`), and its resource URI. |
| `foragent://skills/{+name}` | One site skill's markdown, e.g. `foragent://skills/sites/bsky-app/login`. |
| `foragent://schemas/{+name}` | A saved form schema (`schema.json`). |

## Planner tool surface (inside `browser_task`)

Not exposed over MCP. These are `AIFunction`s the planner model calls in
process (spec Appendix A #16). Refs are Playwright aria-ref ids and are
valid only within the snapshot they came from.

- `snapshot()` — ref-annotated aria tree of the current page.
- `navigate(url)` — load a URL; host must be on the allowlist.
- `click(ref)` — click by ref. A click that looks consequential (a verb
  such as post, send, submit, delete, reply, share in the element's
  accessible name, or the submit control of a `method=post` form) is
  refused without a fresh `confirm` approval for that element; a
  prohibited one is always refused.
- `type(ref, text)` — fill by ref. Cancels any pending approval. Never
  for a password or code.
- `fill_credential(ref, field)` — only with a `credentialId`: type one
  credential field by name; bound to the credential's hosts and, for a
  password, to `type=password` inputs. Recorded masked.
- `request_takeover(reason)` — hand the browser to the human (see
  [Takeover](#takeover)). On "Done", the planner re-snapshots and
  carries on; any other outcome ends the task.
- `wait_for(ref, timeoutSeconds?)` — wait for visibility.
- `confirm(ref, action, summary)` — ask the human to approve the click
  on `ref`. An approval is one-shot, bound to the element itself (its
  DOM identity, so a re-snapshot that renumbers refs doesn't move it to
  another element), its name and the page; typing, navigating or another
  click cancels it. The payload lists the values typed on the page since
  the last approved click. Any
  other outcome ends the task, and every tool then answers "Task ended —
  stop".
- `done(summary, result?)` — mark complete.
- `fail(reason)` — mark failed.

## Removed capabilities

The project is pre-public, so no deprecation path was required:

- `post-to-site` — removed in step 7. `browser_task` + the seeded
  `sites/bsky-app/login` skill cover the use case.
- `fetch-page-title`, `extract-structured-data` — removed in step 9.
  `browser_task` produces the same results; `extract-structured-data`
  also lacked the mandatory allowlist (§7.1).
- The A2A skills `browser-task`, `learn-form-schema`,
  `execute-form-batch` — replaced in step 10 by the MCP tools above,
  with the same contracts.

## Design principles

- Capabilities operate at the task level, not at the DOM-operation level.
- Each tool call gets an isolated `BrowserContext` (spec §3.5).
- Per-task host allowlists are mandatory (spec §7.1).
- Credentials are passed by id; values are resolved inside Foragent and
  never appear in tool arguments, results, progress or logs (spec §6.1).
- Prohibited capabilities — account creation, financial transactions,
  modifying security permissions — are out of scope regardless of
  implementation ease (spec §7.3).
