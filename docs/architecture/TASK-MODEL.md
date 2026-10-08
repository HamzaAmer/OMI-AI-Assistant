# Task Model

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

Define who defines Task rules, who custodies Task records, and how execution of Tasks is divided among platform components. Resolves Task record custody and concurrent-executor semantics.

## Scope

Conceptual only. No database schema, storage technology, table structure, serialization format, API, class or message format.

## Decisions

### Separation of responsibilities

| Component | Responsibility |
|---|---|
| **Core** | Defines canonical Task semantics, lifecycle rules and invariants. Does **not** act as the durable Task record store. |
| **Task Service** (Trusted Platform Service) | Authoritative custodian / system of record for Task records and Task lifecycle state. |
| **Orchestration Service** (Trusted Platform Service) | Coordinates execution using Tasks. Does **not** become the owner or system of record for Task data merely because it schedules Tasks. |
| **Agents / Workflows** | Execute assigned work. |

The Planner (Intelligence Layer) proposes or revises plans. **Planner ≠ Orchestrator.**

### What the Task Service conceptually maintains

- Task identity
- parent/child relationship
- current lifecycle state
- requester
- current primary executor
- dependencies
- authorization context references
- approval/delegation references
- relevant execution history references
- completion outcome
- failure classification
- waiting/resume information
- correlation information

This is conceptual, not a schema. Authorization items are references and evidence, never standing permission (AUTHORITY-MODEL.md). Execution history references point to evidence; the Audit Service holds audit evidence (AUDIT-MODEL.md).

### Primary Task Executor

**A single Task has at most one Primary Task Executor at a time.** This gives one clear accountable executor.

- Parallel work is normally represented by child Tasks, Workflow branches, or independent Tasks with dependencies.
- A Task MAY have supporting components, observers or subordinate work, but only one component holds the Primary Task Executor role at a given moment.
- Executor replacement is an explicit lifecycle transition / handoff recorded by the Task Service. Changes of primary executor are auditable.
- The mechanism for executor leases or exclusivity is not defined, and no database locking is designed here.

### Orchestration Service

The Orchestration Service coordinates: dependencies, scheduling, execution progression, waiting/resume, cancellation, retry policy application, recovery coordination, and executor assignment/handoff. It should remain deterministic where possible and must not embed generalized reasoning merely because planning may require reasoning. It requests Task state changes; the Task Service records them under Core's rules.

### Task Context, Memory and Audit

- **Task Context:** temporary or task-scoped information needed to perform work.
- **Memory:** governed retained context/knowledge/state intended for future use.
- **Audit:** security/operational evidence of what happened.

These are distinct and not interchangeable. Task Context is not automatically promoted into Memory; Memory is not authoritative Audit storage; Audit history is not an Agent's general semantic memory. They may reference one another. A fact may exist in more than one only when governance explicitly requires it. Governed Audit-Derived Memory may be projected from audit evidence but is never the authoritative Audit record (AUDIT-MODEL.md).

## Non-Goals

- Defining a schema, state names, transitions, API or storage.
- Defining the executor lease or handoff mechanism.
- Designing locking or concurrency control.

## Invariants

- Core defines Task semantics but does not persist Task records itself.
- The Task Service is the authoritative custodian of Task records.
- The Orchestration Service coordinates Tasks but does not own their canonical records.
- A Task has at most one Primary Task Executor at a time.
- Executor change is an explicit, auditable handoff.
- Parallel work normally uses child Tasks or Workflow branches.
- Planner ≠ Orchestrator.
- A Task never holds unrestricted executable permission.

## Risks / Failure Modes

- Task Service becomes a bottleneck or single point of failure.
- Orchestration Service keeps shadow Task state that diverges from the system of record.
- Handoff races leave two components acting as primary executor.
- "Supporting components" quietly perform primary work.
- Child-Task proliferation makes progress hard to understand.

## Open Questions

- None at Foundation level. Handoff and lease mechanisms are Phase 1 design.

## Freeze Criteria

- Consistent with TASK-OWNERSHIP.md, PLATFORM-LAYERS.md, AUDIT-MODEL.md and GLOSSARY.md.
- Minimum lifecycle conditions agreed (state names frozen only then).
