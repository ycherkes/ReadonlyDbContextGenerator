namespace UnitTests;

/// <summary>
/// Contexts usually receive their options through a constructor. Visiting the constructor must not
/// crash the generator (RDCTX002 is an error and fails the consumer's build).
/// </summary>
public class ContextConstructorTests
{
    [Theory]
    [InlineData("DbContextOptions<ApplicationContext> options", "DbContextOptions<ReadOnlyApplicationContext> options")]
    [InlineData("DbContextOptions options", "DbContextOptions options")]
    public void RenamesTheConstructorAndRewritesItsParametersAndBody(string parameter, string expectedParameter)
    {
        var source = $$"""
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public class Widget
                {
                    public int Id { get; set; }
                }

                public class ApplicationContext : DbContext
                {
                    public ApplicationContext({{parameter}}) : base(options)
                    {
                        EntityType = typeof(Widget);
                    }

                    public System.Type EntityType { get; }

                    public DbSet<Widget> Widgets { get; set; } = null!;
                }
            }
            """;

        var context = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyApplicationContext.g.cs");

        Assert.Contains($"public ReadOnlyApplicationContext({expectedParameter}) : base(options)", context);
        Assert.Contains("EntityType = typeof(ReadOnlyWidget);", context);
    }
}
