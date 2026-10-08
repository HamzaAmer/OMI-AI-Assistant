# Task Ownership

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

Define who owns Tasks, how Planning and Orchestration differ, how Events relate to Tasks, how Tasks relate to authority, and how waiting is treated. Detailed custody and executor rules are in TASK-MODEL.md.

## Scope

Conceptual rules. No implementation schema and no frozen state-machine.

## Decisions

### Ownership

**The platform owns Tasks. Agents execute Tasks.**

**Task Owner ≠ Task Executor.**

- Core defines canonical Task semantics, lifecycle rules and invariants; it does not persist Task records.
- The **Task Service** (Trusted Platform Service) is the authoritative custodian / system of record for Task records and lifecycle state.
- The **Orchestration Service** coordinates execution using Tasks; it is not the owner or system of record of Task data.
- Agents and Workflows execute assigned work. Agents never own Tasks.

A Task must survive: Agent crash, Agent restart, Agent replacement, and runtime interruption where recovery is possible.

### Primary Task Executor

**A single Task has at most one Primary Task Executor at a time.** Parallel work normally uses child Tasks, Workflow branches, or independent Tasks with dependencies. A Task MAY have supporting components, observers or subordinate work, but only one component holds the primary role. Executor replacement is an explicit lifecycle transition / handoff. The lease mechanism is not defined; no locking is designed.

### Conceptual task information

See TASK-MODEL.md. A Task conceptually carries identity, goal, requester, priority, state, primary executor, dependencies, authorization context references, execution history references, result, failure state. This is not a schema.

### Task authorization

A Task does **not** own unrestricted executable permissions. It may carry Authorization Context, Policy References, Approval References and Delegation References. These are **context and evidence, not permanent unrestricted permission.**

Every protected Action is re-evaluated at the execution boundary (see AUTHORITY-MODEL.md). Authority is also re-evaluated when a waiting Task resumes, execution context materially changes, the environment or resources change, authority expires, or relevant policy changes.

**Authorization of a Goal does not authorize every possible Action that could achieve the Goal.**

### Task Context, Memory and Audit

Task Context (temporary, task-scoped working information), Memory (governed retained knowledge for future use) and Audit (evidence of what happened) are distinct and not interchangeable. Task Context is not automatically Long-Term Memory; promoting it is a governed memory write. Execution history in a Task is a reference to evidence, not a substitute for Audit records. Audit-Derived Memory, if created, is a governed projection and never the authoritative Audit record.

### Planner / Orchestrator

- **Planner** (Intelligence Layer): Goal → decomposition → plan. Produces or revises plans.
- **Orchestrator** (Orchestration Service, a Trusted Platform Service): Plan → controlled execution. Coordinates dependencies, scheduling, execution progression, waiting/resume, cancellation, retry policy application, recovery coordination and executor assignment/handoff.

**Planner ≠ Orchestrator.** The Orchestrator should remain deterministic where possible. A plan is a proposal and grants no authority.

### Events

An Event does **not** automatically become a Task. According to policy, an Event may be:

- ignored
- stored
- aggregated
- notified
- used to resume an existing Task
- converted into a new Task

**The Event Bus is transport, not intelligence.** Policy and Automations decide what an Event means.

### Long-running tasks

Waiting is a legitimate lifecycle condition, not an actively running Agent. Examples (names are illustrative, not frozen):

- WAITING_FOR_RESPONSE
- WAITING_FOR_EXTERNAL_EVENT
- WAITING_FOR_APPROVAL

A waiting Task holds no executor and consumes no Agent runtime. When it resumes, authority is re-evaluated; it does not inherit prior authority.

### Autonomous external engines and standing automations

- Autonomous engine activity (e.g. individual Gold Dash trades) is not automatically a JARVIS Task. A Task may supervise a Delegated Execution Session. See DELEGATED-EXECUTION.md.
- A standing Automation is not a Task. See AUTOMATION-MODEL.md.

### Recovery

Recovery and retry follow EXECUTION-SEMANTICS.md: no universal exactly-once claim, stable operation identity, Outcome Reconciliation of Unknown outcomes, and Audit Reconciliation of missing audit evidence.

## Non-Goals

- Defining a task schema, state-machine names or transitions.
- Selecting a persistence or queue technology.
- Defining the event routing policy language.
- Defining the executor lease or handoff mechanism.

## Invariants

- Core defines Task semantics but does not persist Task records.
- The Task Service is the authoritative custodian of Task records.
- The Orchestration Service coordinates Tasks but does not own their canonical records.
- A Task has at most one Primary Task Executor at a time.
- Replacing the executor does not change Task identity or history, and is an explicit handoff.
- Executor assignment is a platform decision subject to the Authority Model.
- Event-to-Task conversion happens only by policy.
- A Task never holds unrestricted executable permission.
- Task Context is not Long-Term Memory unless promoted through governed memory writes.
- Resumed Tasks re-evaluate authority.
- Planner ≠ Orchestrator.

## Risks / Failure Modes

- Partial side effects when an executor dies mid-action; resumed Tasks may repeat external actions (idempotency).
- Orphaned waiting Tasks never resumed, or resumed twice by duplicate events.
- Approval or delegation references treated as standing authority.
- Planner output treated as trusted, bypassing policy.
- Long-lived Tasks hold stale context after the world has changed.
- Orchestration Service keeps shadow Task state.

## Open Questions

- None at Foundation level.

## Freeze Criteria

- Minimum lifecycle conditions agreed (state names frozen only then).
- Consistent with TASK-MODEL.md, AUTHORITY-MODEL.md and EXECUTION-SEMANTICS.md.
