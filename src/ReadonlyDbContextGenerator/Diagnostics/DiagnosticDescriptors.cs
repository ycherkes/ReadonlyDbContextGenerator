using Microsoft.CodeAnalysis;

namespace ReadonlyDbContextGenerator.Diagnostics;

// Borrowed from: https://github.com/themidnightgospel/Imposter

internal static class DiagnosticDescriptors
{
    private const string CrashIssueUrl =
        "https://github.com/ycherkes/ReadonlyDbContextGenerator/issues/new?labels=bug&title=Generator%20crash:%20RDCTX002";

    public static readonly DiagnosticDescriptor GeneratorCrash = new(
        "RDCTX002",
        "Generator crash",
        "Unhandled exception while generating {0}; it was skipped, other readonly types are still generated: '{1}'",
        "SourceGeneration",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "An unexpected exception bubbled out of the source generator.",
        helpLinkUri: CrashIssueUrl
    );

    public static readonly DiagnosticDescriptor MemberNotTransferred = new(
        id: "RDCTX003",
        title: "Member depends on a method that assigns properties",
        messageFormat: "'{0}' depends on '{1}', which assigns properties that are init-only in readonly entities. {2}",
        category: "SourceGeneration",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ExternalEntityFromReferenceAssembly = new(
        id: "RDCTX008",
        title: "Entities come from a reference assembly",
        messageFormat: "Entities of '{0}' are read from its reference assembly, which omits private setters, backing fields and private fields, so their readonly counterparts lose stored members. Compile against implementation assemblies with <CompileUsingReferenceAssemblies>false</CompileUsingReferenceAssemblies> (the ReadonlyDbContextGenerator package sets it unless the project sets it) or reference the implementation assembly.",
        category: "SourceGeneration",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ExternalEntityTypeConfiguration = new(
        id: "RDCTX010",
        title: "Entity type configuration of an entity from another assembly is not applied",
        messageFormat: "'{0}' is configured with [EntityTypeConfiguration(typeof({1}))]. '{1}' configures '{0}', not '{2}', and has no readonly counterpart, so the readonly model does not apply it. Configure '{2}' in the readonly context or an IEntityTypeConfiguration<{2}> in this project.",
        category: "SourceGeneration",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ExternalMemberWithoutSource = new(
        id: "RDCTX004",
        title: "Member of an entity from another assembly has no source",
        messageFormat: "'{0}' is declared in another assembly, so its body is not available to build '{1}'. {2}",
        category: "SourceGeneration",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor StaleModelManifest = new(
        id: "RDCTX006",
        title: "EF model manifest is out of date",
        messageFormat: "The EF model manifest '{0}' is out of date: {1}. It is not used. Regenerate it with 'dotnet ef migrations add' (or ReadonlyModelManifest.Write), or delete it.",
        category: "SourceGeneration",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ConflictingModelManifests = new(
        id: "RDCTX009",
        title: "EF model manifests map a member to different fields",
        messageFormat: "EF model manifests map '{0}' to different fields ('{1}' and '{2}'), in different contexts or for different ownerships of an owned type. Readonly entities are shared by all contexts, so the manifests are not used for this member; its field is inferred from naming conventions.",
        category: "SourceGeneration",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidModelManifest = new(
        id: "RDCTX007",
        title: "EF model manifest cannot be read",
        messageFormat: "The EF model manifest '{0}' cannot be read: {1}. It is not used. Regenerate it with 'dotnet ef migrations add' (or ReadonlyModelManifest.Write), or delete it.",
        category: "SourceGeneration",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor StoreNamesNotRestored = new(
        id: "RDCTX005",
        title: "Conventional store names of readonly entities are not restored",
        messageFormat: "'{0}' uses an EF Core version without ModelConfigurationBuilder.Conventions (EF Core 7 or later), so store names that EF Core derives from type names (tables of entities without a DbSet, default discriminator values, shadow foreign keys) are derived from the readonly type names. Configure these names explicitly ({1}).",
        category: "SourceGeneration",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnknownGenerationMode = new(
        id: "RDCTX011",
        title: "Unknown ReadonlyDbContextGenerator_Mode",
        messageFormat: "ReadonlyDbContextGenerator_Mode is '{0}', which is not Auto, Attribute or All; Auto is used (only contexts marked with [GenerateReadOnly], or every context when none is marked)",
        category: "SourceGeneration",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnknownEntityShape = new(
        id: "RDCTX012",
        title: "Unknown value of a ReadonlyDbContextGenerator property",
        messageFormat: "{0} is '{1}', which is not {2}; {3} is used",
        category: "SourceGeneration",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor SharedEntityShape = new(
        id: "RDCTX013",
        title: "Readonly entities are shared with a context that has other settings",
        messageFormat: "'{0}' sets {1}, but it shares {2} with a context that keeps the original {3}; contexts share readonly entities, so these keep them here as well",
        category: "SourceGeneration",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor SkippedExternalDbSet = new(
        id: "RDCTX001",
        title: "Readonly DbContext skipping external DbSet",
        messageFormat: "DbContext '{0}' DbSet '{1}' uses external entity type '{2}' and is skipped from readonly generation.",
        category: "SourceGeneration",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);
}
