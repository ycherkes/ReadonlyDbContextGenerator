using Microsoft.CodeAnalysis;
using ReadonlyDbContextGenerator.Diagnostics;
using ReadonlyDbContextGenerator.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReadonlyDbContextGenerator;

/// <summary>
/// The <see cref="EntityShape"/> of every readonly entity. A context can set its own with
/// <c>[GenerateReadOnly(Setters = ..., Collections = ...)]</c>; what it does not set comes from the project.
/// <para>
/// Contexts share readonly entities, so an entity of several contexts has one shape: it keeps the original setters or
/// collections when one of its contexts does. A property that overrides another, or implements one of a generated
/// interface, must have the same accessors and type, so types linked that way have the same shape too.
/// </para>
/// </summary>
internal sealed class EntityShapes
{
    private readonly EntityShape _default;
    private readonly Dictionary<ITypeSymbol, EntityShape> _shapes = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ITypeSymbol, EntityShape> _contexts = new(SymbolEqualityComparer.Default);

    private EntityShapes(EntityShape projectShape)
    {
        _default = projectShape;
    }

    /// <summary>Whether every readonly entity keeps its collections, so that no use of a collection has to be checked.</summary>
    public bool AllKeepCollections => _default.KeepsCollections && _shapes.Values.All(shape => shape.KeepsCollections);

    public EntityShape Of(ITypeSymbol entityType) =>
        entityType != null && _shapes.TryGetValue(entityType.OriginalDefinition, out var shape) ? shape : _default;

    public EntityShape OfContext(INamedTypeSymbol context) => _contexts.TryGetValue(context, out var shape) ? shape : _default;

    /// <param name="generatedTypes">All types with a readonly counterpart.</param>
    /// <param name="entityTypesOf">The types that the readonly model of one context uses.</param>
    public static EntityShapes Create(EntityShape projectShape, IReadOnlyList<INamedTypeSymbol> contexts, IEnumerable<ITypeSymbol> generatedTypes,
        Func<INamedTypeSymbol, IEnumerable<ITypeSymbol>> entityTypesOf, Action<Diagnostic> reportDiagnostic)
    {
        var result = new EntityShapes(projectShape);
        var settings = contexts.Select(context => (Context: context, Setters: Setting(context, "Setters"), Collections: Setting(context, "Collections"))).ToList();
        if (settings.All(setting => setting.Setters == null && setting.Collections == null))
        {
            return result;
        }

        var types = new HashSet<ITypeSymbol>(generatedTypes.Select(type => type.OriginalDefinition), SymbolEqualityComparer.Default);
        var members = new Dictionary<ITypeSymbol, List<ITypeSymbol>>(SymbolEqualityComparer.Default);
        var used = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var (context, setters, collections) in settings)
        {
            result._contexts[context] = new EntityShape(
                setters == null ? projectShape.Setters : (EntitySetters)setters.Value,
                collections == null ? projectShape.Collections : (EntityCollections)collections.Value);
            members[context] = entityTypesOf(context).Select(type => type.OriginalDefinition).Where(types.Contains).ToList();
            used.UnionWith(members[context]);
        }

        // Types that no context is known to use follow the project.
        var keepSetters = Keeping(shape => shape.KeepsSetters, property => property.SetMethod != null);
        var keepCollections = Keeping(shape => shape.KeepsCollections,
            property => property.Type is INamedTypeSymbol { IsGenericType: true } type && SymbolHelper.IsCollection(type.OriginalDefinition));
        foreach (var type in types)
        {
            result._shapes[type] = new EntityShape(
                keepSetters.Contains(type) ? EntitySetters.Original : EntitySetters.Init,
                keepCollections.Contains(type) ? EntityCollections.Original : EntityCollections.ReadOnly);
        }

        foreach (var (context, setters, collections) in settings)
        {
            Report(context, setters == (int)EntitySetters.Init, keepSetters, "Setters = Init", "setters");
            Report(context, collections == (int)EntityCollections.ReadOnly, keepCollections, "Collections = ReadOnly", "collection types");
        }

        return result;

        HashSet<ITypeSymbol> Keeping(Func<EntityShape, bool> keeps, Func<IPropertySymbol, bool> concerns)
        {
            var keeping = new HashSet<ITypeSymbol>(contexts.Where(context => keeps(result._contexts[context])).SelectMany(context => members[context]),
                SymbolEqualityComparer.Default);
            if (keeps(projectShape))
            {
                keeping.UnionWith(types.Where(type => !used.Contains(type)));
            }

            var links = Links(types, concerns).ToList();
            bool changed;
            do
            {
                changed = false;
                foreach (var (first, second) in links)
                {
                    if (keeping.Contains(first) != keeping.Contains(second))
                    {
                        keeping.Add(first);
                        keeping.Add(second);
                        changed = true;
                    }
                }
            }
            while (changed);

            return keeping;
        }

        void Report(INamedTypeSymbol context, bool asksForDefault, HashSet<ITypeSymbol> keeping, string setting, string kept)
        {
            var shared = asksForDefault ? members[context].Where(keeping.Contains).Select(type => type.Name).Distinct().OrderBy(name => name, StringComparer.Ordinal).ToList() : [];
            if (shared.Count > 0)
            {
                var names = string.Join(", ", shared.Take(5)) + (shared.Count > 5 ? $" and {shared.Count - 5} more" : "");
                reportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.SharedEntityShape, context.Locations.FirstOrDefault(), context.Name, setting, names, kept));
            }
        }
    }

    /// <summary>Pairs of generated types whose properties must match: an override or an interface implementation.</summary>
    private static IEnumerable<(ITypeSymbol First, ITypeSymbol Second)> Links(HashSet<ITypeSymbol> types, Func<IPropertySymbol, bool> concerns)
    {
        foreach (var type in types.OfType<INamedTypeSymbol>())
        {
            foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
            {
                for (var overridden = property.OverriddenProperty; overridden != null; overridden = overridden.OverriddenProperty)
                {
                    var declaringType = overridden.ContainingType.OriginalDefinition;
                    if (types.Contains(declaringType) && concerns(overridden))
                    {
                        yield return (type, declaringType);
                    }
                }
            }

            foreach (var contract in type.AllInterfaces.Where(contract => types.Contains(contract.OriginalDefinition)))
            {
                foreach (var property in contract.GetMembers().OfType<IPropertySymbol>().Where(concerns))
                {
                    // The implementation can be inherited from a base class.
                    var declaringType = type.FindImplementationForInterfaceMember(property)?.ContainingType.OriginalDefinition;
                    if (declaringType != null && types.Contains(declaringType))
                    {
                        yield return (declaringType, contract.OriginalDefinition);
                    }
                }
            }
        }
    }

    /// <summary>The value of an argument of <c>[GenerateReadOnly]</c>; null when the context does not set it.</summary>
    private static int? Setting(INamedTypeSymbol context, string name) =>
        context.GetAttributes()
            .Where(GenerationModeOptions.IsGenerateReadOnly)
            .SelectMany(attribute => attribute.NamedArguments)
            .Where(argument => argument.Key == name)
            .Select(argument => argument.Value.Value as int?)
            .FirstOrDefault(value => value is 0 or 1);
}
