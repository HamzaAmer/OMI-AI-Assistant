# Component Taxonomy

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

Give each kind of component one clear meaning so that terms do not overlap.

## Scope

Conceptual definitions only. A "component" here is a role, not a deployable unit. Layer placement is defined in PLATFORM-LAYERS.md.

## Decisions

### Governing principle

**Use the least intelligent component capable of reliably completing the job.**

Preference order:

```
Function → Capability → Workflow → Agent
```

Do not use agentic behavior where deterministic logic is sufficient.

### Definitions

| Term | Definition |
|---|---|
| **CORE** | Small trusted platform governance layer; owns platform invariants and canonical coordination concepts only. |
| **SERVICE** | Persistent infrastructure capability. One of: a *Trusted Platform Service* (Task Service, Policy Engine, Orchestration Service, Memory Service, Audit Service, Scheduler, Runtime Supervisor); a *Trusted Execution Service* (Capability Runtime, Execution Layer); or an *Infrastructure Service* (Event Bus, Telemetry, Persistence, Search/Indexing, Notification). |
| **AGENT** | A specialized decision-making entity with identity, goal/context, state, policies, capabilities, a decision mechanism, and a lifecycle. |
| **FUNCTION** | A bounded deterministic software operation internal to a component. It has no independent identity, no independent lifecycle, does not autonomously choose goals, does not independently hold authority, and should normally have no uncontrolled external side effect. |
| **CAPABILITY / TOOL** | A bounded executable action, exposed across a controlled execution boundary. It does not independently "think". Every Capability definition eventually declares a Baseline Capability Classification; the Policy Engine may add a Contextual Policy Classification that only elevates restriction (CAPABILITY-EXECUTION-MODEL.md). |
| **WORKFLOW** | A predefined deterministic or semi-deterministic sequence of steps. |
| **ADAPTER** | Boundary translator between JARVIS contracts and an external system. |
| **INTERFACE** | Human/system interaction surface: desktop, mobile, voice, CLI, API. |
| **PLANNER** | Transforms complex goals into plans (Intelligence Layer). |
| **ORCHESTRATOR** | Executes and supervises plans: dependencies, scheduling, retries, timeouts, cancellation, concurrency, recovery, executor assignment/handoff (realized as the Orchestration Service). Deterministic where possible; it coordinates Tasks but does not own Task records (the Task Service does). |
| **CAPABILITY RUNTIME** | Trusted Execution Service in the Execution Layer; the protected execution boundary and PEP for Capabilities. Not part of Core; does not reason. |
| **TASK SERVICE** | Trusted Platform Service; authoritative custodian / system of record for Task records and lifecycle state. |
| **AUDIT SERVICE** | Trusted Platform Service; maintains durable security/operational evidence, including Audit Intent and Audit Completion Evidence for protected execution. Audit History belongs here. Distinct from application logs, telemetry and Memory. |
| **POLICY ENGINE** | Policy Decision Point: evaluates whether requested actions are `ALLOW`, `DENY` or `REQUIRE_APPROVAL`. It decides; the execution boundary enforces. |
| **MEMORY** | Platform-governed storage and retrieval of context, knowledge, state and history, provided by the Memory Service. Memory is a Platform Service, not an Agent, and is not Audit storage; governed Audit-Derived Memory may be projected from Audit evidence. |

### Escalation rule for Functions

If an operation crosses a security, permission or external-effect boundary, it should generally be modeled as, or exposed through, a **Capability** rather than treated as an ordinary Function.

### Disambiguation

- A Function is internal to a component; a Capability is addressable across a boundary and subject to policy.
- A Capability has no goal or decision loop; if it needs one, it is an Agent or Workflow.
- A Workflow does not choose its own steps at runtime beyond predefined branching; if it does, it is an Agent.
- Planner plans (Intelligence Layer); Orchestrator executes and supervises (Orchestration Service). **Planner ≠ Orchestrator.** A plan grants no authority. An Agent MAY be used to implement a Planner; that is an implementation choice.
- An Adapter translates; it holds no domain decisions.
- An Interface is not JARVIS and holds no platform logic.
- An Automation (AUTOMATION-MODEL.md) is a definition, not a component kind, and is not an Agent.

### Gold Dash

Gold Dash should **not** be forced into the Agent abstraction merely because JARVIS is multi-agent.

Gold Dash is currently classified as: **External Specialized Trading Engine.** It is reached through an Adapter under a Delegated Execution Session (DELEGATED-EXECUTION.md).

## Non-Goals

- Mandating that every term map to a separate process, module or package.
- Creating base classes or interfaces for these terms.
- Adding further component types without review.

## Invariants

- Each component fits exactly one definition above.
- The preference order is applied before introducing an Agent.
- No component bypasses the Policy Enforcement Point for protected actions.
- Intelligence may request actions; it may not directly perform privileged side effects.
- Functions hold no authority and no uncontrolled external side effect.
- Memory is a Platform Service, not an Agent.
- Capability Runtime is in the Execution Layer, not Core.
- Task Context, Memory and Audit are distinct concepts.
- Planner ≠ Orchestrator.

## Risks / Failure Modes

- Terms drift and become synonyms (everything called an "agent").
- Over-classification creates ceremony for trivial functions.
- A Function with a hidden external effect evades policy (mitigated by the escalation rule).
- Planner/Orchestrator split becomes artificial for simple tasks.

## Open Questions

- None at Foundation level. Placement questions are resolved by PLATFORM-LAYERS.md.

## Freeze Criteria

- Each term has at least one worked example classification.
- Consistent with PLATFORM-LAYERS.md, SYSTEM-BOUNDARIES.md and GLOSSARY.md.
