# Automation Model

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

Define standing automations (rules, monitors, schedules) and how they relate to Tasks, Workflows and Agents.

## Scope

Conceptual. No rule language, scheduler product or storage choice.

## Decisions

An **Automation** is a persistent trigger + policy + target definition that can create, resume or invoke work when conditions are met.

**An Automation is not automatically a Task.**

Trigger kinds (conceptual): time trigger, event trigger, condition trigger, external notification trigger.

Conceptual model:

```
Trigger
  → Automation Policy
    → Ignore / Notify / Resume Task / Create Task / Invoke Workflow
```

- A monitoring rule is normally an Automation or Rule, **not** a continuously-running Agent, unless real ongoing reasoning is actually necessary.
- Principle preserved: use the least intelligent sufficient component.
- Automations are evaluated by deterministic platform mechanisms (e.g. the Scheduler and Event routing); the Event Bus carries events but does not decide.
- Work started by an Automation is subject to the Authority Model; an Automation does not itself hold unrestricted authority. Automation-triggered protected side effects pass through the Capability Runtime like any other request.

## Non-Goals

- Choosing a rule language or scheduler.
- Treating every Automation as a Task, or every monitoring need as an Agent.
- Defining who may create Automations (Authority Model concern).

## Invariants

- An Automation is not a Task; its firing may create or resume one.
- Creating or changing an Automation is itself an authorized, audited action when significant.
- Resuming a Task via an Automation triggers re-evaluation of authority.
- Automation outcomes are limited to the conceptual set: ignore, notify, resume Task, create Task, invoke Workflow.
- Automations obey Execution Semantics (deduplication, no blind retry of unsafe actions).

## Risks / Failure Modes

- Automations multiply into unmanaged hidden behavior.
- Trigger storms (event floods) create Task floods.
- Duplicate event delivery fires an Automation twice.
- Stale Automations continue acting after their purpose or authority has lapsed.
- Automation logic grows into a hidden workflow or agent.

## Open Questions

- None at Foundation level. (Default expiry/review of Automations is a Phase 1 policy matter.)

## Freeze Criteria

- Trigger / policy / outcome vocabulary reviewed.
- Consistent with TASK-OWNERSHIP.md event rules and EXECUTION-SEMANTICS.md.
- Ownership of Automation definitions (service responsible) assigned in a later RFC (Phase 1 design; not a Foundation question).
