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
  `ApiKeys:{key}:CallerId` (optional `ApiKeys:{key}:TenantId`). The
  caller identity comes from the key, never from tool arguments (§7.5).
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

### `browser_task`

Arguments:

| Name | Required | Notes |
|------|----------|-------|
| `intent` | yes | What to accomplish, in plain language. Include any value you want back. Never put secrets here. |
| `allowedHosts` | yes | Non-empty (§7.1). Exact hosts (`bsky.app`), subdomain wildcards (`*.example.com`, which doesn't match `example.com` itself), or `*`. Off-list navigations are aborted inside the browser context before Playwright issues the request. |
| `url` | no | Absolute http(s) start URL; must be inside `allowedHosts`. |
| `credentialId` | no | A credential **id** from `foragent://credentials`, never a value. Resolved inside Foragent; not yet consumed by the planner (step 12 uses it for session reuse). |
| `maxSteps` | no | Default 60, ceiling 150. Enforced tool-side; once exhausted, planner tools return "call done or fail". |
| `maxSeconds` | no | Default 120, ceiling 600. Wall-clock, enforced with a linked cancellation token. |

Result:

```json
{
  "status": "done | failed | incomplete",
  "summary": "one-sentence human-readable result",
  "result": "optional value the intent asked for (e.g. JSON text)",
  "steps": 7,
  "navigations": ["https://host/path", "..."]
}
```

`incomplete` means the budget ran out before the planner called `done`
or `fail`. For extraction, ask for JSON in the intent — e.g. `"Open
https://shop.example/p/42 and return {\"name\":..., \"price_usd\":...}
as JSON in the result field."` — the planner isn't schema-enforced, so
keep the target shape explicit.

Progress: one notification per planner step, e.g. `Step 3: click e12`
or `Step 4: type into e7`. Messages name the action and its target
(URL host or element ref), never typed text.

### `learn_form_schema`

Arguments: `url` and `allowedHosts` (required); `formSelector` (when the
page has more than one form), `credentialId`, `skillName` (defaults to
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
`credentialId`.

Row values may be strings, numbers or booleans; they are normalised to
strings. Required fields are checked before any navigation.

Result:

```json
{
  "status": "done | partial | failed",
  "mode": "abort-on-first",
  "successCount": 2, "failureCount": 0, "pending": 0,
  "rows": [ { "index": 0, "status": "success | validation-error | failed", "error": null } ],
  "error": null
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
| `foragent://credentials` | `{"credentials":[{"id":"bluesky-rocky","kind":"username-password"}]}` — ids and kinds only, never values (§6.4). |
| `foragent://skills` | Site knowledge under `sites/`: name, summary, `hasSchema` (usable as `schemaRef`), and its resource URI. |
| `foragent://skills/{+name}` | One site skill's markdown, e.g. `foragent://skills/sites/bsky-app/login`. |
| `foragent://schemas/{+name}` | A saved form schema (`schema.json`). |

## Planner tool surface (inside `browser_task`)

Not exposed over MCP. These are `AIFunction`s the planner model calls in
process (spec Appendix A #16). Refs are Playwright aria-ref ids and are
valid only within the snapshot they came from.

- `snapshot()` — ref-annotated aria tree of the current page.
- `navigate(url)` — load a URL; host must be on the allowlist.
- `click(ref)` — click by ref.
- `type(ref, text)` — fill by ref.
- `wait_for(ref, timeoutSeconds?)` — wait for visibility.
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
