using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace UnitTests
{
    public class FkBasket
    {
        public int Id { get; set; }
        public List<FkBasketItem> Items { get; set; } = new();
    }

    /// <summary>No navigation to the basket: EF Core finds BasketId by the name of the principal type only.</summary>
    public class FkBasketItem
    {
        public int Id { get; set; }
        public int FkBasketId { get; set; }
        public string Name { get; set; } = "";
    }

    public class FkAuthor
    {
        public int Id { get; set; }
        public List<FkPost> Posts { get; set; } = new();
    }

    public class FkPost
    {
        public int Id { get; set; }
        public int? FkAuthorId { get; set; }
    }

    /// <summary>A key that is not called Id: both FkCountryCode and FkCountryId would match.</summary>
    public class FkCountry
    {
        public string Code { get; set; } = "";
        public List<FkCity> Cities { get; set; } = new();
    }

    public class FkCity
    {
        public int Id { get; set; }
        public string FkCountryCode { get; set; } = "";
    }

    public class FkUser
    {
        public int Id { get; set; }
        public FkProfile? Profile { get; set; }
    }

    public class FkProfile
    {
        public int Id { get; set; }
        public int FkUserId { get; set; }
    }

    /// <summary>A property with the matching name and another type is not the foreign key.</summary>
    public class FkTag
    {
        public int Id { get; set; }
        public List<FkTagUse> Uses { get; set; } = new();
    }

    public class FkTagUse
    {
        public int Id { get; set; }
        public string FkTagId { get; set; } = "";
    }

    /// <summary>Two relationships to one principal: one is configured to use the property, the other has a shadow key.</summary>
    public class FkPerson
    {
        public int Id { get; set; }
        public List<FkLetter> Sent { get; set; } = new();
        public List<FkLetter> Received { get; set; } = new();
    }

    public class FkLetter
    {
        public int Id { get; set; }
        public int FkPersonId { get; set; }
    }

    public class FkWarehouse
    {
        public int Region { get; set; }
        public int Number { get; set; }
        public List<FkShelf> Shelves { get; set; } = new();
    }

    public class FkShelf
    {
        public int Id { get; set; }
        public int FkWarehouseRegion { get; set; }
        public int FkWarehouseNumber { get; set; }
    }

    /// <summary>A foreign key that the model configures explicitly stays, next to a property EF Core would have found.</summary>
    public class FkTeam
    {
        public int Id { get; set; }
        public List<FkMember> Members { get; set; } = new();
    }

    public class FkMember
    {
        public int Id { get; set; }
        public int FkTeamId { get; set; }
        public int CurrentTeam { get; set; }
    }

    public class FkDiscoveryContext(DbContextOptions<FkDiscoveryContext> options) : DbContext(options)
    {
        public DbSet<FkBasket> Baskets { get; set; } = null!;
        public DbSet<FkAuthor> Authors { get; set; } = null!;
        public DbSet<FkCountry> Countries { get; set; } = null!;
        public DbSet<FkUser> Users { get; set; } = null!;
        public DbSet<FkTag> Tags { get; set; } = null!;
        public DbSet<FkPerson> People { get; set; } = null!;
        public DbSet<FkWarehouse> Warehouses { get; set; } = null!;
        public DbSet<FkTeam> Teams { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<FkCountry>().HasKey(c => c.Code);
            modelBuilder.Entity<FkWarehouse>().HasKey(w => new { w.Region, w.Number });
            modelBuilder.Entity<FkPerson>().HasMany(p => p.Sent).WithOne().HasForeignKey(l => l.FkPersonId);
            modelBuilder.Entity<FkPerson>().HasMany(p => p.Received).WithOne();
            modelBuilder.Entity<FkTeam>().HasMany(t => t.Members).WithOne().HasForeignKey(m => m.CurrentTeam);
        }
    }

    /// <summary>
    /// EF Core finds BasketId as the foreign key of Basket.Items by the name of the principal type. The readonly model
    /// must use the same property, not a shadow key BasketId1, which the database does not have.
    /// </summary>
    public class ForeignKeyDiscoveryTests
    {
        [Fact]
        public void ReadonlyModelHasTheForeignKeysOfTheOriginalModel()
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            using var original = new FkDiscoveryContext(new DbContextOptionsBuilder<FkDiscoveryContext>().UseSqlite(connection).Options);
            using var readOnly = new Generated.ReadOnlyFkDiscoveryContext(new DbContextOptionsBuilder<Generated.ReadOnlyFkDiscoveryContext>().UseSqlite(connection).Options);

            var expected = Describe(original.Model);

            Assert.Contains("FkBasketItem(FkBasketId) -> Baskets(Id) required=True unique=False Cascade shadow=False", expected);
            Assert.Contains("FkPost(FkAuthorId) -> Authors(Id) required=False unique=False ClientSetNull shadow=False", expected);
            Assert.Contains("FkCity(FkCountryCode) -> Countries(Code) required=True unique=False Cascade shadow=False", expected);
            Assert.Contains("FkProfile(FkUserId) -> Users(Id) required=True unique=True Cascade shadow=False", expected);
            Assert.Contains("FkShelf(FkWarehouseRegion,FkWarehouseNumber) -> Warehouses(Region,Number) required=True unique=False Cascade shadow=False", expected);
            Assert.Contains("FkMember(CurrentTeam) -> Teams(Id) required=True unique=False Cascade shadow=False", expected);
            Assert.Equal(expected, Describe(readOnly.Model));
        }

        [Fact]
        public void ReadonlyContextLoadsRelatedRowsThroughTheOriginalForeignKey()
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            using (var original = new FkDiscoveryContext(new DbContextOptionsBuilder<FkDiscoveryContext>().UseSqlite(connection).Options))
            {
                original.Database.EnsureCreated();
                original.Add(new FkBasket { Items = { new FkBasketItem { Name = "mug" } } });
                original.Add(new FkUser { Profile = new FkProfile() });
                original.SaveChanges();
            }

            using var readOnly = new Generated.ReadOnlyFkDiscoveryContext(new DbContextOptionsBuilder<Generated.ReadOnlyFkDiscoveryContext>().UseSqlite(connection).Options);

            var basket = Assert.Single(readOnly.Baskets.Include(b => b.Items));
            var item = Assert.Single(basket.Items);
            Assert.Equal("mug", item.Name);
            Assert.Equal(basket.Id, item.FkBasketId);
            Assert.NotNull(Assert.Single(readOnly.Users.Include(u => u.Profile)).Profile);
        }

        [Fact]
        public void TrackedEntitiesOfSeveralQueriesAreConnectedByEfCore()
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            using (var original = new FkDiscoveryContext(new DbContextOptionsBuilder<FkDiscoveryContext>().UseSqlite(connection).Options))
            {
                original.Database.EnsureCreated();
                original.Add(new FkBasket { Items = { new FkBasketItem { Name = "mug" }, new FkBasketItem { Name = "cup" } } });
                original.SaveChanges();
            }

            using var readOnly = new Generated.ReadOnlyFkDiscoveryContext(new DbContextOptionsBuilder<Generated.ReadOnlyFkDiscoveryContext>().UseSqlite(connection).Options);

            // No Include and no assignment: init setters and read-only collections are enough.
            var basket = readOnly.Baskets.Single();
            readOnly.Set<Generated.ReadOnlyFkBasketItem>().Where(i => i.FkBasketId == basket.Id).Load();

            Assert.Equal(["cup", "mug"], basket.Items.Select(i => i.Name).Order());
        }

        private static List<string> Describe(IModel model)
        {
            var result = new List<string>();
            foreach (var entityType in model.GetEntityTypes())
            {
                var table = entityType.GetTableName()!;
                result.AddRange(entityType.GetForeignKeys().Select(fk =>
                    $"{table}({Columns(fk.Properties)}) -> {fk.PrincipalEntityType.GetTableName()}({Columns(fk.PrincipalKey.Properties)}) "
                    + $"required={fk.IsRequired} unique={fk.IsUnique} {fk.DeleteBehavior} shadow={fk.Properties.Any(p => p.IsShadowProperty())}"));
                result.AddRange(entityType.GetIndexes().Select(index => $"{table} index {index.GetDatabaseName()} unique={index.IsUnique}"));
                result.AddRange(entityType.GetProperties().Select(property => $"{table}.{property.GetColumnName()} nullable={property.IsNullable}"));
            }

            result.Sort(StringComparer.Ordinal);
            return result;
        }

        private static string Columns(IEnumerable<IProperty> properties) => string.Join(",", properties.Select(p => p.GetColumnName()));
    }
}
