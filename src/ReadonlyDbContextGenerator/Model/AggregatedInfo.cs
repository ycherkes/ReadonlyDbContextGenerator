using Microsoft.CodeAnalysis;
using System.Collections.Immutable;

namespace ReadonlyDbContextGenerator.Model;

internal class AggregatedInfo(
    ImmutableArray<DbContextInfo> dbContexts,
    ImmutableArray<EntityConfigInfo> configurations,
    ImmutableArray<EntityInfo> entities,
    Compilation compilation,
    ImmutableArray<ModelManifest> manifests = default)
{
    public ImmutableArray<DbContextInfo> DbContexts { get; set; } = dbContexts;
    public ImmutableArray<EntityInfo> Entities { get; } = entities;
    public ImmutableArray<EntityConfigInfo> Configurations { get; set; } = configurations;
    public Compilation Compilation { get; } = compilation;

    /// <summary>EF model manifests (<c>*.readonlymodel.json</c> additional files), not validated yet.</summary>
    public ImmutableArray<ModelManifest> Manifests { get; } = manifests.IsDefault ? ImmutableArray<ModelManifest>.Empty : manifests;

    /// <summary>
    /// Whether contexts of the compilation are left out (see <see cref="GenerationMode"/>). Configurations are then
    /// generated only for entities of the generated contexts.
    /// </summary>
    public bool ExcludesContexts { get; set; }
}