# EF model manifest (optional)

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

[Back to README](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/README.md)
