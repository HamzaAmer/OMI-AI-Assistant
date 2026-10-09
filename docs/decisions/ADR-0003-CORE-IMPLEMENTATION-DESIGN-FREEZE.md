# ADR-0003 — JARVIS Core Implementation Design v1.0 Freeze

Status: **ACCEPTED — FROZEN**

Date: 2026-10-09

Reference: `docs/rfc/RFC-0003-CORE-IMPLEMENTATION-DESIGN.md`

## Why the Core Implementation Design is being frozen

Phase 1B produced an implementation-neutral design for the frozen Core Architecture v1.0: the Core modules, the application and infrastructure boundaries, the decision model, the ports, the test strategy and the first implementation slice. Two design reviews and a final review resolved every design question, and RFC-0003 carries no unresolved blocker. Technology selection and implementation need a stable design to conform to. Freezing it prevents silent drift while leaving technology choices open.

Frozen does not mean finished. JARVIS is not built; no application implementation has started and no implementation technology has been selected.

## Decisions recorded

- Core is deterministic given explicit inputs and infrastructure-free.
- Core performs no I/O: no clock, randomness, environment, filesystem, database, network or external-service access. Timestamps and generated identities are supplied from outside Core.
- Core is neither the PDP nor the PEP. It never calls the Policy Engine, never enforces external authorization and never authorizes an external side effect.
- Ports live outside Core, in the application layer. The six conceptual ports are Clock, Identity Generation, Task Repository, Audit, Policy Decision and Event Publication.
- Core, application layer and infrastructure are separated explicitly; dependencies point toward Core.
- The six Core-domain modules are Identity, Task Lifecycle, Execution Model, Contract Model, Failure Model and Control / Safety Semantics. They are not services.
- State changes follow: current state + command + explicit context → Core Decision. A decision may carry produced domain facts and requested effects but Core never persists or publishes.
- Validate before deciding; persist externally afterward. No partially applied state is representable.
- WAITING evidence is reason-specific. An Outcome Reconciliation wait requires an explicit Reconciliation Disposition before READY, SUCCEEDED or FAILED; an unresolved disposition leaves the Task WAITING; no unsafe Operation retry occurs while an Unknown Outcome is unresolved.
- No PAUSING state exists. A pending pause remains application / orchestration state outside Core state; the Task stays RUNNING until the safe control boundary, and RUNNING → PAUSED requires safe-boundary and attempt-termination evidence and releases the executor.
- The State Revision Token is opaque repository / application metadata, not Core state; Core never interprets, generates or increments it, and stale-write rejection happens outside Core.
- PAUSE, RESUME and CANCEL authorization is command-specific; Core only requires the presence of the appropriate control context. Authority re-evaluation when a WAITING Task becomes executable is an application / execution-layer and Capability Runtime obligation.
- READY → RUNNING does not authorize protected external actions; protected execution remains governed at the Capability Runtime (PEP).
- Core tests run without external infrastructure; the full 64-pair lifecycle matrix is the executable form of the frozen transition table.
- Slice 1 is intentionally limited to lifecycle semantics and their tests: identity/reference primitives, the Task state model, validation of the 21 transitions, terminal protection, the WAITING / PAUSED distinction, Primary Executor entry/exit rules, explicit transition-context validation and the complete lifecycle matrix tests.
- Technology selection remains intentionally undecided and must conform to the frozen Foundation, Core Architecture and Core Implementation Design.

## What is included in the freeze

`docs/design/CORE-IMPLEMENTATION-DESIGN.md`, `docs/design/CORE-PORTS.md`, `docs/design/CORE-TEST-STRATEGY.md`, RFC-0003, and this ADR. Accepted file hashes are recorded in `CORE-IMPLEMENTATION-DESIGN-v1.0-MANIFEST.md`.

## What remains intentionally undecided

Programming language, framework, database, message broker, orchestration product, AI framework, LLM provider, embedding system and cloud platform; identifier formats; locking or concurrency technology and the State Revision Token format; serialization, transport and API syntax; exception classes; persistence and event consistency mechanisms. These are left to Phase 1C (Technology Selection) and later RFCs, evaluated against the technology-selection gates in RFC-0003 §21.

## Rule for future changes

Changes to frozen Core Implementation Design decisions require a new RFC or an explicit superseding design decision, recorded in `docs/decisions/`. Implementation and technology selection must conform to this baseline and may not silently change it. Foundation Architecture v1.0 (ADR-0001) and Core Architecture v1.0 (ADR-0002) remain frozen and take precedence.
