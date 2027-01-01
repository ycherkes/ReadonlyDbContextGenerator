# Read-only contract and limitations

Generated contexts are separate types based on the original context declaration and throw `NotSupportedException` from every `SaveChanges` and `SaveChangesAsync` overload. Generated entities expose `init` accessors (unless [configured otherwise](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/docs/configuration.md#entities-that-can-be-changed-in-memory)), and generated interfaces expose queryable sets rather than mutable `DbSet` members. Interfaces of the original context that name its entities (`IApplicationDbContext` with `DbSet<Order> Orders`) are not implemented by the readonly context; `IReadOnlyXDbContext` takes their place.

This is an application-level guard. EF Core bulk operations such as `ExecuteUpdate` and `ExecuteDelete` run directly against the database and do not call `SaveChanges`. Use database credentials with read-only permissions when writes must be prevented reliably.

The generator supports entities declared in the consuming project, navigation collections, owned types configured with `OwnsOne`, `OwnsMany`, or `Owned`, record entities, and `IEntityTypeConfiguration<T>` implementations. For entities declared in another project, see [Entities in another project](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/docs/cross-project-entities.md).

Generated entities keep the nullable reference type annotations of the originals, so EF Core infers the same required and optional properties for both models.

## Configuration discovery

| Limitation | What to do instead |
|---|---|
| `modelBuilder.ApplyConfigurationsFromAssembly(typeof(MyDbContext).Assembly)` also finds the generated `ReadOnly*Configuration` classes, which live in the same assembly, so the **original** context maps readonly entities and fails to build its model. | Apply configurations explicitly with `modelBuilder.ApplyConfiguration(new OrderConfiguration())`. The readonly context rewrites these calls to the generated `ReadOnly*Configuration` classes. A predicate passed to `ApplyConfigurationsFromAssembly` does not help: the readonly context copies the same call and would then apply the original configurations to its own model. |

[Back to README](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/README.md)
