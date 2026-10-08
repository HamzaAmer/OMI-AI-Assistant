# System Boundaries

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

Define what is inside and outside JARVIS Core, and how external systems relate to the platform.

## Scope

Conceptual boundaries only. No implementation, technology or protocol selection.

## Decisions

1. **JARVIS is a platform, not a single Agent.**
2. **Core handles platform-level governance and coordination, not domain expertise.**
3. Core-level concerns MAY include, conceptually:
   - identity primitives
   - Task lifecycle semantics and canonical state transitions
   - contract / envelope definitions
   - authority enforcement hooks
   - audit requirements
   - runtime supervision contracts
   - safety / control primitives

   Event transport, Task record custody, policy decisions, memory, audit storage, orchestration and scheduling are *not* Core; they are Infrastructure or Trusted Platform Services, and the Capability Runtime is a Trusted Execution Service in the Execution Layer (PLATFORM-LAYERS.md). This list is conceptual. It does not select implementations and is not a commitment that each item is a separate module. Layering, and the placement of trusted services (Policy Engine, Memory Service, Orchestration Service, etc.) outside Core, is defined in PLATFORM-LAYERS.md; the authoritative Core scope is stated there.
4. **Core does NOT contain:**
   - trading logic
   - coding intelligence
   - email logic
   - research intelligence
   - voice intelligence
   - domain prompts
   - specific LLM behavior
5. **If every Agent is removed, JARVIS Core remains a valid platform**, without specialized intelligence.
6. **External systems connect only through contracts and adapters.**
7. **Intelligence may request actions; it may not bypass execution policy and directly perform privileged side effects.**

### Single-user scope (v1)

JARVIS v1 is designed around **one primary human authority principal per deployment**. Multi-user account management is out of scope. The architecture must not encode assumptions that make multiple principals impossible later.

The identity model may conceptually distinguish: Human Principal, Agent Identity, Service Identity, External System Identity. Only one primary Human Principal is in scope for v1.

### Gold Dash

Gold Dash is an existing, completed, architecturally frozen external trading engine. It is classified as:

**External Specialized Trading Engine**

Future conceptual boundary (not implemented, not scheduled):

```
JARVIS
  → Trading Contract
    → Gold Dash Adapter
      → Gold Dash
```

- Gold Dash is autonomous. Its internal activity is handled through a Delegated Execution Session, not by modeling each trade as a Task (DELEGATED-EXECUTION.md).
- The Adapter is the official control boundary; no hidden direct-control paths and no hidden emergency bypass. An independent emergency interface, if one actually exists, may be modeled only as an explicit, governed Emergency Control Capability via an explicit Emergency Adapter (CAPABILITY-EXECUTION-MODEL.md). None is assumed for Gold Dash.
- Gold Dash remains frozen and is not assumed to support Authority Lease semantics. Autonomous delegated execution is not enabled until the integration proves the control boundary can enforce lease semantics (DELEGATED-EXECUTION.md). JARVIS must not modify Gold Dash to satisfy this architecture phase.
- Gold Dash code is not copied into or imported by this repository.
- Gold Dash is not modified by JARVIS work.
- The Trading Contract is defined by JARVIS needs, not by Gold Dash internals.

## Non-Goals

- Selecting languages, frameworks, databases, brokers or LLM providers.
- Defining the Trading Contract or Adapter now.
- Multi-user account management in v1.
- Enumerating a final, complete list of Core modules.

## Invariants

- Core contains no domain logic.
- Core has no compile-time or runtime dependency on any specific Agent.
- Every external system is reached through an Adapter conforming to a JARVIS contract.
- Interfaces reach Core only through defined entry points.
- v1 assumes a single primary human authority principal without precluding more later.
- Memory is a Platform Service, not an Agent; memory access is scoped.

## Risks / Failure Modes

- Core creep: "just this one rule" of domain logic enters Core.
- Adapters leak external-system semantics into contracts, coupling JARVIS to Gold Dash internals.
- The conceptual Core concern list is mistaken for a module design and over-built.
- Safety controls (e.g. kill switch) depend on an external system being reachable.

## Open Questions

- None at Foundation level. (Whether "Core" is one deployable unit or a logical grouping is deliberately left to Phase 1.)

## Freeze Criteria

- Core concern list reviewed and trimmed to the minimum that is justified.
- Contract/Adapter rule agreed, including the emergency control rule.
- Consistent with AUTHORITY-MODEL.md and COMPONENT-TAXONOMY.md.
