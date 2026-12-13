using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using ReadonlyDbContextGenerator.Extensions;
using System;
using System.Linq;

namespace ReadonlyDbContextGenerator.Helpers;

internal static class SymbolHelper
{
    public static bool IsNavigationProperty(IPropertySymbol prop)
    {
        return IsNavigationType(prop.Type);
    }

    public static bool IsNavigationType(ISymbol type)
    {
        return type is INamedTypeSymbol { IsValueType: false, SpecialType: SpecialType.None };
    }

    /// <summary>
    /// Whether a generic type definition is a collection of its single type parameter, e.g. <c>List&lt;T&gt;</c>,
    /// <c>IReadOnlyCollection&lt;T&gt;</c>, <c>HashSet&lt;T&gt;</c> or a custom <c>class Bag&lt;T&gt; : IEnumerable&lt;T&gt;</c>.
    /// Types with several type parameters (<c>Dictionary&lt;K, V&gt;</c>) are not collections of their first argument.
    /// </summary>
    public static bool IsCollection(ITypeSymbol typeSymbol)
    {
        return typeSymbol.IsImmutableArray(out _)
               || typeSymbol.IsList(out _)
               || typeSymbol.IsArray(out _)
               || typeSymbol.IsCollection(out _)
               || typeSymbol.IsEnumerable(out _)
               || typeSymbol is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } namedType
                   && namedType.OriginalDefinition.AllInterfaces.Any(interfaceType =>
                       // SpecialType is only set on the definition: a constructed IEnumerable<T> reports None.
                       interfaceType.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
                       && SymbolEqualityComparer.Default.Equals(interfaceType.TypeArguments[0], namedType.OriginalDefinition.TypeParameters[0]));
    }

    private const string EfCoreNamespace = "Microsoft.EntityFrameworkCore";

    /// <summary>The name <see cref="Compilation.GetTypeByMetadataName"/> takes: namespace, nesting with '+', generic arity.</summary>
    public static string GetFullMetadataName(ITypeSymbol type)
    {
        var name = type.MetadataName;
        for (var containing = type.ContainingType; containing != null; containing = containing.ContainingType)
        {
            name = containing.MetadataName + "+" + name;
        }

        var containingNamespace = type.ContainingNamespace;
        return containingNamespace == null || containingNamespace.IsGlobalNamespace ? name : containingNamespace.ToDisplayString() + "." + name;
    }

    /// <summary>Whether a symbol is declared in Microsoft.EntityFrameworkCore or one of its namespaces.</summary>
    public static bool IsEfCoreSymbol(ISymbol symbol) =>
        symbol?.ContainingNamespace?.ToDisplayString().StartsWith(EfCoreNamespace, StringComparison.Ordinal) == true;

    /// <summary>Whether an attribute is <c>Microsoft.EntityFrameworkCore.{name}</c>.</summary>
    public static bool IsEfCoreAttribute(AttributeData attribute, string name) =>
        attribute.AttributeClass is { } attributeClass && attributeClass.Name == name
        && attributeClass.ContainingNamespace?.ToDisplayString() == EfCoreNamespace;

    /// <summary>The model type of a value converter (<c>TModel</c> of a base <c>ValueConverter&lt;TModel, TProvider&gt;</c>), or null.</summary>
    public static ITypeSymbol ValueConverterModelType(ITypeSymbol converter, INamedTypeSymbol valueConverter)
    {
        for (var current = converter as INamedTypeSymbol; current != null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, valueConverter))
            {
                return current.TypeArguments[0];
            }
        }

        return null;
    }

    /// <summary>
    /// The property a chain of builder calls configures (<c>Property(o =&gt; o.Number).HasConversion(...)</c>): the
    /// first receiver that names one.
    /// </summary>
    public static IPropertySymbol ConfiguredPropertyOfReceivers(IInvocationOperation invocation)
    {
        for (var receiver = invocation.Instance as IInvocationOperation; receiver != null; receiver = receiver.Instance as IInvocationOperation)
        {
            if (ConfiguredProperty(receiver) is { } property)
            {
                return property;
            }
        }

        return null;
    }

    /// <summary>The property a builder call configures: by lambda (<c>o =&gt; o.Lines</c>) or by name (<c>"Lines"</c>).</summary>
    public static IPropertySymbol ConfiguredProperty(IInvocationOperation invocation)
    {
        foreach (var argument in invocation.Arguments)
        {
            var value = argument.Value;
            while (value is IConversionOperation or IDelegateCreationOperation)
            {
                value = value is IConversionOperation conversion ? conversion.Operand : ((IDelegateCreationOperation)value).Target;
            }

            if (value is IAnonymousFunctionOperation lambda
                && lambda.Body.Operations.LastOrDefault() is IReturnOperation { ReturnedValue: { } returned })
            {
                while (returned is IConversionOperation conversion)
                {
                    returned = conversion.Operand;
                }

                return returned is IPropertyReferenceOperation { Instance: IParameterReferenceOperation } reference ? reference.Property : null;
            }

            // Property("Number") on EntityTypeBuilder<TEntity> or OwnedNavigationBuilder<TOwner, TDependent>.
            if (value.ConstantValue is { HasValue: true, Value: string name }
                && invocation.Instance?.Type is INamedTypeSymbol { IsGenericType: true } builder
                && builder.TypeArguments.Last() is INamedTypeSymbol entityType)
            {
                for (var type = entityType; type != null; type = type.BaseType)
                {
                    if (type.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault() is { } property)
                    {
                        return property;
                    }
                }

                return null;
            }
        }

        return null;
    }
}
