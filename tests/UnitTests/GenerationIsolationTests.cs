using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using ReadonlyDbContextGenerator;

namespace UnitTests;

/// <summary>
/// A failure while generating one entity, configuration or context must be reported for that item
/// (RDCTX002 at its declaration) without removing the generated code of the other items.
/// </summary>
public class GenerationIsolationTests
{
    private static readonly Location SomeLocation =
        Location.Create("Order.cs", new TextSpan(10, 5), new LinePositionSpan(new LinePosition(1, 0), new LinePosition(1, 5)));

    [Fact]
    public void FailingItemIsReportedAndOtherItemsAreStillAdded()
    {
        var (output, added, diagnostics) = CreateOutput();

        Assert.True(output.TryAdd("entity 'A'", Location.None, () => [("A.g.cs", "class A {}")]));
        Assert.False(output.TryAdd("entity 'Shop.Order'", SomeLocation, () => throw new InvalidOperationException("boom")));
        Assert.True(output.TryAdd("entity 'C'", Location.None, () => [("C.g.cs", "class C {}")]));

        Assert.Equal(["A.g.cs", "C.g.cs"], added);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("RDCTX002", diagnostic.Id);
        Assert.Equal(SomeLocation, diagnostic.Location);
        Assert.Contains("entity 'Shop.Order'", diagnostic.GetMessage());
        Assert.Contains("boom", diagnostic.GetMessage());
    }

    [Fact]
    public void ItemIsAddedAsAWholeOrNotAtAll()
    {
        var (output, added, diagnostics) = CreateOutput();

        Assert.False(output.TryAdd("context 'Ctx'", Location.None, () => Sources()));

        Assert.Empty(added);
        Assert.Single(diagnostics);

        static IEnumerable<(string, string)> Sources()
        {
            yield return ("ReadOnlyCtx.g.cs", "partial class ReadOnlyCtx {}");
            throw new InvalidOperationException("interface failed");
        }
    }

    [Fact]
    public void DuplicateHintNameFailsOnlyTheLaterItem()
    {
        var (output, added, diagnostics) = CreateOutput();

        Assert.True(output.TryAdd("entity 'First'", Location.None, () => [("Item.g.cs", "class Item {}")]));
        Assert.False(output.TryAdd("entity 'Second'", Location.None, () => [("Other.g.cs", "class Other {}"), ("ITEM.g.cs", "class Item {}")]));

        Assert.Equal(["Item.g.cs"], added);
        Assert.Contains("'ITEM.g.cs'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public void CancellationIsNotReportedAsACrash()
    {
        var (output, _, diagnostics) = CreateOutput();

        Assert.Throws<OperationCanceledException>(() => output.TryAdd("entity 'A'", Location.None, () => throw new OperationCanceledException()));
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void CrashInOneEntityKeepsTheOtherContextsGenerated()
    {
        // Two nested entity types with the same name in one namespace still get the same generated name
        // (REVIEW.md, R4), so the second one fails with a duplicate source file name. That real failure is
        // used here to check the isolation end to end; replace the trigger once R4 is fixed.
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public class Sales { public class Item { public int Id { get; set; } } }
                public class Billing { public class Item { public int Id { get; set; } } }
                public class Widget { public int Id { get; set; } }

                public class ItemsContext : DbContext
                {
                    public DbSet<Sales.Item> SalesItems { get; set; } = null!;
                    public DbSet<Billing.Item> BillingItems { get; set; } = null!;
                }

                public class WidgetsContext : DbContext
                {
                    public DbSet<Widget> Widgets { get; set; } = null!;
                }
            }
            """;

        var compilation = GeneratorHarness.CreateCompilation("Isolation", GeneratorHarness.Parse(source));
        var driver = GeneratorHarness.CreateDriver().RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);
        var result = driver.GetRunResult().Results.Single();

        var crash = Assert.Single(diagnostics, d => d.Id == "RDCTX002");
        Assert.Contains("entity 'Sample.Billing.Item'", crash.GetMessage());
        Assert.True(crash.Location.IsInSource);
        Assert.DoesNotContain(diagnostics, d => d.Id == "CS8785");

        var hintNames = result.GeneratedSources.Select(s => s.HintName).ToArray();
        Assert.Contains("ReadOnlyWidgetsContext.g.cs", hintNames);
        Assert.Contains("IReadOnlyWidgetsContext.g.cs", hintNames);
        Assert.Contains("ReadOnlyWidget.g.cs", hintNames);
        Assert.Contains("ReadOnlyItemsContext.g.cs", hintNames);
    }

    private static (IsolatedSourceOutput Output, List<string> Added, List<Diagnostic> Diagnostics) CreateOutput()
    {
        var added = new List<string>();
        var diagnostics = new List<Diagnostic>();
        return (new IsolatedSourceOutput((hintName, _) => added.Add(hintName), diagnostics.Add), added, diagnostics);
    }
}
