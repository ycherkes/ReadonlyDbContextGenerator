using Microsoft.CodeAnalysis;

namespace UnitTests;

/// <summary>
/// Entities, contexts and configurations are all generated into one namespace, so types with the same
/// short name in different namespaces must get distinct generated names and hint names. A collision used
/// to crash the generator (duplicate hint name), which removed all generated code.
/// </summary>
public class NameCollisionTests
{
    [Fact]
    public void ContextsWithTheSameNameInDifferentNamespacesGetDistinctNames()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample.Sales
            {
                public class Order { public int Id { get; set; } }

                public class AppDbContext : DbContext
                {
                    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }
                    public DbSet<Order> Orders { get; set; } = null!;
                }
            }

            namespace Sample.Billing
            {
                public class Invoice { public int Id { get; set; } }

                public class AppDbContext : DbContext
                {
                    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }
                    public DbSet<Invoice> Invoices { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles([source], out var output);

        var sales = result.GeneratedSource("ReadOnlyAppDbContext_Sample_Sales.g.cs");
        Assert.Contains("public partial class ReadOnlyAppDbContext_Sample_Sales : DbContext, IReadOnlyAppDbContext_Sample_Sales", sales);
        Assert.Contains("public ReadOnlyAppDbContext_Sample_Sales(DbContextOptions<ReadOnlyAppDbContext_Sample_Sales> options)", sales);
        Assert.Contains("DbSet<ReadOnlyOrder> Orders", sales);
        Assert.Contains("DbSet<ReadOnlyInvoice> Invoices", result.GeneratedSource("ReadOnlyAppDbContext_Sample_Billing.g.cs"));
        Assert.NotNull(output.GetTypeByMetadataName("Sample.Generated.IReadOnlyAppDbContext_Sample_Billing"));
    }

    [Fact]
    public void ContextInTheGlobalNamespaceCollidingWithANamespacedOne()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;

            public class Order { public int Id { get; set; } }

            public class AppDbContext : DbContext
            {
                public DbSet<Order> Orders { get; set; } = null!;
            }

            namespace Billing
            {
                public class Invoice { public int Id { get; set; } }

                public class AppDbContext : DbContext
                {
                    public DbSet<Invoice> Invoices { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        Assert.Contains("class ReadOnlyAppDbContext_global", result.GeneratedSource("ReadOnlyAppDbContext_global.g.cs"));
        Assert.Contains("class ReadOnlyAppDbContext_Billing", result.GeneratedSource("ReadOnlyAppDbContext_Billing.g.cs"));
    }

    [Fact]
    public void NestedTypesWithTheSameNameInOneNamespaceGetDistinctNames()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public class Sales { public class Item { public int Id { get; set; } public string Sku { get; set; } = ""; } }
                public class Billing { public class Item { public int Id { get; set; } public decimal Amount { get; set; } } }

                public class ItemsContext : DbContext
                {
                    public DbSet<Sales.Item> SalesItems { get; set; } = null!;
                    public DbSet<Billing.Item> BillingItems { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles([source], out var output);

        var context = result.GeneratedSource("ReadOnlyItemsContext.g.cs");
        Assert.Contains("DbSet<ReadOnlyItem_Sample_Sales> SalesItems", context);
        Assert.Contains("DbSet<ReadOnlyItem_Sample_Billing> BillingItems", context);
        Assert.NotNull(output.GetTypeByMetadataName("Sample.Generated.ReadOnlyItem_Sample_Sales")!.GetMembers("Sku").SingleOrDefault());
        Assert.NotNull(output.GetTypeByMetadataName("Sample.Generated.ReadOnlyItem_Sample_Billing")!.GetMembers("Amount").SingleOrDefault());
    }

    [Fact]
    public void NamesThatStillCollideAfterTheSuffixAreNumbered()
    {
        // Namespace A_B with type C, and namespace A with nested type B.C, both flatten to the suffix A_B.
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace A_B
            {
                public class C { public int Id { get; set; } public string First { get; set; } = ""; }
            }

            namespace A
            {
                public class B { public class C { public int Id { get; set; } public string Second { get; set; } = ""; } }

                public class ApplicationContext : DbContext
                {
                    public DbSet<A_B.C> Firsts { get; set; } = null!;
                    public DbSet<B.C> Seconds { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles([source], out var output);

        var context = result.GeneratedSource("ReadOnlyApplicationContext.g.cs");
        // Numbered in fully qualified name order: global::A.B.C sorts before global::A_B.C.
        Assert.Contains("DbSet<ReadOnlyC_A_B> Seconds", context);
        Assert.Contains("DbSet<ReadOnlyC_A_B_2> Firsts", context);
        Assert.NotNull(output.GetTypeByMetadataName("Generated.ReadOnlyC_A_B")!.GetMembers("Second").SingleOrDefault());
        Assert.NotNull(output.GetTypeByMetadataName("Generated.ReadOnlyC_A_B_2")!.GetMembers("First").SingleOrDefault());
    }

    [Fact]
    public void NumberedNamesSkipNamesThatAreAlreadyTaken()
    {
        // A.B.C and A_B.C both flatten to ReadOnlyC_A_B; ReadOnlyC_A_B_2 already belongs to A_B_2.C.
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace A_B { public class C { public int Id { get; set; } public string First { get; set; } = ""; } }
            namespace A_B_2 { public class C { public int Id { get; set; } public string Second { get; set; } = ""; } }

            namespace A
            {
                public class B { public class C { public int Id { get; set; } public string Third { get; set; } = ""; } }

                public class ApplicationContext : DbContext
                {
                    public DbSet<A_B.C> Firsts { get; set; } = null!;
                    public DbSet<A_B_2.C> Seconds { get; set; } = null!;
                    public DbSet<B.C> Thirds { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        var context = result.GeneratedSource("ReadOnlyApplicationContext.g.cs");
        Assert.Contains("DbSet<ReadOnlyC_A_B> Thirds", context);
        Assert.Contains("DbSet<ReadOnlyC_A_B_2> Seconds", context);
        Assert.Contains("DbSet<ReadOnlyC_A_B_3> Firsts", context);
    }

    [Fact]
    public void ConfigurationsWithTheSameNameInDifferentNamespacesGetDistinctNames()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Sample.Sales
            {
                public class Order { public int Id { get; set; } }

                public class EntityConfiguration : IEntityTypeConfiguration<Order>
                {
                    public void Configure(EntityTypeBuilder<Order> builder) => builder.ToTable("orders");
                }
            }

            namespace Sample.Billing
            {
                public class Invoice { public int Id { get; set; } }

                public class EntityConfiguration : IEntityTypeConfiguration<Invoice>
                {
                    public void Configure(EntityTypeBuilder<Invoice> builder) => builder.ToTable("invoices");
                }
            }

            namespace Sample.Data
            {
                public class ApplicationContext : DbContext
                {
                    public DbSet<Sample.Sales.Order> Orders { get; set; } = null!;
                    public DbSet<Sample.Billing.Invoice> Invoices { get; set; } = null!;

                    protected override void OnModelCreating(ModelBuilder modelBuilder)
                    {
                        modelBuilder.ApplyConfiguration(new Sample.Sales.EntityConfiguration());
                        modelBuilder.ApplyConfiguration(new Sample.Billing.EntityConfiguration());
                    }
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles([source], out var output);

        var context = result.GeneratedSource("ReadOnlyApplicationContext.g.cs");
        Assert.Contains("new ReadOnlyEntityConfiguration_Sample_Sales()", context);
        Assert.Contains("new ReadOnlyEntityConfiguration_Sample_Billing()", context);
        var salesConfiguration = output.GetTypeByMetadataName("Sample.Generated.ReadOnlyEntityConfiguration_Sample_Sales")!;
        Assert.Equal("Sample.Generated.ReadOnlyOrder", Assert.Single(salesConfiguration.Interfaces).TypeArguments[0].ToDisplayString());
    }

    [Fact]
    public void GeneratesEveryConfigurationOfAnEntity()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Sample
            {
                public class Order { public int Id { get; set; } public string Number { get; set; } = ""; }

                public class OrderConfiguration : IEntityTypeConfiguration<Order>
                {
                    public void Configure(EntityTypeBuilder<Order> builder) => builder.ToTable("orders");
                }

                public class OrderNumberConfiguration : IEntityTypeConfiguration<Order>
                {
                    public void Configure(EntityTypeBuilder<Order> builder) => builder.Property(o => o.Number).HasColumnName("order_number");
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;

                    protected override void OnModelCreating(ModelBuilder modelBuilder)
                    {
                        modelBuilder.ApplyConfiguration(new OrderConfiguration());
                        modelBuilder.ApplyConfiguration(new OrderNumberConfiguration());
                    }
                }
            }
            """;

        var context = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyApplicationContext.g.cs");

        Assert.Contains("new ReadOnlyOrderConfiguration()", context);
        Assert.Contains("new ReadOnlyOrderNumberConfiguration()", context);
    }
}
