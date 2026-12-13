using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using ReadonlyDbContextGenerator.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReadonlyDbContextGenerator;

/// <summary>
/// What one generation run reads from the compilation more than once: the operations of contexts and configurations
/// (the selection of configurations and the discovery of entity types read them on every pass), a view of the
/// compilation with private members of referenced assemblies, and the value converters declared in source.
/// </summary>
internal sealed class GenerationAnalysis
{
    private const string ValueConverterMetadataName = "Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter`2";

    private readonly Dictionary<SyntaxNode, IReadOnlyList<IOperation>> _operations = new();
    private readonly Dictionary<SyntaxTree, SemanticModel> _semanticModels = new();
    private readonly Lazy<Compilation> _allMembersCompilation;
    private readonly Lazy<IReadOnlyList<ITypeSymbol>> _sourceConverterModelTypes;

    public GenerationAnalysis(Compilation compilation)
    {
        Compilation = compilation;
        ValueConverter = compilation.GetTypeByMetadataName(ValueConverterMetadataName);
        _allMembersCompilation = new Lazy<Compilation>(() =>
            compilation.WithOptions(compilation.Options.WithMetadataImportOptions(MetadataImportOptions.All)));
        _sourceConverterModelTypes = new Lazy<IReadOnlyList<ITypeSymbol>>(FindSourceConverterModelTypes);
    }

    public Compilation Compilation { get; }

    /// <summary>
    /// The compilation with private members of referenced assemblies imported (<see cref="MetadataImportOptions.All"/>):
    /// private setters, auto-property backing fields and private fields of entities from other assemblies.
    /// </summary>
    public Compilation AllMembersCompilation => _allMembersCompilation.Value;

    /// <summary><c>ValueConverter&lt;TModel, TProvider&gt;</c>; null when EF Core is not referenced.</summary>
    public INamedTypeSymbol ValueConverter { get; }

    /// <summary>Model types of the value converters declared in the project (<c>class IdConverter : ValueConverter&lt;Id, int&gt;</c>).</summary>
    public IReadOnlyList<ITypeSymbol> SourceConverterModelTypes => _sourceConverterModelTypes.Value;

    public SemanticModel SemanticModel(SyntaxTree tree)
    {
        if (!_semanticModels.TryGetValue(tree, out var model))
        {
            model = Compilation.GetSemanticModel(tree);
            _semanticModels[tree] = model;
        }

        return model;
    }

    /// <summary>The operations of the executable code of declarations, with all their descendants.</summary>
    public IEnumerable<IOperation> Operations(IEnumerable<SyntaxNode> declarations) => declarations.SelectMany(Operations);

    private IReadOnlyList<IOperation> Operations(SyntaxNode declaration)
    {
        if (!_operations.TryGetValue(declaration, out var operations))
        {
            operations = MemberTransferPlan.Operations(declaration, SemanticModel(declaration.SyntaxTree))
                .SelectMany(operation => operation.DescendantsAndSelf())
                .ToList();
            _operations[declaration] = operations;
        }

        return operations;
    }

    private IReadOnlyList<ITypeSymbol> FindSourceConverterModelTypes()
    {
        if (ValueConverter == null)
        {
            return [];
        }

        return AllSourceTypes(Compilation.Assembly.GlobalNamespace)
            .Select(type => SymbolHelper.ValueConverterModelType(type.BaseType, ValueConverter))
            .Where(type => type != null)
            .ToList();
    }

    private static IEnumerable<INamedTypeSymbol> AllSourceTypes(INamespaceSymbol namespaceSymbol) =>
        namespaceSymbol.GetTypeMembers().SelectMany(WithNested)
            .Concat(namespaceSymbol.GetNamespaceMembers().SelectMany(AllSourceTypes));

    private static IEnumerable<INamedTypeSymbol> WithNested(INamedTypeSymbol type) =>
        new[] { type }.Concat(type.GetTypeMembers().SelectMany(WithNested));
}
