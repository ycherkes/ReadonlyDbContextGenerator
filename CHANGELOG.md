# Changelog

All notable changes to this project will be documented in this file.

## v0.6.0
Optional EF model manifest (DDD stage 4.3 of DDD_READINESS_PLAN.md).

- **New package `ReadonlyDbContextGenerator.Design`** (EF Core 8 or later). `dotnet ef migrations add` and `remove` also write `{Namespace}.{Context}.readonlymodel.json` from the real model: for every entity type the mapped properties, navigations, skip navigations and complex properties, their fields, declaring types and whether they are stored through a value conversion. `ReadonlyModelManifest.Write(context, directory)` writes it on demand. The package decorates the registered `IMigrationsScaffolder` through a `DispatchProxy`, so it does not depend on the interface of one EF Core version, and adds `*.readonlymodel.json` to `AdditionalFiles`.
- **The generator reads manifests.** It uses them for the fields behind properties of entities from other assemblies (fields named by no convention and configured where the generator does not look), types stored through a value conversion configured where it does not look, and entity types the code does not name. Without a manifest nothing changes.
- **The generator registers the design-time services** with `[assembly: DesignTimeServicesReference(...)]` in projects that reference the Design package.
- **New warnings.** `RDCTX006`: a manifest names a context, type, property or field that does not exist, so it is out of date and not used. `RDCTX007`: a manifest cannot be read (invalid JSON, unsupported format version). `RDCTX009`: manifests of two contexts, or two ownerships of one owned type, map a member to different fields; readonly entities are shared, so the member falls back to naming conventions.
- Owned types used by several ownerships (`Billing` and `Shipping` of type `Address`) are in the manifest, merged per CLR type.
- Complex types (`ComplexProperty`), nested ones included, are listed in a separate `complexTypes` array: their fields and conversions are used, but they are not counted as entity types.
- Fields declared by a base class of the member's type (a protected field behind a property of a derived entity) are found.
- Store names convention sources are emitted after the context interface (stable order of generated files).
- Tests: `ModelManifestTests` writes the manifest from a real model and reads data through the readonly context it enables; `DesignTests` runs EF Core's design-time services and checks that saving a migration writes the manifest.

## v0.5.0
EF model parity (DDD stages 3.2 and 3.3 of DDD_READINESS_PLAN.md). Generated contexts get a new part, hence the minor version.

- **Entity types named only by the Fluent API are generated.** Type arguments of `Entity<T>`, `HasValue<T>`, `HasBaseType<T>`, `HasOne<T>`, `HasMany<T>`, `OwnsOne<T>`, `OwnsMany<T>`, `Owned<T>`, `HasForeignKey<T>`, `HasPrincipalKey<T>`, `UsingEntity<T>`, `ComplexProperty<T>`, `SharedTypeEntity<T>` and `ApplyConfiguration<T>`, and `typeof` arguments of their non-generic forms, in contexts and configurations. Previously a TPH derived type that only `HasValue<CardPayment>` named was not generated, and the readonly model failed to build. Converted types are skipped.
- **Store names are restored.** Each readonly context gets a model finalizing convention (`{ReadOnlyContext}.StoreNames.g.cs`) that gives back the names EF Core derives from the original type names: tables of entities without a `DbSet` (previously "no such table: ReadOnlyOrderLine"), default discriminator values, shadow foreign keys created by convention (`ReadOnlyCustomerId` → `CustomerId`), implicit many-to-many join tables, and columns prefixed with the type name to resolve a clash between TPH siblings. Names configured explicitly are kept, also when they look like readonly type names. Keys of owned types that share their owner's table keep mapping to the owner's columns. Parts of names that come from navigation names (owned column prefixes, foreign keys named after a navigation) are kept, also when a navigation is named like a readonly type; tables are renamed before columns, so a per-table column name follows the table's final name. Foreign key names are rebuilt the way EF Core builds them (base name, then the principal key's name unless it starts with the base name), so keys such as `CustomerId` or `ReadOnlyCustomerId` give the original names. Column names configured for one table are explicit and kept. Owned types on their owner's table follow the owner (also when the owner's table is configured explicitly), and shared-type entities keep the names they were given; implicit join entities named after their types are restored.
- **Registration.** The generated context overrides `ConfigureConventions`; when the original context overrides it, the copied override registers the convention at the end (expression bodies become block bodies). **Behaviour change:** a generated part declares `ConfigureConventions` and a nested `ReadOnlyStoreNamesConvention`.
- **New warning `RDCTX005`** with EF Core 6 and older (no `ModelConfigurationBuilder.Conventions`) when entities without a `DbSet` are generated: their store names follow the readonly type names, so configure them explicitly. Without a relational provider only discriminator values are restored.
- Tests: 35 of 36 DDD scenarios pass end to end (the remaining one is the documented `ApplyConfigurationsFromAssembly` limitation), including new scenarios for convention discriminators, shadow foreign keys without navigation, implicit many-to-many, owned collections with a user `ConfigureConventions`, and TPH sibling column clashes.

## v0.4.0
Entities in another project (DDD stages 3.1, 4.1 and 4.2 of DDD_READINESS_PLAN.md).

- **Entities declared in another assembly** (a Clean Architecture `Domain` project) are supported. Previously their `DbSet`s were skipped with `RDCTX001`. Their readonly counterparts are built from the referenced assembly's metadata, read with private members (`MetadataImportOptions.All`): stored properties keep their accessors (setters become `init`), nullability and EF Core or data-annotation attributes; encapsulated collections become `IReadOnlyCollection<ReadOnlyX>` over their backing field (by convention, `HasField` in the context or configurations, or `[BackingField]`); private fields are kept; a parameterless constructor (protected, private in sealed types) lets EF Core materialize them; base classes from other non-framework assemblies (`Entity<TId>`) are generated too. Classes from other assemblies count as entities when they live in an assembly that holds entities of a context, so third-party types such as spatial types keep their type.
- **Implementation assemblies of referenced projects.** Reference assemblies, which the compiler gets for project references by default, omit private members. The package's `build/ReadonlyDbContextGenerator.props` sets `CompileUsingReferenceAssemblies` to `false` unless the project sets it; new warning `RDCTX008` reports entities that still come from a reference assembly.
- **New warning `RDCTX010`.** `[EntityTypeConfiguration]` of an entity from another assembly names a configuration of the original type, which EF Core rejects for the readonly type; it is reported and not copied.
- **New warning `RDCTX004`.** Method and accessor bodies of entities from other assemblies are not available. A computed property that a readonly context or configuration references, by lambda or by name (`Property("Gross")`, `Ignore("Gross")`), gets a getter that throws `NotSupportedException`; the warning says how to provide a body. Static members of such entities keep their original type in copied code.
- **Readonly types are `partial`.** Members can be added by hand in the project that owns the context; for entities from other assemblies, members declared there are not generated. **Behaviour change:** every generated entity declaration now has the `partial` modifier.
- **Converted types keep their original type.** A type stored through a value conversion is a scalar, not an entity: the model type of a `ValueConverter<TModel, TProvider>` declared in the project, the type of a property configured with `HasConversion`, and the type of `Properties<T>()` in `ConfigureConventions`. **Behaviour change:** strongly typed ids and smart enums declared as classes no longer get `ReadOnly` twins; their converters and static factories keep matching the property type. Previously such models either did not compile or failed when EF Core built the model.
- The generated namespace also takes the namespaces of entities from other assemblies into account, so it does not depend on which project the domain lives in.
- Tests: 27 of 31 DDD scenarios pass end to end, including three with the domain in a separate assembly.

## v0.3.0
Rich domain models (DDD stage 2 of DDD_READINESS_PLAN.md). Generated entities change shape, hence the minor version.

- **Methods are copied when copied code needs them.** Previously every method was removed while calls to it were kept, so computed properties, operators and value-object equality did not compile. A method is now copied when a property accessor or initializer, a field initializer, an operator, an `Equals`/`GetHashCode`/`ToString` override, or a readonly context or configuration (for example `OrderStatus.FromValue` in `HasConversion`) calls it, directly or through other copied methods. Calls are found through method groups, operators, implicit conversions and the methods the compiler calls by pattern (`Deconstruct`, `GetEnumerator`, `GetAwaiter`), and followed through overrides, interface implementations (every construction of a generic interface) and both parts of partial methods. Static constructors are starting points too, so the helpers that initialize static data (smart enum instances) are copied. Behaviour methods that nothing copied calls (`Submit()`, `AddDomainEvent()`) are still not copied. Static method and field references in copied code now point at the readonly type, keeping type arguments (`ReadOnlyOrder.Create()`, `ReadOnlyStatus.Draft`, `ReadOnlyEntity<Guid>.Describe()`).
- **New warning `RDCTX003`.** A method that assigns properties (directly, by compound assignment, increment or deconstruction) cannot be copied, because properties become `init`-only. Methods bound to it by dispatch (overrides, overridden declarations, interface members and implementations) and the other operator of a required pair (`==`/`!=`, `<`/`>`, ...) are not copied either, so the generated types still compile. A getter that depends on such a method throws `NotSupportedException`, setter statements that call it are removed, and operators or overrides that call it are not copied. The warning names the member and the method.
- **Constructors.** Parameter types and bodies are rewritten to the readonly types (previously `Customer(Address address) { Address = address; }` did not compile). Statements that call a method which is not copied are removed, together with statements that depend on locals they declare or write (including `out` arguments and local functions used before their declaration), so domain logic such as raising events does not run. Writes that an `init` accessor does not allow are removed as well: to another instance (`other.Number = ...`) or from a lambda or local function. For each parameter a removed statement used, the property EF Core binds it to (same type; the first of `name`, `Name`, `_name`, `_Name`, `m_name`, `m_Name`, matched exactly) is assigned when no remaining statement assigns it on the instance under construction (deconstruction included) and the `base(...)`/`this(...)` initializer does not receive it. So removing `SetNumber(number)` does not leave `Number` empty, and values set by base constructors are not overwritten.
- **Operators** are copied with readonly parameter and return types. **Positional record parameters** get readonly types.
- **Collection navigations** stay `IReadOnlyCollection<ReadOnlyX>` unless copied code uses the value where only the original collection type fits (passes it to an `ICollection<T>`/`List<T>` parameter, returns or stores it as such, assigns it a collection that is not read-only, calls `Add` or the indexer); such a property keeps its collection type with readonly elements (`List<ReadOnlyLine>`). Domain methods that are not copied do not count.
- **External interfaces** implemented by an entity (`IEquatable<Order>`, `IComparable<Order>`) are kept with readonly type arguments (`IEquatable<ReadOnlyOrder>`), and their implementations are copied. If an implementation cannot be copied (RDCTX003), the interface is dropped together with the implementations and with code that calls it through the interface. Previously all external interfaces were dropped.
- **Generic entity base classes** keep their type arguments: `Order : Entity<Guid>` becomes `ReadOnlyOrder : ReadOnlyEntity<Guid>`. References to generic generated types are renamed everywhere.
- Fixed the v0.2.9 known issue: namespace-scoped usings no longer take precedence over types of the entity's own namespace. When such a using imports a type with the same name as a type that the original code finds first, and the copied code uses that name, the generated namespace block gets an alias for the original type (not for file-local types, which the generated file cannot see). Generic types cannot be aliased; such a conflict remains.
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
