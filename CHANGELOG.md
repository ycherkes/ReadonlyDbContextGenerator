# Changelog

All notable changes to this project will be documented in this file.

## v0.3.0
Rich domain models (DDD stage 2 of DDD_READINESS_PLAN.md). Generated entities change shape, hence the minor version.

- **Methods are copied when copied code needs them.** Previously every method was removed while calls to it were kept, so computed properties, operators and value-object equality did not compile. A method is now copied when a property accessor or initializer, a field initializer, an operator, an `Equals`/`GetHashCode`/`ToString` override, or a readonly context or configuration (for example `OrderStatus.FromValue` in `HasConversion`) calls it, directly or through other copied methods, including overrides and interface implementations. Behaviour methods that nothing copied calls (`Submit()`, `AddDomainEvent()`) are still not copied. Static method calls in copied code now point at the readonly type (`ReadOnlyOrder.Create()`).
- **New warning `RDCTX003`.** A method that assigns properties cannot be copied, because properties become `init`-only. A getter that depends on such a method throws `NotSupportedException`, setter statements that call it are removed, and operators or overrides that call it are not copied. The warning names the member and the method.
- **Constructors.** Parameter types and bodies are rewritten to the readonly types (previously `Customer(Address address) { Address = address; }` did not compile). Statements that call a method which is not copied are removed, together with statements that use locals they declared, so domain logic such as raising events does not run. A parameter that EF Core binds to a property by name is assigned to it when no remaining statement does, so removing `SetNumber(number)` does not leave `Number` empty.
- **Operators** are copied with readonly parameter and return types. **Positional record parameters** get readonly types.
- **Generic entity base classes** keep their type arguments: `Order : Entity<Guid>` becomes `ReadOnlyOrder : ReadOnlyEntity<Guid>`. References to generic generated types are renamed everywhere.
- Fixed the v0.2.9 known issue: namespace-scoped usings no longer take precedence over types of the entity's own namespace. When such a using imports a type with the same name as a type that the original code finds first, the generated namespace block gets an alias for the original type. Generic types cannot be aliased; such a conflict remains.
- Tests: 21 of 28 DDD scenarios pass end to end (12 in v0.2.9).

## v0.2.9
- Fixed the generator crashing (`RDCTX002`, which fails the build) for every `DbContext` whose constructor has parameters, such as `MyDbContext(DbContextOptions<MyDbContext> options) : base(options)`. The constructor was renamed before its parameters and body were visited, so the semantic model rejected them as being outside the syntax tree.
- `IReadOnlyCollection<T>`, `ISet<T>`, `IReadOnlySet<T>`, `HashSet<T>` and custom collections of a single type parameter are now recognised as collection navigations. Previously an encapsulated aggregate collection such as `IReadOnlyCollection<OrderLine> Lines => _lines` kept its original element type, so the readonly model mapped the mutable `OrderLine`. **Behaviour change:** such properties are now generated as `IReadOnlyCollection<ReadOnlyOrderLine>`. A collection property keeps its own collection type, with the element type rewritten, when its initializer, getter or setter body works with a type that is not a read-only collection: `ISet<Line> Lines => _set` becomes `ISet<ReadOnlyLine> Lines => _set` instead of failing to compile (CS0266). The kept type is written fully qualified, so an alias of the mutable collection type is not reused.
- Generated entities, contexts and configurations keep the nullable annotation context of the original code (`#nullable enable annotations`). EF Core now infers the same required/optional properties for both models, and `ComplexProperty` mappings no longer fail with "Configuring the complex property ... as optional is not supported". `#nullable` directives are no longer copied into the middle of the generated usings; the generated interface file gets the same annotation context, and copied usings keep their own annotation context when it differs from the declaration's, so annotated aliases do not warn (CS8669). Fully qualified namespace-scoped aliases keep the nullable annotations of their type arguments (`List<string?>`).
- Using directives declared inside namespace blocks are now kept for entities, entity configurations and the primary context declaration (previously only for additional partial context declarations). Nested namespace blocks (`namespace A { namespace B { ... } }`) are resolved to their full name, and their usings keep their precedence: an import of an inner block wins over one of an outer block instead of becoming ambiguous (CS0104).
- Fixed a target-typed `new()` on a collection navigation (`List<Post> Posts { get; set; } = new();`) generating `IReadOnlyCollection<ReadOnlyPost> Posts { get; init; } = new();`, which does not compile (CS0144). The original concrete type is spelled out: `= new List<ReadOnlyPost>()`.
- Fixed the generator crashing when two contexts, or two configuration classes, have the same name in different namespaces (duplicate hint names removed all generated code). They now get distinct names with a namespace suffix (`ReadOnlyAppDbContext_Sample_Sales`), as entities already did. Types in the global namespace use the suffix `global`. Nested types with the same name in one namespace include their containing types in the suffix (`ReadOnlyItem_Sample_Sales`), and names that still coincide are numbered (`ReadOnlyC_A_B_2`), skipping names that another type already has.
- Fixed configurations being deduplicated by entity type: with two configurations of one entity, the second one was not generated, so the readonly context applied the original configuration and mapped the mutable entity. Every configuration class now gets its readonly counterpart.
- A failure while generating one entity, configuration or context no longer removes the generated code of all the others. Each item is generated in isolation and added as a whole or not at all. `RDCTX002` now names the item that failed and points at its declaration; it includes the stack trace, so Debug builds of the generator no longer rethrow.
- **Known issue:** namespace-scoped usings copied into the generated namespace take precedence over types of the entity's own namespace. With `namespace Sample.Domain { using Lib; ... }` and a type named like one in `Lib` (for example `Token` in both), the generated property refers to `Lib.Token`. Workaround: write the type qualified (`Sample.Domain.Token`). Moving the using to the top of the file does not help: the generated file then imports both namespaces at one level, and the name becomes ambiguous (CS0104). Tracked as R6 in REVIEW.md.
- Tests: `DddScenarioTests` runs DDD-style models end to end (generation, compilation, EF model build, schema parity with the original context, reading data written by the original context). Scenarios that are not supported yet are tracked as expected failures, each with the stage and error it must fail with, so a different failure is caught.
- Documented limitations (domain in another assembly, `ApplyConfigurationsFromAssembly`) and supported DDD shapes in the README.

## v0.2.8
- Fixed namespace-scoped using directives being dropped from additional partial `DbContext` declarations, preserving aliases, namespace imports, and static imports in both block-scoped and file-scoped namespaces.
- Qualified namespace-relative imports using their original semantic targets so relocating generated partial declarations does not change their resolution.
- Added compilation regression tests for namespace-scoped imports and aliases that shadow compilation-unit aliases.

## v0.2.7
- Fixed the explicit `IReadOnly…DbContext` property implementations keeping the original property initializer. `public DbSet<X> Xs { get; set; } = null!;` generated `IQueryable<ReadOnlyX> IReadOnlyContext.Xs => Xs = null!;`, so reading the property through the interface replaced the `DbSet` with `null`.
- Fixed generator crashes (`InvalidCastException`) for nullable (`DbSet<X>?`) and fully qualified (`Microsoft.EntityFrameworkCore.DbSet<X>`) `DbSet` properties.
- Fixed contexts declared in the global namespace generating an invalid `namespace <global namespace>.Generated`.
- Fixed `DbSet` properties with keyword names (`@event`) generating invalid interface members.
- Fixed `DbSet` properties declared in a different partial declaration of the context than its base list: each additional partial declaration is now generated as its own partial file of the readonly context, keeping its usings and aliases scoped to it.
- The generated interface and its explicit implementation are now built from a single list of queryable sets, so they can no longer drift apart.
- Made generator implementation types `internal`. Removed dead code. The package is no longer packed on every build.
- Tests: the new `GeneratorHarness` compiles the generated output against the full EF Core reference set and fails on any error or generator crash.

## v0.2.6
- Rewrite entity backing-field types and explicit type references in property accessor bodies, supporting lazily initialized navigations.

## v0.2.5
- Rewrite entity type references in property initializers, including nested owned objects, aliases, and fully qualified types, so generated read-only properties are initialized with their read-only counterparts.
- Preserve static method receivers in property initializers while rewriting explicit type operands because methods are not copied to generated entities.
- Rewrite entity types in `default`, casts, and `as`/`is` type expressions within property initializers.
- Rewrite entity type arguments in generic initializer calls without changing method names or static receivers.
- Rewrite entity types in declaration, type, and recursive patterns within conditional and switch initializers.
- Rewrite local, foreach, and explicitly typed query declarations inside initializer lambdas.
- Rewrite receivers for copied static properties while preserving receivers for removed methods.
- Rewrite entity operands in `typeof` initializers while preserving scalar value types.
- Preserve inherited static-property receivers when their declaring external base type is not generated.
- Rewrite explicit lambda and anonymous-method parameters and local-function signature types.
- Rewrite entity type operands in `nameof` while preserving scalar types and method receivers.
- Rewrite qualifiers for copied nested enum values, explicit lambda return types, out/deconstruction declaration types, and local-function type constraints.
- Rewrite entity array creation initializers, including aliased and fully qualified element types, while preserving dimension expressions.
- Exclude value types from navigation discovery so struct and record-struct properties retain their original types and initializers.

## v0.2.3
- Fixed generated readonly `DbContext` classes calling the original (non-readonly) `IEntityTypeConfiguration<T>` classes instead of their generated readonly counterparts (e.g. `new FooEntityConfig()` instead of `new ReadOnlyFooEntityConfig()`). This caused readonly entities to be left without their EF Core relationship/index configuration, leading to `InvalidOperationException: Unable to determine the relationship...` at runtime whenever an entity configuration class was referenced by name inside `OnModelCreating` (directly or via a helper method).

## v0.2.2
- Rewrites fully qualified entity member references in generated EF Core configurations, including `nameof(...)` expressions.

## v0.2.1
- Fixed fully qualified entity references in generated EF Core configurations so they point to the generated readonly entity type.

## v0.2.0
- Blocked all `SaveChanges` overloads in generated contexts, including `SaveChanges(bool)`.
- Generated `NotSupportedException` for blocked save operations.
- Avoided generator failures in projects with no discovered `DbContext` and added support for indirect `DbContext` inheritance.
- Corrected crash diagnostic truncation and package README casing.
- Refactored incremental discovery so class syntax candidates are cached independently from compilation-dependent semantic analysis.

## v0.1.7
- Fixed constructor handling in readonly entities to properly update constructor identifiers to match the readonly class name.
- Simplified syntax helper to use `as TypeDeclarationSyntax` instead of explicit type checking, improving support for record entities.
- Added support for C# record entities in readonly entity generation, allowing records with constructors to be properly converted to readonly records.

## v0.1.6
- Updated DbContext analysis in the source generator to detect owned entity types referenced from EF Core fluent API calls (`OwnsOne`, `OwnsMany`, and `Owned`) and include them in read-only entity generation.
- Ensured fluent API type rewriting in generated read-only DbContext works for owned type mappings (for example, `OwnsOne<ShippingAddress>` becomes `OwnsOne<ReadOnlyShippingAddress>`).
