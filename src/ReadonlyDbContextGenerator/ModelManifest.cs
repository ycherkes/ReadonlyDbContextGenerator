using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using ReadonlyDbContextGenerator.Diagnostics;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ReadonlyDbContextGenerator;

/// <summary>
/// An EF Core model manifest (<c>{Namespace}.{Context}.readonlymodel.json</c>, written by ReadonlyDbContextGenerator.Design from the
/// real model): which members EF Core maps for each CLR type, the fields it uses for them, and which properties are
/// stored through a value conversion. It replaces inference from names where the generator has to guess (entities from
/// another assembly, converted types); without a manifest the generator works as before.
/// </summary>
internal sealed class ModelManifest
{
    public const string FileSuffix = ".readonlymodel.json";
    public const int SupportedFormatVersion = 1;

    private ModelManifest(string path, string error, string context, IReadOnlyList<ManifestEntityType> entityTypes)
    {
        Path = path;
        Error = error;
        Context = context;
        EntityTypes = entityTypes;
    }

    public string Path { get; }

    /// <summary>Why the file cannot be used; null for a valid manifest.</summary>
    public string Error { get; }

    /// <summary>The metadata name of the context the manifest describes.</summary>
    public string Context { get; }

    /// <summary>The entity types and, with <see cref="ManifestEntityType.IsComplex"/>, the complex types of the model.</summary>
    public IReadOnlyList<ManifestEntityType> EntityTypes { get; }

    public static bool IsManifest(string path) => path.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase);

    public static ModelManifest Parse(string path, SourceText text)
    {
        if (text == null)
        {
            return Invalid(path, "the file cannot be read");
        }

        object root;
        try
        {
            root = new JsonReader(text.ToString()).ReadDocument();
        }
        catch (FormatException exception)
        {
            return Invalid(path, exception.Message);
        }

        if (root is not Dictionary<string, object> document)
        {
            return Invalid(path, "the root is not a JSON object");
        }

        if (!document.TryGetValue("formatVersion", out var version) || version is not double number || (int)number != SupportedFormatVersion)
        {
            return Invalid(path, $"format version {version ?? "(none)"} is not supported, this generator reads version {SupportedFormatVersion}; update ReadonlyDbContextGenerator and ReadonlyDbContextGenerator.Design to the same version");
        }

        if (!document.TryGetValue("context", out var context) || context is not string contextName)
        {
            return Invalid(path, "'context' is missing");
        }

        var entityTypes = new List<ManifestEntityType>();
        foreach (var (item, complex) in Array(document, "entityTypes").Select(item => (item, false))
                     .Concat(Array(document, "complexTypes").Select(item => (item, true))))
        {
            if (item is not Dictionary<string, object> entityType || String(entityType, "clrType") is not { } clrType)
            {
                return Invalid(path, complex ? "a complex type has no 'clrType'" : "an entity type has no 'clrType'");
            }

            var members = new List<ManifestMember>();
            foreach (var memberItem in Array(entityType, "members"))
            {
                if (memberItem is not Dictionary<string, object> member || String(member, "name") is not { } name)
                {
                    return Invalid(path, $"a member of '{clrType}' has no 'name'");
                }

                members.Add(new ManifestMember(
                    name,
                    String(member, "kind") ?? "property",
                    String(member, "declaringType") ?? clrType,
                    String(member, "field"),
                    String(member, "clrType"),
                    Bool(member, "converted"),
                    Bool(member, "fieldOnly")));
            }

            entityTypes.Add(new ManifestEntityType(clrType, members, complex));
        }

        return new ModelManifest(path, null, contextName, entityTypes);
    }

    private static ModelManifest Invalid(string path, string error) => new(path, error, null, []);

    private static IEnumerable<object> Array(Dictionary<string, object> obj, string name) =>
        obj.TryGetValue(name, out var value) && value is List<object> list ? list : [];

    private static string String(Dictionary<string, object> obj, string name) =>
        obj.TryGetValue(name, out var value) ? value as string : null;

    private static bool Bool(Dictionary<string, object> obj, string name) =>
        obj.TryGetValue(name, out var value) && value is true;

    /// <summary>A minimal JSON reader: objects, arrays, strings, numbers, booleans and null.</summary>
    private sealed class JsonReader(string text)
    {
        private int _position;

        public object ReadDocument()
        {
            var value = ReadValue();
            SkipWhitespace();
            if (_position < text.Length)
            {
                throw Error("unexpected content after the JSON value");
            }

            return value;
        }

        private object ReadValue()
        {
            SkipWhitespace();
            if (_position >= text.Length)
            {
                throw Error("unexpected end of the file");
            }

            switch (text[_position])
            {
                case '{':
                    return ReadObject();
                case '[':
                    return ReadArray();
                case '"':
                    return ReadString();
                case 't':
                    Expect("true");
                    return true;
                case 'f':
                    Expect("false");
                    return false;
                case 'n':
                    Expect("null");
                    return null;
                default:
                    return ReadNumber();
            }
        }

        private Dictionary<string, object> ReadObject()
        {
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            _position++;
            SkipWhitespace();
            if (Peek() == '}')
            {
                _position++;
                return result;
            }

            while (true)
            {
                SkipWhitespace();
                if (Peek() != '"')
                {
                    throw Error("a property name was expected");
                }

                var name = ReadString();
                SkipWhitespace();
                if (Peek() != ':')
                {
                    throw Error("':' was expected");
                }

                _position++;
                result[name] = ReadValue();
                SkipWhitespace();
                var next = Peek();
                _position++;
                if (next == '}')
                {
                    return result;
                }

                if (next != ',')
                {
                    throw Error("',' or '}' was expected");
                }
            }
        }

        private List<object> ReadArray()
        {
            var result = new List<object>();
            _position++;
            SkipWhitespace();
            if (Peek() == ']')
            {
                _position++;
                return result;
            }

            while (true)
            {
                result.Add(ReadValue());
                SkipWhitespace();
                var next = Peek();
                _position++;
                if (next == ']')
                {
                    return result;
                }

                if (next != ',')
                {
                    throw Error("',' or ']' was expected");
                }
            }
        }

        private string ReadString()
        {
            var builder = new StringBuilder();
            _position++;
            while (_position < text.Length)
            {
                var c = text[_position++];
                if (c == '"')
                {
                    return builder.ToString();
                }

                if (c != '\\')
                {
                    builder.Append(c);
                    continue;
                }

                if (_position >= text.Length)
                {
                    break;
                }

                var escaped = text[_position++];
                switch (escaped)
                {
                    case '"': builder.Append('"'); break;
                    case '\\': builder.Append('\\'); break;
                    case '/': builder.Append('/'); break;
                    case 'b': builder.Append('\b'); break;
                    case 'f': builder.Append('\f'); break;
                    case 'n': builder.Append('\n'); break;
                    case 'r': builder.Append('\r'); break;
                    case 't': builder.Append('\t'); break;
                    case 'u' when _position + 4 <= text.Length
                                  && int.TryParse(text.Substring(_position, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code):
                        builder.Append((char)code);
                        _position += 4;
                        break;
                    default:
                        throw Error($"invalid escape '\\{escaped}'");
                }
            }

            throw Error("unterminated string");
        }

        private double ReadNumber()
        {
            var start = _position;
            while (_position < text.Length && "+-0123456789.eE".IndexOf(text[_position]) >= 0)
            {
                _position++;
            }

            if (start == _position || !double.TryParse(text.Substring(start, _position - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                throw Error("a value was expected");
            }

            return number;
        }

        private void Expect(string literal)
        {
            if (string.CompareOrdinal(text, _position, literal, 0, literal.Length) != 0)
            {
                throw Error("a value was expected");
            }

            _position += literal.Length;
        }

        private char Peek() => _position < text.Length ? text[_position] : '\0';

        private void SkipWhitespace()
        {
            while (_position < text.Length && char.IsWhiteSpace(text[_position]))
            {
                _position++;
            }
        }

        private FormatException Error(string message)
        {
            var line = 1 + text.Take(Math.Min(_position, text.Length)).Count(c => c == '\n');
            return new FormatException($"invalid JSON at line {line}: {message}");
        }
    }
}

internal sealed class ManifestEntityType(string clrType, IReadOnlyList<ManifestMember> members, bool isComplex)
{
    public string ClrType { get; } = clrType;
    public IReadOnlyList<ManifestMember> Members { get; } = members;

    /// <summary>A complex type (<c>ComplexProperty</c>), not an entity type: only its members are used.</summary>
    public bool IsComplex { get; } = isComplex;
}

/// <param name="kind">property, indexer (an indexer property such as <c>IndexerProperty("Extra")</c>), complex, navigation or skipNavigation.</param>
/// <param name="declaringType">The CLR type that declares the member (a base class for inherited members).</param>
/// <param name="fieldOnly">The member is a field without a property (<c>Property("_note")</c>).</param>
internal sealed class ManifestMember(string name, string kind, string declaringType, string field, string clrType, bool converted, bool fieldOnly)
{
    public string Name { get; } = name;
    public string Kind { get; } = kind;
    public string DeclaringType { get; } = declaringType;
    public string Field { get; } = field;
    public string ClrType { get; } = clrType;
    public bool Converted { get; } = converted;
    public bool FieldOnly { get; } = fieldOnly;
}

/// <summary>
/// The manifests of a compilation, checked against it. A manifest that cannot be read, or that names types, members or
/// fields that no longer exist, is reported and not used: applying part of a stale manifest would hide the change.
/// </summary>
internal sealed class ModelManifestSet
{
    public static readonly ModelManifestSet Empty = new([], new Dictionary<(string, string), ManifestMember>());

    private readonly Dictionary<(string Type, string Member), ManifestMember> _members;

    private ModelManifestSet(IReadOnlyList<ModelManifest> manifests, Dictionary<(string, string), ManifestMember> members)
    {
        Manifests = manifests;
        _members = members;
    }

    /// <summary>The manifests that passed validation.</summary>
    public IReadOnlyList<ModelManifest> Manifests { get; }

    public static ModelManifestSet Create(IEnumerable<ModelManifest> manifests, Compilation compilation, IReadOnlyCollection<INamedTypeSymbol> contexts,
        Action<Diagnostic> reportDiagnostic)
    {
        var valid = new List<ModelManifest>();
        var members = new Dictionary<(string, string), ManifestMember>();
        var conflicts = new HashSet<(string, string)>();
        var contextNames = new HashSet<string>(contexts.Select(ExternalEntityEmitter.GetFullMetadataName), StringComparer.Ordinal);

        foreach (var manifest in manifests.OrderBy(manifest => manifest.Path, StringComparer.Ordinal))
        {
            var location = Location.Create(manifest.Path, default, default);
            if (manifest.Error != null)
            {
                reportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.InvalidModelManifest, location, System.IO.Path.GetFileName(manifest.Path), manifest.Error));
                continue;
            }

            var problem = FindStaleEntry(manifest, compilation, contextNames);
            if (problem != null)
            {
                reportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.StaleModelManifest, location, System.IO.Path.GetFileName(manifest.Path), problem));
                continue;
            }

            valid.Add(manifest);
            foreach (var member in manifest.EntityTypes.SelectMany(entityType => entityType.Members))
            {
                var key = (member.DeclaringType, member.Name);
                if (conflicts.Contains(key))
                {
                    continue;
                }

                // Readonly entities are shared by all contexts, so a member has one field. Contexts that map it to
                // different fields cannot both be served: the member falls back to the conventions.
                if (members.TryGetValue(key, out var other) && other.Field != member.Field)
                {
                    conflicts.Add(key);
                    members.Remove(key);
                    reportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.ConflictingModelManifests, location,
                        $"{member.DeclaringType}.{member.Name}", other.Field ?? "no field", member.Field ?? "no field"));
                    continue;
                }

                members[key] = member;
            }
        }

        return new ModelManifestSet(valid, members);
    }

    /// <summary>
    /// Metadata names of the CLR types that get readonly counterparts: entity types (owned types included) and complex
    /// types, which the generator finds as it finds types named by <c>ComplexProperty</c>.
    /// </summary>
    public IEnumerable<string> MappedTypeNames => Manifests.SelectMany(manifest => manifest.EntityTypes)
        .Select(entityType => entityType.ClrType).Distinct();

    /// <summary>
    /// Metadata names of the CLR types of properties stored through a value conversion, from every valid manifest: a
    /// conflict between fields (RDCTX009) concerns only the field, not whether the type is stored as a scalar.
    /// </summary>
    public IEnumerable<string> ConvertedTypeNames => Manifests.SelectMany(manifest => manifest.EntityTypes).SelectMany(entityType => entityType.Members)
        .Where(member => member.Converted && member.ClrType != null).Select(member => member.ClrType).Distinct();

    /// <summary>The field EF Core uses for a member of a type, or null when the manifest does not name one.</summary>
    public string FieldOf(ITypeSymbol declaringType, string memberName) =>
        _members.TryGetValue((ExternalEntityEmitter.GetFullMetadataName(declaringType.OriginalDefinition), memberName), out var member) ? member.Field : null;

    private static IEnumerable<INamedTypeSymbol> SelfAndBaseTypes(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            yield return current;
        }
    }

    private static string FindStaleEntry(ModelManifest manifest, Compilation compilation, HashSet<string> contextNames)
    {
        if (!contextNames.Contains(manifest.Context))
        {
            return $"its context '{manifest.Context}' is not a DbContext of this project";
        }

        var allMembers = compilation.WithOptions(compilation.Options.WithMetadataImportOptions(MetadataImportOptions.All));
        foreach (var entityType in manifest.EntityTypes)
        {
            if (allMembers.GetTypeByMetadataName(entityType.ClrType) == null)
            {
                return $"{(entityType.IsComplex ? "complex" : "entity")} type '{entityType.ClrType}' does not exist";
            }

            foreach (var member in entityType.Members)
            {
                var declaringType = allMembers.GetTypeByMetadataName(member.DeclaringType);
                if (declaringType == null)
                {
                    return $"type '{member.DeclaringType}' of member '{member.Name}' does not exist";
                }

                if (member.Kind == "indexer")
                {
                    if (!SelfAndBaseTypes(declaringType).Any(type => type.GetMembers().Any(symbol => symbol is IPropertySymbol { IsIndexer: true })))
                    {
                        return $"indexer of '{member.DeclaringType}' does not exist";
                    }

                    continue;
                }

                if (!member.FieldOnly && !declaringType.GetMembers(member.Name).Any(symbol => symbol is IPropertySymbol))
                {
                    return $"property '{member.DeclaringType}.{member.Name}' does not exist";
                }

                // Compiler-generated backing fields (<Name>k__BackingField) of source types are not members. A field may
                // be declared by a base type of the member's type.
                if (member.Field != null && !member.Field.StartsWith("<", StringComparison.Ordinal)
                    && !SelfAndBaseTypes(declaringType).Any(type => type.GetMembers(member.Field).Any(symbol => symbol is IFieldSymbol)))
                {
                    return $"field '{member.DeclaringType}.{member.Field}' does not exist";
                }
            }
        }

        return null;
    }
}
