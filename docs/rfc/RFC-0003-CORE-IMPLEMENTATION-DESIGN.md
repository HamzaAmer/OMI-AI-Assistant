# RFC-0003: JARVIS Core Implementation Design

Status: **ACCEPTED — FROZEN**

## Acceptance

- **Core Implementation Design version:** 1.0
- **Acceptance date:** 2026-10-09
- **Status:** FROZEN
- **Scope:** JARVIS Core Implementation Design (this RFC, `CORE-IMPLEMENTATION-DESIGN.md`, `CORE-PORTS.md` and `CORE-TEST-STRATEGY.md`)
- **Decision record:** `docs/decisions/ADR-0003-CORE-IMPLEMENTATION-DESIGN-FREEZE.md`; accepted file hashes: `docs/decisions/CORE-IMPLEMENTATION-DESIGN-v1.0-MANIFEST.md`.
- **Change rule:** future changes to frozen Core Implementation Design decisions require a new RFC or an explicit superseding design decision. Implementation and technology selection must conform to the frozen baseline and may not silently change it.
- **Acceptance Criteria section:** the "Acceptance Criteria" sections in this RFC and in the design documents are retained as the historical record of the review; they are satisfied by this acceptance.

## Overview

This RFC defines an implementation-neutral design for the JARVIS Core before any technology is selected or code is written. It builds on Core Architecture v1.0 (RFC-0002, ADR-0002, git tag `core-architecture-v1.0`) and Foundation Architecture v1.0 (RFC-0001, ADR-0001, git tag `foundation-v1.0`), both frozen, which take precedence. Detail lives in `docs/design/CORE-IMPLEMENTATION-DESIGN.md`, `docs/design/CORE-PORTS.md` and `docs/design/CORE-TEST-STRATEGY.md`; terminology follows `GLOSSARY.md`.

## 1. Summary

The Core is implemented as six small, deterministic, Core-domain modules (Identity, Task Lifecycle, Execution Model, Contract Model, Failure Model, Control / Safety Semantics) that contain semantics and invariants and perform no I/O. State changes follow a pure decision pattern — current state + command + explicit context → Core decision — in which time, identities, policy decisions and evidence are supplied as inputs, and persistence, audit and event publication are performed outside Core by the application layer through ports. Validation precedes the decision and no partially applied state is representable. The Core is tested without any infrastructure, starting from a deliberately small first slice: identity/reference primitives, the Task state model, transition validation, terminal-state protection, the WAITING/PAUSED distinction and executor entry/exit rules, verified against the complete 64-pair transition matrix.

## 2. Motivation

Core Architecture v1.0 fixed what Core means but not how it will be built. Without an agreed implementation shape, I/O, ambient clock and identity generation tend to leak into the domain rules; transition logic gets duplicated between services; and invariants become untestable without infrastructure. Deciding the shape and the test strategy first lets the language and framework be chosen against real requirements instead of the other way round.

## 3. Relationship to Frozen Architecture

This RFC implements and does not alter the frozen baseline. It adds no Task state, transition, failure class, identity kind or responsibility. It relies on: Core owns definitions and invariants and depends on no service implementation (RFC-0002 §6–§7); the Task Service is the system of record and Core persists nothing; the Policy Engine decides and the Capability Runtime enforces (Core is neither the PDP nor the PEP and only applies deterministic rules that require supplied control evidence); Audit Intent precedes protected execution; Foundation failure classes; no universal exactly-once claim. The "application layer" in this RFC is the set of Trusted Platform Services acting around Core; no new service is introduced. Where this RFC appears to conflict with a frozen document, the frozen document wins and the conflict is reported. No conflict was found.

## 4. Goals

- Define Core as small deterministic modules with no I/O.
- Define a technology-neutral decision pattern for changing Core state.
- Separate Core, application layer and infrastructure explicitly.
- Define the minimal ports the application layer needs.
- Define the consistency invariants a later persistence/event design must satisfy.
- Define the test strategy and the first implementation slice.
- Define the gates that must pass before a language is chosen.

## 5. Non-Goals

- Application code, tests, or any source file.
- Selecting a programming language, framework, database, message broker, orchestration product, AI framework, LLM provider, embedding system or cloud platform.
- Defining API syntax, schemas, exception classes, serialization, transport or identifier formats.
- Designing the Event Bus, Policy Engine, Audit Service or Task Service.
- Solving the persistence/event consistency problem with a technology.
- Changing any frozen decision.

## 6. Pure Core Principle

Core logic is deterministic given explicit inputs. Core never reads the system clock, a random generator, environment variables, the filesystem, a database, the network or any external service. Timestamps, generated identities, policy decisions and evidence are supplied through explicit inputs; ports exist only in the application layer. No dependency-injection framework is selected. (Design: CORE-IMPLEMENTATION-DESIGN.md.)

## 7. Core Modules

1. **Identity** — validation and semantics of all canonical identities and references; never generates identities.
2. **Task Lifecycle** — eight states, 21 transitions, terminal rules, WAITING/PAUSED semantics, transition validation.
3. **Execution Model** — Task Execution Attempt, Operation, Operation Attempt, executor lifetime, retry identity rules, Unknown Outcome restrictions.
4. **Contract Model** — envelope, version, correlation/causation and reference semantics.
5. **Failure Model** — the four frozen failure classes; Execution Result versus Attempt Termination.
6. **Control / Safety Semantics** — PAUSE, RESUME and CANCEL command semantics, terminality, and the Core rules that require supplied control evidence; never a PDP or PEP and never makes or enforces authorization decisions.

These are Core-domain modules, not services: no process, lifecycle, network presence or persistence. Whether Core is one deployable unit is not decided.

## 8. Application Layer Boundary

The application layer loads Task state; obtains timestamps and identities; obtains policy decisions from the Policy Engine; invokes Core; persists accepted decisions; emits events; requests audit; and coordinates ports. It never re-implements Core rules and never treats a Core rejection as success. In frozen-architecture terms it is where the Task Service, Orchestration Service and other Trusted Platform Services act when using Core.

## 9. Infrastructure Boundary

Infrastructure provides databases, brokers, filesystems, network clients and concrete adapters by implementing ports. It contains no lifecycle rules. Core and the application layer are not coupled to any particular infrastructure.

## 10. Command / Decision Model

Current State + Command / Intent + Explicit Context → Core Decision. A decision conceptually contains: accepted or rejected; the resulting state; the required transition; invariant violations; produced domain facts; and requested external effects expressed as requests. Core never performs an external effect (for example for "Cancel Task" Core determines CANCELLED; persistence and publication occur outside). No API syntax is defined.

## 11. State Mutation Model

Validate first. Produce decision second. Persist later. Core maps old state to new state and a decision; it never mutates canonical state and then discovers a violation. A rejection leaves the supplied state unchanged; a decision is all-or-nothing. No programming paradigm is required.

## 12. Ports

Six conceptual ports in the application layer, each justified by a frozen requirement: Clock, Identity Generation, Task Repository, Audit, Policy Decision, Event Publication. Ports are not Core domain logic and Core does not know they exist. The Task Repository Port returns a Task snapshot together with an opaque **State Revision Token** and receives it back when a decision is persisted; the token is application / repository consistency metadata that Core never interprets, generates, increments or depends on. No separate concurrency port exists, and no locking technology or token format is chosen. The Policy Decision Port serves the application / execution layer; Core never calls it. Candidates considered and not proposed: configuration, logging/telemetry, Memory, capability execution, Scheduler, reconciliation source. (Design: CORE-PORTS.md.)

## 13. Task Transition Implementation Design

A pure validation of (current state, target state, transition context): input sanity; canonical states; canonical table (single source of truth); terminal restrictions; required context; executor and attempt rules on entering/leaving RUNNING; Unknown Outcome and reconciliation restrictions; control evidence for PAUSE, RESUME and CANCEL commands. Invalid transitions produce a structured failure in one of eight conceptual categories (non-canonical transition; terminal source; missing or malformed context; executor/attempt rule violation; Unknown Outcome / reconciliation restriction; missing control evidence; inconsistent input state; unsupported contract version). Exception classes are not defined. The per-transition required-context table is in CORE-IMPLEMENTATION-DESIGN.md.

**Conditional reconciliation evidence.** The requirement is conditional on Wait Reason. If Wait Reason = Outcome Reconciliation, WAITING → READY, WAITING → SUCCEEDED and WAITING → FAILED each require explicit Reconciliation Disposition evidence establishing that transition as safe and correct (confirmed previous success → SUCCEEDED; safe further execution → READY; terminal unrecoverable result → FAILED; unresolved → remain WAITING). Other Wait Reasons use their own condition evidence. No unsafe retry occurs while reconciliation is unresolved. Core validates the supplied disposition deterministically; it runs no reconciliation.

**Pause.** There is no PAUSING state. A pending pause request is application / orchestration control state; the Task remains RUNNING until the active Task Execution Attempt reaches its safe control boundary and is terminated and released. Core receives explicit safe-boundary and attempt-termination evidence when RUNNING → PAUSED is requested.

**Authority is command-specific.** PAUSE, RESUME and CANCEL require valid control authorization context, supplied by the application layer, before Core accepts the corresponding control transition. CREATED → READY, WAITING → READY, READY → RUNNING and the SUCCEEDED / FAILED conclusions do not universally require authorization evidence merely as transitions. READY → RUNNING grants no authority for protected external actions, which remain governed independently at the Capability Runtime (PEP). Core is neither PDP nor PEP: the Policy Engine produces the decision; the application / execution layer obtains and supplies the context; Core applies only deterministic rules that require supplied evidence; the Capability Runtime enforces.

**Frozen-text note.** The frozen Core text states that authority is re-evaluated before protected execution resumes and whenever a WAITING Task becomes READY. It does not place that re-evaluation inside Core. Under this design it is an obligation of the application / execution layer (obtaining fresh policy decisions) and of the Capability Runtime (enforcing at each protected action), not a Core transition gate. Core's own gate for resumption is the RESUME command's control authorization context for PAUSED → READY. This is a placement of an existing frozen requirement, not a change to it.

## 14. Execution Attempt / Operation Attempt Design

The execution record is a value: Task state, Wait Reason, executor reference and active attempt (only while RUNNING), ended-attempt history, and the active attempt's Operations and Operation Attempts with Execution Results and any unreconciled Unknown Outcome. Attempts begin only as part of READY → RUNNING and end as part of leaving RUNNING with the executor released in the same decision. Operation retries create a new Operation Attempt Identity under the same Execution Attempt and Operation Identity and do not change Task state. An Unknown Outcome with possible harmful duplication marks the Operation unreconciled and, in the same decision, moves the Task RUNNING → WAITING (Outcome Reconciliation); no further Operation Attempt is accepted for it before a Reconciliation Disposition that resolves it. The unreconciled mark is a fact on the Operation, not a Task state; there is no RECONCILING state.

## 15. Time and Identity Inputs

Core never calls the wall clock; every timestamp comes from explicit application context and is an opaque ordered value to Core. Core validates and uses identities but does not generate them; generation occurs outside Core and requires stable, unique-within-scope, immutable-once-assigned values. UUID, ULID, snowflake identifiers and database sequences are not chosen.

## 16. Domain Event Production

Core produces domain facts as deterministic outputs and never publishes them: Core Decision → Domain Facts → Application layer → Event Publication Port → Event infrastructure. Core-owned facts: Task created; Task state changed; Execution Attempt started/ended; executor handoff recorded; Operation registered; Operation Attempt started/concluded; Unknown Outcome and reconciliation recorded; control action accepted. Domain facts are not audit records and not Memory. The Event Bus is not designed here.

## 17. Atomicity / Consistency Requirements

No transactional technology is assumed. A later persistence/event design must satisfy: decision/state integrity (all-or-nothing); a single writer of lifecycle truth with stale-state conflicts never both recorded (satisfied outside Core through the opaque State Revision Token); no effect requested before the state is durably recorded; audit before protected execution (apart from the frozen emergency exception); no lost facts and idempotent publication by Event Identity; durable supplied identities; durable Unknown Outcome before any further attempt; no exactly-once claim; and reconstructability of state from recorded decisions. (Detail: CORE-IMPLEMENTATION-DESIGN.md.)

## 18. Test Strategy

Core tests run without external infrastructure. Levels: unit tests (every canonical transition and every invalid category); table-driven lifecycle tests over the 64 (source, target) pairs (21 canonical + 8 self + 21 out-of-terminal + 14 other non-canonical); invariant tests for every frozen Core invariant; purity/determinism tests; property-based tests where useful (no library selected); contract tests; integration tests deferred until application and infrastructure layers exist. (Detail: CORE-TEST-STRATEGY.md.)

## 19. First Implementation Slice

**Slice 1 includes:** identity/reference primitives; the Task state model; validation of the 21 canonical transitions; terminal-state protection; the WAITING / PAUSED distinction; Primary Executor entry/exit rules; explicit transition-context validation (including Reconciliation Disposition, safe-boundary / attempt-termination and control-authorization context, exercised through explicit transition-context fixtures only); and tests for the complete 64-pair lifecycle matrix, with the per-transition context and executor/attempt expectations.

**Slice 1 excludes:** ports; persistence; database; reconciliation engine; Policy Engine; Capability Runtime; Operation execution; Event Bus; Memory; Agents; LLM; Gold Dash; network; UI. It also excludes the Contract Model, Failure Model and Operation/Operation Attempt behavior, which are later slices (Slice 1 consumes only explicit inputs). Slice 1 depends on nothing outside itself, can be built and tested independently, and needs no infrastructure.

## 20. Proposed Logical Repository Layout

Logical categories only; no source files are created, no file extensions or language-specific package names are chosen:

```
core/
  identity/
  task/
  execution/
  contracts/
  failure/
  control/

tests/
  core/
```

The `core/` and `tests/` directories already exist as reserved placeholders. Placement of the application layer and infrastructure (the reserved `runtime/` and `adapters/` directories are candidates) is not decided. Core must not import from application or infrastructure locations.

## 21. Technology Selection Gates

No language or framework is selected here. Selection is the next milestone (Phase 1C — Technology Selection) and must conform to the frozen Foundation Architecture, Core Architecture and this Core Implementation Design. Candidate languages will be evaluated against:

- deterministic domain modeling
- strong typing / invariant support
- test ecosystem
- async / concurrency needs
- interoperability with future AI / Agent components
- Windows development environment
- packaging / deployment
- maintainability
- observability ecosystem
- performance requirements

Before selecting, the architect must know: the accepted design (module boundaries, decision pattern, ports, Slice 1 scope); how strongly the language must make invalid states unrepresentable; the concurrency model the application layer will need; and the expected interoperability surface with Agent/AI components. Any selection is recorded as a decision in `docs/decisions/`.

## 22. Risks

- Core acquires ambient I/O (clock, randomness, configuration) and loses determinism.
- Control-evidence rules drift into authorization logic in Core, making Core a de facto PDP or PEP.
- READY → RUNNING misread as granting permission for protected external actions.
- The State Revision Token leaks into Core state or logic.
- A pending pause request modeled as a lifecycle state (PAUSING).
- Transition rules duplicated in the application layer (two sources of truth).
- Application layer persists state without passing through Core, or ignores rejections.
- Stale-state races defeat the single-executor / single-attempt invariants.
- Decision structure grows into a general workflow engine (Core creep).
- Domain facts mistaken for audit evidence or public Events.
- Port set expands without a frozen requirement.
- Technology selected in a way that silently contradicts the frozen design.
- The transition dataset drifts from the frozen table.

## 23. Alternatives Rejected

- **Core as a service with its own persistence:** rejected (frozen: Core does not persist Tasks).
- **Core reading the clock or generating identities directly:** rejected; breaks determinism and replay.
- **In-place mutation then validation:** rejected; allows partial state.
- **Core making or enforcing authorization decisions (acting as PDP or PEP):** rejected (frozen: Policy Engine decides, Capability Runtime enforces).
- **Requiring authorization evidence for every transition, or reconciliation evidence for every WAITING exit:** rejected; authority is command-specific and reconciliation evidence is conditional on Wait Reason.
- **A PAUSING state or Core-held pending-pause flag:** rejected; a pending pause is application / orchestration control state.
- **Repository revision metadata inside Core Task state:** rejected; the opaque State Revision Token stays in the application / repository layer, with no separate concurrency port.
- **Core publishing events directly:** rejected; Core produces facts, infrastructure transports them.
- **A pending-state or RECONCILING lifecycle state to model in-flight control or reconciliation:** rejected (frozen: no such state).
- **Choosing the language first and designing Core within it:** rejected; selection follows acceptance of this design.
- **Starting with persistence or services in the first slice:** rejected; Slice 1 is pure Core with no infrastructure.
- **Integration tests as the primary Core tests:** rejected; Core tests need no infrastructure.

## 24. Open Questions

None. No unresolved blockers remain before technology selection. The four questions raised in Core Implementation Design Review #1 (reconciliation evidence on WAITING exits, pause semantics, stale-state detection, authority evidence by transition) are resolved by the architect and incorporated in §10–§14 and §17.

## 25. Acceptance Criteria

- The architect confirms or amends the six Core modules, the pure Core principle, the decision pattern, the transition validation design, the execution-attempt design, the port set, the atomicity requirements, the test strategy and Slice 1 scope.
- No unresolved Core implementation design question remains (§24).
- A full consistency read finds no conflict with Foundation v1.0 or Core Architecture v1.0.
- No technology is selected and no source code exists.
- Acceptance is recorded as a decision in `docs/decisions/`. Satisfied: the architect accepted this RFC on 2026-10-09 and the decision is recorded in ADR-0003.
