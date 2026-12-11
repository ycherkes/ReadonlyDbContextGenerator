using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace UnitTests
{
    public abstract class StoreShape
    {
        public int Id { get; set; }
    }

    public sealed class StoreCircle : StoreShape
    {
        public double Radius { get; set; }
    }

    public sealed class StoreSquare : StoreShape
    {
        public double Side { get; set; }
    }

    public sealed class StoreLabel
    {
        public int Id { get; set; }
        public string Text { get; set; } = "";
    }

    public sealed class StoreNote
    {
        public int Id { get; set; }
        public string Text { get; set; } = "";
    }

    public sealed class StoreAddress
    {
        public string Street { get; set; } = "";
    }

    /// <summary>Navigations whose names look like readonly type names: names derived from them are the same in both models.</summary>
    public sealed class StoreCustomer
    {
        public int Id { get; set; }
        public StoreAddress ReadOnlyStoreAddress { get; set; } = new();
        public StoreLabel? ReadOnlyStoreLabel { get; set; }
    }

    /// <summary>
    /// Store names that EF Core derives from type names (no DbSet for <see cref="StoreLabel"/>, default
    /// discriminators, a shadow foreign key without navigation) next to names configured explicitly with values that
    /// look like readonly type names, which must be kept.
    /// </summary>
    public sealed class StoreNamesDbContext(DbContextOptions<StoreNamesDbContext> options) : DbContext(options)
    {
        public DbSet<StoreShape> Shapes { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<StoreCircle>();
            modelBuilder.Entity<StoreSquare>();
            modelBuilder.Entity<StoreLabel>().HasOne<StoreShape>().WithMany();
            modelBuilder.Entity<StoreCustomer>().OwnsOne(c => c.ReadOnlyStoreAddress);
            modelBuilder.Entity<StoreNote>(note =>
            {
                note.ToTable("ReadOnlyStoreNote");
                note.Property(n => n.Text).HasColumnName("ReadOnlyStoreLabelText");
                note.HasOne<StoreLabel>().WithMany().HasForeignKey("ReadOnlyStoreLabelId");
            });
        }
    }

    public class StoreNamesConventionTests
    {
        [Fact]
        public void ReadonlyModelHasTheStoreNamesOfTheOriginalModel()
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            using var original = new StoreNamesDbContext(new DbContextOptionsBuilder<StoreNamesDbContext>().UseSqlite(connection).Options);
            using var readOnly = new Generated.ReadOnlyStoreNamesDbContext(new DbContextOptionsBuilder<Generated.ReadOnlyStoreNamesDbContext>().UseSqlite(connection).Options);

            var expected = Describe(original.Model);
            Assert.Contains("StoreLabel.StoreShapeId", expected);
            Assert.Contains("Shapes discriminator=StoreCircle", expected);
            Assert.Contains("ReadOnlyStoreNote.ReadOnlyStoreLabelText", expected);
            Assert.Contains("ReadOnlyStoreNote.ReadOnlyStoreLabelId", expected);
            Assert.Contains("StoreCustomer.ReadOnlyStoreAddress_Street", expected);
            Assert.Contains("StoreCustomer.ReadOnlyStoreLabelId", expected);
            Assert.Equal(expected, Describe(readOnly.Model));
        }

        [Fact]
        public void ReadonlyContextReadsRowsOfEntitiesWithoutDbSet()
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            using (var original = new StoreNamesDbContext(new DbContextOptionsBuilder<StoreNamesDbContext>().UseSqlite(connection).Options))
            {
                original.Database.EnsureCreated();
                var circle = new StoreCircle { Radius = 2 };
                original.Add(circle);
                original.SaveChanges();
                var label = new StoreLabel { Text = "round" };
                original.Add(label);
                original.Entry(label).Property("StoreShapeId").CurrentValue = circle.Id;
                original.Add(new StoreNote { Text = "note" });
                original.Add(new StoreCustomer { ReadOnlyStoreAddress = new StoreAddress { Street = "Main" }, ReadOnlyStoreLabel = label });
                original.SaveChanges();
            }

            using var readOnly = new Generated.ReadOnlyStoreNamesDbContext(new DbContextOptionsBuilder<Generated.ReadOnlyStoreNamesDbContext>().UseSqlite(connection).Options);

            Assert.Equal(2, Assert.IsType<Generated.ReadOnlyStoreCircle>(Assert.Single(readOnly.Shapes)).Radius);
            Assert.Equal("round", Assert.Single(readOnly.Set<Generated.ReadOnlyStoreLabel>()).Text);
            Assert.Equal("note", Assert.Single(readOnly.Set<Generated.ReadOnlyStoreNote>()).Text);
            var customer = Assert.Single(readOnly.Set<Generated.ReadOnlyStoreCustomer>().Include(c => c.ReadOnlyStoreLabel));
            Assert.Equal("Main", customer.ReadOnlyStoreAddress.Street);
            Assert.Equal("round", customer.ReadOnlyStoreLabel?.Text);
        }

        [Fact]
        public void ConventionIsRegisteredInTheCopiedConfigureConventionsOverride()
        {
            var source = """
                using Microsoft.EntityFrameworkCore;

                namespace App
                {
                    public class Item { public int Id { get; set; } public decimal Price { get; set; } }

                    public class AppContext : DbContext
                    {
                        public DbSet<Item> Items { get; set; } = null!;

                        protected override void ConfigureConventions(ModelConfigurationBuilder builder)
                        {
                            builder.Properties<decimal>().HavePrecision(18, 2);
                        }
                    }
                }
                """;

            var result = GeneratorHarness.RunAndAssertCompiles(source);

            var context = result.GeneratedSource("ReadOnlyAppContext.g.cs");
            Assert.Contains("builder.Properties<decimal>().HavePrecision(18, 2);", context);
            Assert.Contains("builder.Conventions.Add(_ => new ReadOnlyStoreNamesConvention());", context);
            var storeNames = result.GeneratedSource("ReadOnlyAppContext.StoreNames.g.cs");
            Assert.DoesNotContain("ConfigureConventions", storeNames);
            Assert.Contains("private sealed class ReadOnlyStoreNamesConvention", storeNames);
        }

        [Fact]
        public void EntityTypesNamedOnlyByTypeOfInFluentApiCallsAreGenerated()
        {
            var source = """
                using Microsoft.EntityFrameworkCore;
                using Microsoft.EntityFrameworkCore.Metadata.Builders;

                namespace App
                {
                    public abstract class Payment { public int Id { get; set; } }
                    public sealed class CardPayment : Payment { public string Last4 { get; set; } = ""; }

                    public sealed class PaymentConfiguration : IEntityTypeConfiguration<Payment>
                    {
                        public void Configure(EntityTypeBuilder<Payment> builder) =>
                            builder.HasDiscriminator<string>("Kind").HasValue(typeof(CardPayment), "card");
                    }

                    public class AppContext : DbContext
                    {
                        public DbSet<Payment> Payments { get; set; } = null!;
                        protected override void OnModelCreating(ModelBuilder b) => b.ApplyConfiguration(new PaymentConfiguration());
                    }
                }
                """;

            var result = GeneratorHarness.RunAndAssertCompiles(source);

            Assert.Contains("public sealed partial class ReadOnlyCardPayment : ReadOnlyPayment", result.GeneratedSource("ReadOnlyCardPayment.g.cs"));
            Assert.Contains("HasValue(typeof(ReadOnlyCardPayment), \"card\")", result.GeneratedSource("App_ReadOnlyPaymentConfiguration.g.cs"));
        }

        private static List<string> Describe(IModel model)
        {
            var result = new List<string>();
            foreach (var entityType in model.GetEntityTypes())
            {
                var table = entityType.GetTableName();
                var store = StoreObjectIdentifier.Table(table!, entityType.GetSchema());
                result.AddRange(entityType.GetDeclaredProperties().Select(property => $"{table}.{property.GetColumnName(store)}"));
                if (entityType.GetDiscriminatorValue() is { } discriminator)
                {
                    result.Add($"{table} discriminator={discriminator}");
                }
            }

            result.Sort(StringComparer.Ordinal);
            return result;
        }
    }
}
