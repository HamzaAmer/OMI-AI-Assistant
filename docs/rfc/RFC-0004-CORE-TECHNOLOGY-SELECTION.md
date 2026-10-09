# RFC-0004: JARVIS Core Technology Selection

Status: **ACCEPTED — FROZEN**

## Acceptance and Architect Decision

- **Core Technology Selection version:** 1.0
- **Acceptance date:** 2026-10-09
- **Status:** FROZEN
- **Scope:** the primary implementation language and runtime of the JARVIS Core
- **Architect decision:** **C# 14 on .NET 10 LTS** (target framework family `net10.0`). Preview language features are **not allowed**. The Core remains dependency-light and architecture-neutral.
- **Decision record:** `docs/decisions/ADR-0004-CORE-TECHNOLOGY-SELECTION.md`
- **Second choice:** Rust 1.99 stable.
- **Change rule:** a future change to the Core's primary language or runtime requires a new RFC or an explicit superseding architecture decision.
- **Evaluation sections retained:** §1–§14 are retained as the historical record of the evaluation that preceded the decision. Wording in them such as "recommendation", "the architect's decision is required" and "not selected" describes the evaluation at that time and is superseded by this section and ADR-0004.
- **"As understood" claims:** the version-specific claims marked "as understood" (for example the C# union-type timeline and the .NET 10 support period) are to be re-checked when the Phase 2 project is set up. They did not block the decision.

### Architect decision and reasons

1. Strong domain modeling and type safety for Core invariants.
2. High long-term maintainability and refactoring safety.
3. Strong testing and tooling ecosystem.
4. Excellent Windows development and tooling fit.
5. Better development velocity and lower cognitive cost than Rust for this Core.
6. Future Python Agents remain practical because Agents integrate through language-neutral JARVIS contracts rather than depending directly on the Core library.

### Statements of record

- Rust is recorded as the second choice. Its stronger compile-time guarantees did not justify its added complexity for this Core.
- Python remains a strong future Agent/AI language but is not selected for the canonical Core.
- TypeScript on Node.js is not selected for the Core.
- Performance was not a primary driver, because the Core is primarily deterministic domain logic.
- This decision does not require the whole JARVIS platform, its services or its Agents to use C#.

## Evaluation

This RFC evaluated candidate implementation languages/runtimes for the JARVIS **Core only**, against the frozen Foundation Architecture v1.0 (RFC-0001), Core Architecture v1.0 (RFC-0002) and Core Implementation Design v1.0 (RFC-0003). The evaluation produced a recommendation, which the lead architect accepted. No code was written, no dependency was installed and no prototype was built to produce the evaluation.

## 1. Decision Context

RFC-0003 deferred technology selection to Phase 1C and defined the gates a language must be evaluated against. This RFC applies those gates to four candidates for the primary Core language/runtime:

1. Python 3.14
2. TypeScript on Node.js 24 LTS
3. Rust 1.99 stable
4. C# on .NET 10 LTS

Scope is the **Core**: six pure, deterministic, infrastructure-free domain modules, starting with Slice 1 (lifecycle semantics and their tests). It is *not* the whole future JARVIS system. Agents, the Intelligence Layer, services, infrastructure and interfaces may use other languages (see §8). Choosing the Core language does not choose the language of anything else.

Evaluation method and its limits:

- Scores are the implementation engineer's judgment on a 1–10 scale (10 = best for this Core), not measurements. They are reviewable and are intended to be argued with.
- The candidate versions are those named in the brief. They were not independently verified for this RFC. The judgments rest on language-level properties that are stable across minor versions; version-specific claims below are marked "as understood" and should be re-checked before the decision.
- Unknown inputs that could change the outcome are listed in §14. In particular, the architect's own fluency in each language and the implementation language of Gold Dash were not available to this evaluation and are not scored.

## 2. Frozen Requirements

The decision criteria come from the frozen documents, not from general language preference.

| Frozen requirement | Source | What it demands of a language |
|---|---|---|
| Core is deterministic given explicit inputs; no clock, randomness, filesystem, database, network or ambient configuration | RFC-0003 §6 | Pure functions over immutable values are natural to write; ambient APIs are easy to keep out of one module. No language *enforces* purity, so tooling (analyzers/lints, dependency checks) matters. |
| State changes are values: validate first, decide, persist later; no partially applied state representable | RFC-0003 §10–§11 | Cheap immutable records, copy-with-change, exhaustive handling of outcomes. |
| 8 Task states, 21 allowed transitions, 3 terminal, closed set, no extra states | RFC-0002 §9 | A *closed* state type that cannot hold undefined values, with exhaustive matching. |
| Four distinct identity kinds that are not interchangeable (Task, Execution Attempt, Operation, Operation Attempt) plus other references | RFC-0002 §13; RFC-0003 Identity module | Cheap distinct value types (newtype-like) so kinds cannot be confused at compile time. |
| Executor and attempt invariants (executor and active attempt exist exactly when RUNNING) | RFC-0002 §18 | Make illegal combinations unrepresentable, or cheaply validated. |
| Structured rejection with categories, not exceptions-as-flow; no exception classes defined yet | RFC-0003 §13 | Result/sum-type style outcomes. |
| Complete test pyramid with no infrastructure: all 64 state pairs, invariant tests, property tests, purity tests | RFC-0003 §18; CORE-TEST-STRATEGY | Strong unit/table-driven test tooling; a credible property-based testing library with stateful/sequence generation. |
| Core independent of services, Agents, LLMs; Core contracts are technology-neutral | RFC-0002 §7; CORE-CONTRACTS | Language must be able to interoperate across a contract boundary; Core itself needs no AI/LLM ecosystem. |
| Windows 11 development environment | RFC-0003 §21 | First-class Windows toolchain and editor experience. |
| Decades-long architecture maintenance; frozen semantics | Foundation/Core freezes | Stability, long-term support, refactoring safety, low cost of re-onboarding. |
| Slice 1 is not compute-heavy | RFC-0003 §19 | Performance carries minimal weight. |

## 3. Candidates

| # | Candidate | Core character (for this evaluation) |
|---|---|---|
| 1 | **Python 3.14** | Dynamic language with optional static typing (type checker such as mypy or pyright is a separate tool); frozen dataclasses, `Enum`, `match`; fastest iteration; the center of the AI/Agent ecosystem. |
| 2 | **TypeScript on Node.js 24 LTS** | Static structural typing that is erased at runtime; discriminated unions with exhaustive checking; a single-threaded event-loop runtime. |
| 3 | **Rust 1.99 stable** | Compile-time-enforced ownership and types; algebraic enums with exhaustive `match`; newtypes; no null; no garbage collector. |
| 4 | **C# on .NET 10 LTS** | Statically typed, nullable reference types, records, pattern matching, mature runtime and tooling; no closed discriminated union type in C# as shipped with .NET 10 (as understood). |

## 4. Weighted Decision Matrix

### Weights

The brief ranks the priorities: (1) correctness / invariant safety, (2) maintainability, (3) testing, (4) development velocity, (5) interoperability, (6) operational reliability. Weights are allocated by group so that group totals fall in that order, and performance is deliberately given the minimum weight. Weights sum to 100.

| Group | Group weight | Criteria (weight) |
|---|---|---|
| 1. Correctness / invariant safety | 30 | Deterministic domain modeling (7); strong typing and invariant enforcement (10); enums / state machines / value objects (9); refactoring safety (4) |
| 2. Maintainability | 20 | Maintainability over many years (10); long-term support / stability (4); complexity / cognitive cost (6) |
| 3. Testing | 15 | Test ecosystem (7); property-based testing support (8) |
| 4. Development velocity | 14 | Development velocity (7); Windows development experience (3); Visual Studio / editor tooling (3); ecosystem maturity (1) |
| 5. Interoperability | 11 | Interoperability with future Python / AI Agents (7); interoperability with external engines / services (4) |
| 6. Operational reliability | 10 | Runtime reliability (4); concurrency / async capability (2); packaging and deployment (2); observability ecosystem (1); performance (1) |

"Complexity / cognitive cost" is scored so that **10 = lowest cost** (a high score is good).

### Scores (1–10)

| Criterion | Weight | Python 3.14 | TypeScript / Node 24 | Rust 1.99 | C# / .NET 10 |
|---|---:|---:|---:|---:|---:|
| Deterministic domain modeling | 7 | 6 | 7 | 9 | 8 |
| Strong typing and invariant enforcement | 10 | 5 | 7 | 10 | 8 |
| Enums / state machines / value objects | 9 | 6 | 8 | 10 | 7 |
| Refactoring safety | 4 | 5 | 8 | 9 | 9 |
| Maintainability over many years | 10 | 6 | 7 | 7 | 9 |
| Long-term support / stability | 4 | 8 | 6 | 8 | 9 |
| Complexity / cognitive cost (10 = lowest) | 6 | 9 | 7 | 3 | 6 |
| Test ecosystem | 7 | 9 | 8 | 7 | 9 |
| Property-based testing support | 8 | 10 | 8 | 8 | 7 |
| Development velocity | 7 | 10 | 8 | 4 | 7 |
| Windows development experience | 3 | 8 | 8 | 6 | 10 |
| Visual Studio / editor tooling | 3 | 8 | 9 | 7 | 10 |
| Ecosystem maturity | 1 | 10 | 8 | 7 | 9 |
| Interoperability with future Python / AI Agents | 7 | 10 | 6 | 7 | 5 |
| Interoperability with external engines / services | 4 | 8 | 8 | 8 | 8 |
| Runtime reliability | 4 | 6 | 6 | 10 | 9 |
| Concurrency / async capability | 2 | 5 | 7 | 8 | 9 |
| Performance | 1 | 3 | 6 | 10 | 8 |
| Packaging and deployment | 2 | 5 | 6 | 9 | 8 |
| Observability ecosystem | 1 | 8 | 7 | 7 | 9 |
| **Weighted total (out of 10)** | 100 | **7.40** | **7.31** | **7.68** | **7.88** |
| **Rank** | | **3** | **4** | **2** | **1** |

### Group subtotals (weighted mean within group, 1–10)

| Group (weight) | Python | TypeScript | Rust | C# |
|---|---:|---:|---:|---:|
| 1. Correctness / invariant safety (30) | 5.53 | 7.43 | **9.63** | 7.83 |
| 2. Maintainability (20) | 7.30 | 6.80 | 6.00 | **8.10** |
| 3. Testing (15) | **9.53** | 8.00 | 7.53 | 7.93 |
| 4. Development velocity (14) | **9.14** | 8.21 | 5.29 | 8.43 |
| 5. Interoperability (11) | **9.27** | 6.73 | 7.36 | 6.09 |
| 6. Operational reliability (10) | 5.50 | 6.30 | **9.10** | 8.70 |

### Sensitivity (how fragile is the ranking?)

| Scenario | Python | TypeScript | Rust | C# | Leader |
|---|---:|---:|---:|---:|---|
| Baseline weights | 7.40 | 7.31 | 7.68 | 7.88 | C# |
| Unweighted mean of all 20 criteria | 7.25 | 7.25 | 7.70 | 8.20 | C# |
| Performance weight raised from 1 to 10 | 7.04 | 7.20 | 7.87 | 7.89 | C# (Rust within 0.02) |
| Interoperability weights doubled | 7.59 | 7.25 | 7.65 | 7.70 | C# (Rust, Python within 0.11) |
| Development-velocity group doubled | 7.61 | 7.42 | 7.39 | 7.95 | C# |
| **Correctness group doubled** | 6.97 | 7.34 | **8.13** | 7.87 | **Rust** |

Reading: C# leads in five of six scenarios but the baseline margin over Rust is only 0.20 points, and Rust leads as soon as correctness is weighted more heavily. The honest conclusion is that C# and Rust are close, and the choice between them depends on how much the architect values compile-time invariant strength (Rust) versus maintainability, tooling and iteration speed (C#). Python and TypeScript do not lead under any tested scenario.

## 5. Candidate Analysis

### 5.1 Python 3.14

**Strengths.** Highest iteration speed; Hypothesis is the best property-based testing tool in this comparison, including stateful (sequence) testing that maps directly onto "no sequence of commands reaches an invalid state"; pytest is excellent for table-driven tests; frozen dataclasses, `Enum`, `NewType`, `Literal` and structural `match` can model Slice 1 adequately; the AI/Agent ecosystem is native; very low cognitive cost; the language has a stable, predictable release and support cycle.

**Weaknesses.** Static typing is optional and external: invariants hold only if a type checker is run strictly in CI and the team keeps to it, and nothing at runtime stops an invalid value (a state not in the set, a wrong identity kind) unless explicit validation code is written for every construction. Identity-kind distinctness (`NewType`) is checker-only. Purity is by convention. `match` exhaustiveness is a checker feature. Refactoring safety is the weakest of the four unless the checker is strict. Concurrency is limited (a free-threaded build is supported as understood, with uneven ecosystem support). Packaging and deployment are the weakest.

**Fit to frozen requirements.** Satisfies Slice 1 with discipline but relies on tooling and convention for exactly the properties the frozen design cares about most (illegal states unrepresentable, closed state set, distinct identities).

**Strongest reason not to choose it.** The frozen Core's value is *enforced* invariants, and Python enforces none of them at the language level; correctness becomes a function of CI configuration and reviewer discipline, over decades. Its main advantages (AI ecosystem, velocity) are largely irrelevant to a pure, non-AI Core.

### 5.2 TypeScript on Node.js 24 LTS

**Strengths.** Discriminated unions with exhaustive `never` checks model the state machine well; `readonly` and `as const` give cheap immutability; branded types give distinct identity kinds at compile time; excellent editor tooling and refactoring; fast-check is a capable property-testing library; vitest or the built-in test runner are fast; good Windows experience; mature async model.

**Weaknesses.** Types are erased at runtime, so a value arriving across a boundary is untyped unless validated again; escape hatches (`any`, `as`, non-null `!`) weaken guarantees and are common in practice; structural typing lets distinct identity types be confused unless branding is used consistently; numbers are IEEE doubles (no native 64-bit integer except `bigint`), which matters for identities/timestamps if a numeric format were ever chosen; the npm ecosystem has high churn and supply-chain surface; single-threaded runtime; a Node runtime must ship with the Core.

**Fit.** Slice 1 fits well at the type level. The erased-type problem is the same one Python has, only smaller.

**Strongest reason not to choose it.** The compile-time guarantees do not exist at runtime and the ecosystem's churn and supply-chain surface work against a decades-stable, dependency-minimal kernel; it also has no decisive advantage in any weighted group (its interoperability score, 6.73, trails Python and Rust) and ranks last overall (7.31).

### 5.3 Rust 1.99 stable

**Strengths.** Strongest compile-time modeling: algebraic enums with mandatory exhaustive `match` (so adding a state breaks every incomplete handler), newtypes with zero cost, no null, immutable by default, ownership that rules out whole classes of shared-mutation bugs, `Result`-based rejection as the language idiom (matches the structured-failure design), proptest for property tests, built-in test harness, single static binary, best reliability and performance. A Rust Core can be exposed to Python through bindings (PyO3 / maturin, as understood), which is a real route to using the same Core from Python Agents.

**Weaknesses.** Highest cognitive cost (ownership, lifetimes, trait bounds); slowest iteration and compile times; smaller pool of maintainers familiar with it; the application layer around Core (services, async, persistence, HTTP) is considerably heavier to write in Rust than in the other candidates; Windows development requires the MSVC build tools and is serviceable but less polished than .NET; Visual Studio support is weaker than VS Code with rust-analyzer; there is no long-term-support release train (stability is by compatibility promise and editions).

**Fit.** Slice 1 is close to ideal at the domain-model level: the closed state set, distinct identities, executor invariants and rejection categories all map to language features with compile-time enforcement.

**Strongest reason not to choose it.** The cost is paid for the lifetime of the project and mostly outside Core's pure logic: Rust's strength is largest in the small kernel and shrinks sharply once the application layer, services and Agent integration are built around it, where iteration speed (velocity 4/10) and cognitive cost (3/10) dominate day-to-day work.

### 5.4 C# on .NET 10 LTS

**Strengths.** Best Windows and Visual Studio experience (the architect's environment is Windows 11); records give cheap immutable values with `with` copy-update; `readonly record struct` gives distinct identity types; nullable reference types plus analyzers (warnings-as-errors) give strong compile-time null and misuse checking; mature switch expressions and pattern matching; xUnit/NUnit/MSTest are mature for table-driven tests; the runtime and ecosystem are mature and stable, with an LTS release (about three years of support, as understood); strong async, observability (OpenTelemetry), packaging (self-contained or single-file deployment) and refactoring tooling; FsCheck and CsCheck provide property testing.

**Weaknesses.** C# `enum`s are open (any integer can be cast to an enum type), so the closed set of eight states must be modeled with a sealed type/record hierarchy or a private-constructor value type rather than a plain `enum`; there is no built-in closed discriminated union as of C# in .NET 10 (as understood; a union feature has been proposed for a later version, which should be re-checked), so exhaustive matching over a sealed hierarchy is by convention plus analyzers rather than guaranteed by the compiler; property-based testing tools are less mature than Hypothesis or fast-check/proptest; the AI/Agent ecosystem is centered on Python, with .NET offering libraries but a smaller community.

**Fit.** Slice 1 is a natural fit with moderate ceremony (the state set and identity types need deliberate modeling to be closed and distinct); tooling support for doing so is excellent.

**Strongest reason not to choose it.** Its compile-time guarantees for a closed state machine are weaker than Rust's (open enums, no compiler-enforced closed unions), and it sits furthest from the Python/AI ecosystem (interoperability 5/10), so every Python Agent integration crosses a process/contract boundary.

## 6. Slice 1 Fit

Assessment of how naturally each candidate implements each Slice 1 element (4 = natural / enforced, 3 = natural with discipline, 2 = workable with extra tooling or ceremony, 1 = awkward). Informational; not part of the weighted score.

| Slice 1 element | Python | TypeScript | Rust | C# |
|---|---|---|---|---|
| Identity / reference primitives (distinct kinds, immutable) | 2 — `NewType` is checker-only; runtime classes needed for enforcement | 3 — branded types; discipline needed | 4 — newtypes, zero cost | 4 — `readonly record struct`, compiler-checked |
| 8 Task states (closed set) | 3 — `Enum`; closed at runtime, exhaustiveness via checker | 4 — string-literal union, exhaustive `never` | 4 — enum, mandatory exhaustive match | 2 — enums are open; closed type needs a sealed/private-constructor pattern |
| 21-transition matrix (table-driven, exhaustive) | 3 — dict/frozenset table; easy; verified by tests | 3 — typed table; easy | 4 — match or const table; compile-time exhaustiveness | 3 — table or switch; exhaustiveness by tests/analyzers |
| Explicit transition context (rich, optional, typed evidence) | 3 — dataclasses; optionality by convention | 4 — typed objects, unions | 3 — structs/enums; verbose but precise | 4 — records with `required` members |
| Immutable, validated state decisions | 2 — frozen dataclasses; validation by hand | 3 — `readonly`; erased at runtime | 4 — default immutability, `Result` | 4 — records, `with`, init-only |
| Executor invariants (present exactly when RUNNING) | 2 — runtime validation in constructors | 3 — discriminated union per state | 4 — enum variants carry the executor; illegal combos unrepresentable | 3 — sealed subtypes per state carry executor; discipline needed |
| Complete unit / invariant / property tests | 4 — pytest + Hypothesis (best) | 3 — vitest + fast-check | 3 — cargo test + proptest | 3 — xUnit + FsCheck/CsCheck |

All four can implement Slice 1. The difference is how much of the frozen invariant set is enforced by the language versus by tests and review: Rust most, then TypeScript and C#, then Python.

## 7. Testing Fit

The frozen test strategy requires: a 64-pair table-driven lifecycle dataset; invariant tests; purity/determinism tests (including a structural check that Core's dependency set has no port, infrastructure, service or Agent dependency); property-based tests over command sequences; contract tests; no infrastructure.

| Need | Python | TypeScript | Rust | C# |
|---|---|---|---|---|
| Table-driven 64-pair dataset | pytest parametrize — excellent | vitest `each` — excellent | table + loop or macro; no built-in parametrization (via crates) — good | xUnit theories — excellent |
| Property-based sequences (stateful) | Hypothesis stateful testing — best | fast-check model/command testing — very good | proptest state-machine strategies — good, more setup | FsCheck / CsCheck — good, less mature |
| Structural "Core has no outward dependency" check | import-linter-style tools — workable | dependency-cruiser-style tools — workable | crate boundaries enforced by the build — **strongest** | assembly/project references enforced by the build; architecture-test libraries — strong |
| Purity enforcement (no ambient clock/random/I/O) | convention + lint | convention + lint | convention; crate with no I/O deps is easy to keep clean | analyzers can ban APIs (banned-symbols) — strong |
| Speed of the test loop | fast | fast | slower compile | fast |

Notes: a build-system-level boundary (Rust crates; .NET projects/assemblies) turns "Core depends on no service, port or infrastructure" from a convention into a build failure, which is directly aligned with RFC-0002 §7. Python and TypeScript need extra tooling to approximate this.

## 8. Interoperability / Polyglot Analysis

### 8.1 Do Agents need the Core's language?

**No, by the frozen architecture.** Agents execute assigned work and request protected effects; they do not store canonical Task state, make authorization decisions or apply lifecycle rules (RFC-0002 §19; Foundation). The Task Service records state under Core's rules, and the Orchestration Service requests changes. Core contracts are explicitly technology-neutral (identities, envelope, versioning), so an Agent in any language needs the **contract definitions**, not the Core library. The Core library is consumed by the application layer (Task Service, Orchestration Service and similar), not by Agents.

### 8.2 What a non-Python Core costs

If the application layer is written in the same language as Core, Python Agents talk to it across the contract boundary (a network or process boundary through a serialization format that is yet to be chosen). The costs of a polyglot JARVIS are:

- two toolchains, two dependency ecosystems, two CI pipelines and two sets of security patching;
- contract definitions that must be kept identical on both sides (mitigated by generating both sides from one language-neutral contract definition — a decision for a later RFC);
- developer context switching and the need for skills in both languages;
- a boundary that must be tested (contract tests, integration tests).

The benefits are that the Core and trusted platform services get a stronger-typed, more reliable implementation language while Agents keep Python's AI ecosystem and velocity. Because Agents sit behind the Policy Engine and the Capability Runtime and may not bypass them, an explicit process/contract boundary is architecturally *desirable*, not just tolerable: it is the same boundary the frozen design already requires.

### 8.3 Does a non-Python Core justify polyglot?

- **Rust:** Justified when the architect prioritizes enforced invariants above all else; the polyglot cost is highest in development effort (a Rust application layer is heavy) but lowest in integration risk, and PyO3-style bindings offer an optional in-process route for Python.
- **C#:** Justified by the maintainability, tooling and operational group scores, and by Windows alignment; polyglot cost is the ordinary cost of a service boundary, with no in-process route as good as Rust's bindings (Python.NET exists but is not assumed).
- **TypeScript:** Hardest to justify; it brings the polyglot cost for a moderate correctness gain over Python, yet trails Rust and C# on maintainability and operational reliability, and ranks last.
- **Python:** No polyglot cost for the Core, but the cost shifts to enforcing invariants by discipline for the life of the project.

The operational cost of polyglot is real but bounded and is largely already implied by the frozen architecture (separate trusted services, Agents behind a contract boundary). It does **not** by itself justify rejecting a non-Python Core; it does favor keeping the contract definition language-neutral, which RFC-0002 already requires.

### 8.4 Gold Dash and external engines

Gold Dash is an external engine reached through contracts and Adapters (frozen). Its implementation language is not known to this evaluation and does not enter the score. Interoperability with external engines is scored equally (8) for all candidates because it depends on the contract boundary, not on the Core's language.

## 9. Operational and Maintenance Risk

| Risk | Python | TypeScript | Rust | C# |
|---|---|---|---|---|
| Invariant erosion over time (silent drift of the frozen semantics) | High — relies on type-checker discipline | Medium — types erased at runtime | Low | Low–Medium |
| Dependency churn / supply-chain surface | Medium | High | Medium (crates; lockfile) | Low–Medium |
| Support lifecycle | Stable annual releases | LTS but fast ecosystem churn | No LTS; strong compatibility promise | LTS releases (about 3 years) |
| Hiring / onboarding | Easy | Easy | Hard | Moderate |
| Runtime failure modes | Type errors at runtime | Type errors at runtime from untyped boundaries | Few (panics) | Few (nullability, casts) |
| Deployment | Needs interpreter and environment management | Needs Node runtime | Single binary | Self-contained or single-file |
| Tooling lock-in | Low | Low | Low | Low–Medium (strong Microsoft tooling, but the runtime is open and cross-platform) |

## 10. Alternatives Rejected

- **Other languages not in the brief** (for example Go, Java/Kotlin, F#, OCaml, Haskell) were not evaluated; the brief fixed four candidates. F# on .NET is worth noting because it provides true discriminated unions and exhaustive matching and shares the .NET runtime and tooling with C#; it is not scored and is listed under §14 as a variant if the architect wants stronger domain modeling than C# offers while staying on .NET.
- **A multi-language Core** (for example a Rust kernel with C# or Python services in the same process): rejected for Slice 1; it adds boundary complexity before there is a need.
- **Python as Core with a strict type checker as a substitute for language enforcement:** considered under Python; rejected as primary because enforcement depends on CI discipline (see §5.1) rather than on the language.
- **TypeScript:** not rejected outright on quality (it scores close to Python), but it ranks last in this evaluation and has no decisive advantage on any weighted group.

## 11. Recommendation

**PRIMARY RECOMMENDATION: C# on .NET 10 LTS** (weighted score 7.88/10, rank 1).

Basis: highest overall weighted score; best maintainability group (8.10) and strong operational reliability (8.70); first-class Windows and Visual Studio experience in the architect's actual environment; project/assembly boundaries make "Core depends on nothing outward" a build-enforced rule; records, `readonly record struct`, nullable reference types and banned-API analyzers cover immutable values, distinct identities and purity discipline; mature LTS runtime, observability and packaging. The closed-state-set weakness (open enums) is addressable with a deliberate sealed-type pattern and a test that asserts the state set and the 64-pair matrix.

**SECOND CHOICE: Rust 1.99 stable** (7.68/10, rank 2).

It lost because its large advantage on correctness (9.63) is offset by the lowest development velocity (5.29), lowest maintainability among the top two (6.00, driven by cognitive cost and contributor pool), and heavier cost in the application layer around Core. It wins if the architect weights correctness more heavily (§4 sensitivity).

Third: Python 3.14 (7.40); fourth: TypeScript on Node 24 (7.31).

The architect accepted the primary recommendation (C# on .NET 10 LTS); see the Acceptance section and ADR-0004.

## 12. Confidence

**Moderate (about 55–60%) that C# is the best choice for this Core; high (about 85%) that the best choice is C# or Rust.**

Why not higher: the C#–Rust margin is 0.20 points on subjective scores, one tested scenario reverses it, no prototype was built, and the architect's language fluency and Gold Dash's language are unknown inputs. Why still reasonably high that it is one of the two: both are consistently ahead of Python and TypeScript on the heaviest-weighted groups (correctness and maintainability), and Python/TypeScript lead no tested scenario.

## 13. Risks of Recommended Choice

- **Open enums** allow undefined state values; mitigated by a sealed/private-constructor state type, plus a test asserting exactly eight states and the 64-pair matrix.
- **No compiler-closed unions** (as understood for .NET 10): adding a state or an evidence variant may not break incomplete handlers at compile time; mitigated by analyzers set to error, exhaustive-matching tests, and the table-driven dataset equality test. Re-check whether a union feature is available in the targeted language version.
- **Property-based testing tools are less mature** than Hypothesis/proptest/fast-check; mitigated by choosing a maintained library at implementation time and keeping Slice 1 properties simple.
- **Distance from the AI/Agent ecosystem:** every Python Agent crosses a contract boundary; mitigated by the frozen design that already requires that boundary.
- **Microsoft tooling gravity:** convenient tooling may pull Core toward framework-heavy patterns; mitigated by the frozen rule that Core depends on nothing outward and by project-level dependency restrictions.
- **Purity is by convention**: no language enforces it; mitigated by banned-API analyzers (clock, random, file, network, environment) in the Core project.

## 14. Conditions That Would Change the Recommendation

- **Toward Rust:** the architect decides correctness/compile-time invariant strength is the dominant priority (the correctness-doubled scenario), or accepts a slower application layer for a stronger kernel, or wants an in-process Core usable from Python through bindings.
- **Toward Python:** the Core and application layer should share a language with the Agents for staff or velocity reasons; the team is much stronger in Python than in the alternatives; the architect accepts enforcement by strict type-checking and CI discipline.
- **Toward F# (not scored):** the architect wants true discriminated unions and exhaustive matching on the .NET platform; this keeps C#'s runtime, tooling and Windows fit.
- **Away from C#:** a requirement to avoid the Microsoft ecosystem; a requirement for a single static binary with no runtime; evidence that the closed-state-set pattern cannot be made robust enough with analyzers and tests.
- **Away from any candidate:** a prototype of Slice 1 in two candidates shows a materially different cost than estimated here, or Gold Dash's implementation language or the architect's fluency strongly favors one candidate.
- **Re-verify before the decision:** the version-specific claims marked "as understood" (C# union support timeline, .NET 10 support period, Python free-threaded status, Rust/PyO3 binding maturity).

## Acceptance Criteria

- The architect reviews the criteria, weights and scores and amends any that do not reflect the frozen priorities.
- The architect records the technology decision in `docs/decisions/`. Satisfied: the architect decided on 2026-10-09 and the decision is recorded in ADR-0004.
- The decision conforms to the frozen Foundation, Core Architecture and Core Implementation Design.
