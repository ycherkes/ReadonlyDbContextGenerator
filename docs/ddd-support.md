# Domain-driven design models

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

Methods are copied to readonly entities only when copied code needs them; behaviour such as `Submit()` is not. A method that assigns properties cannot be copied, because properties are `init`-only in readonly entities (unless `ReadonlyDbContextGenerator_Setters` is `Original`); members that depend on one are reported with warning `RDCTX003`.

### Store names

EF Core derives some store names from type names: the table of an entity without a `DbSet`, default discriminator values, shadow foreign keys of relationships without a navigation (`HasOne<Customer>().WithMany()` gives `CustomerId`), implicit many-to-many join tables, and columns it prefixes with the type name to resolve a clash between TPH siblings. Readonly types are named `ReadOnlyX`, so every readonly context gets a model finalizing convention (`{ReadOnlyContext}.StoreNames.g.cs`) that restores the original names. It changes only names that are not configured explicitly, so `ToTable`, `HasColumnName`, `HasValue` and `HasForeignKey("...")` are kept as written.

Use a string for such names, not `nameof` of an entity type: the copy of `ToTable(nameof(Order))` is `ToTable(nameof(ReadOnlyOrder))`, a table the database does not have. Write `ToTable("Order")`.

Names EF Core builds from navigation names (column prefixes of owned types, foreign keys named after a navigation) are left as they are, because navigations keep their names, even when a navigation is named like a readonly type (`ReadOnlyAddress`). Foreign key names are rebuilt the way EF Core builds them, from the original type name and the principal key's name (`Customer` with key `CustomerId` gives `CustomerId`). Column names configured for one table (`ToTable("Orders", t => t.Property(...).HasColumnName(...))`) are explicit and kept. An owned type on its owner's table follows the owner, and a shared-type entity keeps the name it was given (`SharedTypeEntity<Dictionary<string, object>>("...")`), unless it is an implicit join entity named after its two types.

The convention also finds foreign keys that EF Core finds by the name of the principal type: without a navigation to `Basket`, `BasketItem.BasketId` stays the foreign key of `Basket.Items`.

The convention is registered in `ConfigureConventions`: the generated context overrides it, or, when your context overrides it, the copied override registers the convention as its first statement. It needs EF Core 7 or later; with older versions warning `RDCTX005` asks you to configure these names explicitly. Without a relational provider only discriminator values are restored.

[Back to README](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/README.md)
