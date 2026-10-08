# JARVIS Vision v0.1

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

State what JARVIS is, why it exists, and the principles every later design decision must respect.

## Scope

Vision-level intent only. No technology, schema or implementation choices.

## Decisions

### What JARVIS is

JARVIS is a **Personal Intelligence and Agent Operating Platform**. It coordinates:

- goals
- tasks
- events
- memory
- specialized agents
- capabilities
- external systems
- policies
- automation

The user always retains ultimate authority.

JARVIS is **not a Super Agent**. Chat, voice, desktop UI, mobile UI, CLI and other interaction methods are **interfaces to JARVIS, not JARVIS itself**.

### Platform-level outcomes

UNDERSTAND, DECIDE, ACT and LEARN are **platform-level capabilities / outcomes**. They are not functions performed by the Core.

| Outcome | Meaning |
|---|---|
| **UNDERSTAND** | Relevant goals, context, state and events are understood. |
| **DECIDE** | It is determined what should happen and which component should handle it. |
| **ACT** | Permitted actions are executed through controlled capabilities. |
| **LEARN** | Useful knowledge, outcomes and context are retained under explicit memory governance. |

Each outcome may be fulfilled by different combinations of deterministic rules, context services, the Planner, specialized Agents, Workflows, Capabilities and Memory. The Core itself is not the "brain".

**JARVIS is intelligent as a system; the Core does not need to be intelligent.**

"Learn" does **not** mean autonomous self-modification. JARVIS does not rewrite its own code, policies or authority.

### Architectural principles

1. Core stays minimal.
2. Specialized intelligence stays outside Core.
3. Agents are replaceable.
4. Capabilities are permission-controlled.
5. Significant external actions are observable and auditable.
6. Memory is scoped, sourced and governed.
7. No Agent becomes a hidden dependency of the platform.
8. JARVIS owns orchestration; specialized components own expertise.
9. Deterministic mechanisms are preferred where they are sufficient.
10. The user retains ultimate authority.

### Memory principles

- Memory is a **Platform Service, not an Agent**.
- Memory is **not** synonymous with a Vector Database.
- Potential future categories (conceptual, not a schema): Working Memory, Episodic Memory, Semantic Memory, Procedural Memory, User Profile, Agent State.
- No storage technology is chosen.
- Agent access to Memory is scoped. No Agent receives automatic access to all memory.
- Task Context, Memory and Audit are distinct. Task Context is not automatically Long-Term Memory, and Memory writes may require governance.
- Audit History belongs to the Audit Service as authoritative security/operational evidence (AUDIT-MODEL.md); it is not a Memory category and not semantic user memory, and semantic Memory is not authoritative Audit storage. Governed Audit-Derived Memory may later be projected from audit evidence, with provenance, but is never the authoritative Audit record.
- Audit, application logs, telemetry, Memory and Task Context are distinct and not interchangeable.
- Private chain-of-thought is not stored.
- Future explainability relies on structured decision evidence: trigger, relevant context, policy evaluation, selected executor, requested action, result, state changes, memory changes.

## Non-Goals

- Not a chatbot, and not a wrapper around one LLM.
- Not a monolithic or "super" agent.
- Not a trading application (trading is an external specialized engine, see SYSTEM-BOUNDARIES.md).
- Not autonomous self-modification.
- Not tied to any specific framework, database, message broker or LLM provider at this stage.
- Not a collection of loosely connected agents without shared governance.

## Success Criteria

- Adding a new Agent does not require modifying Core.
- Replacing an Agent does not destroy the Task it was working on.
- External systems connect only through defined contracts/adapters.
- Important actions are traceable.
- JARVIS remains understandable as it scales.
- Removing every Agent leaves a valid (if unintelligent) platform.

## Invariants

- The user has ultimate authority and can revoke delegated authority.
- Interfaces never contain platform logic.
- Intelligence is never a hidden dependency of Core.

## Risks / Failure Modes

- Core accretes domain logic over time ("Core creep").
- "Multi-agent" becomes a goal rather than a means, producing agents where functions would do.
- Memory becomes an unscoped shared pool, leaking context between agents.
- Vision terms ("Understand", "Decide") are read as requiring an LLM; they may be satisfied deterministically.

## Open Questions

- None currently blocking Foundation approval (see RFC-0001 §18).

## Freeze Criteria

- Architecture review completed with no unresolved contradictions across the architecture documents and RFC-0001.
- Success Criteria are each expressible as a verifiable check.
- Recorded as a decision in `docs/decisions/`.
