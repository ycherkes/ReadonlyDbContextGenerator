using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;

namespace ReadonlyDbContextGenerator;

/// <summary>
/// Decides which methods of the generated (readonly) types are copied.
/// <para>
/// A readonly entity carries data, not behaviour, so methods are not copied by default. A method is copied when
/// something that stays in a readonly type needs it: property accessors and initializers, field initializers,
/// operators, overrides of <c>Equals</c>, <c>GetHashCode</c> and <c>ToString</c>, and code of the readonly contexts
/// and configurations (for example <c>OrderStatus.FromValue</c> inside <c>HasConversion</c>). Calls are followed
/// across all generated types, including overrides and interface implementations.
/// </para>
/// <para>
/// A method that assigns a property cannot be copied: properties with setters become <c>init</c>-only. Members
/// that depend on such a method are "blocked" and get special treatment by the generator (see <see cref="Blocked"/>).
/// Constructor bodies are not starting points: domain logic in constructors is pruned instead.
/// </para>
/// </summary>
internal sealed class MemberTransferPlan
{
    private readonly HashSet<ITypeSymbol> _types;
    private readonly HashSet<IMethodSymbol> _transferred;

    private MemberTransferPlan(HashSet<ITypeSymbol> types, HashSet<IMethodSymbol> transferred, IReadOnlyList<BlockedMember> blocked)
    {
        _types = types;
        _transferred = transferred;
        Blocked = blocked;
    }

    /// <summary>Starting points that depend on a method which assigns properties, with that method.</summary>
    public IReadOnlyList<BlockedMember> Blocked { get; }

    /// <summary>Whether a method declared in a generated type is copied to it.</summary>
    public bool IsTransferred(IMethodSymbol method) =>
        method != null && _transferred.Contains(Normalize(method));

    /// <summary>
    /// Whether <paramref name="method"/> belongs to a generated type but is not copied, so code that calls it
    /// cannot be copied either.
    /// </summary>
    public bool IsRemoved(IMethodSymbol method)
    {
        if (method == null)
        {
            return false;
        }

        var normalized = Normalize(method);
        return normalized.MethodKind == MethodKind.Ordinary
               && normalized.ContainingType != null
               && _types.Contains(normalized.ContainingType.OriginalDefinition)
               && !_transferred.Contains(normalized);
    }

    public BlockedMember FindBlocked(ISymbol member) =>
        Blocked.FirstOrDefault(blocked => SymbolEqualityComparer.Default.Equals(blocked.Member, member.OriginalDefinition));

    internal sealed class BlockedMember(ISymbol member, IMethodSymbol blockingMethod, Location location)
    {
        public ISymbol Member { get; } = member;
        public IMethodSymbol BlockingMethod { get; } = blockingMethod;
        public Location Location { get; } = location;
    }

    public static MemberTransferPlan Create(IEnumerable<ITypeSymbol> generatedTypes, IEnumerable<SyntaxNode> additionalRoots, Compilation compilation)
    {
        var types = new HashSet<ITypeSymbol>(generatedTypes.Select(type => type.OriginalDefinition), SymbolEqualityComparer.Default);
        var analysis = new Analysis(types, compilation);

        var roots = new List<(ISymbol Member, SyntaxNode Syntax)>();
        foreach (var type in types.OfType<INamedTypeSymbol>())
        {
            foreach (var member in type.GetMembers())
            {
                switch (member)
                {
                    case IPropertySymbol property:
                        roots.AddRange(property.DeclaringSyntaxReferences.Select(reference => ((ISymbol)property, reference.GetSyntax())));
                        break;
                    case IFieldSymbol field:
                        roots.AddRange(field.DeclaringSyntaxReferences.Select(reference => ((ISymbol)field, reference.GetSyntax())));
                        break;
                    case IMethodSymbol method when IsRootMethod(method) && !method.IsImplicitlyDeclared:
                        roots.AddRange(method.DeclaringSyntaxReferences.Select(reference => ((ISymbol)method, reference.GetSyntax())));
                        break;
                }
            }
        }

        roots.AddRange(additionalRoots.Select(syntax => ((ISymbol)null, syntax)));

        // Everything reachable from the starting points.
        var candidates = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var pending = new Queue<IMethodSymbol>();
        foreach (var (member, syntax) in roots)
        {
            if (member is IMethodSymbol rootMethod)
            {
                Enqueue(rootMethod);
            }

            foreach (var method in analysis.ReferencedMethods(syntax))
            {
                Enqueue(method);
            }
        }

        while (pending.Count > 0)
        {
            var method = pending.Dequeue();
            foreach (var related in analysis.RelatedMethods(method))
            {
                Enqueue(related);
            }

            foreach (var syntax in method.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax()))
            {
                foreach (var referenced in analysis.ReferencedMethods(syntax))
                {
                    Enqueue(referenced);
                }
            }
        }

        // Methods that assign properties, and everything that depends on them, cannot be copied.
        var blockedMethods = new Dictionary<IMethodSymbol, IMethodSymbol>(SymbolEqualityComparer.Default);
        foreach (var method in candidates.Where(method => method.MethodKind == MethodKind.Ordinary && analysis.AssignsProperties(method)))
        {
            blockedMethods[method] = method;
        }

        bool changed;
        do
        {
            changed = false;
            foreach (var method in candidates.Where(method => !blockedMethods.ContainsKey(method)))
            {
                var blocking = method.DeclaringSyntaxReferences
                    .SelectMany(reference => analysis.ReferencedMethods(reference.GetSyntax()))
                    .FirstOrDefault(blockedMethods.ContainsKey);
                if (blocking != null)
                {
                    blockedMethods[method] = blockedMethods[blocking];
                    changed = true;
                }
            }
        }
        while (changed);

        var blocked = new List<BlockedMember>();
        foreach (var (member, syntax) in roots)
        {
            var blocking = (member is IMethodSymbol method && blockedMethods.TryGetValue(method, out var own) ? own : null)
                           ?? analysis.ReferencedMethods(syntax).Where(blockedMethods.ContainsKey).Select(m => blockedMethods[m]).FirstOrDefault();
            if (blocking != null && blocked.All(existing => !SymbolEqualityComparer.Default.Equals(existing.Member, member) || member == null))
            {
                blocked.Add(new BlockedMember(member?.OriginalDefinition, blocking, GetLocation(member, syntax)));
            }
        }

        var transferred = new HashSet<IMethodSymbol>(candidates.Where(method => !blockedMethods.ContainsKey(method)), SymbolEqualityComparer.Default);
        return new MemberTransferPlan(types, transferred, blocked);

        void Enqueue(IMethodSymbol method)
        {
            // Members the compiler declares (record Equals, ToString, ...) are declared again for the readonly type.
            var normalized = Normalize(method);
            if (!normalized.IsImplicitlyDeclared
                && normalized.ContainingType != null
                && types.Contains(normalized.ContainingType.OriginalDefinition)
                && candidates.Add(normalized))
            {
                pending.Enqueue(normalized);
            }
        }
    }

    private static Location GetLocation(ISymbol member, SyntaxNode syntax) =>
        syntax switch
        {
            PropertyDeclarationSyntax property => property.Identifier.GetLocation(),
            MethodDeclarationSyntax method => method.Identifier.GetLocation(),
            OperatorDeclarationSyntax @operator => @operator.OperatorToken.GetLocation(),
            _ => member?.Locations.FirstOrDefault() ?? syntax.GetLocation()
        };

    private static bool IsRootMethod(IMethodSymbol method) =>
        method.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion
        || method.IsOverride && method.Name is "Equals" or "GetHashCode" or "ToString";

    private static IMethodSymbol Normalize(IMethodSymbol method) => (method.ReducedFrom ?? method).OriginalDefinition;

    private sealed class Analysis(HashSet<ITypeSymbol> types, Compilation compilation)
    {
        private readonly Dictionary<SyntaxTree, SemanticModel> _models = new();

        private SemanticModel Model(SyntaxTree tree)
        {
            if (!_models.TryGetValue(tree, out var model))
            {
                model = compilation.GetSemanticModel(tree);
                _models[tree] = model;
            }

            return model;
        }

        /// <summary>Methods of generated types that <paramref name="syntax"/> calls or refers to.</summary>
        public IEnumerable<IMethodSymbol> ReferencedMethods(SyntaxNode syntax)
        {
            var model = Model(syntax.SyntaxTree);
            foreach (var node in syntax.DescendantNodesAndSelf())
            {
                ISymbol symbol = node switch
                {
                    SimpleNameSyntax name => model.GetSymbolInfo(name).Symbol,
                    BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or CastExpressionSyntax
                        => model.GetSymbolInfo(node).Symbol,
                    _ => null
                };

                if (symbol is IMethodSymbol method)
                {
                    var normalized = Normalize(method);
                    if (normalized.ContainingType != null && types.Contains(normalized.ContainingType.OriginalDefinition))
                    {
                        yield return normalized;
                    }
                }
            }
        }

        /// <summary>
        /// Methods that must be copied together with <paramref name="method"/>: the declarations it overrides
        /// (an override needs its base), its overrides (a virtual call may reach any of them) and, for an
        /// interface method, its implementations.
        /// </summary>
        public IEnumerable<IMethodSymbol> RelatedMethods(IMethodSymbol method)
        {
            for (var overridden = method.OverriddenMethod; overridden != null; overridden = overridden.OverriddenMethod)
            {
                yield return overridden;
            }

            var isInterfaceMethod = method.ContainingType?.TypeKind == TypeKind.Interface;
            if (!method.IsVirtual && !method.IsAbstract && !method.IsOverride && !isInterfaceMethod)
            {
                yield break;
            }

            foreach (var type in types.OfType<INamedTypeSymbol>())
            {
                if (isInterfaceMethod)
                {
                    if (type.TypeKind != TypeKind.Interface
                        && type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, method.ContainingType.OriginalDefinition))
                        && type.FindImplementationForInterfaceMember(FindConstructed(type, method)) is IMethodSymbol implementation)
                    {
                        yield return implementation;
                    }

                    continue;
                }

                foreach (var candidate in type.GetMembers(method.Name).OfType<IMethodSymbol>().Where(m => m.IsOverride))
                {
                    for (var overridden = candidate.OverriddenMethod; overridden != null; overridden = overridden.OverriddenMethod)
                    {
                        if (SymbolEqualityComparer.Default.Equals(overridden.OriginalDefinition, method))
                        {
                            yield return candidate;
                            break;
                        }
                    }
                }
            }
        }

        private static ISymbol FindConstructed(INamedTypeSymbol type, IMethodSymbol interfaceMethod)
        {
            var constructedInterface = type.AllInterfaces.First(i =>
                SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, interfaceMethod.ContainingType.OriginalDefinition));
            return constructedInterface.GetMembers(interfaceMethod.Name)
                .FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, interfaceMethod)) ?? interfaceMethod;
        }

        /// <summary>
        /// Whether the method assigns (or increments) a property of a generated type that has a setter: setters
        /// become <c>init</c> accessors, which a method cannot call. Object and <c>with</c> initializers are fine.
        /// </summary>
        public bool AssignsProperties(IMethodSymbol method)
        {
            foreach (var syntax in method.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax()))
            {
                var model = Model(syntax.SyntaxTree);
                foreach (var node in syntax.DescendantNodes())
                {
                    var targets = node switch
                    {
                        AssignmentExpressionSyntax assignment when assignment.Parent is not InitializerExpressionSyntax
                            => assignment.Left is TupleExpressionSyntax tuple
                                ? tuple.Arguments.Select(argument => argument.Expression)
                                : [assignment.Left],
                        PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression)
                            => [prefix.Operand],
                        PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression)
                            => [postfix.Operand],
                        _ => []
                    };

                    if (targets.Any(target => model.GetSymbolInfo(target).Symbol is IPropertySymbol { SetMethod: { IsInitOnly: false } } property
                                              && types.Contains(property.ContainingType.OriginalDefinition)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
