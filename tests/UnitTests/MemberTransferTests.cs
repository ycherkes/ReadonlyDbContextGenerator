using System.Reflection;
using Microsoft.CodeAnalysis;

namespace UnitTests;

/// <summary>
/// Readonly entities carry data, not behaviour: methods are copied only when copied code needs them,
/// and constructors keep their assignments but lose calls to methods that are not copied.
/// </summary>
public class MemberTransferTests
{
    private static string Entity(string members, string extraTypes = "", string onModelCreating = "") => $$"""
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using Microsoft.EntityFrameworkCore;

        namespace Sample
        {
            {{extraTypes}}

            public class Order
            {
                {{members}}
            }

            public class ApplicationContext : DbContext
            {
                public DbSet<Order> Orders { get; set; } = null!;
                {{onModelCreating}}
            }
        }
        """;

    [Fact]
    public void ConstructorLosesCallsToRemovedMethodsButKeepsBindableAssignments()
    {
        var source = Entity("""
            private Order() { }
            public Order(string number) { SetNumber(number); }
            public int Id { get; private set; }
            public string Number { get; private set; } = "";
            private void SetNumber(string number)
            {
                if (string.IsNullOrWhiteSpace(number)) throw new ArgumentException("required", nameof(number));
                Number = number;
            }
            """);

        var order = GeneratorHarness.RunAndAssertCompiles([source], out var output).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains("this.Number = number;", order);
        Assert.DoesNotContain("SetNumber", order);
        Assert.Equal("A-1", Property(Construct(output, "Sample.Generated.ReadOnlyOrder", "A-1"), "Number"));
    }

    [Fact]
    public void StatementsUsingLocalsOfRemovedStatementsAreRemovedToo()
    {
        var source = Entity("""
            public Order(string number)
            {
                var normalized = Normalize(number);
                Number = normalized;
                Created = true;
            }
            public int Id { get; private set; }
            public string Number { get; private set; } = "";
            public bool Created { get; private set; }
            private static string Normalize(string value) => value.Trim();
            """);

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.DoesNotContain("normalized", order);
        Assert.Contains("Created = true;", order);
        Assert.Contains("this.Number = number;", order);
    }

    [Fact]
    public void DelegatingConstructorDoesNotRepeatAssignments()
    {
        var source = Entity("""
            public Order(string number) : this(number, 1) { }
            public Order(string number, int revision) { Number = number; Revision = revision; }
            public int Id { get; private set; }
            public string Number { get; private set; } = "";
            public int Revision { get; private set; }
            """);

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains("public ReadOnlyOrder(string number) : this(number, 1)", order);
        Assert.DoesNotContain("this.Number = number;", order);
    }

    [Fact]
    public void BehaviourIsNotCopiedButMethodsThatCopiedMembersNeedAre()
    {
        var source = Entity("""
            public int Id { get; private set; }
            public decimal Net { get; private set; }
            public string Status { get; private set; } = "Draft";
            public decimal Gross => ApplyTax(Net);
            private static decimal ApplyTax(decimal value) => Round(value * 1.2m);
            private static decimal Round(decimal value) => Math.Round(value, 2);
            public void Submit() { Status = "Submitted"; }
            """);

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains("ApplyTax", order);
        Assert.Contains("Round(", order);
        Assert.DoesNotContain("Submit", order);
    }

    [Fact]
    public void GetterDependingOnAMethodThatAssignsPropertiesThrowsAndIsReported()
    {
        var source = Entity("""
            public int Id { get; private set; }
            public decimal Cached { get; private set; }
            public decimal Total => Recalculate();
            private decimal Recalculate() { Cached = 42; return Cached; }
            """, onModelCreating: "protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().Ignore(o => o.Total);");

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        var warning = Assert.Single(result.Diagnostics, d => d.Id == "RDCTX003");
        Assert.Contains("Sample.Order.Total", warning.GetMessage());
        Assert.Contains("Sample.Order.Recalculate()", warning.GetMessage());
        Assert.True(warning.Location.IsInSource);
        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.Contains("Total => throw new global::System.NotSupportedException", order);
        Assert.DoesNotContain("Recalculate", order);
    }

    [Fact]
    public void OverridesAndInterfaceImplementationsOfCopiedMethodsAreCopied()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public interface IPriced { decimal Price(); }

                public abstract class Shape : IPriced
                {
                    public int Id { get; set; }
                    public abstract double Area();
                    public double Size => Area();
                    public abstract decimal Price();
                    public decimal Display => ((IPriced)this).Price();
                }

                public class Square : Shape
                {
                    public double Side { get; set; }
                    public override double Area() => Side * Side;
                    public override decimal Price() => (decimal)Area();
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Shape> Shapes { get; set; } = null!;
                    public DbSet<Square> Squares { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        var square = result.GeneratedSource("ReadOnlySquare.g.cs");
        Assert.Contains("public override double Area()", square);
        Assert.Contains("public override decimal Price()", square);
        Assert.Contains("decimal Price();", result.GeneratedSource("ReadOnlyIPriced.g.cs"));
    }

    [Fact]
    public void ConvertedTypesKeepTheirOriginalType()
    {
        // A type stored through a value conversion is a scalar: no readonly twin, so its converter and its
        // static factory keep matching the property type.
        var source = Entity("""
            private Order() { }
            public Order(Status status) { Status = status; }
            public int Id { get; private set; }
            public Status Status { get; private set; } = null!;
            """, extraTypes: """
            public sealed class Status
            {
                public static readonly Status Draft = new(1);
                private Status(int value) { Value = value; }
                public int Value { get; }
                public static Status FromValue(int value) => Draft;
            }
            """, onModelCreating: "protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().Property(o => o.Status).HasConversion(s => s.Value, v => Status.FromValue(v));");

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        Assert.DoesNotContain(result.GeneratedSources, s => s.HintName == "ReadOnlyStatus.g.cs");
        Assert.Contains("public Status Status { get; private init; }", result.GeneratedSource("ReadOnlyOrder.g.cs"));
        Assert.Contains("v => Status.FromValue(v)", result.GeneratedSource("ReadOnlyApplicationContext.g.cs"));
    }

    [Fact]
    public void MethodsCalledByConfigurationsAreCopied()
    {
        var source = Entity("""
            public int Id { get; private set; }
            public string Number { get; private set; } = "";
            public static string Hidden() => "hidden";
            public void Unused() { }
            """, onModelCreating: "protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().HasQueryFilter(o => o.Number != Order.Hidden());");

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.Contains("public static string Hidden()", order);
        Assert.DoesNotContain("Unused", order);
        Assert.Contains("ReadOnlyOrder.Hidden()", result.GeneratedSource("ReadOnlyApplicationContext.g.cs"));
    }

    [Fact]
    public void LocalsWrittenByRemovedStatementsAreRemovedToo()
    {
        var source = Entity("""
            public Order(string number) { string normalized; Normalize(number, out normalized); Number = normalized; }
            public int Id { get; private set; }
            public string Number { get; private set; } = "";
            private static void Normalize(string value, out string result) { result = value.Trim(); }
            """);

        var order = GeneratorHarness.RunAndAssertCompiles([source], out var output).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.DoesNotContain("Number = normalized", order);
        Assert.Equal("A-1", Property(Construct(output, "Sample.Generated.ReadOnlyOrder", "A-1"), "Number"));
    }

    [Fact]
    public void LocalFunctionsUsedBeforeTheirDeclarationAreRemovedWithTheirCalls()
    {
        var source = Entity("""
            public Order(string number) { Initialize(); void Initialize() { Touch(); } Number = number; }
            public int Id { get; private set; }
            public string Number { get; private set; } = "";
            private void Touch() { }
            """);

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.DoesNotContain("Initialize", order);
    }

    [Fact]
    public void ValuesAssignedByBaseConstructorsAndDeconstructionAreNotOverwritten()
    {
        var source = Entity("""
            public Order(string name, int id) : base(name) { (Code, Id) = (name.Trim(), id); Touch(); }
            public int Id { get; private set; }
            public string Code { get; private set; } = "";
            private void Touch() { }
            """, extraTypes: """
            public abstract class Named
            {
                protected Named(string name) { Name = name.ToUpperInvariant(); }
                public string Name { get; protected set; } = "";
            }
            """).Replace("public class Order", "public class Order : Named");

        var order = GeneratorHarness.RunAndAssertCompiles([source], out var output).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.DoesNotContain("this.Name = name", order);
        Assert.DoesNotContain("this.Code = ", order);
        var instance = Construct(output, "Sample.Generated.ReadOnlyOrder", " abc ", 7);
        Assert.Equal(" ABC ", Property(instance, "Name"));
        Assert.Equal("abc", Property(instance, "Code"));
        Assert.Equal(7, Property(instance, "Id"));
    }

    [Fact]
    public void PrefixedPropertyNamesThatEfCoreBindsAreAssigned()
    {
        var source = Entity("""
            public Order(string number) { SetNumber(number); }
            public int Id { get; private set; }
            public string _number { get; private set; } = "";
            private void SetNumber(string value) { _number = value; }
            """);

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains("this._number = number;", order);
    }

    [Fact]
    public void BlockingFollowsOverridesAndInterfaceImplementations()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public interface ICounter { int Count(); }

                public abstract class Shape
                {
                    public int Id { get; set; }
                    public int Hits { get; set; }
                    public abstract int Compute();
                    public int Size => Compute();
                }

                public class Square : Shape, ICounter
                {
                    public int Value { get; set; }
                    public override int Compute() { Hits = 1; return 2; }
                    int ICounter.Count() { Value++; return Value; }
                    public int Shown => ((ICounter)this).Count();
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Square> Squares { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        Assert.Contains(result.Diagnostics, d => d.Id == "RDCTX003" && d.GetMessage().Contains("Sample.Shape.Size"));
        Assert.Contains(result.Diagnostics, d => d.Id == "RDCTX003" && d.GetMessage().Contains("Sample.Square.Shown"));
        Assert.DoesNotContain("Compute", result.GeneratedSource("ReadOnlySquare.g.cs"));
        Assert.DoesNotContain("Compute", result.GeneratedSource("ReadOnlyShape.g.cs"));
    }

    [Fact]
    public void NestedDeconstructionIntoAPropertyIsDetected()
    {
        var source = Entity("""
            public int Id { get; private set; }
            public int Value { get; private set; }
            public int Shown => Helper();
            private int Helper() { int x, y; ((Value, x), y) = ((1, 2), 3); return x + y; }
            """, onModelCreating: "protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().Ignore(o => o.Shown);");

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        Assert.Contains(result.Diagnostics, d => d.Id == "RDCTX003");
        Assert.DoesNotContain("Helper", result.GeneratedSource("ReadOnlyOrder.g.cs"));
    }

    [Fact]
    public void RemovedOperatorsAndConversionsAreDetectedAndPairedOperatorsGoTogether()
    {
        var source = Entity("""
            public int Id { get; private set; }
            public int Hits { get; private set; }
            public static implicit operator int(Order order) { order.Hits = 1; return order.Id; }
            public int Value => this;
            public static bool operator ==(Order? a, Order? b) { if (a is not null) a.Hits = 1; return ReferenceEquals(a, b); }
            public static bool operator !=(Order? a, Order? b) => !ReferenceEquals(a, b);
            public override bool Equals(object? obj) => ReferenceEquals(this, obj);
            public override int GetHashCode() => Id;
            """, onModelCreating: "protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().Ignore(o => o.Value);");

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains("Value => throw new global::System.NotSupportedException", order);
        Assert.DoesNotContain("operator ==", order);
        Assert.DoesNotContain("operator !=", order);
        Assert.DoesNotContain("implicit operator", order);
    }

    [Fact]
    public void BothPartsOfAPartialMethodAreCopied()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public partial class Order
                {
                    public int Id { get; set; }
                    public int Total { get { var value = 1; Adjust(ref value); return value; } }
                    partial void Adjust(ref int value);
                }

                public partial class Order
                {
                    partial void Adjust(ref int value) { value = 42; }
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles([source], out var output);

        Assert.Contains("value = 42", result.GeneratedSource("ReadOnlyOrder_1.g.cs"));
        Assert.Equal(42, Property(Construct(output, "Sample.Generated.ReadOnlyOrder"), "Total"));
    }

    [Fact]
    public void StaticMembersOfCopiedTypesPointAtTheReadonlyTypeKeepingTypeArguments()
    {
        var source = """
            using System;
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public sealed class Status
                {
                    public static readonly Status Draft = new(1);
                    private Status(int value) { Value = value; }
                    public int Value { get; }
                    public static Status FromValue(int value) => Status.Draft;
                }

                public abstract class Entity<TId>
                {
                    public TId Id { get; set; } = default!;
                    public static string Describe() => typeof(TId).Name;
                }

                public class Order : Entity<Guid>
                {
                    public Status Status { get; set; } = Status.FromValue(1);
                    public string Label { get; set; } = Entity<Guid>.Describe();
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        Assert.Contains("=> ReadOnlyStatus.Draft", result.GeneratedSource("ReadOnlyStatus.g.cs"));
        Assert.Contains("ReadOnlyEntity<Guid>.Describe()", result.GeneratedSource("ReadOnlyOrder.g.cs"));
    }

    [Fact]
    public void ConstructorWritesThatInitAccessorsForbidAreRemoved()
    {
        // Writes to another instance, or from a lambda, are not allowed on init accessors; they are removed and
        // do not count as assigning this instance's property.
        var source = Entity("""
            public Order() { }
            public Order(Order other) { other.Number = "changed"; }
            public Order(string number)
            {
                SetNumber(number);
                Action touch = () => { var created = new Order(); created.Number = "lambda"; };
                var copy = new Order { Number = "initializer" };
            }
            public int Id { get; private set; }
            public string Number { get; private set; } = "";
            private void SetNumber(string value) { Number = value; }
            """);

        var order = GeneratorHarness.RunAndAssertCompiles([source], out var output).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.DoesNotContain("other.Number", order);
        Assert.DoesNotContain("created.Number", order);
        Assert.Contains("Number = \"initializer\"", order);
        Assert.Equal("A-1", Property(Construct(output, "Sample.Generated.ReadOnlyOrder", "A-1"), "Number"));
    }

    [Fact]
    public void ParametersBindToTheNameEfCoreTriesFirst()
    {
        var source = Entity("""
            private Order() { }
            public Order(string name) { SetName(name); }
            public int Id { get; private set; }
            public string Name { get; private set; } = "";
            public string name { get; private set; } = "";
            private void SetName(string value) { name = value; }
            """);

        GeneratorHarness.RunAndAssertCompiles([source], out var output);

        var instance = Construct(output, "Sample.Generated.ReadOnlyOrder", "A");
        Assert.Equal("A", Property(instance, "name"));
        Assert.Equal("", Property(instance, "Name"));
    }

    [Fact]
    public void EveryConstructionOfAGenericInterfaceKeepsItsImplementation()
    {
        var source = Entity("""
            public int Id { get; private set; }
            int IValue<int>.Read() => Id;
            string IValue<string>.Read() => "x";
            public int Shown => ((IValue<int>)this).Read();
            """, extraTypes: "public interface IValue<T> { T Read(); }").Replace("public class Order", "public class Order : IValue<int>, IValue<string>");

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains("int ReadOnlyIValue<int>.Read()", order);
        Assert.Contains("string ReadOnlyIValue<string>.Read()", order);
    }

    [Fact]
    public void MethodsTheCompilerCallsByPatternAreCopied()
    {
        var source = Entity("""
            public int Id { get; private set; }
            public int Quantity { get; private set; }
            public void Deconstruct(out int id, out int quantity) { id = Id; quantity = Quantity; }
            public LineEnumerator GetEnumerator() => new LineEnumerator();
            public int Sum => Add(this);
            private static int Add(Order order)
            {
                var (id, quantity) = order;
                var total = id + quantity;
                foreach (var line in order) total += line;
                return total;
            }
            """, extraTypes: "public struct LineEnumerator { public int Current => 1; public bool MoveNext() => false; }");

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains("public void Deconstruct(out int id, out int quantity)", order);
        Assert.Contains("public LineEnumerator GetEnumerator()", order);
    }

    [Fact]
    public void StaticConstructorsKeepWhatTheyNeedToInitializeStaticData()
    {
        var source = Entity("""
            public int Id { get; private set; }
            public Status Status { get; private set; } = Status.Draft;
            """, extraTypes: """
            public sealed class Status
            {
                public static readonly Status Draft;
                static Status() { Draft = Create(); }
                private Status() { }
                public int Value { get; private set; }
                private static Status Create() => new Status { Value = 1 };
            }
            """);

        GeneratorHarness.RunAndAssertCompiles([source], out var output);

        using var stream = new MemoryStream();
        Assert.True(output.Emit(stream).Success);
        var status = Assembly.Load(stream.ToArray()).GetType("Sample.Generated.ReadOnlyStatus", throwOnError: true)!;
        Assert.NotNull(status.GetField("Draft")!.GetValue(null));
    }

    [Fact]
    public void BlockingTravelsALongCallChain()
    {
        const int length = 200;
        var methods = string.Join(Environment.NewLine, Enumerable.Range(1, length - 1)
            .Select(i => $"private int M{i}() => M{i + 1}();"));
        var source = Entity($$"""
            public int Id { get; private set; }
            public int Hits { get; private set; }
            public int Value => M1();
            {{methods}}
            private int M{{length}}() { Hits++; return Hits; }
            """, onModelCreating: "protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().Ignore(o => o.Value);");

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        Assert.Contains(result.Diagnostics, d => d.Id == "RDCTX003" && d.GetMessage().Contains($"Sample.Order.M{length}()"));
        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.Contains("Value => throw new global::System.NotSupportedException", order);
        Assert.DoesNotContain("M1()", order);
    }

    [Theory]
    [InlineData("""
        public List<Line> Lines { get; private set; } = new();
        public override string ToString() => Format(Lines);
        private static string Format(ICollection<Line> lines) => lines.Count.ToString();
        """, "global::System.Collections.Generic.List<ReadOnlyLine> Lines")]
    [InlineData("""
        private Order() { }
        public Order(ICollection<Line> lines) { Lines = lines; }
        public ICollection<Line> Lines { get; private set; } = new List<Line>();
        """, "global::System.Collections.Generic.ICollection<ReadOnlyLine> Lines")]
    [InlineData("""
        public List<Line> Lines { get; private set; } = new();
        public int Count => Lines.Count;
        public override string ToString() => string.Join(",", Lines.Select(l => l.Id));
        public void AddLine(Line line) => Lines.Add(line);
        """, "IReadOnlyCollection<ReadOnlyLine> Lines")]
    public void CollectionsKeepTheirTypeOnlyWhenCopiedCodeNeedsIt(string members, string expected)
    {
        var source = Entity("public int Id { get; private set; }" + Environment.NewLine + members,
            extraTypes: "public class Line { public int Id { get; set; } }");

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains(expected, order);
    }

    [Fact]
    public void ExternalInterfacesAreKeptWhenTheReadonlyTypeImplementsThem()
    {
        var source = Entity("""
            public int Id { get; private set; }
            bool IEquatable<Order>.Equals(Order? other) => other is not null && other.Id == Id;
            public override bool Equals(object? obj) => obj is Order other && ((IEquatable<Order>)this).Equals(other);
            public override int GetHashCode() => Id;
            """).Replace("public class Order", "public sealed class Order : IEquatable<Order>");

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains("public sealed partial class ReadOnlyOrder : IEquatable<ReadOnlyOrder>", order);
        Assert.Contains("bool IEquatable<ReadOnlyOrder>.Equals(ReadOnlyOrder? other)", order);
    }

    [Fact]
    public void ExternalInterfaceIsDroppedWithEverythingThatCallsItWhenItsImplementationIsBlocked()
    {
        var source = Entity("""
            public int Id { get; private set; }
            public int Comparisons { get; private set; }
            bool IEquatable<Order>.Equals(Order? other) { Comparisons++; return other is not null && other.Id == Id; }
            public override bool Equals(object? obj) => obj is Order other && ((IEquatable<Order>)this).Equals(other);
            public override int GetHashCode() => Id;
            """).Replace("public class Order", "public sealed class Order : IEquatable<Order>");

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.Matches(@"public sealed partial class ReadOnlyOrder\s*\{", order);
        Assert.DoesNotContain("IEquatable", order);
        Assert.DoesNotContain("bool Equals(object", order);
        Assert.Contains(result.Diagnostics, d => d.Id == "RDCTX003");
    }

    [Fact]
    public void GenericBaseClassKeepsItsTypeArguments()
    {
        var source = """
            using System;
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public abstract class Entity<TId> where TId : notnull
                {
                    public TId Id { get; protected set; } = default!;
                }

                public abstract class AggregateRoot<TId> : Entity<TId> where TId : notnull { }

                public class Order : AggregateRoot<Guid>
                {
                    public string Number { get; set; } = "";
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles([source], out var output);

        Assert.Contains("public partial class ReadOnlyOrder : ReadOnlyAggregateRoot<Guid>", result.GeneratedSource("ReadOnlyOrder.g.cs"));
        Assert.Contains("ReadOnlyAggregateRoot<TId> : ReadOnlyEntity<TId>", result.GeneratedSource("ReadOnlyAggregateRoot.g.cs"));
        var id = output.GetTypeByMetadataName("Sample.Generated.ReadOnlyOrder")!.BaseType!.BaseType!.GetMembers("Id").OfType<IPropertySymbol>().Single();
        Assert.Equal("System.Guid", id.Type.ToDisplayString());
    }

    /// <summary>Creates an instance of a generated type, through a non-public constructor if needed.</summary>
    private static object Construct(Compilation output, string typeName, params object[] arguments)
    {
        using var stream = new MemoryStream();
        var emit = output.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        var type = Assembly.Load(stream.ToArray()).GetType(typeName, throwOnError: true)!;
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, arguments, null)!;
    }

    private static object? Property(object instance, string name) =>
        instance.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(instance);
}
