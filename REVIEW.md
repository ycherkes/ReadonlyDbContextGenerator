# Review: ReadonlyDbContextGenerator

Status as of **v0.6.0** (2026-12-11). This document replaces the earlier review notes and is the single list of known findings. Plans that implement them:

- [DDD_READINESS_PLAN.md](DDD_READINESS_PLAN.md): staged fixes for rich domain models.
- [READONLY_QUERY_MODEL_IMPROVEMENTS.md](READONLY_QUERY_MODEL_IMPROVEMENTS.md): longer-term design of the readonly query model (EF model parity, member classification, configurations owned by their context).

## Sources

| Source | Date | Baseline | What it covered |
|---|---|---|---|
| Project analysis | 2026-09-06 | v0.1.x | Write guard, empty discovery, symbol identity, C# shapes, runtime tests, packaging |
| Design review | 2026-11-17 | v0.2.3 | Architecture, incrementality, read-only contract, code structure, tests, release |
| Review of the design review | 2026-11-17 | v0.2.7 | Corrections to the design review's recommendations |
| Improvements assessment | 2026-11-22 | v0.2.8 | EF model parity, name collisions, nullable context, configurations |
| DDD readiness probe | 2026-12-01 | v0.2.8 → v0.2.9 | 27 rich-domain-model scenarios run end to end ([DddScenarioTests](tests/UnitTests/DddScenarioTests.cs)) |
| Cross-assembly research | 2026-12-08 | v0.3.0 | What a generator sees of entities in a referenced assembly (experiment), and how AlephMapper, EntityFrameworkCore.Projectables, ExpressiveSharp, Expressionify and Facet handle types from other assemblies |
| Codex review of PR #28 | 2026-12-01 | v0.3.0 (unreleased) | Three passes over DDD stage 2. First pass: 14 findings (11 build-breaking edge cases, 3 silent behaviour changes). Second pass: 6 more and one performance issue; one claim was not reproducible. Third pass: 2 more (moderate likelihood in real code), the rest reported clean. All reproduced findings fixed before release |
| Codex review of PR #27 | 2026-12-01 | v0.2.9 (unreleased) | Two passes over the v0.2.9 changes. First pass: 4 build-breaking edge cases and 1 test-design issue. Second pass: 4 more cases, 3 of them introduced by the first-pass fixes. All reproduced; all fixed before release except R6 |

Every open finding below was re-checked against the v0.6.0 code. **Verified** means a test reproduces it; *code* means it was established by reading the code.

## 1. Assessment

**Strengths.**

- A narrow, clear purpose and no runtime dependency.
- Correct analyzer packaging (`netstandard2.0`, Roslyn 4.5, `analyzers/dotnet/cs`).
- Type references are rewritten through the semantic model, not by string replacement.
- Crashes surface as diagnostics.
- The tests cover a lot:
  - a harness that compiles all generated output;
  - an end-to-end SQLite test;
  - DDD scenarios that compare both EF schemas and read back data written by the original context.

**Main risks.**

1. **Silent mismatch between the readonly EF model and the real schema.** It shows up only at runtime, against a real database.
2. **Some DDD mappings do not map yet.** Rich entities compile and read correctly since v0.3.0 (35 of 36 DDD scenarios pass, including the domain in a separate assembly since v0.4.0 and conventional store names since v0.5.0); the remaining scenario is the documented `ApplyConfigurationsFromAssembly` limitation.

## 2. Open findings

Priority: **P0** gives a wrong EF model or broken build for common code. **P1** affects robustness and API. **P2** affects performance, maintainability or release.

### 2.1 EF model parity

| ID | P | Finding | Evidence | Planned in |
|---|---|---|---|---|
| A5 | P2 | Every `IEntityTypeConfiguration<T>` in the project is generated, whether or not a context uses it. This adds noise and moves the computed common namespace. | *code* | Query model §7 |

**Correction kept from the review of the design review.** Entity discovery must keep following navigations, as EF itself does (`DbSet<Blog>` brings in `Post` through `Blog.Posts`). Explicit EF signals such as `Entity<T>`, `HasValue<T>`, `[NotMapped]` and `Ignore` refine the result; they do not replace navigation discovery.

### 2.2 Entity generation

| ID | P | Finding | Evidence | Planned in |
|---|---|---|---|---|
| E5 | P2 | Marker interfaces without members (`IAggregateRoot`) are copied as `ReadOnlyIAggregateRoot`. | *code* | DDD 3.1 (optional) |

### 2.3 Robustness

| ID | P | Finding | Evidence | Planned in |
|---|---|---|---|---|
| R5 | P2 | Usings of nested namespace blocks keep their precedence by being placed in nested blocks of the generated namespace. When the generated namespace has fewer segments than there are nested blocks with usings (generated namespace `Generated`, entity in `namespace A { using X; namespace B { using Y; ... } }`), the outer levels share one block, and two imports there that contain the same type name make it ambiguous (CS0104). | *code* | Not yet planned: qualify copied type references semantically |
| R3 | P1 | Generation is global. Since v0.7.0, contexts can be chosen with `[GenerateReadOnly]` and `ReadonlyDbContextGenerator_Mode`; without marked contexts every `DbContext` still gets a twin. The namespace is the common prefix of *all* contexts, entities and configurations, so adding an entity in another namespace renames every generated type. Since v0.8.0, setters and collection types can be configured for the project or a context. There is no way to configure the namespace or prefix. | *code* | Query model §8.3, §8.4 |

### 2.4 Entities in another assembly (supported since v0.4.0)

| ID | P | Finding | Evidence | Planned in |
|---|---|---|---|---|
| X2 | P2 | Readonly counterparts of entities from other assemblies are built from metadata, so they carry data but no behaviour: computed properties referenced by readonly code throw (RDCTX004) unless declared by hand in a partial readonly type, and value-object equality becomes reference equality. Member classification is exact with the optional EF model manifest (v0.6.0) and inferred from names without it. | *code* | Won't fix: method bodies are IL only (README) |

### 2.5 Incrementality

| ID | P | Finding | Evidence |
|---|---|---|---|
| I1 | P1 | (Query model §10) The models hold `ISymbol`, `SyntaxNode` and `Compilation` and have no value equality. Candidates are combined with `CompilationProvider`, and the `Compilation` reaches `RegisterSourceOutput`. In the IDE, everything is regenerated and re-normalized on every edit. The incremental test checks only the purely syntactic `ClassCandidates` step. | *code* ([ReadOnlyDbContextGenerator.cs:24](src/ReadonlyDbContextGenerator/ReadOnlyDbContextGenerator.cs:24)) |

**Recommendation, with its correction.** Registering one output per context is not enough on its own: combining every context with the whole shared entity set still invalidates all of them. After discovery, select the dependencies of each context into an equatable per-context model and register outputs against that model. Test with two independent contexts, where editing one context's entity leaves the other cached, and with a shared entity, where both regenerate.

### 2.6 Read-only contract

| ID | P | Finding |
|---|---|---|
| C1 | P2 | `IReadOnly…DbContext.Database` exposes `DatabaseFacade`, so `ExecuteSqlRaw`, transactions and migrations are reachable. |
| C2 | P2 | The concrete readonly context keeps `Add`, `Update`, `Remove` and `Attach`. Change tracking is on, so queries pay for tracking without benefit. Query model §9.2 proposes `NoTracking` as the documented default of the context registration rather than forcing it in generated code; changing the default for existing users is a behaviour change. |
| C3 | P2 | `ExecuteUpdate` and `ExecuteDelete` on `IQueryable` bypass `SaveChanges`. This is documented in the README; an optional analyzer could flag such calls on readonly sets. |

**Correction kept from the review of the design review.** Removing `Database` from the generated interface, or narrowing its type, is a **source-breaking** change, not only a behaviour change. Ship it with the breaking release (0.3 / 1.0), or deprecate it first.

### 2.7 Code health, tests and release

| ID | P | Finding |
|---|---|---|
| H1 | P2 | `CodeGenerator` is a static class of about 1,200 lines. It mixes naming, discovery, rewriting and emission, and passes mutable shared state between them. |
| H2 | P2 | Nullable reference types are off in the generator project. |
| H3 | P2 | Name-based special case `ValueComparer<List<T>>` → `IReadOnlyCollection<T>` inside the general rewriter. |
| H4 | P2 | `NormalizeWhitespace` runs twice per file. Semantic models are re-created for every entity, configuration and base type. Rewriters are allocated per node. |
| H5 | P2 | Tests run against one EF Core version (9.0) and one Roslyn version (4.5); there is no compatibility matrix. Expected outputs are inline strings, so formatting changes touch many tests. |
| H6 | P2 | The version is hard-coded in the `.csproj`. There is no tag-based release workflow, no `AnalyzerReleases.*.md` for the RDCTX IDs, and no `.editorconfig` or format gate. Generated files have no `// <auto-generated/>` header. |

## 3. Won't fix: documented limitations

This limitation is described in the README. Entities in another assembly were listed here until v0.4.0, which supports them (X1, resolved).

| Finding | Why it stays |
|---|---|
| `ApplyConfigurationsFromAssembly` in the original context also picks up the generated `ReadOnly*Configuration` classes from the same assembly, so the **original** model fails to build. Verified (DDD #16). | Workaround: explicit `ApplyConfiguration(new …)`. Rewriting only the readonly context does not help, because the original context is the one that breaks. A predicate passed by the user does not help either: the readonly context copies the call and applies the original configurations to its own model. The long-term direction (generated mapping helpers that do not implement `IEntityTypeConfiguration<T>`) is in Query model §7.2. |

## 4. Resolved findings

| Finding | Fixed in |
|---|---|
| `SaveChanges(bool)` was not blocked. Save overloads threw `NotImplementedException`. | v0.2.0 |
| Crash when no `DbContext` was discovered. Indirect `DbContext` inheritance was not detected. | v0.2.0 |
| Crash diagnostic kept the tail instead of the head of the message. README file-name casing. | v0.2.0 |
| Same short entity names in different namespaces collided. Only the first partial declaration of an entity was generated. `HashSet<T>` collections. | v0.2.0 |
| Runtime EF tests on SQLite. Windows and Linux CI that builds, tests and packs. | v0.2.0 |
| Fully qualified entity references in configurations, including `nameof`. | v0.2.1, v0.2.2 |
| `new FooConfig()` in `OnModelCreating` applied the original configuration to the readonly model. | v0.2.3 |
| Entity types in property initializers and accessor bodies were not rewritten. Backing-field types. | v0.2.5, v0.2.6 |
| `(GenericNameSyntax)` cast crashed on nullable and qualified `DbSet`. Interface and its implementation were built from different lists. Initializer leaked into the interface implementation. Invalid global namespace. Keyword `DbSet` names. Public internals, dead code, `GeneratePackageOnBuild`. Missing compile check of generated output. | v0.2.7 |
| Entities were matched to `DbSet` properties by name instead of by symbol. | By v0.2.8 |
| Namespace-scoped usings were dropped from additional partial context declarations. | v0.2.8 |
| Every context whose constructor has parameters crashed the generator (`RDCTX002`, a build error), a regression from #17. | v0.2.9 |
| `IReadOnlyCollection<T>` (and `ISet`, `IReadOnlySet`) navigations were not recognised, so aggregates mapped mutable child entities. | v0.2.9 |
| Generated files lost the nullable annotation context. EF inferred different requiredness, `ComplexProperty` failed, and nullable members produced CS8669 warnings. | v0.2.9 |
| Namespace-scoped usings were dropped from entities, configurations and the primary context. Nested namespace blocks were resolved to their innermost name. | v0.2.9 |
| A target-typed `new()` on a collection navigation (`List<Post> Posts { get; set; } = new();`) did not compile after the type became `IReadOnlyCollection<ReadOnlyPost>` (CS0144). | v0.2.9 |
| Contexts or configurations with the same short name in different namespaces produced duplicate hint names, so the generator crashed and all generated code disappeared. They now get distinct names (`ReadOnlyAppDbContext_Sales`), like entities. | v0.2.9 |
| Configurations were deduplicated by entity type. A second configuration of the same entity was applied with the original, mutable type, which put that type in the readonly model. | v0.2.9 |
| One exception anywhere in generation removed the generated code of every context. Each entity, configuration and context is now generated in isolation, and `RDCTX002` names the failed item at its declaration. | v0.2.9 |
| Codex review of v0.2.9, second pass: a kept collection type written through an alias still named the mutable element (CS0266); qualified namespace-scoped aliases lost the `?` of type arguments; copied usings with annotations enabled lost them when the declaration had annotations disabled (CS8669). | v0.2.9 |
| Codex review of v0.2.9: interface-typed collection getters (`ISet<Line> Lines => _set`) did not compile after re-typing; a numbered name could repeat another type's name; imports of nested namespace blocks became ambiguous when merged; the generated interface lost the nullable context of copied aliases; expected-failure scenarios accepted any failure. | v0.2.9 |
| Constructor parameters and bodies were not rewritten (`Customer(Address address)` assigned `Address` to a `ReadOnlyAddress` property). | v0.3.0 |
| All methods were removed while their callers were kept: constructors calling `SetNumber()` or `AddDomainEvent()`, computed properties calling helpers, operators calling `EqualOperator`. Methods are now copied when copied code needs them; constructors lose calls to the others. | v0.3.0 |
| Generic entity base classes lost their type arguments (`ReadOnlyOrder : ReadOnlyEntity`). | v0.3.0 |
| Codex review of v0.3.0: blocking did not follow dispatch (an abstract member without its blocked override); writes in explicit interface implementations, operators and nested deconstruction were not detected; partial method implementations were lost; dropped operators and implicit conversions were not detected, and paired operators were dropped one at a time; constructor pruning missed locals written through `out` and local functions used before their declaration; added constructor assignments overwrote values set by base constructors or deconstruction and missed `_x`/`m_x` property names; static fields and generic receivers in copied code kept the mutable type; R6 aliases could target file-local types. | v0.3.0 |
| Codex review of v0.3.0, second pass: constructor writes to other instances or from lambdas became illegal init assignments; a parameter could bind to `Name` instead of the exact `name`; only one construction of a generic interface kept its implementation; methods the compiler calls by pattern (`Deconstruct`, `GetEnumerator`, `GetAwaiter`) were not followed; helpers called only by static constructors were removed, leaving static data null; blocking propagated one call per pass (quadratic). | v0.3.0 |
| Codex review of v0.3.0, third pass: a copied helper taking `ICollection<Line>` (or a constructor assigning an `ICollection<Line>` parameter) did not compile once the property became `IReadOnlyCollection<ReadOnlyLine>`; external interfaces such as `IEquatable<Order>` were dropped while copied equality code still cast to them. | v0.3.0 |
| Namespace-scoped usings copied in v0.2.9 took precedence over types of the entity's own namespace, silently changing a property type (R6). Conflicting types now get an alias; generic types cannot be aliased. | v0.3.0 |
| Any reference type with source was treated as an entity: strongly typed ids declared as classes and smart enums got readonly twins that their value converters and static factories no longer matched. Converted types now keep their original type (A2). | v0.4.0 |
| Entities declared in another assembly were skipped with `RDCTX001`. Their readonly counterparts are now built from metadata, readonly types are `partial` for hand-written members (X1). | v0.4.0 |
| Renaming `X` to `ReadOnlyX` changed store names that EF derives from type names: tables of entities without a `DbSet`, join tables, default discriminators, shadow FKs, TPH column clash prefixes. A generated convention restores them (A1). | v0.5.0 |
| TPH derived types referenced only from configuration (`HasValue<CardPayment>`) were not generated. Entity types named by Fluent API calls in contexts and configurations are now generated (A3). | v0.5.0 |
| Members of entities from other assemblies were classified only by naming conventions. The optional EF model manifest (`ReadonlyDbContextGenerator.Design`) gives the generator the real mapping: fields, converted types, entity types (X2, classification part). | v0.6.0 |
| Nested entity types with the same name in one namespace (`Sales.Item`, `Billing.Item`) got the same generated name, and generation failed with a duplicate source file name. The collision suffix now includes containing types (`ReadOnlyItem_Sample_Sales`); names that still coincide are numbered. | v0.2.9 |
| Dogfooding on open-source projects: entities with source lost base classes from other assemblies; foreign keys found by the principal type name became shadow keys (`BasketId1`); the readonly context declared interfaces with `DbSet<T>` it cannot implement; array arguments of attributes on entities from other assemblies were not valid C#. | v0.8.0 |

The improvements assessment recommended `#nullable enable` in every file. v0.2.9 emits `#nullable enable annotations`, and only where the original code has annotations enabled. The metadata EF needs is kept, without adding warnings to generated code.

## 5. Recommended order

| # | Items | Why | Breaking |
|---|---|---|---|
| 1 | A5 | Noisy configurations | No |
| 2 | I1 | IDE performance | No |
| 3 | R3, C1, C2 | Predictable API, stronger contract | Yes: release as 1.0 |
| 4 | R5, H1–H6 | Rare import ambiguity; maintainability and release quality | No |
