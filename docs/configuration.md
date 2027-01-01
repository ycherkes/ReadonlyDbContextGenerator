# Configuration and context selection

By default every class that inherits from `DbContext` gets a read-only counterpart. Once a context of the project is marked with `[ReadonlyDbContextGenerator.GenerateReadOnly]`, only marked contexts do, so test, migration and other contexts are left out. The generator adds the attribute to the project (internal and conditional, so nothing is compiled into your assembly). Configurations (`IEntityTypeConfiguration<T>`) are then generated only for entities of the generated contexts.

The MSBuild property `ReadonlyDbContextGenerator_Mode` sets the rule:

| Value | Generated contexts |
|---|---|
| `Auto` (default) | The marked contexts; every context when none is marked. |
| `Attribute` | Only the marked contexts; none when none is marked. |
| `All` | Every context; the attribute only carries [settings](#entities-that-can-be-changed-in-memory). |

```xml
<PropertyGroup>
  <ReadonlyDbContextGenerator_Mode>Attribute</ReadonlyDbContextGenerator_Mode>
</PropertyGroup>
```

The package makes the property visible to the generator. An unknown value is reported with warning `RDCTX011`, and `Auto` is used.

## Entities that can be changed in memory

To put an object together from several queries, readonly entities can keep their original setters and collection types. Two MSBuild properties, independent of each other, set it for the project:

| Property | Default | `Original` |
|---|---|---|
| `ReadonlyDbContextGenerator_Setters` | `Init`: setters become `init` | The declared accessors: `set` stays `set`, `private set` stays private, `init` stays `init` |
| `ReadonlyDbContextGenerator_Collections` | `ReadOnly`: `IReadOnlyCollection<ReadOnlyLine>` | The declared type with readonly elements: `List<ReadOnlyLine>` |

```xml
<PropertyGroup>
  <ReadonlyDbContextGenerator_Setters>Original</ReadonlyDbContextGenerator_Setters>
  <ReadonlyDbContextGenerator_Collections>Original</ReadonlyDbContextGenerator_Collections>
</PropertyGroup>
```

```csharp
var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id);
order.Customer = await db.Customers.AsNoTracking().SingleAsync(c => c.Id == order.CustomerId);
order.Lines.AddRange(await db.Lines.AsNoTracking().Where(l => l.OrderId == id).ToListAsync());
```

- Use `AsNoTracking()` when you connect entities yourself. Tracked entities of one context are connected by EF Core as they are loaded, also with the default settings, so adding them by hand would add them twice.
- Changes stay in memory: `SaveChanges` still throws, and nothing warns about a change that is never saved.
- Members that are not public in the original stay so. A collection exposed as `IReadOnlyCollection<Line> Lines => _lines` cannot be filled from outside; add a method in your own part of the `partial` readonly type.
- The body of a setter in another assembly is not known. For a collection over a field, the generated setter assigns the value, or copies its items when the field has another type or is `readonly`.

An unknown value is reported with warning `RDCTX012`, and the default is used.

A context can have its own settings, which override those of the project. What the attribute does not set comes from the project:

```csharp
using ReadonlyDbContextGenerator;

[GenerateReadOnly(Setters = ReadOnlyEntitySetters.Original, Collections = ReadOnlyEntityCollections.Original)]
public class OrdersContext : DbContext { /* ... */ }
```

In the default mode, marking one context leaves out the unmarked ones (see above). Mark every context you need, or set `ReadonlyDbContextGenerator_Mode` to `All` and put the attribute only where the settings differ.

The settings apply to every entity the context uses, including those reached only by navigations or configurations. EF Core allows several contexts to map the same entity type, and the generator creates one readonly type for it. Such a shared entity keeps the original setters (or collections) when any of its contexts does. So do types that must match it: a base class with an overridden property, or an interface it implements. If another context explicitly asked for `Init` or `ReadOnly`, warning `RDCTX013` names the shared entities. Contexts without common entities do not affect each other.

[Back to README](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/README.md)
