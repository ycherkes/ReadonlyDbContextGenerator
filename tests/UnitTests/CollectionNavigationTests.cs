namespace UnitTests;

/// <summary>
/// Collection navigations are exposed as <c>IReadOnlyCollection&lt;ReadOnlyX&gt;</c> whatever collection
/// type the original entity uses, and the element entity gets a readonly counterpart.
/// </summary>
public class CollectionNavigationTests
{
    [Theory]
    [InlineData("public IReadOnlyCollection<Line> Lines => _lines;")]
    [InlineData("public IReadOnlyCollection<Line> Lines { get; private set; } = new List<Line>();")]
    [InlineData("public ISet<Line> Lines { get; set; } = new HashSet<Line>();")]
    [InlineData("public HashSet<Line> Lines { get; set; } = new HashSet<Line>();")]
    [InlineData("public IReadOnlySet<Line> Lines { get; set; } = new HashSet<Line>();")]
    [InlineData("public Bag<Line> Lines { get; set; } = new Bag<Line>();")]
    [InlineData("public List<Line> Lines { get; set; } = new();")]
    [InlineData("public List<Line>? Lines { get; set; } = new();")]
    [InlineData("public HashSet<Line> Lines { get; set; } = new(capacity: 4);")]
    [InlineData("public Bag<Line> Lines { get; set; } = new() { new Line() };")]
    public void RewritesCollectionNavigationToReadOnlyElements(string navigation)
    {
        var source = $$"""
            using System.Collections.Generic;
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public class Bag<T> : List<T> { }

                public class Order
                {
                    private readonly List<Line> _lines = new();
                    public int Id { get; set; }
                    {{navigation}}
                }

                public class Line
                {
                    public int Id { get; set; }
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        Assert.Matches(@"IReadOnlyCollection<ReadOnlyLine>\??\s+Lines", result.GeneratedSource("ReadOnlyOrder.g.cs"));
        Assert.Contains("public partial class ReadOnlyLine", result.GeneratedSource("ReadOnlyLine.g.cs"));
    }

    [Fact]
    public void SpellsOutTheOriginalCollectionTypeForTargetTypedNew()
    {
        var source = """
            using System.Collections.Generic;
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public class Order
                {
                    public int Id { get; set; }
                    public List<Line> Lines { get; set; } = new() { new Line { Id = 1 } };
                }

                public class Line
                {
                    public int Id { get; set; }
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                }
            }
            """;

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains("IReadOnlyCollection<ReadOnlyLine> Lines { get; init; } = new List<ReadOnlyLine>()", order);
        Assert.Contains("new ReadOnlyLine", order);
    }

    [Theory]
    [InlineData("private readonly ISet<Line> _set = new HashSet<Line>();", "public ISet<Line> Lines => _set;", "ISet<ReadOnlyLine> Lines")]
    [InlineData("private readonly ICollection<Line> _col = new List<Line>();", "public ICollection<Line> Lines => _col;", "ICollection<ReadOnlyLine> Lines")]
    [InlineData("private readonly List<Line> _all = new();", "public IEnumerable<Line> Lines => _all.Where(l => l.Id > 0);", "IEnumerable<ReadOnlyLine> Lines")]
    [InlineData("private readonly ISet<Line> _set = new HashSet<Line>();", "public ISet<Line> Lines { get { if (_set.Count > 0) { return _set; } return _set; } }", "ISet<ReadOnlyLine> Lines")]
    [InlineData("private List<Line> _lines = new();", "public ICollection<Line> Lines { get => _lines; set => _lines = (List<Line>)value; }", "ICollection<ReadOnlyLine> Lines")]
    [InlineData("private readonly List<Line> _lines = new();", "public IEnumerable<Line> Lines => _lines;", "IReadOnlyCollection<ReadOnlyLine> Lines")]
    [InlineData("private readonly List<Line> _lines = new();", "public IList<Line> Lines { get { return _lines; } }", "IReadOnlyCollection<ReadOnlyLine> Lines")]
    public void KeepsTheCollectionTypeWhenItsValuesAreNotReadOnlyCollections(string field, string navigation, string expected)
    {
        var source = $$"""
            using System.Collections.Generic;
            using System.Linq;
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public class Order
                {
                    {{field}}
                    public int Id { get; set; }
                    {{navigation}}
                }

                public class Line
                {
                    public int Id { get; set; }
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        Assert.Contains(expected, result.GeneratedSource("ReadOnlyOrder.g.cs"));
        Assert.Contains("public partial class ReadOnlyLine", result.GeneratedSource("ReadOnlyLine.g.cs"));
    }

    [Fact]
    public void KeptCollectionTypeDoesNotReuseAnAliasOfTheMutableElement()
    {
        var source = """
            using System.Collections.Generic;
            using Microsoft.EntityFrameworkCore;
            using Lines = System.Collections.Generic.ICollection<Sample.Line>;

            namespace Sample
            {
                public class Line
                {
                    public int Id { get; set; }
                }

                public class Order
                {
                    private List<Line> _lines = new();
                    public int Id { get; set; }
                    public Lines Children { get => _lines; set => _lines = (List<Line>)value; }
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                }
            }
            """;

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains("global::System.Collections.Generic.ICollection<ReadOnlyLine> Children", order);
    }

    [Fact]
    public void DoesNotTreatDictionaryAsCollectionOfItsKeys()
    {
        var source = """
            using System.Collections.Generic;
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public class Order
                {
                    public int Id { get; set; }
                    public Dictionary<string, Line> LinesBySku { get; set; } = new();
                    public List<Line> Lines { get; set; } = new List<Line>();
                }

                public class Line
                {
                    public int Id { get; set; }
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                }
            }
            """;

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains("public Dictionary<string, ReadOnlyLine> LinesBySku", order);
        Assert.Contains("IReadOnlyCollection<ReadOnlyLine> Lines", order);
    }
}
