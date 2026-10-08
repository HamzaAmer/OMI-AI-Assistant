# Platform Layers

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

Establish the conceptual layering of JARVIS and what each layer may and may not do.

## Scope

Conceptual layers only. No code, schemas, products or deployment topology. Layers are logical groupings, not necessarily separate processes.

## Decisions

### Layer overview

The numbering is an enumeration, not a strict call hierarchy. The binding rules are the invariants below.

```
Interfaces (desktop, mobile, voice, CLI, API)        -- interfaces to JARVIS, outside the layers

1. CORE / KERNEL
   canonical invariants, canonical Task semantics, identity primitives,
   authority hooks/contracts, safety/control primitives

2. TRUSTED PLATFORM SERVICES
   Task Service, Policy Engine, Orchestration Service, Memory Service,
   Audit Service, Scheduler, Runtime Supervisor

3. INFRASTRUCTURE SERVICES
   Event Bus, telemetry, persistence infrastructure,
   indexing/search infrastructure, notification infrastructure

4. INTELLIGENCE LAYER
   Planner, Agents, Reasoners

5. EXECUTION LAYER
   Capability Runtime (Trusted Execution Service), Capabilities,
   Workflows where they execute effects, Adapters, External Systems
```

### 1. JARVIS Core / Kernel

The smallest trusted platform layer. It owns only platform invariants and canonical coordination concepts. Conceptually it may own:

- identity primitives
- canonical Task semantics (lifecycle semantics and canonical state transitions)
- contract / envelope definitions
- authority enforcement hooks / contracts
- audit requirements
- runtime supervision contracts
- safety / control primitives

Core defines **what the rules and shapes are**; other layers carry out the work. Core is **not** the durable Task record store. Core must NOT contain domain expertise or specialized reasoning, and must NOT contain: trading intelligence, coding intelligence, email intelligence, research intelligence, domain prompts, specific LLM behavior, application-specific workflows.

### 2. Trusted Platform Services

Trusted infrastructure services outside Core: **Task Service**, Policy Engine, Orchestration Service, Memory Service, Audit Service, Scheduler, Runtime Supervisor. **"Trusted" does not mean "inside Core."** They are trusted because the platform depends on their correctness, and they are held to Core's contracts.

### 3. Infrastructure Services

Event Bus, telemetry, persistence infrastructure, indexing/search infrastructure, notification infrastructure. No product selection is made. The Event Bus is transport, not intelligence.

### 4. Intelligence Layer

Planner, Agents, Reasoners. These may use probabilistic/AI behavior. They must not bypass platform authority.

### 5. Execution Layer

**Capability Runtime** (a **Trusted Execution Service** within the Execution Layer, not part of Core), Capabilities, Workflows where they execute effects, Adapters, External Systems. All meaningful external side effects must cross controlled execution boundaries; see CAPABILITY-EXECUTION-MODEL.md.

### Placement table

| Component | Placement |
|---|---|
| Canonical Task semantics | Core |
| Task records (system of record) | Task Service (Trusted Platform Service) |
| Planner | Intelligence Layer |
| Orchestrator | Orchestration Service (Trusted Platform Service) |
| Policy Engine (PDP) | Trusted Platform Service |
| Policy Enforcement Point | Capability Runtime (Trusted Execution Service, Execution Layer) |
| Memory | Memory Service (Trusted Platform Service) |
| Audit | Audit Service (Trusted Platform Service) |
| Event Bus | Infrastructure Service |

## Non-Goals

- Selecting products, languages, topology or deployment units.
- Declaring each service a separate process.
- Adding layers or components beyond those named.

## Invariants

- Core contains no domain expertise and performs no specialized reasoning.
- Core defines Task semantics but does not persist Task records.
- **Intelligence may REQUEST actions. It may not bypass execution policy and directly perform privileged side effects.**
- All meaningful external side effects cross controlled execution boundaries.
- Trusted services are not part of Core merely because they are trusted.
- Capability Runtime is in the Execution Layer, not Core.
- Planner and Orchestrator are in different layers and remain separate.
- The Intelligence Layer is replaceable without modifying Core.
- Removing every Agent leaves Core and the trusted services valid.

## Risks / Failure Modes

- Core creep, justified as "platform invariant".
- Trusted services become a de facto second Core with unbounded responsibility.
- Intelligence components obtain privileged access through a side channel.
- The layer numbering is read as a strict call hierarchy and creates artificial indirection.
- Trusted services depend on Intelligence components (hidden dependency).
- Workflows that execute effects are treated as exempt from the Capability Runtime.

## Open Questions

- None at Foundation level.

## Freeze Criteria

- Layer responsibilities accepted without contradictions in the other architecture documents.
- Core's concern list reviewed and trimmed to the minimum justified.
- Recorded as a decision in `docs/decisions/`.
