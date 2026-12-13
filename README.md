[![Stand With Ukraine](https://raw.githubusercontent.com/vshymanskyy/StandWithUkraine/main/banner2-direct.svg)](https://stand-with-ukraine.pp.ua)

# ReadOnly DbContext Source Generator
[![NuGet version (ReadOnlyDbContextGenerator)](https://img.shields.io/nuget/v/ReadOnlyDbContextGenerator.svg?style=flat-square)](https://www.nuget.org/packages/ReadOnlyDbContextGenerator/)

## Overview

The `ReadOnlyDbContextGenerator` is a C# source generator that creates read-only versions of EF Core DbContext and entities.

See [CHANGELOG.md](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/CHANGELOG.md) for release notes and recent changes.

## How It Works

1. **DbContext Analysis**
   - Identifies classes inheriting from `Microsoft.EntityFrameworkCore.DbContext` (all of them, or only those marked with `[GenerateReadOnly]`, see [Choosing contexts](#choosing-contexts)).
   - Extracts the DbSet properties and their entity types.

2. **Entity Processing**
   - Analyzes the entity types referenced in the DbSet properties.
   - Converts their properties to `init`-only.
   - Modifies navigation properties to reference read-only entities or collections.

3. **Entity Configuration**
   - Identifies and processes `IEntityTypeConfiguration` implementations.
   - Generates read-only configuration classes for the entities.

4. **Code Generation**
   - Produces source files for:
     - Read-only DbContext.
     - Read-only entity classes.
     - Entity configuration classes.
     - `IReadOnlyDbContext` interface.

## Usage

1. Add the source generator to your project:

   ```bash
   dotnet add package ReadonlyDbContextGenerator
   ```

2. Optionally, mark the contexts that need read-only counterparts (see [Choosing contexts](#choosing-contexts)):

   ```csharp
   [ReadonlyDbContextGenerator.GenerateReadOnly]
   public class MyDbContext : DbContext { ... }
   ```

3. Build your project. The generator will create source files for the read-only components.

4. Access the generated read-only DbContext and entities:

   ```csharp
   var readOnlyDbContext = new ReadOnlyMyDbContext();
   ```

## Choosing contexts

By default every class that inherits from `DbContext` gets a read-only counterpart. Once a context of the project is marked with `[ReadonlyDbContextGenerator.GenerateReadOnly]`, only marked contexts do, so test, migration and other contexts are left out. The generator adds the attribute to the project (internal and conditional, so nothing is compiled into your assembly). Configurations (`IEntityTypeConfiguration<T>`) are then generated only for entities of the generated contexts.

The MSBuild property `ReadonlyDbContextGenerator_Mode` sets the rule:

| Value | Generated contexts |
|---|---|
| `Auto` (default) | The marked contexts; every context when none is marked. |
| `Attribute` | Only the marked contexts; none when none is marked. |
| `All` | Every context; the attribute is ignored. |

```xml
<PropertyGroup>
  <ReadonlyDbContextGenerator_Mode>Attribute</ReadonlyDbContextGenerator_Mode>
</PropertyGroup>
```

The package makes the property visible to the generator. An unknown value is reported with warning `RDCTX011`, and `Auto` is used.

## Read-only contract

Generated contexts inherit from the original `DbContext` type and throw `NotSupportedException` from every `SaveChanges` and `SaveChangesAsync` overload. Generated entities expose `init` accessors, and generated interfaces expose queryable sets rather than mutable `DbSet` members.

This is an application-level guard. EF Core bulk operations such as `ExecuteUpdate` and `ExecuteDelete` run directly against the database and do not call `SaveChanges`. Use database credentials with read-only permissions when writes must be prevented reliably.

The generator supports entities declared in the consuming project, navigation collections, owned types configured with `OwnsOne`, `OwnsMany`, or `Owned`, record entities, and `IEntityTypeConfiguration<T>` implementations. `DbSet` properties whose entity type is defined in another assembly are skipped with diagnostic `RDCTX001`.

Generated entities keep the nullable reference type annotations of the originals, so EF Core infers the same required and optional properties for both models.

## Limitations

| Limitation | What to do instead |
|---|---|
| `modelBuilder.ApplyConfigurationsFromAssembly(typeof(MyDbContext).Assembly)` also finds the generated `ReadOnly*Configuration` classes, which live in the same assembly, so the **original** context maps readonly entities and fails to build its model. | Apply configurations explicitly with `modelBuilder.ApplyConfiguration(new OrderConfiguration())`. The readonly context rewrites these calls to the generated `ReadOnly*Configuration` classes. A predicate passed to `ApplyConfigurationsFromAssembly` does not help: the readonly context copies the same call and would then apply the original configurations to its own model. |

## Domain-driven design models

Rich domain models are supported in part. The following shapes produce a working readonly model:

- private setters, private constructors, factory methods and behaviour methods;
- constructors that take entities or value objects and validate or call domain methods: calls to methods that are not copied are removed, and parameters are assigned to the properties EF Core binds them to;
- computed properties, operators and value-object equality (`Equals`, `GetHashCode`, `GetEqualityComponents`, `IEquatable<T>`), together with the methods they call;
- domain events kept in a backing field and ignored in the model;
- generic entity base classes such as `Entity<TId>` and `AggregateRoot<TId>`;
- encapsulated child collections exposed as `IReadOnlyCollection<T>` or `IReadOnlyList<T>` over a backing field, also when the child entity has no `DbSet`;
- TPH hierarchies whose derived types only the Fluent API names (`HasValue<CardPayment>`, `Entity<CardPayment>()`, `HasBaseType<Payment>()`, in the context or in a configuration);
- strongly typed ids and smart enums (enumeration classes) stored through a value conversion, whether declared as value types or classes, inline (`HasConversion(...)`) or with a `ValueConverter` class: a converted type is a scalar and keeps its original type in readonly entities;
- references to other aggregates by id;
- owned value objects (`OwnsOne`) and complex properties.

Methods are copied to readonly entities only when copied code needs them; behaviour such as `Submit()` is not. A method that assigns properties cannot be copied, because properties are `init`-only in readonly entities; members that depend on one are reported with warning `RDCTX003`.

### Store names

EF Core derives some store names from type names: the table of an entity without a `DbSet`, default discriminator values, shadow foreign keys of relationships without a navigation (`HasOne<Customer>().WithMany()` gives `CustomerId`), implicit many-to-many join tables, and columns it prefixes with the type name to resolve a clash between TPH siblings. Readonly types are named `ReadOnlyX`, so every readonly context gets a model finalizing convention (`{ReadOnlyContext}.StoreNames.g.cs`) that restores the original names. It changes only names that are not configured explicitly, so `ToTable`, `HasColumnName`, `HasValue` and `HasForeignKey("...")` are kept as written.

Names EF Core builds from navigation names (column prefixes of owned types, foreign keys named after a navigation) are left as they are, because navigations keep their names, even when a navigation is named like a readonly type (`ReadOnlyAddress`). Foreign key names are rebuilt the way EF Core builds them, from the original type name and the principal key's name (`Customer` with key `CustomerId` gives `CustomerId`). Column names configured for one table (`ToTable("Orders", t => t.Property(...).HasColumnName(...))`) are explicit and kept. An owned type on its owner's table follows the owner, and a shared-type entity keeps the name it was given (`SharedTypeEntity<Dictionary<string, object>>("...")`), unless it is an implicit join entity named after its two types.

The convention is registered in `ConfigureConventions`: the generated context overrides it, or, when your context overrides it, the copied override registers the convention as its first statement. It needs EF Core 7 or later; with older versions warning `RDCTX005` asks you to configure these names explicitly. Without a relational provider only discriminator values are restored.

## Entities in another project

Entities may be declared in another project than the `DbContext`, such as a Clean Architecture `Domain` project. The generator has no source for them, so their readonly counterparts are built from the referenced assembly's metadata:

- stored properties keep their accessors (setters become `init`), nullability and EF Core or data-annotation attributes ([Key], [MaxLength], [Owned], ...);
- encapsulated collections become `IReadOnlyCollection<ReadOnlyX>` over their backing field: one EF Core finds by convention (`_lines`) or one configured with `HasField("_items")` or `[BackingField]`; private fields are kept for `HasField` and `Property("_x")`;
- `[EntityTypeConfiguration(typeof(OrderConfiguration))]` is not copied: the configuration configures `Order`, not `ReadOnlyOrder`. Warning `RDCTX010` reports it; configure the readonly type in the readonly context or in an `IEntityTypeConfiguration<ReadOnlyOrder>` of your own;
- base classes such as `Entity<TId>` are generated as well, and converted types (ids, smart enums) keep their original type;
- behaviour is not: method and computed-property bodies exist only as IL. A computed property that the readonly context or a configuration references (for example `Ignore(o => o.Gross)` or `Property("Gross")`) gets a getter that throws `NotSupportedException`, reported with warning `RDCTX004`.

Private setters, backing fields and private fields are not in reference assemblies, which the compiler gets for project references by default. The package therefore sets `<CompileUsingReferenceAssemblies>false</CompileUsingReferenceAssemblies>` in the project that references it, unless the project sets the property itself; the project then also recompiles when the implementation of a referenced project changes. When entities still come from a reference assembly (the property set to `true`, the generator referenced without its package), warning `RDCTX008` says so.

Readonly types are `partial`. To give a computed member a body, declare it in your own part of the readonly type, in the generated namespace of the project that owns the `DbContext`:

```csharp
namespace MyApp.Generated;

public partial class ReadOnlyOrder
{
    public decimal Gross => Net * 1.2m;
}
```

Members declared there are not generated.

## EF model manifest (optional)

Without help, the generator infers how EF Core maps an entity from another project from names and from the configuration it sees in the project: an auto-property is stored data, `_lines` or a field named in `HasField("_items")` backs `Lines`, a type in `HasConversion` is a scalar. The optional package `ReadonlyDbContextGenerator.Design` (EF Core 8 or later) writes what the real model maps, so nothing is inferred:

```shell
dotnet add package ReadonlyDbContextGenerator.Design
dotnet ef migrations add AddOrders
```

Every `dotnet ef migrations add` and `remove` then also writes `{Namespace}.{Context}.readonlymodel.json` to the project directory of the context. Commit it with the migration. The manifest lists, for every entity type and complex type, the properties, navigations and complex properties EF Core maps, the fields it uses for them (`HasField("items")`) and which properties are stored through a value conversion. The generator reads it as an additional file (the package adds `*.readonlymodel.json` to `AdditionalFiles`) and uses it for:

- the fields behind properties of entities from other assemblies, also when their names follow no EF Core convention and are configured where the generator does not look (a base context, a convention, a name that is not a constant);
- types stored through a value conversion configured where the generator does not look (a base context, a convention in another assembly);
- entity types the code does not name.

The package registers its design-time services through `[assembly: DesignTimeServicesReference]`, which the generator adds to the project that references it. To write a manifest yourself, for example in a test, call `ReadonlyModelManifest.Write(context, projectDirectory)`; without the package, add the file with `<AdditionalFiles Include="Shop.Infrastructure.ShopContext.readonlymodel.json" />`.

A manifest that names types, members or fields that no longer exist is not used and reported with warning `RDCTX006`; one that cannot be read, with `RDCTX007`. Readonly entities are shared by all contexts of a project, so when manifests of two contexts, or two ownerships of one owned type, map a member to different fields, warning `RDCTX009` reports it and the field is inferred from naming conventions. Regenerate it, or delete it. Without a manifest the generator works as before.

## Example

### Input

#### DbContext
```csharp
public class MyDbContext : DbContext
{
    public DbSet<User> Users { get; set; }
    public DbSet<Order> Orders { get; set; }
}
```

#### Entity
```csharp
public class User
{
    public int Id { get; set; }
    public string Name { get; set; }
    public ICollection<Order> Orders { get; set; }
}

public class Order
{
    public int Id { get; set; }
    public string Product { get; set; }
    public User User { get; set; }
}
```

### Generated Output

#### ReadOnlyMyDbContext
```csharp
public partial class ReadOnlyMyDbContext : DbContext, IReadOnlyMyDbContext
{
    public DbSet<ReadOnlyUser> Users { get; }
    public DbSet<ReadOnlyOrder> Orders { get; }

    public sealed override int SaveChanges()
    {
        throw new NotSupportedException("Saving changes is not supported by a readonly db context.");
    }

    public sealed override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        throw new NotSupportedException("Saving changes is not supported by a readonly db context.");
    }

    IQueryable<ReadOnlyUser> IReadOnlyMyDbContext.Users => Users;
    IQueryable<ReadOnlyOrder> IReadOnlyMyDbContext.Orders => Orders;
    IQueryable<TEntity> IReadOnlyMyDbContext.Set<TEntity>()
        where TEntity : class => Set<TEntity>();
}
```

#### ReadOnlyUser
```csharp
public partial class ReadOnlyUser
{
    public int Id { get; init; }
    public string Name { get; init; }
    public IReadOnlyCollection<ReadOnlyOrder> Orders { get; init; }
}
```

#### ReadOnlyOrder
```csharp
public partial class ReadOnlyOrder
{
    public int Id { get; init; }
    public string Product { get; init; }
    public ReadOnlyUser User { get; init; }
}
```

#### IReadOnlyMyDbContext
```csharp
public partial interface IReadOnlyMyDbContext : IDisposable, IAsyncDisposable
{
    IQueryable<ReadOnlyUser> Users { get; }
    IQueryable<ReadOnlyOrder> Orders { get; }
    IQueryable<TEntity> Set<TEntity>() where TEntity : class;
    DatabaseFacade Database { get; }
}
```

## Contributing

Known issues, their status and the plans that address them are listed in [REVIEW.md](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/REVIEW.md).

Contributions are welcome! Please submit issues or pull requests on the [ReadonlyDbContextGenerator](https://github.com/ycherkes/ReadonlyDbContextGenerator).

We welcome ideas, bug reports, and feature suggestions from the community!
