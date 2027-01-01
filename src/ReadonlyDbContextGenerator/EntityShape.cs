using Microsoft.CodeAnalysis.Diagnostics;
using System;
using System.Collections.Immutable;

namespace ReadonlyDbContextGenerator;

/// <summary>The setters of readonly entities, set with the MSBuild property <c>ReadonlyDbContextGenerator_Setters</c>.</summary>
internal enum EntitySetters
{
    /// <summary>Setters become <c>init</c> (default).</summary>
    Init,

    /// <summary>Accessors are kept as they are declared.</summary>
    Original
}

/// <summary>The collection navigations of readonly entities, set with the MSBuild property <c>ReadonlyDbContextGenerator_Collections</c>.</summary>
internal enum EntityCollections
{
    /// <summary><c>IReadOnlyCollection&lt;ReadOnlyX&gt;</c> (default).</summary>
    ReadOnly,

    /// <summary>The declared collection type with readonly elements: <c>List&lt;ReadOnlyX&gt;</c>.</summary>
    Original
}

/// <summary>
/// How readonly entities can be changed in memory: of the project, a context or an entity (see <see cref="EntityShapes"/>). Nothing is saved in any case: <c>SaveChanges</c> of a readonly context throws.
/// </summary>
internal readonly struct EntityShape(EntitySetters setters, EntityCollections collections) : IEquatable<EntityShape>
{
    public const string SettersPropertyName = "ReadonlyDbContextGenerator_Setters";

    public const string CollectionsPropertyName = "ReadonlyDbContextGenerator_Collections";

    public EntitySetters Setters { get; } = setters;

    public EntityCollections Collections { get; } = collections;

    public bool KeepsSetters { get; } = setters == EntitySetters.Original;

    public bool KeepsCollections { get; } = collections == EntityCollections.Original;

    public static EntityShape Read(AnalyzerConfigOptionsProvider options) =>
        new(Read<EntitySetters>(options, SettersPropertyName, out _), Read<EntityCollections>(options, CollectionsPropertyName, out _));

    /// <summary>The properties whose value is not known: the default is used and RDCTX012 reported.</summary>
    public static ImmutableArray<(string PropertyName, string Value, string KnownValues, string Default)> ReadUnknown(AnalyzerConfigOptionsProvider options)
    {
        Read<EntitySetters>(options, SettersPropertyName, out var setters);
        Read<EntityCollections>(options, CollectionsPropertyName, out var collections);
        var unknown = ImmutableArray.CreateBuilder<(string PropertyName, string Value, string KnownValues, string Default)>();
        if (setters != null)
        {
            unknown.Add(setters.Value);
        }

        if (collections != null)
        {
            unknown.Add(collections.Value);
        }

        return unknown.ToImmutable();
    }

    /// <summary>The value of the property; the first value of the enum when it is not set or not known.</summary>
    private static T Read<T>(AnalyzerConfigOptionsProvider options, string propertyName, out (string PropertyName, string Value, string KnownValues, string Default)? unknown) where T : struct, Enum
    {
        unknown = null;
        if (!options.GlobalOptions.TryGetValue("build_property." + propertyName, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return default;
        }

        foreach (T known in Enum.GetValues(typeof(T)))
        {
            if (string.Equals(known.ToString(), value.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }
        }

        unknown = (propertyName, value, string.Join(" or ", Enum.GetNames(typeof(T))), default(T).ToString());
        return default;
    }

    public bool Equals(EntityShape other) => KeepsSetters == other.KeepsSetters && KeepsCollections == other.KeepsCollections;

    public override bool Equals(object obj) => obj is EntityShape other && Equals(other);

    public override int GetHashCode() => (KeepsSetters ? 1 : 0) + (KeepsCollections ? 2 : 0);
}
