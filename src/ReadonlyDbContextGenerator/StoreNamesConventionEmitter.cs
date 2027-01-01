using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ReadonlyDbContextGenerator;

/// <summary>
/// EF Core derives conventional store names from CLR type names, and readonly types are renamed (<c>ReadOnlyX</c>):
/// the table of an entity without a DbSet, default discriminator values, shadow foreign keys named after the
/// principal type (<c>HasOne&lt;Customer&gt;().WithMany()</c>), implicit many-to-many join tables and column names
/// that EF Core prefixes with the type name all differ from the original model. Each readonly context gets a model
/// finalizing convention that restores the original names of everything not configured explicitly. A convention
/// runs after all configuration, so it never overrides an explicit mapping (<c>ToTable</c>, <c>HasColumnName</c>,
/// <c>HasValue</c>) and does not change how types are mapped.
/// </summary>
internal sealed class StoreNamesConventionEmitter
{
    public const string ConventionClassName = "ReadOnlyStoreNamesConvention";

    private const string ConventionSetBuilderMetadataName = "Microsoft.EntityFrameworkCore.Metadata.Builders.ConventionSetBuilder";
    private const string RelationalExtensionsMetadataName = "Microsoft.EntityFrameworkCore.RelationalEntityTypeExtensions";

    private readonly bool _isRelational;
    private readonly IReadOnlyList<(string ReadOnly, string Original)> _typeNames;

    private StoreNamesConventionEmitter(bool isRelational, IReadOnlyList<(string ReadOnly, string Original)> typeNames)
    {
        _isRelational = isRelational;
        _typeNames = typeNames;
    }

    /// <summary>
    /// Null when the EF Core version has no <c>ModelConfigurationBuilder.Conventions</c> (EF Core 6 and older) or
    /// no type is renamed.
    /// </summary>
    public static StoreNamesConventionEmitter Create(Compilation compilation, IEnumerable<ITypeSymbol> entityTypes,
        IReadOnlyDictionary<ITypeSymbol, string> generatedTypeNames)
    {
        if (!IsSupported(compilation))
        {
            return null;
        }

        var typeNames = entityTypes
            .Where(type => generatedTypeNames.ContainsKey(type.OriginalDefinition))
            .Select(type => (ReadOnly: generatedTypeNames[type.OriginalDefinition], Original: type.Name))
            .Distinct()
            // Longest first, so that ReadOnlyOrderLine is restored as a whole, not as ReadOnlyOrder + "Line".
            .OrderByDescending(pair => pair.ReadOnly.Length)
            .ThenBy(pair => pair.ReadOnly, StringComparer.Ordinal)
            .ToList();

        return typeNames.Count == 0
            ? null
            : new StoreNamesConventionEmitter(compilation.GetTypeByMetadataName(RelationalExtensionsMetadataName) != null, typeNames);
    }

    public static bool IsSupported(Compilation compilation) => compilation.GetTypeByMetadataName(ConventionSetBuilderMetadataName) != null;

    /// <summary>Whether the original context overrides <c>ConfigureConventions</c>: the convention is then registered in its copy.</summary>
    public static bool DeclaresConfigureConventions(INamedTypeSymbol contextType) =>
        contextType.GetMembers("ConfigureConventions").OfType<IMethodSymbol>().Any(method => method.IsOverride && method.Parameters.Length == 1);

    /// <summary>Adds the registration of the convention at the start of a copied <c>ConfigureConventions</c> override.</summary>
    public static MemberDeclarationSyntax WithRegistration(MemberDeclarationSyntax member)
    {
        if (member is not MethodDeclarationSyntax { Identifier.ValueText: "ConfigureConventions", ParameterList.Parameters.Count: 1 } method
            || !method.Modifiers.Any(SyntaxKind.OverrideKeyword))
        {
            return member;
        }

        var parameter = method.ParameterList.Parameters[0].Identifier.ValueText;
        var registration = SyntaxFactory.ParseStatement($"{EscapeIdentifier(parameter)}.Conventions.Add(_ => new {ConventionClassName}());");

        // First, so an early return of the override does not skip it.
        if (method.Body != null)
        {
            return method.WithBody(method.Body.WithStatements(method.Body.Statements.Insert(0, registration)));
        }

        if (method.ExpressionBody != null)
        {
            var body = SyntaxFactory.Block(registration, SyntaxFactory.ExpressionStatement(method.ExpressionBody.Expression));
            return method.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body);
        }

        return member;
    }

    public string Emit(string commonNamespace, string readonlyContextName, INamedTypeSymbol contextType, IEnumerable<string> dbSetNames)
    {
        var typeParameters = contextType.TypeParameters.Length == 0
            ? string.Empty
            : $"<{string.Join(", ", contextType.TypeParameters.Select(parameter => parameter.Name))}>";

        var builder = new StringBuilder();
        builder.AppendLine("// <auto-generated/>");
        builder.AppendLine("#nullable enable");
        builder.AppendLine();
        builder.AppendLine("using Microsoft.EntityFrameworkCore;");
        builder.AppendLine("using Microsoft.EntityFrameworkCore.Metadata;");
        builder.AppendLine();
        builder.AppendLine($"namespace {commonNamespace}");
        builder.AppendLine("{");
        builder.AppendLine($"    partial class {readonlyContextName}{typeParameters}");
        builder.AppendLine("    {");

        if (!DeclaresConfigureConventions(contextType))
        {
            builder.AppendLine("        protected override void ConfigureConventions(global::Microsoft.EntityFrameworkCore.ModelConfigurationBuilder configurationBuilder)");
            builder.AppendLine("        {");
            builder.AppendLine("            base.ConfigureConventions(configurationBuilder);");
            builder.AppendLine($"            configurationBuilder.Conventions.Add(_ => new {ConventionClassName}());");
            builder.AppendLine("        }");
            builder.AppendLine();
        }

        builder.AppendLine("        /// <summary>");
        builder.AppendLine("        /// Restores the store names that EF Core derives from the original type names (tables of entities without a DbSet,");
        builder.AppendLine("        /// default discriminator values, shadow foreign keys, join tables) unless they are configured explicitly, and the");
        builder.AppendLine("        /// foreign key properties that it finds by these names.");
        builder.AppendLine("        /// </summary>");
        builder.AppendLine($"        private sealed class {ConventionClassName} : global::Microsoft.EntityFrameworkCore.Metadata.Conventions.IModelFinalizingConvention");
        builder.AppendLine("        {");
        builder.AppendLine("            private static readonly (string ReadOnly, string Original)[] TypeNames =");
        builder.AppendLine("            {");
        foreach (var (readOnly, original) in _typeNames)
        {
            builder.AppendLine($"                ({Literal(readOnly)}, {Literal(original)}),");
        }
        builder.AppendLine("            };");
        builder.AppendLine();
        builder.AppendLine("            private static readonly global::System.Collections.Generic.HashSet<string> DbSetNames = new(global::System.StringComparer.Ordinal)");
        builder.AppendLine("            {");
        foreach (var dbSetName in dbSetNames.Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal))
        {
            builder.AppendLine($"                {Literal(dbSetName)},");
        }
        builder.AppendLine("            };");
        builder.AppendLine();
        builder.AppendLine("            public void ProcessModelFinalizing(");
        builder.AppendLine("                global::Microsoft.EntityFrameworkCore.Metadata.Builders.IConventionModelBuilder modelBuilder,");
        builder.AppendLine("                global::Microsoft.EntityFrameworkCore.Metadata.Conventions.IConventionContext<global::Microsoft.EntityFrameworkCore.Metadata.Builders.IConventionModelBuilder> context)");
        builder.AppendLine("            {");
        builder.AppendLine("                RestoreForeignKeyProperties(modelBuilder);");
        builder.AppendLine();
        if (_isRelational)
        {
            builder.AppendLine("                var tables = new global::System.Collections.Generic.List<(global::Microsoft.EntityFrameworkCore.Metadata.IConventionEntityType EntityType, string Table)>();");
        }
        builder.AppendLine("                foreach (var entityType in modelBuilder.Metadata.GetEntityTypes())");
        builder.AppendLine("                {");
        builder.AppendLine("                    // A shared-type entity's default discriminator is the name it was given, not a readonly type name.");
        builder.AppendLine("                    if (entityType.GetDiscriminatorValue() is string discriminator");
        builder.AppendLine("                        && !entityType.HasSharedClrType");
        builder.AppendLine("                        && IsByConvention(entityType.GetDiscriminatorValueConfigurationSource())");
        builder.AppendLine("                        && discriminator == entityType.ShortName()");
        builder.AppendLine("                        && Restore(discriminator, NoNames) is { } originalDiscriminator)");
        builder.AppendLine("                    {");
        builder.AppendLine("                        entityType.SetDiscriminatorValue(originalDiscriminator);");
        builder.AppendLine("                    }");
        if (_isRelational)
        {
            builder.AppendLine();
            builder.AppendLine("                    // Tables named after a DbSet keep their name; a derived type that shares the table of its base type");
            builder.AppendLine("                    // (TPH) and an owned type that shares the table of its owner follow that type. A shared-type entity");
            builder.AppendLine("                    // keeps the name it was given, unless it is a join entity named after its two types.");
            builder.AppendLine("                    if (IsByConvention(entityType.GetTableNameConfigurationSource())");
            builder.AppendLine("                        && entityType.GetTableName() is { } table");
            builder.AppendLine("                        && !IsDbSetTable(entityType, table)");
            builder.AppendLine("                        && (entityType.BaseType == null || table != entityType.BaseType.GetTableName())");
            builder.AppendLine("                        && (entityType.FindOwnership() is not { } ownership || table != ownership.PrincipalEntityType.GetTableName())");
            builder.AppendLine("                        && (!entityType.HasSharedClrType || entityType.FindOwnership() != null || IsJoinEntityNamedAfterItsTypes(entityType))");
            builder.AppendLine("                        && Restore(table, NavigationNames(entityType, null)) is { } originalTable)");
            builder.AppendLine("                    {");
            builder.AppendLine("                        tables.Add((entityType, originalTable));");
            builder.AppendLine("                    }");
        }
        builder.AppendLine("                }");
        if (_isRelational)
        {
            builder.AppendLine();
            builder.AppendLine("                // Column names EF Core chose for a table (a clash between TPH siblings) are kept for its old name: they move");
            builder.AppendLine("                // to the restored table.");
            builder.AppendLine("                var moved = new global::System.Collections.Generic.List<(global::Microsoft.EntityFrameworkCore.Metadata.IConventionEntityType EntityType, global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty Property, string Column)>();");
            builder.AppendLine("                foreach (var (entityType, _) in tables)");
            builder.AppendLine("                {");
            builder.AppendLine("                    if (global::Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Create(entityType, global::Microsoft.EntityFrameworkCore.Metadata.StoreObjectType.Table) is not { } oldStore) continue;");
            builder.AppendLine("                    foreach (var type in entityType.GetDerivedTypesInclusive())");
            builder.AppendLine("                    {");
            builder.AppendLine("                        foreach (var property in type.GetDeclaredProperties())");
            builder.AppendLine("                        {");
            builder.AppendLine("                            if (property.FindOverrides(oldStore) is { IsColumnNameOverridden: true, ColumnName: { } column } overrides");
            builder.AppendLine("                                && IsByConvention(overrides.GetColumnNameConfigurationSource()))");
            builder.AppendLine("                            {");
            builder.AppendLine("                                moved.Add((entityType, property, column));");
            builder.AppendLine("                                property.RemoveOverrides(oldStore);");
            builder.AppendLine("                            }");
            builder.AppendLine("                        }");
            builder.AppendLine("                    }");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                // Applied after all decisions: the table of a derived type is compared with the original name of its base.");
            builder.AppendLine("                foreach (var (entityType, table) in tables)");
            builder.AppendLine("                {");
            builder.AppendLine("                    entityType.SetTableName(table);");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                foreach (var (entityType, property, column) in moved)");
            builder.AppendLine("                {");
            builder.AppendLine("                    if (global::Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Create(entityType, global::Microsoft.EntityFrameworkCore.Metadata.StoreObjectType.Table) is { } newStore)");
            builder.AppendLine("                    {");
            builder.AppendLine("                        property.SetColumnName(column, newStore);");
            builder.AppendLine("                    }");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                // Columns after tables: a column name EF Core chose for one table is an override for that table's final name.");
            builder.AppendLine("                foreach (var entityType in modelBuilder.Metadata.GetEntityTypes())");
            builder.AppendLine("                {");
            builder.AppendLine("                    // Shadow properties that EF Core created (foreign keys named after the principal type; a name given in");
            builder.AppendLine("                    // HasForeignKey(\"...\") is explicit) and columns that EF Core renames in");
            builder.AppendLine("                    // the table, e.g. prefixes with the type name to resolve a clash between TPH siblings.");
            builder.AppendLine("                    var store = global::Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Create(entityType, global::Microsoft.EntityFrameworkCore.Metadata.StoreObjectType.Table);");
            builder.AppendLine("                    foreach (var property in InNumberOrder(entityType.GetDeclaredProperties()))");
            builder.AppendLine("                    {");
            builder.AppendLine("                        if (IsByConvention(property.GetColumnNameConfigurationSource())");
            builder.AppendLine("                            && (store == null || IsByConvention(property.FindOverrides(store.Value)?.GetColumnNameConfigurationSource()))");
            builder.AppendLine("                            // A key column shared with the owner (table splitting) follows the owner's property, explicit or restored.");
            builder.AppendLine("                            && (store == null || property.FindSharedStoreObjectRootProperty(store.Value) is not { } root || root == property)");
            builder.AppendLine("                            && (store == null ? property.GetColumnName() : property.GetColumnName(store.Value)) is { } column");
            builder.AppendLine("                            && (IsCreatedByConvention(property) || column != property.Name)");
            builder.AppendLine("                            && OriginalColumn(entityType, property, column) is { } originalColumn)");
            builder.AppendLine("                        {");
            builder.AppendLine("                            // A name EF Core chose for this table only (a TPH sibling clash) is an override for the table.");
            builder.AppendLine("                            if (store != null && column != property.GetColumnName())");
            builder.AppendLine("                            {");
            builder.AppendLine("                                property.SetColumnName(originalColumn, store.Value);");
            builder.AppendLine("                            }");
            builder.AppendLine("                            else");
            builder.AppendLine("                            {");
            builder.AppendLine("                                property.SetColumnName(originalColumn);");
            builder.AppendLine("                            }");
            builder.AppendLine("                        }");
            builder.AppendLine("                    }");
            builder.AppendLine("                }");
        }
        builder.AppendLine("            }");
        builder.AppendLine();
        builder.AppendLine("            private static readonly string[] NoNames = global::System.Array.Empty<string>();");
        builder.AppendLine();
        if (_isRelational)
        {
            builder.AppendLine("            /// <summary>");
            builder.AppendLine("            /// Navigation names that EF Core builds store names from: the ownership navigations of an owned type (column");
            builder.AppendLine("            /// prefixes) and the navigations a foreign key property is named after. Navigations keep their names in the");
            builder.AppendLine("            /// readonly model, so these parts are already original even when they look like readonly type names.");
            builder.AppendLine("            /// </summary>");
            builder.AppendLine("            private static global::System.Collections.Generic.List<string> NavigationNames(");
            builder.AppendLine("                global::Microsoft.EntityFrameworkCore.Metadata.IConventionEntityType entityType,");
            builder.AppendLine("                global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty? property)");
            builder.AppendLine("            {");
            builder.AppendLine("                var names = new global::System.Collections.Generic.List<string>();");
            builder.AppendLine("                for (var owned = entityType; owned.FindOwnership() is { } ownership; owned = ownership.PrincipalEntityType)");
            builder.AppendLine("                {");
            builder.AppendLine("                    if (ownership.PrincipalToDependent is { } navigation) names.Add(navigation.Name);");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                foreach (var foreignKey in property?.GetContainingForeignKeys() ?? global::System.Linq.Enumerable.Empty<global::Microsoft.EntityFrameworkCore.Metadata.IConventionForeignKey>())");
            builder.AppendLine("                {");
            builder.AppendLine("                    if (foreignKey.DependentToPrincipal is { } navigation) names.Add(navigation.Name);");
            builder.AppendLine("                    foreach (var skipNavigation in foreignKey.GetReferencingSkipNavigations())");
            builder.AppendLine("                    {");
            builder.AppendLine("                        if (skipNavigation.Inverse is { } inverse && HasClrMember(inverse)) names.Add(inverse.Name);");
            builder.AppendLine("                    }");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                // The longest first, so a navigation is not cut short by another that starts it.");
            builder.AppendLine("                names.Sort((x, y) => y.Length.CompareTo(x.Length));");
            builder.AppendLine("                return names;");
            builder.AppendLine("            }");
            builder.AppendLine();
            builder.AppendLine("            /// <summary>");
            builder.AppendLine("            /// The column with the parts EF Core derived from readonly type names restored; null when it has none. A column is a");
            builder.AppendLine("            /// prefix (the navigations of an owned type, the type name of a TPH sibling) followed by the property name.");
            builder.AppendLine("            /// </summary>");
            builder.AppendLine("            private static string? OriginalColumn(");
            builder.AppendLine("                global::Microsoft.EntityFrameworkCore.Metadata.IConventionEntityType entityType,");
            builder.AppendLine("                global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty property,");
            builder.AppendLine("                string column)");
            builder.AppendLine("            {");
            builder.AppendLine("                var navigationNames = NavigationNames(entityType, property);");
            builder.AppendLine("                if (!column.EndsWith(property.Name, global::System.StringComparison.Ordinal))");
            builder.AppendLine("                {");
            builder.AppendLine("                    return Restore(column, navigationNames);");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                var prefix = column.Substring(0, column.Length - property.Name.Length);");
            builder.AppendLine("                var originalColumn = (Restore(prefix, navigationNames) ?? prefix) + OriginalPropertyName(entityType, property, 0);");
            builder.AppendLine("                return originalColumn == column ? null : originalColumn;");
            builder.AppendLine("            }");
            builder.AppendLine();
            builder.AppendLine("            /// <summary>");
            builder.AppendLine("            /// The name of a property in the original model. EF Core names a foreign key property it creates after the");
            builder.AppendLine("            /// navigation (kept) or the principal type (restored), followed by the principal key's name unless that starts with it.");
            builder.AppendLine("            /// </summary>");
            builder.AppendLine("            private static string OriginalPropertyName(");
            builder.AppendLine("                global::Microsoft.EntityFrameworkCore.Metadata.IConventionEntityType entityType,");
            builder.AppendLine("                global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty property,");
            builder.AppendLine("                int depth)");
            builder.AppendLine("            {");
            builder.AppendLine("                if (!IsCreatedByConvention(property) || depth > 8)");
            builder.AppendLine("                {");
            builder.AppendLine("                    return property.Name;");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                foreach (var foreignKey in property.GetContainingForeignKeys())");
            builder.AppendLine("                {");
            builder.AppendLine("                    var index = 0;");
            builder.AppendLine("                    while (index < foreignKey.Properties.Count && foreignKey.Properties[index] != property) index++;");
            builder.AppendLine("                    if (index == foreignKey.Properties.Count) continue;");
            builder.AppendLine();
            builder.AppendLine("                    var key = foreignKey.PrincipalKey.Properties[index];");
            builder.AppendLine("                    var navigation = foreignKey.DependentToPrincipal?.Name;");
            builder.AppendLine("                    foreach (var skipNavigation in foreignKey.GetReferencingSkipNavigations())");
            builder.AppendLine("                    {");
            builder.AppendLine("                        // The inverse of a unidirectional many-to-many has no CLR member: EF Core names it after the type.");
            builder.AppendLine("                        if (skipNavigation.Inverse is { } inverse && HasClrMember(inverse)) navigation ??= inverse.Name;");
            builder.AppendLine("                        break;");
            builder.AppendLine("                    }");
            builder.AppendLine();
            builder.AppendLine("                    // EF Core numbers the name when a member already has it (CustomerId1). Other names are taken in the");
            builder.AppendLine("                    // original model than in the readonly one, so the number is chosen again for the original name.");
            builder.AppendLine("                    var baseName = navigation ?? foreignKey.PrincipalEntityType.ShortName();");
            builder.AppendLine("                    var name = ForeignKeyPropertyName(baseName, key.Name);");
            builder.AppendLine("                    if (!property.Name.StartsWith(name, global::System.StringComparison.Ordinal)) continue;");
            builder.AppendLine("                    if (!IsUniquifier(property.Name.Substring(name.Length))) continue;");
            builder.AppendLine();
            builder.AppendLine("                    // The name of a shared-type entity is given explicitly: it is the same in both models.");
            builder.AppendLine("                    var originalBase = navigation");
            builder.AppendLine("                        ?? (foreignKey.PrincipalEntityType.HasSharedClrType ? baseName : Restore(baseName, NoNames) ?? baseName);");
            builder.AppendLine("                    return Uniquify(entityType, property, ForeignKeyPropertyName(originalBase, OriginalPropertyName(foreignKey.PrincipalEntityType, key, depth + 1)));");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                return Restore(property.Name, NavigationNames(entityType, property)) ?? property.Name;");
            builder.AppendLine("            }");
            builder.AppendLine();
            builder.AppendLine("            /// <summary>The table is named after a DbSet of this entity type (DbSet&lt;Audit&gt; ReadOnlyOrder names only Audit's table).</summary>");
            builder.AppendLine("            private static bool IsDbSetTable(global::Microsoft.EntityFrameworkCore.Metadata.IConventionEntityType entityType, string table)");
            builder.AppendLine("            {");
            builder.AppendLine("                if (!DbSetNames.Contains(table)) return false;");
            builder.AppendLine($"                foreach (var property in typeof({readonlyContextName}{typeParameters}).GetProperties(global::System.Reflection.BindingFlags.Instance | global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.NonPublic))");
            builder.AppendLine("                {");
            builder.AppendLine("                    if (property.Name == table");
            builder.AppendLine("                        && property.PropertyType.IsGenericType");
            builder.AppendLine("                        && property.PropertyType.GetGenericTypeDefinition() == typeof(global::Microsoft.EntityFrameworkCore.DbSet<>)");
            builder.AppendLine("                        && property.PropertyType.GetGenericArguments()[0] == entityType.ClrType)");
            builder.AppendLine("                    {");
            builder.AppendLine("                        return true;");
            builder.AppendLine("                    }");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                return false;");
            builder.AppendLine("            }");
            builder.AppendLine();
            builder.AppendLine("            /// <summary>");
            builder.AppendLine("            /// An implicit many-to-many join entity: EF Core creates it by convention and names it after the two types it joins");
            builder.AppendLine("            /// (PostTag). A join named explicitly (UsingEntity(\"...\")) keeps its name.");
            builder.AppendLine("            /// </summary>");
            builder.AppendLine("            private static bool IsJoinEntityNamedAfterItsTypes(global::Microsoft.EntityFrameworkCore.Metadata.IConventionEntityType entityType)");
            builder.AppendLine("            {");
            builder.AppendLine("                if (entityType.GetConfigurationSource() != global::Microsoft.EntityFrameworkCore.Metadata.ConfigurationSource.Convention)");
            builder.AppendLine("                {");
            builder.AppendLine("                    return false;");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                var types = new global::System.Collections.Generic.List<string>();");
            builder.AppendLine("                foreach (var foreignKey in entityType.GetForeignKeys())");
            builder.AppendLine("                {");
            builder.AppendLine("                    types.Add(foreignKey.PrincipalEntityType.ShortName());");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                var name = entityType.Name;");
            builder.AppendLine("                return types.Count == 2");
            builder.AppendLine("                    && (name.StartsWith(types[0] + types[1], global::System.StringComparison.Ordinal)");
            builder.AppendLine("                        || name.StartsWith(types[1] + types[0], global::System.StringComparison.Ordinal));");
            builder.AppendLine("            }");
            builder.AppendLine();
            builder.AppendLine("            /// <summary>");
            builder.AppendLine("            /// Properties by name, numbered names by number (CustomerId2 before CustomerId10): EF Core numbers keys in the");
            builder.AppendLine("            /// order it creates them, and restored keys are numbered again in this order, so each keeps its relationship.");
            builder.AppendLine("            /// </summary>");
            builder.AppendLine("            private static global::System.Collections.Generic.List<global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty> InNumberOrder(");
            builder.AppendLine("                global::System.Collections.Generic.IEnumerable<global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty> properties)");
            builder.AppendLine("            {");
            builder.AppendLine("                var result = new global::System.Collections.Generic.List<global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty>(properties);");
            builder.AppendLine("                result.Sort((x, y) =>");
            builder.AppendLine("                {");
            builder.AppendLine("                    var (xStem, xNumber) = SplitNumber(x.Name);");
            builder.AppendLine("                    var (yStem, yNumber) = SplitNumber(y.Name);");
            builder.AppendLine("                    var byStem = string.CompareOrdinal(xStem, yStem);");
            builder.AppendLine("                    if (byStem != 0) return byStem;");
            builder.AppendLine("                    var byLength = xNumber.Length.CompareTo(yNumber.Length);");
            builder.AppendLine("                    return byLength != 0 ? byLength : string.CompareOrdinal(xNumber, yNumber);");
            builder.AppendLine("                });");
            builder.AppendLine("                return result;");
            builder.AppendLine("            }");
            builder.AppendLine();
            builder.AppendLine("            private static (string Stem, string Number) SplitNumber(string name)");
            builder.AppendLine("            {");
            builder.AppendLine("                var end = name.Length;");
            builder.AppendLine("                while (end > 0 && char.IsDigit(name[end - 1])) end--;");
            builder.AppendLine("                return (name.Substring(0, end), name.Substring(end));");
            builder.AppendLine("            }");
            builder.AppendLine();
            builder.AppendLine("            private static bool HasClrMember(global::Microsoft.EntityFrameworkCore.Metadata.IConventionSkipNavigation navigation) =>");
            builder.AppendLine("                navigation.PropertyInfo != null || navigation.FieldInfo != null;");
            builder.AppendLine();
            builder.AppendLine("            /// <summary>The name, numbered like EF Core numbers it when another member of the type has it.</summary>");
            builder.AppendLine("            private static string Uniquify(");
            builder.AppendLine("                global::Microsoft.EntityFrameworkCore.Metadata.IConventionEntityType entityType,");
            builder.AppendLine("                global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty property,");
            builder.AppendLine("                string name)");
            builder.AppendLine("            {");
            builder.AppendLine("                var candidate = name;");
            builder.AppendLine("                for (var number = 1; number < 1000 && IsTaken(entityType, property, candidate); number++)");
            builder.AppendLine("                {");
            builder.AppendLine("                    candidate = name + number;");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                return candidate;");
            builder.AppendLine("            }");
            builder.AppendLine();
            builder.AppendLine("            private static bool IsTaken(");
            builder.AppendLine("                global::Microsoft.EntityFrameworkCore.Metadata.IConventionEntityType entityType,");
            builder.AppendLine("                global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty property,");
            builder.AppendLine("                string name)");
            builder.AppendLine("            {");
            builder.AppendLine("                foreach (var member in entityType.FindMembersInHierarchy(name))");
            builder.AppendLine("                {");
            builder.AppendLine("                    if (ReferenceEquals(member, property)) continue;");
            builder.AppendLine();
            builder.AppendLine("                    // A shadow key EF Core created has its readonly name here, not its original one: its column, checked below,");
            builder.AppendLine("                    // holds the original name once it is restored.");
            builder.AppendLine("                    if (member is global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty other");
            builder.AppendLine("                        && IsCreatedByConvention(other) && other.IsForeignKey())");
            builder.AppendLine("                    {");
            builder.AppendLine("                        continue;");
            builder.AppendLine("                    }");
            builder.AppendLine();
            builder.AppendLine("                    return true;");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                // Shadow keys already restored keep their readonly property names: their columns hold the original names.");
            builder.AppendLine("                // The types EF Core checks (FindMembersInHierarchy): base types and derived types, not siblings.");
            builder.AppendLine("                foreach (var type in global::System.Linq.Enumerable.Concat(entityType.GetAllBaseTypesInclusive(), entityType.GetDerivedTypes()))");
            builder.AppendLine("                {");
            builder.AppendLine("                    foreach (var other in type.GetDeclaredProperties())");
            builder.AppendLine("                    {");
            builder.AppendLine("                        if (ReferenceEquals(other, property) || other.GetColumnName() != name) continue;");
            builder.AppendLine();
            builder.AppendLine("                        // A shadow key still to be restored has its readonly name as its column for now (ReadOnlyCustomerId of");
            builder.AppendLine("                        // Customer, while the key of ReadOnlyCustomer is restored to ReadOnlyCustomerId).");
            builder.AppendLine("                        if (other.GetColumnName() == other.Name");
            builder.AppendLine("                            && IsCreatedByConvention(other) && other.IsForeignKey()");
            builder.AppendLine("                            && Restore(other.Name, NavigationNames(type, other)) != null)");
            builder.AppendLine("                        {");
            builder.AppendLine("                            continue;");
            builder.AppendLine("                        }");
            builder.AppendLine();
            builder.AppendLine("                        return true;");
            builder.AppendLine("                    }");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                // Like EF Core, only instance properties and fields of the CLR type and its base types (also private) take a name.");
            builder.AppendLine("                const global::System.Reflection.BindingFlags flags = global::System.Reflection.BindingFlags.Instance | global::System.Reflection.BindingFlags.Public");
            builder.AppendLine("                    | global::System.Reflection.BindingFlags.NonPublic | global::System.Reflection.BindingFlags.DeclaredOnly;");
            builder.AppendLine("                for (var type = entityType.ClrType; type != null; type = type.BaseType)");
            builder.AppendLine("                {");
            builder.AppendLine("                    if (type.GetField(name, flags) != null) return true;");
            builder.AppendLine("                    foreach (var clrProperty in type.GetProperties(flags))");
            builder.AppendLine("                    {");
            builder.AppendLine("                        if (clrProperty.Name == name) return true;");
            builder.AppendLine("                    }");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                return false;");
            builder.AppendLine("            }");
            builder.AppendLine();
            builder.AppendLine("            private static bool IsUniquifier(string suffix)");
            builder.AppendLine("            {");
            builder.AppendLine("                foreach (var c in suffix)");
            builder.AppendLine("                {");
            builder.AppendLine("                    if (c < '0' || c > '9') return false;");
            builder.AppendLine("                }");
            builder.AppendLine();
            builder.AppendLine("                return true;");
            builder.AppendLine("            }");
            builder.AppendLine();
            builder.AppendLine("            private static string ForeignKeyPropertyName(string baseName, string keyName) =>");
            builder.AppendLine("                keyName.StartsWith(baseName, global::System.StringComparison.OrdinalIgnoreCase) ? keyName : baseName + keyName;");
            builder.AppendLine();
        }

        foreach (var line in ForeignKeyMembers.Split('\n').Select(line => line.TrimEnd('\r')))
        {
            builder.AppendLine(line.Length == 0 ? line : "            " + line);
        }

        builder.AppendLine("            private static bool IsByConvention(global::Microsoft.EntityFrameworkCore.Metadata.ConfigurationSource? source) =>");
        builder.AppendLine("                source is null or global::Microsoft.EntityFrameworkCore.Metadata.ConfigurationSource.Convention;");
        builder.AppendLine();
        builder.AppendLine("            /// <summary>");
        builder.AppendLine("            /// The name with readonly type names replaced by the original ones, except inside the given navigation names;");
        builder.AppendLine("            /// null when nothing is replaced.");
        builder.AppendLine("            /// </summary>");
        builder.AppendLine("            private static string? Restore(string name, global::System.Collections.Generic.IReadOnlyList<string> navigationNames)");
        builder.AppendLine("            {");
        builder.AppendLine("                var result = new global::System.Text.StringBuilder(name.Length);");
        builder.AppendLine("                var changed = false;");
        builder.AppendLine("                for (var i = 0; i < name.Length;)");
        builder.AppendLine("                {");
        builder.AppendLine("                    var kept = false;");
        builder.AppendLine("                    foreach (var navigationName in navigationNames)");
        builder.AppendLine("                    {");
        builder.AppendLine("                        if (navigationName.Length > 0 && string.CompareOrdinal(name, i, navigationName, 0, navigationName.Length) == 0)");
        builder.AppendLine("                        {");
        builder.AppendLine("                            result.Append(navigationName);");
        builder.AppendLine("                            i += navigationName.Length;");
        builder.AppendLine("                            kept = true;");
        builder.AppendLine("                            break;");
        builder.AppendLine("                        }");
        builder.AppendLine("                    }");
        builder.AppendLine();
        builder.AppendLine("                    if (kept)");
        builder.AppendLine("                    {");
        builder.AppendLine("                        continue;");
        builder.AppendLine("                    }");
        builder.AppendLine();
        builder.AppendLine("                    var matched = false;");
        builder.AppendLine("                    foreach (var (readOnly, original) in TypeNames)");
        builder.AppendLine("                    {");
        builder.AppendLine("                        var end = i + readOnly.Length;");
        builder.AppendLine("                        if (string.CompareOrdinal(name, i, readOnly, 0, readOnly.Length) == 0");
        builder.AppendLine("                            && (end == name.Length || !char.IsLower(name[end])))");
        builder.AppendLine("                        {");
        builder.AppendLine("                            result.Append(original);");
        builder.AppendLine("                            i = end;");
        builder.AppendLine("                            matched = changed = true;");
        builder.AppendLine("                            break;");
        builder.AppendLine("                        }");
        builder.AppendLine("                    }");
        builder.AppendLine();
        builder.AppendLine("                    if (!matched)");
        builder.AppendLine("                    {");
        builder.AppendLine("                        result.Append(name[i]);");
        builder.AppendLine("                        i++;");
        builder.AppendLine("                    }");
        builder.AppendLine("                }");
        builder.AppendLine();
        builder.AppendLine("                return changed ? result.ToString() : null;");
        builder.AppendLine("            }");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString();
    }

    /// <summary>
    /// Members of the convention that find the foreign keys EF Core finds in the original model by the name of the principal
    /// type. They follow EF Core's <c>ForeignKeyPropertyDiscoveryConvention</c>, which looks for <c>ReadOnlyBasketId</c> here.
    /// </summary>
    internal const string ForeignKeyMembers = """
        /// <summary>
        /// EF Core uses a property named after the principal type (BasketId for Basket) as the foreign key. Here the type is
        /// ReadOnlyBasket, so EF Core finds no such property and creates a shadow foreign key, a column the database does not
        /// have. The property is looked up again by the original type name, by the rules EF Core follows.
        /// </summary>
        private static void RestoreForeignKeyProperties(global::Microsoft.EntityFrameworkCore.Metadata.Builders.IConventionModelBuilder modelBuilder)
        {
            var foreignKeys = new global::System.Collections.Generic.List<global::Microsoft.EntityFrameworkCore.Metadata.IConventionForeignKey>();
            foreach (var entityType in modelBuilder.Metadata.GetEntityTypes())
            {
                foreignKeys.AddRange(entityType.GetDeclaredForeignKeys());
            }

            foreach (var foreignKey in foreignKeys)
            {
                if (!foreignKey.IsInModel
                    || !IsByConvention(foreignKey.GetPropertiesConfigurationSource())
                    || !global::System.Linq.Enumerable.All(foreignKey.Properties, IsCreatedByConvention))
                {
                    continue;
                }

                // Either end can hold the key when the relationship does not say which (User.Profile and Profile.UserId).
                var canInvert = !foreignKey.IsOwnership
                    && !foreignKey.DeclaringEntityType.IsKeyless
                    && foreignKey.PrincipalToDependent?.IsCollection != true
                    && (foreignKey.IsUnique || IsByConvention(foreignKey.GetIsUniqueConfigurationSource()))
                    && foreignKey.DeclaringEntityType.FindOwnership() == null
                    && foreignKey.PrincipalEntityType.FindOwnership() == null
                    && IsByConvention(foreignKey.GetPrincipalEndConfigurationSource());

                var onDependent = FindForeignKeyProperties(foreignKey, true, false);
                var onPrincipal = canInvert ? FindForeignKeyProperties(foreignKey, false, false) : null;
                if (onDependent == null && onPrincipal == null && canInvert && foreignKey.IsUnique
                    && foreignKey.DeclaringEntityType.BaseType == null
                    && foreignKey.DeclaringEntityType != foreignKey.PrincipalEntityType)
                {
                    onDependent = FindForeignKeyProperties(foreignKey, true, true);
                    onPrincipal = FindForeignKeyProperties(foreignKey, false, true);
                }

                // With a match on both ends the principal is ambiguous: EF Core keeps the shadow key.
                if (onDependent != null && onPrincipal == null)
                {
                    foreignKey.Builder.HasForeignKey(onDependent, fromDataAnnotation: true);
                }
                else if (onPrincipal != null && onDependent == null)
                {
                    foreignKey.Builder
                        .HasEntityTypes(foreignKey.DeclaringEntityType, foreignKey.PrincipalEntityType, fromDataAnnotation: true)
                        ?.HasForeignKey(onPrincipal, fromDataAnnotation: true);
                }
            }
        }

        private static global::System.Collections.Generic.IReadOnlyList<global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty>? FindForeignKeyProperties(
            global::Microsoft.EntityFrameworkCore.Metadata.IConventionForeignKey foreignKey,
            bool onDependent,
            bool matchPrimaryKey)
        {
            var entityType = onDependent ? foreignKey.DeclaringEntityType : foreignKey.PrincipalEntityType;
            var referencedType = onDependent ? foreignKey.PrincipalEntityType : foreignKey.DeclaringEntityType;
            var referencedProperties = onDependent ? foreignKey.PrincipalKey.Properties : foreignKey.DeclaringEntityType.FindPrimaryKey()?.Properties;
            if (referencedProperties == null
                || referencedType.HasSharedClrType
                || Restore(referencedType.ShortName(), NoNames) is not { } originalName)
            {
                return null;
            }

            // A property named after the navigation comes first. EF Core has seen it and did not use it: it stops there.
            var navigation = onDependent ? foreignKey.DependentToPrincipal : foreignKey.PrincipalToDependent;
            if (navigation != null && FindPropertiesNamedAfter(entityType, navigation.Name, referencedProperties) != null)
            {
                return null;
            }

            var properties = FindPropertiesNamedAfter(entityType, originalName, referencedProperties);
            if (properties == null)
            {
                return null;
            }

            for (var i = 0; i < properties.Count; i++)
            {
                if (WithoutNullable(properties[i].ClrType) != WithoutNullable(referencedProperties[i].ClrType))
                {
                    return null;
                }
            }

            foreach (var key in entityType.GetKeys())
            {
                if (global::System.Linq.Enumerable.All(key.Properties, property => properties.Contains(property))
                    && (!foreignKey.IsUnique || (key.IsPrimaryKey() && !matchPrimaryKey)))
                {
                    return null;
                }
            }

            // The first relationship takes the property, the others keep shadow keys.
            foreach (var other in entityType.FindForeignKeys(properties))
            {
                if (other != foreignKey) return null;
            }

            foreach (var derivedType in entityType.GetDerivedTypes())
            {
                foreach (var other in derivedType.FindDeclaredForeignKeys(properties))
                {
                    if (other != foreignKey) return null;
                }
            }

            return properties;
        }

        /// <summary>Basket + Id for every referenced property; BasketId also for a single key with another name.</summary>
        private static global::System.Collections.Generic.List<global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty>? FindPropertiesNamedAfter(
            global::Microsoft.EntityFrameworkCore.Metadata.IConventionEntityType entityType,
            string baseName,
            global::System.Collections.Generic.IReadOnlyList<global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty> referencedProperties)
        {
            var result = new global::System.Collections.Generic.List<global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty>();
            foreach (var referencedProperty in referencedProperties)
            {
                var property = FindPropertyNamed(entityType, baseName + referencedProperty.Name)
                    ?? (referencedProperties.Count == 1 ? FindPropertyNamed(entityType, baseName + "Id") : null);
                if (property == null)
                {
                    return null;
                }

                result.Add(property);
            }

            return result;
        }

        private static global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty? FindPropertyNamed(
            global::Microsoft.EntityFrameworkCore.Metadata.IConventionEntityType entityType,
            string name)
        {
            foreach (var property in entityType.GetProperties())
            {
                if (!IsCreatedByConvention(property) && string.Equals(property.Name, name, global::System.StringComparison.OrdinalIgnoreCase))
                {
                    return property;
                }
            }

            return null;
        }

        private static global::System.Type WithoutNullable(global::System.Type type) => global::System.Nullable.GetUnderlyingType(type) ?? type;

        /// <summary>
        /// A property without a CLR member that EF Core created: a shadow foreign key, or an indexer foreign key of an
        /// implicit many-to-many join entity (a property bag).
        /// </summary>
        private static bool IsCreatedByConvention(global::Microsoft.EntityFrameworkCore.Metadata.IConventionProperty property) =>
            (property.IsShadowProperty() || property.IsIndexerProperty()) && IsByConvention(property.GetConfigurationSource());

        """;

    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);

    private static string EscapeIdentifier(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
}
