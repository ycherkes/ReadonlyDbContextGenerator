namespace UnitTests;

/// <summary>A member that is not copied must not leave half of a directive pair behind.</summary>
public class PairedDirectiveTests
{
    [Fact]
    public void DirectivesAroundMembersThatAreNotCopiedDoNotBreakTheOutput()
    {
        var result = GeneratorHarness.RunAndAssertCompiles("""
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public class Order
                {
                    public int Id { get; set; }
                    #region Behavior
                    public void Rename() => Id++;
                    #endregion
                #if !NEVER
                    public void Close() => Id--;
                    public string Active { get; set; } = "";
                #else
                    public string Inactive { get; set; } = "";
                #endif
                }

                public class AppDbContext : DbContext
                {
                    #region Sets
                    public DbSet<Order> Orders { get; set; } = null!;
                    #endregion

                    #region SaveChanges overrides
                    public override int SaveChanges() => base.SaveChanges();
                    #endregion
                }
            }
            """);

        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.Contains("Active", order);
        Assert.DoesNotContain("Inactive", order);
        Assert.DoesNotContain(result.GeneratedSources, s => s.SourceText.ToString().Contains("#endregion") || s.SourceText.ToString().Contains("#endif"));
    }
}
