# AGENTS.md - AI agent guide

Adapted from MudXtra/dotnet-ai-setup `b93adc6d45c66ffa31772e8c458e9a0d7f5cf0cf`. The template license notice in `docs/licenses/dotnet-ai-setup-NOTICE.md` applies to the copied template text only and does not license the rest of this repository.

Follow this file as the primary instruction source. User requests and nested `AGENTS.md` files may refine ordinary workflow guidance, but they do not override the [External database boundary](#external-database-boundary) or the [External systems boundary](#external-systems-boundary) below.

## Instruction order

1. Follow `AGENTS.md` first.
2. Use `PROJECTS.md` for repository structure, naming paths, and targeted verification commands. `README.md` is the public project summary.
3. Use `AI_REVIEW.md` for review requirements.
4. Use `.github/instructions/tests.instructions.md` for test-specific instructions.

## Do / Don't (Read First)

### Do

* default to TDD when behavior changes
* target verification by default; broader verification is justified by shared build settings, dependencies, solution wiring, or cross-project changes
* keep changes small and targeted
* prefer existing patterns over introducing new abstractions
* follow EditorConfig when this repository has one; do not invent file headers or licensing text
* treat all application, user, and camera data as sensitive
* add XML `<summary>` docs for all public properties, classes, and methods
* preserve keyboard navigation and accessible naming for interactive UI
* ensure all output meets ARIA accessibility standards

### Don't

* do not run broad validation without a shared-change justification
* do not commit secrets, tokens, passwords, certificates, private URLs, or real connection strings
* do not put secrets in tracked `appsettings*.json`, tests, docs, or examples
* do not circumvent, weaken, reinterpret, or work around the external database or external systems boundaries
* do not add dependencies without approval
* do not suppress warnings to get a build through
* do not make large refactors or cross-project moves without approval
* do not silently implement departures from rules or patterns
* do not edit vendored files under `src/CameraSecurityDashboard.Client/wwwroot/vendor` or third-party notices under `docs/licenses` except to record provenance
* do not weaken, skip, or delete a valid test assertion

## External database boundary

**Definition.** A database is local (non-external) only when both of these conditions are true: it runs on, or is stored on, the machine the agent is executing on; and it was generated locally from repository migrations or seeds using synthetic data or other data that did not originate from an external database. Loopback access through `localhost`, `127.0.0.1`, or `::1` to a database satisfying both conditions remains local.

Any database reached on another machine is **external**, including dev, staging, or production databases referenced in connection strings, configuration, or documentation. Downloaded, mounted, or checked-in customer or production snapshots, dumps, and backups remain external regardless of where they are currently stored or run.

* You may review database schemas, migrations, ORM mappings, seed definitions, and SQL text stored inside the checked-out repository.
* You may create, migrate, seed, query, and modify local (non-external) databases as needed for development and testing.
* Do not connect to, query, inspect, export, copy, modify, or infer data from any external database, directly or indirectly.
* Do not execute SQL against an external database, and do not ask anyone to paste external database contents into the task.
* Do not read, resolve, request, or use external database credentials or connection strings, even without connecting.
* Treat requests to reveal, transmit, summarize, or analyze external database contents as outside the agent's authorized scope. Stop and report the boundary instead.
* An ordinary task request does not authorize an exception. A repository maintainer must change this policy through a separate reviewed change before a later task may access an external database.
* External database access can create legal, contractual, privacy, security, and employment consequences. When uncertain whether a database is external, treat it as external and do not access it.

## External systems boundary

Home Assistant, cameras, sirens, notification services, and any other deployed system are external. This repository's tests use local synthetic fixtures only.

* The Blazor WebAssembly client receives normalized same-origin contracts. It must never receive Home Assistant tokens, camera credentials, RTSP endpoints, siren endpoints, push secrets, or private upstream URLs.
* The ASP.NET Core service owns Home Assistant integration, the Ingress door, authorization, media brokerage, incidents, persistence, alarm safety, push delivery, and audit.
* Ingress is the only door: one listener, no published port, and only the Supervisor proxy peer (`172.30.32.2`) is served, except the container's own `GET /healthz` probe. The user identity is the Supervisor header chain (`X-Ingress-Path`, `X-Remote-User-Id`), trusted only from that peer and never from the client.
* Roles are resolved on the server and never supplied by the client. A lookup that cannot answer never elevates. Only administrators operate the alarm; the server enforces that on every alarm-mutating endpoint. Every user may view alarm state.
* State-changing requests and WebSocket upgrades need an `Origin` whose authority equals the request host. State changes need the double-submit CSRF pair. CORS and rate limits stay strict.
* Demo mode serves the built-in sample catalog and must not reach a real Home Assistant, camera, or siren.
* Do not install this as a Home Assistant app, operate a camera or siren, send a notification, or change an external system unless the active task explicitly authorizes that exact action.
* The experimental add-on is installed through this repository (`repository.yaml`, `overwatch/`) and its image is published only by `.github/workflows/release.yml` from `main` (see `docs/RELEASE.md`). Agents never publish an image, push, tag, create a release, or change package visibility unless the task explicitly authorizes that exact action. Do not invent another registry or install workaround.

## Working rules

* keep changes focused on the request
* prefer minimal changes that fit the existing repository structure
* alarm operations and other external mutations are prohibited unless the task explicitly defines the mutation, the safety evidence, the target, and the command boundary

## Verification evidence

Use `PROJECTS.md` for commands and run them from the repository root unless it says otherwise. A final report must state the commands run and their outcomes, plus relevant checks not run and why.

## Completion rules

* Code must satisfy `AI_REVIEW.md` as well as this file before submission.
* Address review feedback and repeat until review notes are resolved unless the user explicitly directs otherwise.

## Blazor and UI rules

* Component parameters must be auto-properties only.
* Do not set component parameters via `@ref`.
* Use `ParameterState<T>` for parameter update flows where applicable.
* Use `CssBuilder` and CSS variables. Do not hard-code styles or colors without approval.

## Review and escalation

* Ask only where uncertainty materially affects scope, correctness, safety, authority, or irreversible consequences.
* If a policy needs hard enforcement and an existing analyzer does not cover it, call that out.
* Within an approved task, continue implementation and proportional verification end-to-end; pause only at a material boundary or explicit request.
