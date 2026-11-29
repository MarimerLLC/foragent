# Foragent

> ⚠️ **Alpha quality — APIs will change without notice.** Foragent is
> implementing spec v0.3 (MCP transport) and is still pre-1.0; it is not
> yet publishing NuGet or Docker artifacts.

**Foragent** is a self-hosted browser agent for .NET, served as an
[MCP](https://modelcontextprotocol.io) server. It exposes task-level
browser tools so other agents — RockBot, Claude Code, any MCP client —
can delegate browser work rather than reasoning about DOM selectors,
login flows, or session management themselves.

Foragent is built on the [RockBot framework](https://github.com/MarimerLLC/rockbot)
and uses [Microsoft.Playwright](https://playwright.dev/dotnet/) for browser
automation.

Project site: [foragent.dev](https://foragent.dev)

## Build status

![CI](https://github.com/MarimerLLC/foragent/actions/workflows/ci.yml/badge.svg)

## What Foragent does

- Accepts browser tasks over MCP (streamable HTTP), as plain calls or
  as long-running MCP tasks with progress notifications
- Executes tasks in a real browser (Chromium via Playwright) with
  LLM-in-the-loop planning over ref-annotated aria snapshots
- Manages one shared browser per process with a fresh `BrowserContext`
  per task for isolation
- Keeps credentials inside the Foragent process — callers reference
  them by id, never by value
- Learns from successful tasks: persists reusable site skills and
  form schemas, consolidated by a daily dream pass

Tools today:

- `browser_task` — LLM-planned multi-step browser work under a host
  allowlist
- `learn_form_schema` — scan a form (without submitting) and persist a
  typed schema
- `execute_form_batch` — submit a batch of rows against a learned
  schema

Plus resources for the credential-id catalog (`foragent://credentials`)
and learned site knowledge (`foragent://skills`).

See [docs/capabilities.md](docs/capabilities.md) for the full contract.

## What Foragent is not

- Not a Playwright MCP server (Microsoft already ships one) — its tools
  are task-level; clicks and aria snapshots stay inside Foragent
- Not a test automation framework
- Not a general browser orchestration platform

## Getting started

The fastest path is the end-to-end dev harness at the repo root:

```bash
docker compose up --build
```

That brings up Foragent (MCP at `http://localhost:5210/mcp`, header
`X-Api-Key: rockbot-calls-foragent`) and a RockBot agent with Foragent
registered as an MCP server, plus RockBot's Blazor UI at
`http://localhost:8080`. To talk to Foragent directly:

```bash
FORAGENT_API_KEY=rockbot-calls-foragent \
  dotnet run --project samples/Foragent.Sample.Console -- http://localhost:5210/mcp
```

A curl-based smoke test is at the top of `docker-compose.yml`.

For local builds without Docker:

```bash
dotnet restore
dotnet build --configuration Release
dotnet test  --configuration Release
```

Target framework is **.NET 10**. Foragent requires an LLM — configure
`ForagentLlm:Endpoint`, `ModelId`, and `ApiKey` — and at least one API
key for callers (`ApiKeys:{key}:CallerId`). `dotnet run --project
src/Foragent.Agent` serves MCP at `http://localhost:5203/mcp`.

To run it in Kubernetes, see [deploy/k8s](deploy/k8s/README.md): sample
manifests with credentials from Kubernetes Secrets, per-tenant credential
namespaces, least-privilege RBAC and a NetworkPolicy.

## Documentation

- [Specification](docs/foragent-specification.md) — the governing
  design document (v0.3)
- [Architecture](docs/architecture.md) — how the pieces fit together
- [Capabilities](docs/capabilities.md) — the MCP tools and resources
- [Credentials](docs/credentials.md) — how credentials are modeled and
  resolved
- [Kubernetes deployment](deploy/k8s/README.md) — sample manifests

## Contributing

External code contributions are not yet open — see
[CONTRIBUTING.md](CONTRIBUTING.md). Bug reports and capability
suggestions via [issues](https://github.com/MarimerLLC/foragent/issues)
are welcome.

## License

MIT — see [LICENSE](LICENSE).
