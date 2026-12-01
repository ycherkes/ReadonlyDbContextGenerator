# Review of DESIGN_REVIEW.md

Date: 2026-11-17  
Document reviewed: [DESIGN_REVIEW.md](DESIGN_REVIEW.md), based on commit `76a1283` (v0.2.3)  
Implementation checked: commit `53830df` (v0.2.7)

This review checks the design document's recommendations against the current implementation. It identifies four corrections to make before using the document as an implementation roadmap. Findings about completed work reflect changes since the document's stated baseline; they do not invalidate its historical assessment.

## Findings

### 1. [P1] Preserve convention-based entity discovery

**Location:** DESIGN_REVIEW.md, §3.3, line 131.

The proposed list of EF signals omits entities discovered through navigation properties. EF recursively explores navigations from known entity types. For example, a context can expose only `DbSet<Blog>` while `Blog.Posts` causes `Post` to be included in the model without a separate `DbSet`, configuration class, attribute, or explicit `Entity<Post>()` call.

If the proposed signals become the exclusive discovery rules, the generator could stop producing twins for these entities. Keeping their original types would leave mutable navigations in the generated model; omitting their members would change the model's shape.

**Recommended correction:** Retain recursive navigation discovery alongside explicit EF signals. Define how exclusions such as `[NotMapped]` and `Ignore` are handled, and report unsupported or ambiguous mappings. Add a regression test for a navigation target that has no independent explicit signal.

Source: [EF Core entity type discovery](https://learn.microsoft.com/ef/core/modeling/entity-types).

### 2. [P2] Project shared inputs into a model for each context

**Location:** DESIGN_REVIEW.md, §3.1, line 111.

Registering an output for each context does not, by itself, isolate edits. In the proposed `contexts.Combine(sharedEntities)` pipeline, changing the complete shared-entity collection changes the combined input for every context. Even value equality on the collection cannot prevent this when an unrelated entity actually changes.

**Recommended correction:** After combining discovery inputs, select the dependencies relevant to each context and return an equatable generation model. Register output against that model. Add an incremental test with two independent contexts: editing an entity used by one must leave the other's output cached. Include a shared-entity case where both contexts correctly regenerate.

Source: [Roslyn incremental generator model guidance](https://github.com/dotnet/roslyn/blob/main/docs/features/incremental-generators.cookbook.md).

### 3. [P2] Classify the interface change as source-breaking

**Location:** DESIGN_REVIEW.md, §3.4, line 140, and §4, line 192.

Phase 2 is labeled as a minor behavior change, but removing `DatabaseFacade Database` from the generated interface, or replacing its type with a narrower abstraction, breaks existing callers at compile time. This is a public API change in addition to a behavior change.

**Recommended correction:** Mark phase 2 as including a source-breaking change. Either group the interface change with the planned breaking release or introduce a compatibility and deprecation path. Document how existing callers should migrate.

### 4. [P2] Rebase the roadmap onto the current implementation

**Location:** DESIGN_REVIEW.md, §2.3, §2.5–2.7, and §4, particularly line 190.

The document explicitly reviews v0.2.3, while the current checkout is v0.2.7. Much of phase 0 has already been implemented:

- Nullable and qualified `DbSet` declarations use semantic rewriting rather than the reported syntax cast.
- A shared `GetQueryableSets` list supplies both interface declarations and explicit implementations.
- The named implementation helpers are internal; the unused partial-merging helper is gone, and save-guard syntax is initialized once in a static readonly field.
- `GeneratePackageOnBuild` and `EmitCompilerGeneratedFiles` have been removed from the generator project.
- A shared compilation-checking harness and regression tests have been added.

The implementation also now rewrites entity backing-field types and many explicit type references inside property bodies, and emits each partial context declaration into its own file. Consequently, the blanket statement that entity bodies are not rewritten, and the claim that partial contexts lack tests, need updating. Constructor handling and other remaining gaps should be assessed separately.

**Recommended correction:** Record the current baseline, mark completed items as resolved, and narrow remaining findings to behavior that is still unsupported. Keep the stronger incrementality work as an outstanding item: the pipeline still combines candidates with `CompilationProvider` and carries the compilation into the aggregated output model.

## Validation and limits

The review compared the document with generator sources, project configuration, tests, and changes between its baseline and the current commit. EF discovery and Roslyn caching recommendations were checked against the primary sources linked above.

The existing suite passed at commit `53830df`:

```text
dotnet test ReadonlyDbContextGenerator.sln --no-restore --verbosity minimal
Passed: 27, Failed: 0, Skipped: 0
```

The proposed redesign has not been implemented or reproduced in new failing tests. Its findings describe risks in the recommendations. Passing the existing suite does not establish coverage of all remaining design concerns.
