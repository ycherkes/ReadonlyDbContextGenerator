# Configuration and context selection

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

[Back to README](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/README.md)
