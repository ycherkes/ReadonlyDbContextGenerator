namespace UnitTests;

/// <summary>
/// Interfaces of the original context. One that names the original entities (<c>IApplicationDbContext</c> with
/// <c>DbSet&lt;Order&gt;</c>) cannot be implemented by the readonly context and is left out; others are kept.
/// </summary>
public class ContextInterfaceTests
{
    private const string Source = """
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;

        namespace Sample
        {
            public class Order { public int Id { get; set; } }
            public interface IApplicationDbContext
            {
                DbSet<Order> Orders { get; }
                Task<int> SaveChangesAsync(CancellationToken cancellationToken);
            }
            public interface IExtendedDbContext : IApplicationDbContext { }
            public interface IHasTenant { string Tenant { get; } }
            public interface IOrderSource { Order? First(); }
        """;

    private static string Generate(string context) =>
        GeneratorHarness.RunAndAssertCompiles(Source + context + "}").GeneratedSource("ReadOnlyAppDbContext.g.cs");

    [Fact]
    public void InterfaceWithDbSetsIsLeftOutAndOthersAreKept()
    {
        var generated = Generate("""
            public class AppDbContext : DbContext, IApplicationDbContext, IHasTenant
            {
                public DbSet<Order> Orders => Set<Order>();
                public string Tenant => "a";
            }
            """);

        Assert.Contains("class ReadOnlyAppDbContext : DbContext, IHasTenant, IReadOnlyAppDbContext", generated);
    }

    [Fact]
    public void InterfaceThatInheritsDbSetsIsLeftOut()
    {
        var generated = Generate("""
            public class AppDbContext : DbContext, IExtendedDbContext
            {
                public DbSet<Order> Orders { get; set; } = null!;
            }
            """);

        Assert.Contains("class ReadOnlyAppDbContext : DbContext, IReadOnlyAppDbContext", generated);
    }

    [Fact]
    public void ExplicitImplementationGoesWithTheInterface()
    {
        var generated = Generate("""
            public class AppDbContext : DbContext, IOrderSource, IHasTenant
            {
                public DbSet<Order> Orders { get; set; } = null!;
                Order? IOrderSource.First() => null;
                string IHasTenant.Tenant => "a";
            }
            """);

        Assert.DoesNotContain("IOrderSource", generated);
        Assert.Contains("string IHasTenant.Tenant", generated);
    }

    [Fact]
    public void InterfaceOnAnotherPartIsLeftOut()
    {
        var result = GeneratorHarness.RunAndAssertCompiles([Source + """
            public partial class AppDbContext : DbContext
            {
                public DbSet<Order> Orders { get; set; } = null!;
            }
            }
            """, """
            namespace Sample
            {
                public partial class AppDbContext : IApplicationDbContext, IHasTenant
                {
                    public string Tenant => "a";
                }
            }
            """]);

        Assert.DoesNotContain(result.GeneratedSources, s => s.SourceText.ToString().Contains(" IApplicationDbContext"));
        Assert.Contains(result.GeneratedSources, s => s.SourceText.ToString().Contains("IHasTenant"));
    }
}
