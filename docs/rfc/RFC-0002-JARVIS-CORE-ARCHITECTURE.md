# RFC-0002: JARVIS Core Architecture

Status: **ACCEPTED — FROZEN**

## Acceptance

- **Core Architecture version:** 1.0
- **Acceptance date:** 2026-10-09
- **Status:** FROZEN
- **Scope:** JARVIS Core Architecture (this RFC, `CORE-ARCHITECTURE.md`, `CORE-TASK-LIFECYCLE.md` and `CORE-CONTRACTS.md`)
- **Decision record:** `docs/decisions/ADR-0002-CORE-ARCHITECTURE-FREEZE.md`; accepted file hashes: `docs/decisions/CORE-ARCHITECTURE-v1.0-MANIFEST.md`.
- **Change rule:** future changes to frozen Core Architecture decisions require a new RFC or an explicit superseding architecture decision. Implementation must conform to the frozen baseline and may not silently change it.
- **Acceptance Criteria section:** the "Acceptance Criteria" sections in this RFC and in the Core documents are retained as the historical record of the review; they are satisfied by this acceptance.

## Overview

This RFC defines the architecture of the JARVIS Core before any Core implementation begins. It incorporates the Core Architecture Review #1 and #2 decisions. It is technology-neutral. It builds on Foundation Architecture v1.0 (RFC-0001, ADR-0001, git tag `foundation-v1.0`), which is frozen and takes precedence. Detail lives in `docs/architecture/CORE-ARCHITECTURE.md`, `CORE-TASK-LIFECYCLE.md` and `CORE-CONTRACTS.md`; terminology follows `GLOSSARY.md`.

## 1. Summary

Core is the smallest stable kernel of canonical platform semantics. It owns definitions and invariants — identity, Task lifecycle, the Task → Task Execution Attempt → Operation → Operation Attempt hierarchy, contract envelopes, correlation/causation, failure classification, control states, versioning rules and authority/safety enforcement hooks — and no infrastructure implementation. Services, Intelligence and Execution depend on Core contracts; Core depends on none of them. The Task lifecycle has eight states (three terminal), a Task is distinct from its Execution Attempts, and WAITING carries a Wait Reason instead of multiplying states.

## 2. Motivation

Foundation fixed what Core is not and which services own what, but deliberately left the Task lifecycle state names, attempt semantics, identity/envelope semantics and Core's dependency direction undecided (ADR-0001). Implementation cannot begin until these are agreed, and without them retry logic, executor handoff and traceability tend to leak into ad hoc state.

## 3. Goals

- Define Core as a minimal kernel with a one-way dependency direction toward Core contracts.
- Define canonical Task states and transitions, with Execution Attempts separated from Task state.
- Define identity, correlation/causation and the contract envelope without choosing any format.
- Keep Core invariants enforceable independently of Agent intelligence.
- Remove ambiguous shared ownership between Core and services.

## 4. Non-Goals

- Any implementation, code, schema, API or storage.
- Choosing a language, framework, database, message broker, orchestration product, AI framework, LLM provider, embedding system or cloud platform.
- Changing any frozen Foundation decision.
- Defining retry counts, lease/locking mechanisms, identifier formats, serialization or transport.

## 5. Relationship to Foundation v1.0

Foundation v1.0 is the baseline. This RFC adds Phase 1 detail within the space ADR-0001 left open (Task lifecycle state names, executor handoff semantics at the concept level, Core's form deferred) and must not rewrite Foundation. Where it appears to conflict, Foundation wins and the conflict is reported.

Foundation statements relied on: Core defines Task semantics and does not persist Task records; the Task Service is the system of record; the Orchestration Service requests state changes recorded "under Core's rules"; a Task has one Primary Task Executor; executor replacement is an explicit recorded handoff; "a waiting Task holds no executor"; resumed Tasks re-evaluate authority; failure classes and Unknown-Outcome handling; the PDP/PEP split; no universal exactly-once claim.

Because a waiting Task holds no executor (Foundation), entering WAITING ends the active Execution Attempt and releases the executor; this is consistent with the executor lifetime rules in §9–§11.

Points where Phase 1 and Foundation touch, as resolved by the architect without altering Foundation: Foundation's action-level "DENY or PAUSE" describes the **Action**, not an automatic Task state (§12); "scheduling" is split between the Scheduler (temporal triggers) and the Orchestration Service (execution scheduling) without changing either service's Foundation placement (§19); Foundation's *audit requirements* and *runtime supervision contracts* Core concerns are covered by existing Core responsibilities (§8).

## 6. Core Boundary

Core owns canonical definitions and invariants. Core does not persist Tasks, execute domain actions, plan, decide the business meaning of Events, provide semantic Memory, or decide authorization (it provides hooks/contracts). Core contains no domain expertise or specific LLM behavior (Foundation). See CORE-ARCHITECTURE.md.

## 7. Dependency Direction

Interfaces, Intelligence, Services and Execution depend on Core contracts. Core must not depend on Agents, the Planner, or any implementation of the Orchestration Service, Task Service, Policy Engine, Memory Service, Audit Service, Event Bus or Capability Runtime (or any other platform service such as the Scheduler or Runtime Supervisor), nor on external systems, LLMs or domain logic. Whether Core is one deployable unit or a logical grouping is not decided here.

## 8. Core Responsibilities

1. Canonical identity semantics. 2. Canonical Task lifecycle semantics. 3. Canonical execution-attempt semantics (Task Execution Attempt, Operation, Operation Attempt). 4. Canonical contract/envelope semantics. 5. Canonical correlation and causation semantics. 6. Canonical failure classification. 7. Canonical control-state semantics. 8. Platform invariant definitions. 9. Versioning rules for Core contracts. 10. Safety and authority enforcement hooks.

Foundation's *audit requirements* concern is covered by invariant definitions (8) and contract/enforcement-hook semantics (4, 10): Core defines audit semantics/invariants, the Audit Service stores evidence, the Capability Runtime participates in enforcement. Foundation's *runtime supervision contracts* concern is covered by contract/envelope semantics (4), control-state semantics (7) and invariant definitions (8): Core defines supervision contracts/invariants, the Runtime Supervisor implements supervision behavior. No infrastructure is added to Core.

## 9. Task Lifecycle

Canonical states: CREATED, READY, RUNNING, WAITING, PAUSED, SUCCEEDED, FAILED, CANCELLED. Terminal: SUCCEEDED, FAILED, CANCELLED. There is no PLANNING, REJECTED or RECONCILING state. Allowed transitions:

- CREATED → READY, CANCELLED, FAILED
- READY → RUNNING, PAUSED, CANCELLED, FAILED
- RUNNING → READY, WAITING, PAUSED, SUCCEEDED, FAILED, CANCELLED
- WAITING → READY (condition cleared, more work remains), PAUSED, CANCELLED, FAILED, SUCCEEDED (requires authoritative evidence that the goal is complete without further execution, for example from Outcome Reconciliation)
- PAUSED → READY, CANCELLED, FAILED

RUNNING → READY is canonical: the Task Execution Attempt itself ends without making the Task terminal and the Task is immediately eligible for a new assignment and a new Task Execution Attempt (executor handoff, runtime interruption, recoverable Task-level attempt termination, another condition that releases the executor with no waiting condition); it is not used for an operation-level retry (which stays inside the same attempt) and is never used for an Unknown Outcome. FAILED is a Task-level terminal decision available from any non-terminal state; it is separate from Execution Attempt failure. Terminal Tasks never return to active states; re-attempting a terminal goal requires a new or explicitly linked successor Task. See CORE-TASK-LIFECYCLE.md.

## 10. Execution Attempt Model

Canonical hierarchy: **Task → Task Execution Attempt → Operation → Operation Attempt**.

```
Task
└── Task Execution Attempt
    ├── Operation A
    │   ├── Operation Attempt 1
    │   └── Operation Attempt 2
    └── Operation B
        └── Operation Attempt 1
```

A **Task Execution Attempt** (short form: Execution Attempt) is a bounded period during which one Primary Task Executor actively works on a Task while the Task is RUNNING. An **Operation** is one logical Action intent within Task execution. An **Operation Attempt** is one concrete try to execute that Operation. They are distinct concepts with distinct identities (Task Identity, Execution Attempt Identity, Operation Identity, Operation Attempt Identity). A Task may have multiple sequential Task Execution Attempts (one active at a time); a Task Execution Attempt may contain zero, one or many Operations; an Operation may have multiple sequential Operation Attempts.

**Retry inside the same Task Execution Attempt.** An operation-level retry may remain inside the same Task Execution Attempt (Task RUNNING → E1 → O1 → OA1 fails transiently → safe retry allowed → OA2 → Task still RUNNING, still E1). It requires neither RUNNING → READY → RUNNING nor a new Task Execution Attempt.

**Retry across Task Execution Attempts.** The Task round-trips through READY only when the Task Execution Attempt itself ends and later execution must restart (executor handoff, runtime interruption, leaving RUNNING for WAITING or PAUSED, recoverable Task-level attempt termination, or another condition that releases the executor). Later READY → RUNNING assigns a Primary Task Executor and begins a new Task Execution Attempt with a new Execution Attempt Identity; the same logical Operation may keep its Operation Identity if its intent, target and meaningful parameters are unchanged and the retry remains authorized and safe; every concrete try receives a new Operation Attempt Identity.

A task-level view: at most one Task Execution Attempt is active at a time, and only while the Task is RUNNING. Executor lifetime: no Primary Task Executor exists in CREATED, READY, WAITING, PAUSED or any terminal state; the executor is assigned as part of READY → RUNNING together with a new attempt; a RUNNING Task has exactly one; leaving RUNNING for any other state ends the active attempt and releases the executor. A transient Operation Attempt failure does not change Task state and does not make the Task FAILED; if the Task Execution Attempt itself ends, Orchestration decides immediate restart eligibility (RUNNING → READY), a waiting condition (RUNNING → WAITING) or a Task-level failure. An **Execution Result** (known work/effect outcome of an Operation Attempt, aggregated for the Task Execution Attempt) is distinct from **Attempt Termination** (why a Task Execution Attempt stopped: conceptually completed, waiting, paused, cancelled, handoff, runtime interruption, attempt failure — not a frozen enum). No retry counts are defined.

## 11. Executor Handoff

Replacement is explicit: current attempt terminates → handoff recorded → Task READY → a new Primary Task Executor is assigned at READY → RUNNING → new Execution Attempt. No executor silently takes over an active attempt. No locking or lease mechanism is designed.

## 12. Waiting and Pause Semantics

WAITING is one state with a conceptual Wait Reason (for example dependency, external event, approval, human input, scheduled time, retry delay, external system availability, Outcome Reconciliation); there are no per-reason Task states. WAITING means progress cannot continue until a condition may change; PAUSED means an authorized control or policy has deliberately suspended otherwise-possible progress (deliberate suspension, not generic blocking). Cancellation is terminal; pause is reversible; resume goes WAITING or PAUSED → READY → RUNNING, never directly to RUNNING; authority is re-evaluated before protected execution resumes.

**Action policy outcome is not Task state.** Action-level outcomes (such as DENY, or Foundation's DENY-or-PAUSE when the PDP or audit capability is unavailable) do not directly determine Task state. A DENY does not automatically pause the Task. The Task owner / orchestration logic decides the consequence: PAUSED only for deliberate authorized control or policy suspension; WAITING when progress awaits a condition that may change (approval required, policy condition awaiting change, a service such as the PDP temporarily unavailable, a dependency, a scheduled retry, Outcome Reconciliation); FAILED when a terminal Task-level conclusion is reached and no valid recovery remains; and a denied individual Action may leave the Task RUNNING if another authorized approach is legitimately available. Goal authorization does not imply unrestricted Action authorization.

**Unknown Outcome flow.** If an Operation Attempt produces an Unknown Outcome and harmful duplication is possible, no further Operation Attempt is created and no new Operation Identity is created to bypass the problem; the Task moves RUNNING → WAITING with Wait Reason Outcome Reconciliation, the current Task Execution Attempt ends and the Primary Task Executor is released. No further protected attempt starts until reconciliation establishes what happened or a safe next action. Afterwards: proven goal success → SUCCEEDED; safe further work required → READY; unrecoverable terminal failure → FAILED; continued external dependency → remains WAITING. There is no RECONCILING state.

## 13. Identity and Reference Semantics

Identity primitives: Principal, Agent, Service, External System. Canonical references: Task Identity, Execution Attempt Identity, Operation Identity, Operation Attempt Identity, Event Identity, Correlation Identity, Causation Identity, Capability Reference, Resource Reference, Policy Reference, Approval Reference, Delegation Reference, Environment Reference. Values are stable and unambiguous within their defined scope; no identifier format is chosen. Four distinct identities: **Task Identity**; **Execution Attempt Identity** (one Task Execution Attempt); **Operation Identity** (one logical Operation, i.e. one Action intent); **Operation Attempt Identity** (one concrete try of that Operation). The same logical Operation retains its Operation Identity across Operation Attempts — inside one Task Execution Attempt or across several — while intent, target/resource and meaningful parameters are unchanged and the retry is authorized and safe; every concrete try receives a new Operation Attempt Identity, and every Task Execution Attempt a new Execution Attempt Identity. A new Operation Identity is required only when the logical intended effect materially changes (different target, materially changed parameters, different intended side effect, new independent Action). An Unknown Outcome must be reconciled before another Operation Attempt that could duplicate the same harmful effect, and a new Operation Identity is never used to bypass this. See CORE-CONTRACTS.md.

## 14. Correlation and Causation

Correlation Identity groups related activity in the same broader interaction, workflow or execution context. Causation Identity identifies the immediately preceding operation or Event that caused the current one. They are not interchangeable (example: User Goal → Task A → Event B → Task C share a correlation; Task C's causation is Event B).

## 15. Contract Envelope

A technology-neutral envelope capable of carrying: contract type; contract version; message/event/request identity; timestamp; actor identity; initiating principal where applicable; Task identity where applicable; operation identity where applicable; correlation identity; causation identity where applicable; environment; and payload or a reference to domain content. Core owns envelope semantics; domains own payload semantics. No JSON, protobuf or class schema is defined.

## 16. Contract Versioning

Core contracts are explicitly versioned; frozen semantics are not silently changed; additive backward-compatible evolution is preferred where practical; breaking changes require an explicit new contract version; consumers must not infer semantics from unknown fields; no transport format is selected and no version syntax is defined.

## 17. Failure and Result Semantics

Foundation failure classes are carried forward unchanged: Transient Failure, Policy Failure, Unknown Outcome, Permanent Failure. Classification describes execution-outcome semantics, not Task state. An Execution Result is the known work/effect result of an Operation Attempt (and, in aggregate, of its Task Execution Attempt) (success, failure classification, unknown outcome, produced references/artifacts, external-effect status where applicable) and never contains private chain-of-thought; it is distinct from Attempt Termination, which says why the attempt stopped. An Unknown Outcome requires Outcome Reconciliation where harmful duplication is possible.

## 18. Core Invariants

- Terminal Tasks cannot silently restart.
- Only one Primary Task Executor exists at a time.
- Only one Task Execution Attempt is active per Task.
- Task, Task Execution Attempt, Operation and Operation Attempt have distinct identities; an operation-level retry does not change Task state; an Unknown Outcome creates no further Operation Attempt before Outcome Reconciliation.
- Correlation and causation identities preserve their defined semantics.
- Protected execution cannot bypass authority hooks.
- Core contract versions cannot be silently reinterpreted.
- Core depends on no service implementation, Agent or domain logic.
- These invariants are enforced by deterministic platform mechanisms and cannot be overridden by Agent prompts.

## 19. Responsibility Matrix

Full matrix in CORE-ARCHITECTURE.md. Summary: Core defines semantics; the Task Service stores canonical Task state; the Orchestration Service schedules and coordinates Task execution (dependency readiness, executor assignment, ordering, retry progression, concurrency, handoff, waiting/resume progression); the Scheduler fires temporal triggers (specific times, delayed wakeups, recurring triggers) and does not decide execution order or choose Agents — Scheduler → temporal condition satisfied → Task/Automation eligible → Orchestration Service coordinates; the Policy Engine decides authorization; the Capability Runtime executes protected effects as the PEP; the Event Bus transports events; the Memory Service stores memory; the Audit Service stores audit evidence; the Planner plans; Agents execute assigned work and request protected effects.

## 20. Risks

- Core creep and a hard-to-change Core contract surface.
- Invariants defined but not enforced anywhere in practice.
- Retry/recovery logic leaking into Task state.
- WAITING state explosion through reintroduced per-reason variants.
- Blurring between the Scheduler (temporal triggers) and the Orchestration Service (execution coordination).
- Orchestration treating an action-level DENY as an automatic Task pause or failure.
- A Task stuck in WAITING (Outcome Reconciliation) because reconciliation never completes.
- A new Operation Identity minted to bypass reconciliation of an Unknown Outcome.
- Operation Attempt conflated with Task Execution Attempt, so operation-level retries churn Task state and executor assignment.
- Changing the frozen Core lifecycle or contract semantics without a new RFC or an explicit superseding architecture decision.

## 21. Alternatives Rejected

- **A PLANNING Task state:** rejected; planning is Planner work, not a universal lifecycle state.
- **Per-reason WAITING states:** rejected; use a Wait Reason to avoid state explosion.
- **Retry as Task failure:** rejected; a transient failure does not make the Task FAILED.
- **A new Task Execution Attempt (and a READY round-trip) for every Operation retry:** rejected; an operation-level retry stays inside the same Task Execution Attempt.
- **Resuming a terminal Task:** rejected; use a new or linked successor Task.
- **Resume directly to RUNNING:** rejected; resume returns to READY so authority is re-evaluated.
- **Core owning service implementations or Task persistence:** rejected (Foundation).
- **Conflating correlation and causation:** rejected.
- **A REJECTED or RECONCILING Task state:** rejected; failure is a Task-level FAILED decision and reconciliation is a Wait Reason.
- **Mapping action-level policy outcomes directly to Task state (e.g. DENY → PAUSED):** rejected; the Task consequence is an orchestration decision.
- **Retaining an executor while WAITING or PAUSED:** rejected; leaving RUNNING releases the executor.
- **A new Operation Identity on every retry:** rejected; it defeats idempotency, deduplication and reconciliation. Each retry gets a new Operation Attempt Identity instead.
- **Merging the Scheduler into the Orchestration Service:** rejected; temporal triggers and execution coordination stay separate.

## 22. Open Questions

None currently blocking RFC-0002 acceptance. The nine questions raised in Core Architecture Review #1 are resolved in §5 and §8–§19 and are not retained here.

## 23. Acceptance Criteria

- The architect confirms or amends the Core boundary, dependency direction, ten responsibilities, lifecycle states and transitions, four-level execution hierarchy and executor-lifetime model, policy-outcome and Unknown Outcome rules, identity and retry-identity rules, envelope capabilities, versioning rules and responsibility matrix (including Scheduler versus Orchestration Service).
- No unresolved Core-level architecture question remains (§22).
- A full consistency read finds no conflict with Foundation v1.0.
- No technology is selected and no implementation exists.
- Acceptance is recorded as a decision in `docs/decisions/`. Satisfied: the architect accepted this RFC on 2026-10-09 and the decision is recorded in ADR-0002.
