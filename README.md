[![Stand With Ukraine](https://raw.githubusercontent.com/vshymanskyy/StandWithUkraine/main/banner2-direct.svg)](https://stand-with-ukraine.pp.ua)

# ReadonlyDbContextGenerator

[![NuGet](https://img.shields.io/nuget/v/ReadonlyDbContextGenerator.svg)](https://www.nuget.org/packages/ReadonlyDbContextGenerator/)

**One EF Core model. Two DbContexts. Zero manual duplication.**

Generate a read-only counterpart of your existing EF Core DbContext, entities, and entity configurations at compile time. Keep your write model as the single source of truth and use a separate, strongly typed model for queries.

## Why?

- **Read replicas** — route queries to a separate database connection.
- **CQRS** — separate query handlers from command handlers without maintaining two EF models manually.
- **DDD** — query domain data without exposing state-changing domain behavior.
- **Reporting** — use a dedicated query model for reports and dashboards.
- **Safer data access** — catch accidental entity modifications at compile time and block `SaveChanges` at runtime.
- **Self-documenting code** — names like `ReadOnlyOrder` and `IReadOnlyAppDbContext` make read-only intent explicit in method signatures, dependencies, and code reviews.
- **Incremental refactoring** — identify and separate read-only code paths from those that mutate state, without redesigning your persistence layer upfront.

When refactoring an existing application, gradually replace your regular DbContext with the generated read-only interface in query-oriented services. Compiler errors reveal dependencies on mutable entities and unavailable write APIs, helping you separate reads from writes without a large-scale architectural rewrite. No CQRS or DDD adoption is required.

## Getting started

### 1. Install

```bash
dotnet add package ReadonlyDbContextGenerator
```

### 2. Use your existing DbContext

```csharp
using Microsoft.EntityFrameworkCore;

namespace MyApp;

public class AppDbContext(DbContextOptions<AppDbContext> options)
    : DbContext(options)
{
    public DbSet<Order> Orders { get; set; } = null!;
}

public class Order
{
    public int Id { get; set; }
    public decimal Total { get; set; }
}
```

### 3. Build

The generator creates the following types in `MyApp.Generated`:

- `ReadOnlyAppDbContext` — a separate EF Core context.
- `IReadOnlyAppDbContext` — a query-oriented interface exposing `IQueryable<T>` instead of `DbSet<T>`.
- `ReadOnlyOrder` — an entity with `init`-only properties.
- Read-only entity configurations, when present.

For example, the generated entity looks like this:

```csharp
public partial class ReadOnlyOrder
{
    public int Id { get; init; }
    public decimal Total { get; init; }
}
```

### 4. Register both contexts

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MyApp;
using MyApp.Generated;

services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(primaryConnectionString));

services.AddDbContext<IReadOnlyAppDbContext, ReadOnlyAppDbContext>(options =>
    options.UseSqlServer(readConnectionString)
        .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking));
```

Both contexts can use the same database, or the read-only context can connect to a read replica. The SQL Server example assumes the EF Core SQL Server provider is installed.

## Query with confidence

Inject the generated interface into your query services:

```csharp
using Microsoft.EntityFrameworkCore;
using MyApp.Generated;

public class OrderQueryService(IReadOnlyAppDbContext db)
{
    public Task<decimal> GetTotalAsync(CancellationToken ct = default) =>
        db.Orders.SumAsync(order => order.Total, ct);
}
```

You can use familiar EF Core features such as LINQ, projections, navigation properties, and asynchronous queries. No repository abstraction or custom query API is required.

The generated type names also communicate intent without requiring readers to inspect the implementation. For example, `CalculateTotal(ReadOnlyOrder order)` explicitly accepts a read-only view of an order, unlike `CalculateTotal(Order order)`. This makes read and mutation paths easier to distinguish when navigating or reviewing code.

The separate types make accidental mutations visible to the compiler:

```csharp
var order = await db.Orders.FirstAsync();

// order.Total = 100;       // Does not compile: init-only property.
// db.Orders.Add(order);    // Does not compile: IQueryable, not DbSet.
// await db.SaveChangesAsync(); // Does not compile: not on the interface.
```

## Why not just AsNoTracking()?

`AsNoTracking()` disables change tracking for a query. It does not make the entities or DbContext read-only.

| Feature | AsNoTracking() | Generated read model |
|---|:---:|:---:|
| No change tracking | Yes | Configure separately |
| Init-only entity properties | No | Yes |
| Read-only navigation collection API | No | Yes |
| Query-oriented interface | No | Yes |
| SaveChanges protection | No | Yes |
| Separate DbContext type | No | Yes |
| Automatically generated EF mappings | No | Yes |

The two approaches complement each other.

## Features

- Compile-time generation of contexts, entities and EF Core configurations.
- Preservation of relational mapping names and nullable annotations.
- Support for navigation collections, owned types, inheritance and value conversions.
- Support for many rich domain model patterns and entities in referenced projects, subject to documented limitations.
- Optional EF model manifest for advanced cross-project mappings.

## Multiple DbContexts

By default, all DbContexts in the project get a read-only counterpart unless at least one is explicitly marked:

```csharp
[ReadonlyDbContextGenerator.GenerateReadOnly]
public class AppDbContext : DbContext
{
    // ...
}
```

Once a context is marked, only marked contexts are generated in the default mode. See [configuration](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/docs/configuration.md) for other modes.

## Assemble entities from several queries

Generated entities are `init`-only by default. To fill an entity in parts from several queries, let all contexts or a single one keep the original setters and collection types:

```csharp
using ReadonlyDbContextGenerator;

[GenerateReadOnly(Setters = ReadOnlyEntitySetters.Original, Collections = ReadOnlyEntityCollections.Original)]
public class AppDbContext : DbContext
{
    // ...
}
```

`SaveChanges` still throws. See [entities that can be changed in memory](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/docs/configuration.md#entities-that-can-be-changed-in-memory).

## Important limitations

The generated model is an application-level safeguard, not a database security boundary or a guarantee of deep immutability.

All generated `SaveChanges` and `SaveChangesAsync` overloads throw `NotSupportedException`. However, `ExecuteUpdate`, `ExecuteDelete`, and raw SQL can bypass them. Use read-only database credentials when writes must be prevented reliably.

Apply entity configurations explicitly with `ApplyConfiguration` rather than `ApplyConfigurationsFromAssembly`, which may discover both original and generated configurations. See the [limitations](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/docs/limitations.md) for details.

## Documentation

- [Configuration and context selection](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/docs/configuration.md)
- [Domain-driven design and store mappings](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/docs/ddd-support.md)
- [Entities in referenced projects](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/docs/cross-project-entities.md)
- [Optional EF model manifest](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/docs/model-manifest.md)
- [Read-only contract and limitations](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/docs/limitations.md)
- [How it works and generated code example](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/docs/how-it-works.md)
- [Release notes](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/CHANGELOG.md)
- [Known issues and plans](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/REVIEW.md)

## Contributing

Issues, feature suggestions and pull requests are welcome on [GitHub](https://github.com/ycherkes/ReadonlyDbContextGenerator).

## License

[Apache 2.0](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/LICENSE)
