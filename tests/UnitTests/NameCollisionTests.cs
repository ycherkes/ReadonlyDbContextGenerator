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
