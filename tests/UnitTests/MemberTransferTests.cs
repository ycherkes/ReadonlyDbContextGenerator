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

        var order = GeneratorHarness.RunAndAssertCompiles(source).GeneratedSource("ReadOnlyOrder.g.cs");

        Assert.Contains("this.Number = number;", order);
        Assert.DoesNotContain("SetNumber", order);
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
    public void MethodsCalledByConfigurationsAreCopied()
    {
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
                public void Unused() { }
            }
            """, onModelCreating: "protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().Property(o => o.Status).HasConversion(s => s.Value, v => Status.FromValue(v));");

        var result = GeneratorHarness.RunAndAssertCompiles(source);

        var status = result.GeneratedSource("ReadOnlyStatus.g.cs");
        Assert.Contains("public static ReadOnlyStatus FromValue(int value)", status);
        Assert.DoesNotContain("Unused", status);
        Assert.Contains("ReadOnlyStatus.FromValue(v)", result.GeneratedSource("ReadOnlyApplicationContext.g.cs"));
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

        Assert.Contains("public class ReadOnlyOrder : ReadOnlyAggregateRoot<Guid>", result.GeneratedSource("ReadOnlyOrder.g.cs"));
        Assert.Contains("ReadOnlyAggregateRoot<TId> : ReadOnlyEntity<TId>", result.GeneratedSource("ReadOnlyAggregateRoot.g.cs"));
        var id = output.GetTypeByMetadataName("Sample.Generated.ReadOnlyOrder")!.BaseType!.BaseType!.GetMembers("Id").OfType<IPropertySymbol>().Single();
        Assert.Equal("System.Guid", id.Type.ToDisplayString());
    }
}
