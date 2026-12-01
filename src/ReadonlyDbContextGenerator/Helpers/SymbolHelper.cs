using Microsoft.CodeAnalysis;
using ReadonlyDbContextGenerator.Extensions;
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
}
