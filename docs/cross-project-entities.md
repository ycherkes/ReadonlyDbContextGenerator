# Entities in another project

Entities may be declared in another project than the `DbContext`, such as a Clean Architecture `Domain` project. The generator has no source for them, so their readonly counterparts are built from the referenced assembly's metadata:

- stored properties keep their accessors (setters become `init`), nullability and EF Core or data-annotation attributes ([Key], [MaxLength], [Owned], ...);
- encapsulated collections become `IReadOnlyCollection<ReadOnlyX>` over their backing field: one EF Core finds by convention (`_lines`) or one configured with `HasField("_items")` or `[BackingField]`; private fields are kept for `HasField` and `Property("_x")`;
- `[EntityTypeConfiguration(typeof(OrderConfiguration))]` is not copied: the configuration configures `Order`, not `ReadOnlyOrder`. Warning `RDCTX010` reports it; configure the readonly type in the readonly context or in an `IEntityTypeConfiguration<ReadOnlyOrder>` of your own;
- base classes such as `Entity<TId>` are generated as well, also for entities whose own source is in the project of the `DbContext`; framework base classes such as `IdentityUser` are kept as they are, including their setters;
- converted types (ids, smart enums) keep their original type;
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

[Back to README](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/README.md)
