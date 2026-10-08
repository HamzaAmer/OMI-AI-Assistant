# Core Architecture

Status: **CORE ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0002 on 2026-10-09; changes require a new RFC or an explicit superseding architecture decision — see ADR-0002; conforms to Foundation Architecture v1.0, which is frozen)

## Purpose

Define the JARVIS Core as the smallest stable kernel of canonical platform semantics: what it owns, what it never owns, which way dependencies point, how its invariants are enforced independently of Agent intelligence, and who owns what.

## Scope

Conceptual architecture only. No code, schema, API, storage, language, framework, deployment topology or technology. Detailed semantics live in CORE-TASK-LIFECYCLE.md and CORE-CONTRACTS.md. Foundation v1.0 is authoritative; where this document appears to conflict with it, Foundation wins and the conflict is reported.

## Decisions

### Core's architectural role

Core is the smallest stable kernel of **canonical platform semantics**. **Core owns definitions and invariants. Core does not own infrastructure implementations.**

### Dependency direction

Core must not depend on: Agents; the Planner; any Orchestration Service implementation; any Task Service implementation; any Policy Engine implementation; any Memory Service implementation; any Audit Service implementation; any Event Bus implementation; any Capability Runtime implementation; any other platform service implementation (for example the Scheduler or Runtime Supervisor); external systems; LLMs; domain logic.

Dependencies point toward **Core contracts**, never from Core toward service implementations:

```
Interfaces / Intelligence / Services / Execution
                     ↓
               Core Contracts
```

and never:

```
Core
 ↓
Service implementations
```

Whether Core is one deployable unit or a logical grouping remains a later design decision.

### Core responsibilities

1. Canonical identity semantics.
2. Canonical Task lifecycle semantics.
3. Canonical execution-attempt semantics (Task Execution Attempt, Operation and Operation Attempt; see below).
4. Canonical contract/envelope semantics.
5. Canonical correlation and causation semantics.
6. Canonical failure classification.
7. Canonical control-state semantics (pause, resume, cancel).
8. Platform invariant definitions.
9. Versioning rules for Core contracts.
10. Safety and authority enforcement hooks.

### Canonical execution hierarchy

Core defines the semantics of this four-level hierarchy and the four distinct identities that go with it (Task Identity, Execution Attempt Identity, Operation Identity, Operation Attempt Identity); details are in CORE-TASK-LIFECYCLE.md and CORE-CONTRACTS.md.

```
Task
└── Task Execution Attempt
    ├── Operation A
    │   ├── Operation Attempt 1
    │   └── Operation Attempt 2
    └── Operation B
        └── Operation Attempt 1
```

A Task Execution Attempt is a bounded period during which one Primary Task Executor actively works on a RUNNING Task; an Operation is one logical Action intent within Task execution; an Operation Attempt is one concrete try to execute that Operation. An operation-level retry may remain inside the same Task Execution Attempt without a READY round-trip; the Task round-trips through READY only when the Task Execution Attempt itself ends. Core defines these semantics; the Task Service records Task state, the Orchestration Service coordinates Task-level execution and retry progression, and the Capability Runtime is where protected Operation Attempts are enforced.

### Coverage of Foundation Core concerns

Foundation lists *audit requirements* and *runtime supervision contracts* among the conceptual Core concerns. They are covered by the ten responsibilities above without adding new ones or any infrastructure into Core:

- **Audit requirements** are covered by *platform invariant definitions* (8) and *contract/enforcement-hook semantics* (4, 10). Core defines the required audit semantics and invariants. The **Audit Service** stores audit evidence; the **Capability Runtime** participates in enforcement.
- **Runtime supervision contracts** are covered by *canonical contract/envelope semantics* (4), *canonical control-state semantics* (7) and *platform invariant definitions* (8). Core defines the supervision contracts and invariants. The **Runtime Supervisor** implements supervision behavior.

### What Core does not do

- Core does not persist Tasks (the Task Service does).
- Core does not execute domain actions.
- Core does not perform planning.
- Core does not decide the business meaning of Events.
- Core does not provide semantic Memory.
- Core does not decide authorization (it provides hooks/contracts; the Policy Engine decides and the Capability Runtime enforces).

### Invariant enforcement independent of Agent intelligence

Core invariants are enforced by deterministic platform mechanisms that conform to Core, not by Agent behavior. Agents cannot override Core invariants through prompts. Conceptually:

- Task lifecycle and executor/attempt invariants are applied when state changes are recorded under Core's rules (Task Service as system of record; Orchestration Service only requests).
- Authority hooks are enforced at the protected execution boundary (Capability Runtime as PEP).
- Contract envelope and version rules are enforced wherever a Core contract is accepted.

Examples of enforceable invariants: terminal Tasks cannot silently restart; only one Primary Task Executor exists at a time; only one Task Execution Attempt is active per Task; Operation Identity, Execution Attempt Identity and Operation Attempt Identity stay distinct and are never reused for a different entity; an Unknown Outcome never produces another Operation Attempt before Outcome Reconciliation; causation and correlation identities preserve their semantics; protected execution cannot bypass authority hooks; Core contract versions cannot be silently reinterpreted.

### Responsibility matrix

Column meaning: **Defines semantics** = owns the canonical platform definition. **Stores state** = holds canonical Task/lifecycle records. **Plans** = decomposes goals into plans. **Schedules execution** = coordinates Task execution (dependency readiness, executor assignment, ordering, retry progression, concurrency, handoff, waiting/resume progression). **Fires temporal triggers** = produces time-based wakeups/triggers. **Executes protected effects** = is where a Capability performs a protected external side effect. **Decides authorization** = produces the ALLOW/DENY/REQUIRE_APPROVAL decision. **Transports events** = carries Events. **Stores memory** = holds governed Memory. **Stores audit evidence** = holds authoritative Audit records.

| Component | Defines semantics | Stores state | Plans | Schedules execution | Fires temporal triggers | Executes protected effects | Decides authorization | Transports events | Stores memory | Stores audit evidence |
|---|---|---|---|---|---|---|---|---|---|---|
| **Core** | YES | no | no | no | no | no | no (hooks only) | no | no | no |
| **Task Service** | no (conforms to Core) | YES | no | no | no | no | no | no | no | no |
| **Orchestration Service** | no | no (requests changes) | no | YES | no | no | no | no | no | no |
| **Scheduler** | no | no | no | no | YES | no | no | no | no | no |
| **Policy Engine** | no | no | no | no | no | no | YES (PDP) | no | no | no |
| **Capability Runtime** | no | no | no | no | no | YES (as PEP; emits audit) | no (enforces) | no | no | no |
| **Event Bus** | no | no | no | no | no | no | no | YES | no | no |
| **Memory Service** | no | no | no | no | no | no | no | no | YES | no |
| **Audit Service** | no | no | no | no | no | no | no | no | no | YES |
| **Planner** | no | no | YES | no | no | no | no | no | no | no |
| **Agent** | no | no | no (note 1) | no | no | no (requests via Capability Runtime) | no | no | no | no |

1. **Agent.** An Agent executes assigned Task work as Primary Task Executor and makes domain decisions, but does not own plan semantics; an Agent may implement a Planner role (Foundation), in which case it acts as the Planner for that function.
2. **Runtime Supervisor.** The Runtime Supervisor (Trusted Platform Service) implements supervision behavior against Core's supervision contracts and invariants; it is not a row above because it owns none of the listed capabilities.

Every Agent effect that is protected goes through the Capability Runtime; no Agent stores canonical state, authorization decisions, memory or audit evidence.

### Scheduler versus Orchestration Service

The two remain separate Trusted Platform Services.

- The **Scheduler** is responsible for **temporal wakeups and triggers**: run at a specific time, wake a waiting Task after a delay, recurring temporal triggers. It does **not** decide general Task execution order or choose Agents.
- The **Orchestration Service** is responsible for **Task execution scheduling and coordination**: dependency readiness, executor assignment, execution ordering, retry progression, concurrency coordination, handoff, and waiting/resume progression.

Conceptual interaction: Scheduler → a temporal condition becomes satisfied → the Task/Automation becomes eligible → the Orchestration Service coordinates execution.

## Non-Goals

- Implementing Core or choosing its form (library, service, process).
- Defining schemas, APIs, storage or transport.
- Changing any Foundation v1.0 decision.
- Moving service responsibilities into Core.

## Invariants

- Core owns definitions and invariants only; it owns no infrastructure implementation.
- Core depends on no service implementation, Agent, Planner, external system, LLM or domain logic.
- Dependencies point toward Core contracts.
- Core does not persist Tasks, execute domain actions, plan, interpret Events or provide semantic Memory.
- Core invariants are enforced independently of Agent intelligence and cannot be overridden by prompts.
- Task, Task Execution Attempt, Operation and Operation Attempt are distinct concepts with distinct identities; an operation-level retry does not by itself change Task state.
- Each responsibility in the matrix has exactly one owner.
- The Scheduler fires temporal triggers; it never decides execution order or Agent selection. The Orchestration Service coordinates execution; it never fires temporal triggers.
- Audit requirements and runtime supervision contracts are defined by Core and implemented outside it (Audit Service, Capability Runtime, Runtime Supervisor).

## Risks / Failure Modes

- Core creep: services' behavior pulled into "canonical semantics".
- Core contracts become a coupling point that is hard to change; versioning discipline erodes.
- Invariants stated but not enforced anywhere ("everyone assumes someone else enforces").
- Matrix ownership reads differently from Foundation text and drifts.
- Scheduler and Orchestration Service responsibilities blur (temporal triggers drifting into execution ordering, or the reverse).
- Core's size grows past "smallest stable kernel".

## Open Questions

None currently blocking RFC-0002 acceptance.

## Acceptance Criteria

- The architect confirms the Core boundary, the ten responsibilities, the four-level execution hierarchy, the coverage of Foundation Core concerns and the matrix ownership (including Scheduler versus Orchestration Service).
- No conflict with Foundation v1.0 is found in a full consistency read.
- RFC-0002 acceptance is recorded in `docs/decisions/`.
