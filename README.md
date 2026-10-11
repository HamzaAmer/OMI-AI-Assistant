# JARVIS

**Current milestone: JARVIS DEVICE CONTROL v1 — applications** (on top of JARVIS v0.1, which is alive end to end)

- **Dynamic application discovery:** JARVIS finds the installed desktop applications itself (the Windows Start apps list, Start Menu shortcuts and a few built-in Windows apps), with no fixed allowlist and no disk scan. Uninstallers, help links and other noise are dropped; the catalog is cached, refreshed at startup and on a miss.
- **Natural app lookup:** "افتح Spotify", "open Discord", "vscode", "chrome": deterministic matching by exact or normalized name, aliases, then prefix or contains. If several apps match, JARVIS asks which one and never guesses.
- **Auto-launch of ordinary apps:** opening an installed ordinary application needs no approval. The model supplies only a name; the launch target comes from the trusted catalog. It still goes through the protected path: Policy (a standing low-risk grant, never a fake owner approval) → durable Audit Intent → Capability Runtime / PEP → Windows → Completion → Task closure.
- **Guarded termination:** closing an application always needs the owner's approval (local `[y/N]` or Telegram buttons). JARVIS finds the application's main process; it refuses JARVIS itself, system and protected processes, and several separate instances.
- **Safety:** no arbitrary executable paths, command lines or arguments from the model; shells, terminals, script interpreters and system-management tools (PowerShell, cmd, Windows Terminal, Registry Editor, Task Scheduler, policy and services tools, disk tools, elevated apps) are refused; every side effect still uses Policy/Audit/PEP.
- **Tools:** read-only `get_system_status`, `list_processes`, `is_process_running`, `list_fixed_drives`, `find_applications`, `list_installed_applications`, `is_application_running`; device actions `open_application` (low-risk) and `terminate_process` (approval). Local chat and Telegram behave the same.
- This is application control only, not full Windows control.

**JARVIS v0.1 — ALIVE** (working end to end)

- **Working interfaces:** local CLI (`status`, `tasks`), local natural-language chat (`chat`), and Telegram natural-language chat (`telegram`).
- **LLM providers:** Groq (default), Gemini, OpenRouter.
- **Working capabilities:** `get_system_status`, `list_processes`, `is_process_running`, `list_fixed_drives` (read-only); `open_application`, `terminate_process` (reversible, owner-approved).
- **Protected action path:** Owner Approval → Policy → Durable Audit Intent → Capability Runtime / PEP → Windows → Completion → Task Closure.
- **Telegram security:** numeric owner user ID only; durable one-time approvals; expiry; restart persistence; replay protection; typed text never counts as approval.
- **Development direction:** VERTICAL-SLICE PRODUCT DEVELOPMENT.

Architecture-first phase: **COMPLETE**. Current product-development mode: **VERTICAL SLICES**.

First real capability: **`GetSystemStatus`** (read-only, Windows). Current path: `Local Host → GetSystemStatus → Windows → Local Response`. Try it: `dotnet run --project src/Jarvis.Host -- status`.

Working now (local): a natural-language assistant. `dotnet run --project src/Jarvis.Host -- chat` talks to an LLM and lets it use an explicit Windows tool registry.

**LLM providers** (chosen by the Host; the Brain does not know which one is active, and the same system prompt, tools and approval rules apply). `JARVIS_LLM_PROVIDER` accepts `groq` (default), `gemini` or `openrouter`; anything else is a clear configuration error. Keys are never printed or committed.
- **Groq (default):** OpenAI-compatible API with tool calling. Key only from `GROQ_API_KEY`; model from `JARVIS_GROQ_MODEL` (default `openai/gpt-oss-120b`). The free tier caps tokens per minute, so a short rate-limit wait is honored once; otherwise the error is reported and the conversation continues.
- **Gemini:** Google Gemini Developer API with function calling. Key only from `GEMINI_API_KEY`; model from `JARVIS_GEMINI_MODEL` (default `gemini-flash-latest`).
- **OpenRouter:** key only from `OPENROUTER_API_KEY`; model from `JARVIS_LLM_MODEL` (default `openrouter/free`).

- Runnable Host, natural-language local chat (Arabic and English), session memory only.
- Tools: `get_system_status`, `list_processes`, `is_process_running`, `list_fixed_drives` (read-only, run automatically); `open_application` (allowlist: Notepad, Calculator, File Explorer) and `terminate_process` (by name only) are reversible and need the owner approval `[y/N]` for each call.
- Safety: the LLM never executes anything itself; the registry owns each tool safety class; the application, not the model, decides approval, and an approval is bound to the exact call and arguments. Destructive or high-risk capabilities are not implemented: no shell, PowerShell, arbitrary paths or PIDs, file writes, shutdown or registry access. System and critical processes, JARVIS itself and ambiguous targets are refused.

**Protected device actions (v0.1).** Reversible actions (`open_application`, `terminate_process`) no longer run from the Brain. After the owner approves the exact call, they follow the frozen Application path: Owner Approval → Application Policy (local-owner policy) → durable Audit Intent → Capability Runtime / PEP → Windows → Completion / Recovery. Approval is necessary but not sufficient: Policy and the Runtime check again. Read-only inspection tools stay lightweight direct tools. The Brain does not directly control Windows side effects, and it still references no Application, Core or Infrastructure code.

One-action protected device Tasks now close after a known terminal execution outcome: a succeeded action ends its Task as SUCCEEDED and a permanent failure as FAILED, using only Core rules, with the attempt ended and the executor released. An Unknown Outcome keeps its Task WAITING for Outcome Reconciliation, and transient or policy failures leave the Task open for retry. `dotnet run --project src/Jarvis.Host -- tasks` is a read-only report of stored Tasks (older Tasks from before closure stay as they were, and are not guessed at).

**Telegram (v0.1).** `dotnet run --project src/Jarvis.Host -- telegram` lets the owner talk to the SAME Brain, tool registry and protected execution path from Telegram (library: Telegram.Bot, long polling). Working interfaces: local CLI (`status`, `tasks`), local chat (`chat`, `[y/N]`), and Telegram chat (inline Approve / Deny buttons).

- Configuration only from `JARVIS_TELEGRAM_BOT_TOKEN` and `JARVIS_TELEGRAM_ALLOWED_USER_ID` (never printed or committed). The command fails clearly if either is missing or malformed.
- Authorization is the numeric Telegram user id of the owner in a private chat. Usernames are never used. Every other sender is silently ignored: no reply, no Brain turn, no tool, no machine information.
- Remote approvals are durable one-time records in the local SQLite file (`pending_approvals`): the exact tool, canonical arguments and fingerprint, owner id, creation and expiry time (10 minutes, enforced from the stored record, not from the message text), and state Pending / Approved / Denied / Expired. The button carries only an opaque approval id. A decision is recorded once by an atomic conditional update, so double taps, replays and expired or foreign taps do nothing. A pending approval survives a restart: approving it afterwards runs the stored call once, through the same registry tool and the same protected Application path, and reports the result. The Telegram adapter never touches Windows.
- Telegram messages are plain-language: the approval shows only what JARVIS wants to do, the same message is edited to the outcome (approved and done, denied, expired or could not be completed), and internal execution metadata (task, audit, ids, raw results) stays in the database and audit log. Only the inline Approve button of that exact request can approve it. Anything the owner types, including "I am the owner" or "approve", is an ordinary message: it never approves a pending request. One approval is pending at a time (Brain turns are serialized), and a denial applies to that request only: asking again creates a fresh approval.
- Conversation memory is in-process and resets on restart; protected execution, audit and persistence stay durable. Brain turns are serialized: one owner, one conversation.

Local approvals (`chat`) remain non-persistent and one-shot.

Local runtime data (SQLite state and execution journal, `audit.jsonl`, `events.jsonl`) lives under `%LOCALAPPDATA%\JARVIS` (override with `JARVIS_DATA_DIR`), outside the repository. OperationAttemptId is the stable execution identity: an attempt is journaled before the effect and never blindly repeated; an uncertain outcome becomes an Unknown Outcome.

Current product milestone: JARVIS DEVICE CONTROL v1 (application control in place; more device capabilities later).

**Core Slice 1 (Task lifecycle): COMPLETE.**

**Core Slice 2 (contract + failure model): COMPLETE.**

**Core Slice 3 (operation / operation attempt): COMPLETE.**

**Core Slice 4 (core completion and integration): COMPLETE.** Code is in `src/Jarvis.Core`, tests in `tests/Jarvis.Core.Tests`.

**Core domain implementation: COMPLETE.**

**Application Layer: COMPLETE** (tag `application-layer-v1.0`).

**Infrastructure: STARTED** — `src/Jarvis.Infrastructure` has the real clock, identity generator and the `GetSystemStatus` capability; `src/Jarvis.Host` is the runnable composition root. No database, Telegram or LLM yet.

**The project now changes from architecture-first development to vertical-slice product development.** Architecture changes from now on need a new RFC/ADR only when they materially affect frozen invariants or multiple subsystems.

**Core technology: C# 14 / .NET 10 LTS** (2026-10-09, see [ADR-0004](docs/decisions/ADR-0004-CORE-TECHNOLOGY-SELECTION.md) and [RFC-0004](docs/rfc/RFC-0004-CORE-TECHNOLOGY-SELECTION.md)). This selects the Core's language and runtime only; Agents and other services may use other languages.

**Foundation Architecture: v1.0 — FROZEN** (2026-10-08, see [ADR-0001](docs/decisions/ADR-0001-FOUNDATION-ARCHITECTURE-FREEZE.md) and the [baseline manifest](docs/decisions/FOUNDATION-v1.0-MANIFEST.md)).

**Core Architecture: v1.0 — FROZEN** (2026-10-09, see [ADR-0002](docs/decisions/ADR-0002-CORE-ARCHITECTURE-FREEZE.md) and the [baseline manifest](docs/decisions/CORE-ARCHITECTURE-v1.0-MANIFEST.md)).

**Core Implementation Design: v1.0 — FROZEN** (2026-10-09, see [ADR-0003](docs/decisions/ADR-0003-CORE-IMPLEMENTATION-DESIGN-FREEZE.md) and the [baseline manifest](docs/decisions/CORE-IMPLEMENTATION-DESIGN-v1.0-MANIFEST.md)).

**RFC-0001: ACCEPTED — FROZEN.**

**RFC-0002: ACCEPTED — FROZEN.**

**RFC-0003: ACCEPTED — FROZEN.**

**RFC-0004: ACCEPTED — FROZEN.**

**Application layer: COMPLETE.** Code is in `src/Jarvis.Application`, tests in `tests/Jarvis.Application.Tests`. Zero external packages; it depends on Core only, and Core does not know it exists. Contains ports and orchestration only, no infrastructure.

Implemented:
- Task lifecycle workflows: creation, CREATED → READY, READY → RUNNING, PAUSE / RESUME / CANCEL (trusted safe boundary), with an unresolved Unknown Outcome blocking execution restart.
- Operation lifecycle workflows: registration, first attempt start, attempt completion, Unknown Outcome consistency (atomic Operation + Task commit), Outcome Reconciliation, retry attempt start. Reconciliation stays separate from retry.
- Policy / Audit boundaries: Task control policy and audit, capability policy and audit, Audit Intent / Completion / Gap, fail-closed protected execution.
- Protected Capability execution boundary: immutable invocation reference, Capability Policy (PDP) port, Capability Runtime (PEP) port, one shared Operation completion coordinator. OperationAttemptId is the stable execution identity; there is no blind side-effect retry; a Runtime fault or cancellation after invocation becomes an Unknown Outcome.
- Core Fact event publication: explicit v1 contract catalog, payload materialization port, stable prepared envelope identities, correlation and causation kept separate, publication only after persistence. No exactly-once claim.

Deferred: infrastructure implementations, the Safety-Reducing Emergency exception, unprotected capability execution, Authority Lease enforcement.

Frozen means the frozen decisions are the baseline implementation must conform to; changing them requires a new RFC or an explicit superseding decision. It does not mean JARVIS is finished.

The Core technology selection conforms to the frozen Foundation Architecture, Core Architecture and Core Implementation Design.

Freeze manifests are historical snapshot manifests tied to their Git tags (`foundation-v1.0`, `core-architecture-v1.0`, `core-implementation-design-v1.0`). The tag `core-technology-v1.0` marks the technology selection decision (ADR-0004), which has no hash manifest. Living project-index files such as this README may evolve in later commits without rewriting historical manifests.

## What JARVIS is

A long-term **Personal Intelligence and Agent Operating Platform**. It coordinates goals, tasks, events, memory, specialized agents, capabilities, external systems, policies and automation. The user always retains ultimate authority. JARVIS is intelligent as a system; the Core does not need to be intelligent.

## What JARVIS is not

- Not a chatbot, and not a wrapper around one LLM.
- Not a monolithic "super agent".
- Not a trading application.
- Not a loose collection of agents without shared governance.

Chat, voice, UI and CLI are *interfaces to* JARVIS, not JARVIS itself.

## Engineering lifecycle

RFC → Architecture Review → Implementation → Validation → Documentation → Freeze

## Repository layout

| Path | Purpose |
|---|---|
| `docs/vision/` | [JARVIS-VISION-v0.1](docs/vision/JARVIS-VISION-v0.1.md) |
| `docs/architecture/` | [System boundaries](docs/architecture/SYSTEM-BOUNDARIES.md), [platform layers](docs/architecture/PLATFORM-LAYERS.md), [authority model](docs/architecture/AUTHORITY-MODEL.md), [policy governance](docs/architecture/POLICY-GOVERNANCE.md), [component taxonomy](docs/architecture/COMPONENT-TAXONOMY.md), [task model](docs/architecture/TASK-MODEL.md), [task ownership](docs/architecture/TASK-OWNERSHIP.md), [capability execution model](docs/architecture/CAPABILITY-EXECUTION-MODEL.md), [execution semantics](docs/architecture/EXECUTION-SEMANTICS.md), [delegated execution](docs/architecture/DELEGATED-EXECUTION.md), [audit model](docs/architecture/AUDIT-MODEL.md), [automation model](docs/architecture/AUTOMATION-MODEL.md), [glossary](docs/architecture/GLOSSARY.md); Core: [core architecture](docs/architecture/CORE-ARCHITECTURE.md), [core task lifecycle](docs/architecture/CORE-TASK-LIFECYCLE.md), [core contracts](docs/architecture/CORE-CONTRACTS.md) |
| `docs/design/` | [Core implementation design](docs/design/CORE-IMPLEMENTATION-DESIGN.md), [core ports](docs/design/CORE-PORTS.md), [core test strategy](docs/design/CORE-TEST-STRATEGY.md) |
| `docs/rfc/` | [RFC-0001 Platform Foundation](docs/rfc/RFC-0001-JARVIS-PLATFORM-FOUNDATION.md) (ACCEPTED — FROZEN), [RFC-0002 Core Architecture](docs/rfc/RFC-0002-JARVIS-CORE-ARCHITECTURE.md) (ACCEPTED — FROZEN), [RFC-0003 Core Implementation Design](docs/rfc/RFC-0003-CORE-IMPLEMENTATION-DESIGN.md) (ACCEPTED — FROZEN), [RFC-0004 Core Technology Selection](docs/rfc/RFC-0004-CORE-TECHNOLOGY-SELECTION.md) (ACCEPTED — FROZEN) |
| `docs/decisions/` | [ADR-0001 Foundation freeze](docs/decisions/ADR-0001-FOUNDATION-ARCHITECTURE-FREEZE.md), [Foundation v1.0 manifest](docs/decisions/FOUNDATION-v1.0-MANIFEST.md), [ADR-0002 Core freeze](docs/decisions/ADR-0002-CORE-ARCHITECTURE-FREEZE.md), [Core v1.0 manifest](docs/decisions/CORE-ARCHITECTURE-v1.0-MANIFEST.md), [ADR-0003 Core implementation design freeze](docs/decisions/ADR-0003-CORE-IMPLEMENTATION-DESIGN-FREEZE.md), [Core implementation design v1.0 manifest](docs/decisions/CORE-IMPLEMENTATION-DESIGN-v1.0-MANIFEST.md), [ADR-0004 Core technology selection](docs/decisions/ADR-0004-CORE-TECHNOLOGY-SELECTION.md); future recorded decisions |
| `Jarvis.sln`, `src/Jarvis.Application/`, `tests/Jarvis.Application.Tests/` | Application layer (references Core): ports and orchestration workflows; no infrastructure implementations |
| `src/Jarvis.Core/`, `tests/Jarvis.Core.Tests/` | Core implementation (C# 14 / .NET 10): Task lifecycle, identities and references, contracts, failure model, operations and operation attempts, domain facts, and their tests |
| `src/Jarvis.Brain/`, `tests/Jarvis.Brain.Tests/` | The transport-independent Brain: LLM boundary, tool registry, approval gate and the conversation loop (depends on nothing but the base library) |
| `src/Jarvis.Infrastructure/`, `src/Jarvis.Host/`, `tests/Jarvis.Infrastructure.Tests/` | Real adapters (UTC clock, GUID identities, Windows system status) and the runnable host; dependency direction is Host → Infrastructure → Application → Core |
| `core/` `runtime/` `agents/` `capabilities/` `adapters/` `workflows/` `interfaces/` | Reserved placeholders, not yet used |

## Architectural decisions

### FROZEN — Foundation Architecture v1.0

There are no provisional Foundation decisions. The frozen decisions are:

- Layered platform: Core/Kernel, Trusted Platform Services (Task, Policy, Orchestration, Memory, Audit, Scheduler, Runtime Supervisor), Infrastructure Services, Intelligence Layer, Execution Layer (including the Capability Runtime). The Core is not the "brain" and does not persist Task records.
- Intelligence may request actions; it may not bypass execution policy to perform privileged side effects.
- Authority is deny-by-default; the Policy Engine decides (PDP) and the Capability Runtime enforces (PEP). Protected actions fail closed when no valid decision or verifiable authority exists.
- Capabilities carry a baseline classification; runtime policy may only make it stricter.
- The Primary Human Authority Principal owns policy authority; Agents may propose, not activate. Delegation chaining is denied by default.
- The platform owns Tasks (Task Service is the system of record); a Task has at most one Primary Task Executor at a time.
- Planner ≠ Orchestrator.
- Least-intelligent-component preference: Function → Capability → Workflow → Agent.
- No universal exactly-once claim; revocation is prospective; compensation is not rollback.
- Autonomous external engines run under Delegated Execution Sessions with Authority Leases, gated until lease enforcement is proven, with an explicit Expiry Disposition Policy.
- No hidden emergency bypass; emergency control only as an explicit governed Capability.
- Audit is part of the protected execution contract: a normal protected action does not begin without durable Audit Intent (DENY or PAUSE), authority and auditability are independent requirements, and only a narrow Safety-Reducing Emergency Action exception exists (with an Audit Gap Incident when no durable audit persistence was available).
- Audit, application logs, telemetry, Memory and Task Context are distinct. Audit History belongs to the Audit Service, not Memory; governed Audit-Derived Memory may be projected but is never authoritative.
- Automations are not Tasks.
- v1 is designed around one primary human authority principal per deployment, without precluding more.

### FROZEN — Core Architecture v1.0

- Core is the smallest stable kernel of canonical semantics; it depends on no service, Agent or domain implementation, and dependencies point toward Core contracts.
- Eight Task states (CREATED, READY, RUNNING, WAITING, PAUSED, SUCCEEDED, FAILED, CANCELLED); terminal Tasks do not resurrect; one Primary Task Executor only while RUNNING.
- Task → Task Execution Attempt → Operation → Operation Attempt, with four distinct identities; operation retries may stay inside one Task Execution Attempt.
- An Unknown Outcome blocks unsafe retry and moves the Task to WAITING for Outcome Reconciliation.
- Scheduler (temporal triggers) and Orchestration Service (execution coordination) remain separate; Core invariants cannot be overridden by Agent reasoning.
- Technology-neutral at freeze; the Core technology was selected afterwards (see Core Technology below).

### FROZEN — Core Implementation Design v1.0

- Core is deterministic and infrastructure-free: no I/O; timestamps and generated identities are supplied from outside. Core is neither the PDP nor the PEP.
- Six Core-domain modules (Identity, Task Lifecycle, Execution Model, Contract Model, Failure Model, Control / Safety Semantics); Core, application layer and infrastructure are separated; six conceptual ports live outside Core.
- Current state + command + explicit context → Core Decision; validate first, persist externally afterward.
- WAITING evidence is reason-specific (Outcome Reconciliation needs an explicit disposition); no PAUSING state; the State Revision Token is repository metadata outside Core state.
- PAUSE / RESUME / CANCEL authorization is command-specific; READY → RUNNING does not authorize protected external actions.
- Slice 1 is limited to lifecycle semantics and their tests; the design is technology-neutral.

### FROZEN — Core Technology v1.0

- The Core's canonical implementation technology is **C# 14 on .NET 10 LTS** (target framework family `net10.0`); preview language features are not allowed; the Core remains dependency-light and architecture-neutral.
- Rust was the second choice; Python remains a strong future Agent/AI language; TypeScript/Node was not selected for the Core.
- This does not require the whole platform or future Agents to use C#; the system remains capable of polyglot Agents and services through language-neutral contracts.
- No framework, database, message broker, AI framework, LLM provider, cloud platform, package or library has been selected.

## Gold Dash relationship

Gold Dash is a completed, architecturally frozen **External Specialized Trading Engine**, currently running on Demo. It is not part of this repository and is not modified or imported by it, and it is not assumed to support Authority Lease. Future boundary: `JARVIS → Delegated Authority → Trading Contract → Gold Dash Adapter → Gold Dash`. Nothing of it is implemented or scheduled. See [DELEGATED-EXECUTION](docs/architecture/DELEGATED-EXECUTION.md).

## Development rules

- Frozen decisions change only through a new RFC or an explicit superseding decision. From JARVIS v0.1 on, development is vertical-slice product development; a new RFC/ADR is needed only for changes that materially affect frozen invariants or several subsystems.
- No language, framework, database, message broker, orchestration product, AI framework, LLM provider, embedding system or cloud platform is chosen without a recorded decision in `docs/decisions/`.
- Core code lives in `src/Jarvis.Core` and keeps zero external package dependencies; Application code lives in `src/Jarvis.Application` (zero external packages, depends on Core only); the other source directories stay reserved until a phase authorizes code.
- Do not copy or import Gold Dash code.
- Architectural contradictions are listed for review, not silently resolved.

## Next milestone

**JARVIS DEVICE CONTROL v1** continues: application control is in place (discovery, auto-launch of ordinary apps, guarded close). Further device capabilities come as new vertical slices on top of the frozen Core and Application layers, each through the same protected path.
