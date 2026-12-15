# How it works

1. **DbContext Analysis**
   - Identifies classes inheriting from `Microsoft.EntityFrameworkCore.DbContext` (all of them, or only those marked with `[GenerateReadOnly]`, see [Choosing contexts](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/docs/configuration.md)).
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

[Back to README](https://github.com/ycherkes/ReadonlyDbContextGenerator/blob/main/README.md)
