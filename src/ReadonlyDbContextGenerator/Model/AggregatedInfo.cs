using Microsoft.CodeAnalysis;
using System.Collections.Immutable;

namespace ReadonlyDbContextGenerator.Model;

internal sealed class AggregatedInfo(
    ImmutableArray<DbContextInfo> dbContexts,
    ImmutableArray<EntityConfigInfo> configurations,
    ImmutableArray<EntityInfo> entities,
    Compilation compilation,
    ImmutableArray<ModelManifest> manifests = default,
    bool excludesContexts = false)
{
    public ImmutableArray<DbContextInfo> DbContexts { get; } = dbContexts;
    public ImmutableArray<EntityInfo> Entities { get; } = entities;
    public ImmutableArray<EntityConfigInfo> Configurations { get; } = configurations;
    public Compilation Compilation { get; } = compilation;

    /// <summary>EF model manifests (<c>*.readonlymodel.json</c> additional files), not validated yet.</summary>
    public ImmutableArray<ModelManifest> Manifests { get; } = manifests.IsDefault ? ImmutableArray<ModelManifest>.Empty : manifests;

    /// <summary>
    /// Whether contexts of the compilation are left out (see <see cref="GenerationMode"/>). Configurations are then
    /// generated only for entities of the generated contexts.
    /// </summary>
    public bool ExcludesContexts { get; } = excludesContexts;

    public AggregatedInfo WithConfigurations(ImmutableArray<EntityConfigInfo> configurations) =>
        new(DbContexts, configurations, Entities, Compilation, Manifests, ExcludesContexts);

    public AggregatedInfo WithEntities(ImmutableArray<EntityInfo> entities) =>
        new(DbContexts, Configurations, entities, Compilation, Manifests, ExcludesContexts);
}
