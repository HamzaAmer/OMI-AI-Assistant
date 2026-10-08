# ADR-0002 — JARVIS Core Architecture v1.0 Freeze

Status: **ACCEPTED — FROZEN**

Date: 2026-10-09

Reference: `docs/rfc/RFC-0002-JARVIS-CORE-ARCHITECTURE.md`

## Why the Core Architecture is being frozen

Phase 1 produced a consistent, reviewed definition of the JARVIS Core on top of the frozen Foundation Architecture v1.0. Two architecture reviews, an execution-attempt model decision and a final acceptance review resolved every Core-level question, and RFC-0002 carries no unresolved blocker. Core implementation design needs a stable baseline to conform to. Freezing it prevents silent drift while leaving implementation choices open.

Frozen does not mean finished. JARVIS is not built; no application implementation has started. The freeze fixes Core semantics and vocabulary, not the system.

## Decisions recorded

- Core is the smallest stable kernel of canonical platform semantics. It owns definitions and invariants, not infrastructure implementations.
- Core depends on no service, Agent or domain implementation. Dependencies point toward Core contracts, never from Core toward service implementations.
- The Task Service stores Tasks; Core defines their semantics.
- The eight canonical Task states are CREATED, READY, RUNNING, WAITING, PAUSED, SUCCEEDED, FAILED and CANCELLED. SUCCEEDED, FAILED and CANCELLED are terminal.
- Terminal Tasks do not resurrect; re-attempting a terminal goal requires a new or explicitly linked successor Task.
- One Primary Task Executor exists only while the Task is RUNNING.
- The execution hierarchy is Task → Task Execution Attempt → Operation → Operation Attempt, with four distinct identities.
- Operation retries may occur within one Task Execution Attempt; the Task round-trips through READY only when the Task Execution Attempt itself ends.
- Operation Identity and Operation Attempt Identity are distinct. The same logical Operation keeps its Operation Identity across legitimate retries; every concrete try has a new Operation Attempt Identity.
- An Unknown Outcome blocks unsafe retry and moves the Task RUNNING → WAITING with Wait Reason Outcome Reconciliation; the attempt ends and the executor is released.
- Action-level policy outcomes do not map directly to Task state.
- The Planner and the Orchestrator remain separate.
- The Scheduler handles temporal triggers; the Orchestration Service coordinates execution.
- Contract semantics (identities, correlation versus causation, envelope capabilities, versioning, failure classification, Execution Result versus Attempt Termination) are technology-neutral.
- Core invariants are enforced by deterministic platform mechanisms and cannot be overridden by Agent reasoning or prompts.
- Implementation choices remain intentionally undecided.

## What is included in the freeze

`docs/architecture/CORE-ARCHITECTURE.md`, `docs/architecture/CORE-TASK-LIFECYCLE.md`, `docs/architecture/CORE-CONTRACTS.md`, RFC-0002, and this ADR. Accepted file hashes are recorded in `CORE-ARCHITECTURE-v1.0-MANIFEST.md`.

## What remains intentionally undecided

Programming languages, frameworks, databases, message brokers, orchestration products, AI frameworks, LLM providers, embedding systems and cloud platforms; schemas, APIs, identifier formats, serialization and transport; whether Core is one deployable unit or a logical grouping; retry counts; executor lease or locking mechanisms; version-numbering syntax. These are left to Phase 1B (Core Implementation Design) and later RFCs.

## Rule for future changes

Changes to frozen Core Architecture decisions require a new RFC or an explicit superseding architecture decision, recorded in `docs/decisions/`. Implementation must conform to this baseline and may not silently change it. Foundation Architecture v1.0 (ADR-0001) remains frozen and takes precedence.
