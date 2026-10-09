# Core Ports

Status: **CORE IMPLEMENTATION DESIGN v1.0 — FROZEN** (accepted with RFC-0003 on 2026-10-09; changes require a new RFC or an explicit superseding design decision — see ADR-0003; conforms to Core Architecture v1.0 and Foundation Architecture v1.0, both frozen)

## Purpose

Define the minimal conceptual external contracts the application layer around Core will need, so that Core stays pure while the platform can still obtain time, identities, state, policy decisions, audit evidence and event publication.

## Scope

Conceptual boundaries only. No interfaces, signatures, protocols, technologies or implementations. Each port is justified by a frozen requirement; nothing is added without one.

## Decisions

### Ports are not Core

**Ports are not Core domain logic. Core does not know ports exist.** A port is a boundary used by the *application layer* (in frozen-architecture terms, the Task Service, Orchestration Service and other Trusted Platform Services acting around Core). The application layer calls a port, receives a value, and passes that value into Core as explicit context (CORE-IMPLEMENTATION-DESIGN.md). Core never calls a port, never receives a port, and never imports infrastructure. Infrastructure implements ports; Core never sees the implementation.

```
Infrastructure  implements →  Port  ← used by →  Application layer  → explicit inputs →  Core
```

### Port set

| Port | Why it is needed (frozen requirement) | Direction | What crosses the boundary (conceptual) |
|---|---|---|---|
| **Clock Port** | Core must never read the wall clock; transitions, attempts, operations and contracts need timestamps (CORE-CONTRACTS.md envelope: timestamp). | Application ← infrastructure | A timestamp. |
| **Identity Generation Port** | Core validates but does not generate identities; Task, Execution Attempt, Operation, Operation Attempt and Event identities must be created somewhere (CORE-CONTRACTS.md). | Application ← infrastructure | A new identity of a requested kind, stable and unique within scope, immutable once assigned. |
| **Task Repository Port** | The Task Service is the system of record for Tasks; Core persists nothing (Foundation; RFC-0002 §6). | Application ↔ infrastructure | Load a Task snapshot (including execution record) for a Task Identity together with an opaque **State Revision Token**; record an accepted decision's resulting state, supplying that token. |
| **Audit Port** | The Audit Service owns authoritative audit evidence; protected execution requires durable Audit Intent and Completion Evidence (Foundation audit model). | Application → infrastructure | A request to durably record audit evidence (Audit Intent, Completion Evidence) related to a decision; confirmation of durability. |
| **Policy Decision Port** | The Policy Engine is the PDP; authority is deny-by-default and fails closed; Core is neither PDP nor PEP and only applies rules requiring supplied control evidence (Foundation; RFC-0002 §6). | Application ← infrastructure | A request for a policy decision about an action; a decision (or reference to one) the application layer may supply to Core as authorization context. |
| **Event Publication Port** | Events are transported by the Event Bus; Core produces facts but does not publish (Foundation; RFC-0002 §19). | Application → infrastructure | A request to publish Core domain facts, wrapped in the Core envelope, with confirmation. |

### Requirements per port (conceptual)

**Clock Port.** Supplies a timestamp on request. Core treats timestamps as opaque ordered values. A decision uses the timestamp supplied for that decision and nothing else. No time source, format or precision is chosen.

**Identity Generation Port.** Supplies identities that are stable, unique within the required scope, and immutable once assigned. The application layer must record a supplied identity with the decision that uses it (an application-step retry must not mint a different identity for the same intent; see the atomicity requirements). No scheme (UUID, ULID, snowflake, database sequence) is chosen.

**Task Repository Port.** Must let the application layer (a) read an authoritative Task snapshot together with an **opaque State Revision Token** and (b) record an accepted decision's resulting state, with the application layer supplying the token it received. The repository implementation will later use the token to detect stale or concurrent updates, so that a decision based on a stale state is not recorded alongside a newer one (a *consistency requirement*: the single Primary Task Executor and single active Execution Attempt must not be violated by concurrent decisions). The token is application / repository consistency metadata: it is not part of Core Task state, and Core does not interpret, generate, increment or depend on it. Stale-write rejection happens outside Core. No locking technology and no token format is chosen, and no separate concurrency port exists. The repository stores values; it applies no lifecycle rules (those are Core's).

**Audit Port.** Must allow audit evidence to be requested and its durability to be confirmed before dependent steps proceed. It is the application layer's route to the Audit Service; it carries the evidence Core has said is required. Core never decides audit content beyond the frozen semantics, and the port does not give Core audit knowledge.

**Policy Decision Port.** Lets the application / execution layer obtain a policy decision from the Policy Engine (the PDP). The application layer may pass relevant authorization context into Core, for example control authorization context for a PAUSE, RESUME or CANCEL command; Core applies only the deterministic rule that the required control evidence must be present. Core does not call this port, does not authenticate policy evidence and is not the PEP; the Capability Runtime remains the PEP for protected external actions. If no decision can be obtained, the application layer cannot supply the context, so the control command is not submitted or Core rejects it for absent evidence. The port does not return "permission" that outlives its scope; evidence is context, not standing permission (Foundation).

**Event Publication Port.** Accepts facts to publish. It must support at-least-once delivery with idempotence by Event Identity (atomicity requirement 5). It does not decide what a fact means; Core defines the fact's semantics.

### Candidates considered and not proposed

| Candidate | Why not a port in this RFC |
|---|---|
| Configuration | Core has no ambient configuration; any parameter is an explicit input. No frozen requirement for a port. |
| Logging / telemetry | Application logs and telemetry are distinct from audit (Foundation) and are an infrastructure concern outside Core; not a Core-adjacent requirement. |
| Memory | Memory Service is a platform service unrelated to Core decisions (Core provides no semantic Memory). |
| Capability execution | The Capability Runtime is the PEP; protected execution is outside Core. Not a Core-adjacent port. |
| Scheduler | Temporal triggers reach the application layer as ordinary inputs; Core's Wait Reasons (for example scheduled time) are data, not a dependency. |
| Reconciliation source | Reconciliation evidence arrives as explicit context (a reference); how it is obtained belongs to later Outcome/Audit Reconciliation design. |
| Random / entropy | Covered by the Identity Generation Port; no other Core need. |

## Non-Goals

- Defining interfaces, signatures, protocols, error models or technologies.
- Designing the Policy Engine, Audit Service, Task Service or Event Bus.
- Giving Core knowledge of any port.

## Invariants

- Core depends on no port and no infrastructure.
- Every value a port supplies reaches Core only as an explicit input, except the State Revision Token, which never reaches Core at all.
- Core does not interpret, generate, increment or depend on the State Revision Token.
- Ports carry no lifecycle rules, no authorization logic and no invariants; those stay in Core and the PDP/PEP.
- Every port is justified by a frozen requirement.
- Port names and shapes leak no infrastructure vocabulary (tables, queues, topics, connections, vendors).

## Risks / Failure Modes

- Ports grow into a general service-locator or a place for domain logic.
- The repository port quietly becomes the owner of lifecycle rules (two sources of truth).
- The State Revision Token leaks into Core state or Core logic, coupling Core to repository concurrency.
- A policy "decision" cached or reused beyond its scope becomes standing permission.
- Port set expands without a frozen requirement.
- Infrastructure vocabulary leaks into port definitions and then into Core.

## Open Questions

None. See RFC-0003 §24.

## Acceptance Criteria

- The architect confirms the six ports and the exclusions above.
- No port requires Core to perform I/O or hold infrastructure knowledge.
- No technology is selected.
