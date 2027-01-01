using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using System;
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
/// across all generated types, including method groups, operators, conversions, overrides and interface
/// implementations, and both parts of partial methods.
/// </para>
/// <para>
/// A method that assigns a property cannot be copied: properties with setters become <c>init</c>-only. Such a
/// method is blocked, and so is everything that calls it or is bound to it by dispatch (its overrides, the
/// declarations it overrides, interface members and implementations), and the other operator of a required
/// pair. Starting points that depend on a blocked method are listed in <see cref="Blocked"/> (RDCTX003).
/// Constructor bodies are not starting points: domain logic in constructors is pruned instead.
/// </para>
/// </summary>
internal sealed class MemberTransferPlan
{
    private static readonly (string, string)[] OperatorPairs =
    [
        ("op_Equality", "op_Inequality"),
        ("op_LessThan", "op_GreaterThan"),
        ("op_LessThanOrEqual", "op_GreaterThanOrEqual"),
        ("op_True", "op_False")
    ];

    private readonly HashSet<ITypeSymbol> _types;
    private readonly HashSet<IMethodSymbol> _transferred;
    private readonly Func<ITypeSymbol, bool> _keepsSetters;

    private MemberTransferPlan(HashSet<ITypeSymbol> types, HashSet<IMethodSymbol> transferred, IReadOnlyList<BlockedMember> blocked,
        Func<ITypeSymbol, bool> keepsSetters)
    {
        _keepsSetters = keepsSetters;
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
    /// cannot be copied either. Members the compiler declares (record equality, ...) are declared again.
    /// </summary>
    public bool IsRemoved(IMethodSymbol method)
    {
        if (method == null)
        {
            return false;
        }

        var normalized = Normalize(method);
        return IsTransferableKind(normalized)
               && !normalized.IsImplicitlyDeclared
               && normalized.ContainingType != null
               && _types.Contains(normalized.ContainingType.OriginalDefinition)
               && !_transferred.Contains(normalized);
    }

    /// <summary>
    /// Whether the readonly copy of <paramref name="property"/> has an <c>init</c> accessor where the original has a
    /// setter (not when setters are kept, see <see cref="EntityShape"/>). Such a property can only be assigned on <c>this</c>, directly in a constructor or init accessor.
    /// </summary>
    public bool BecomesInitOnly(IPropertySymbol property) =>
        property is { IsStatic: false, SetMethod: { IsInitOnly: false } }
        && !_keepsSetters(property.ContainingType)
        && _types.Contains(property.ContainingType.OriginalDefinition);

    /// <summary>
    /// Whether the readonly copy of <paramref name="type"/> can implement the external interface
    /// <paramref name="contract"/> (with rewritten type arguments): every member it requires is implemented by a
    /// copied method, a default interface method or the compiler, or by a get-only property (setters become init).
    /// </summary>
    public bool KeepsExternalInterface(INamedTypeSymbol type, INamedTypeSymbol contract)
    {
        foreach (var member in contract.AllInterfaces.Append(contract).SelectMany(i => i.GetMembers()).Where(m => m.IsAbstract && !m.IsStatic))
        {
            var implementation = type.FindImplementationForInterfaceMember(member);
            var implemented = implementation switch
            {
                IMethodSymbol { ContainingType.TypeKind: TypeKind.Interface } => true,
                IMethodSymbol { IsImplicitlyDeclared: true } => true,
                IMethodSymbol method => _types.Contains(method.ContainingType.OriginalDefinition) && IsTransferred(method),
                IPropertySymbol property => _types.Contains(property.ContainingType.OriginalDefinition)
                                            && (_keepsSetters(property.ContainingType) || member is IPropertySymbol { SetMethod: null or { IsInitOnly: true } }),
                IEventSymbol @event => _types.Contains(@event.ContainingType.OriginalDefinition),
                _ => false
            };
            if (!implemented)
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<INamedTypeSymbol> ExternalInterfaces(INamedTypeSymbol type, HashSet<ITypeSymbol> types) =>
        type.Interfaces.Where(contract => !types.Contains(contract.OriginalDefinition));

    private static IEnumerable<IMethodSymbol> ContractMethods(INamedTypeSymbol contract) =>
        contract.AllInterfaces.Append(contract).SelectMany(i => i.GetMembers()).OfType<IMethodSymbol>()
            .Where(method => method.IsAbstract && !method.IsStatic && method.MethodKind == MethodKind.Ordinary);

    /// <summary>Whether <paramref name="node"/> calls, references or converts through a method that is not copied.</summary>
    public bool ReferencesRemovedMethod(SyntaxNode node, SemanticModel semanticModel) =>
        node != null && ReferencedMethods(node, semanticModel).Any(IsRemoved);

    internal sealed class BlockedMember(ISymbol member, IMethodSymbol blockingMethod, Location location)
    {
        public ISymbol Member { get; } = member;
        public IMethodSymbol BlockingMethod { get; } = blockingMethod;
        public Location Location { get; } = location;
    }

    public static MemberTransferPlan Create(IEnumerable<ITypeSymbol> generatedTypes, IEnumerable<SyntaxNode> additionalRoots, Compilation compilation,
        Func<ITypeSymbol, bool> keepsSetters)
    {
        var types = new HashSet<ITypeSymbol>(generatedTypes.Select(type => type.OriginalDefinition), SymbolEqualityComparer.Default);
        var analysis = new Analysis(types, compilation, keepsSetters);

        var roots = new List<(ISymbol Member, SyntaxNode Syntax)>();
        var externalContracts = new List<List<IMethodSymbol>>();
        foreach (var type in types.OfType<INamedTypeSymbol>())
        {
            // Implementations of external interfaces (IEquatable<Order>, IComparable<Order>) keep the readonly type
            // implementing the contract. The implementations of one interface are copied or blocked together.
            foreach (var contract in ExternalInterfaces(type, types))
            {
                var implementations = ContractMethods(contract)
                    .Select(member => type.FindImplementationForInterfaceMember(member) as IMethodSymbol)
                    .Where(implementation => implementation != null
                                             && SymbolEqualityComparer.Default.Equals(implementation.ContainingType.OriginalDefinition, type))
                    .Select(Normalize)
                    .ToList();
                externalContracts.Add(implementations);
                roots.AddRange(implementations.SelectMany(implementation => analysis.Syntaxes(implementation)
                    .Select(syntax => ((ISymbol)implementation, syntax))));
            }

            foreach (var member in type.GetMembers().Where(member => !member.IsImplicitlyDeclared))
            {
                switch (member)
                {
                    case IPropertySymbol property:
                        roots.AddRange(property.DeclaringSyntaxReferences.Select(reference => ((ISymbol)property, reference.GetSyntax())));
                        break;
                    case IFieldSymbol field:
                        roots.AddRange(field.DeclaringSyntaxReferences.Select(reference => ((ISymbol)field, reference.GetSyntax())));
                        break;
                    case IMethodSymbol method when IsRootMethod(method):
                        roots.AddRange(analysis.Syntaxes(method).Select(syntax => ((ISymbol)Normalize(method), syntax)));
                        break;
                    case IMethodSymbol { MethodKind: MethodKind.StaticConstructor } staticConstructor:
                        // Static constructors initialize copied static data, like field initializers.
                        roots.AddRange(staticConstructor.DeclaringSyntaxReferences.Select(reference => ((ISymbol)staticConstructor, reference.GetSyntax())));
                        break;
                }
            }
        }

        roots.AddRange(additionalRoots.Select(syntax => ((ISymbol)null, syntax)));

        // Everything reachable from the starting points. The edges found on the way are kept: a method depends on
        // the methods it calls, on the methods bound to it by dispatch (copying only part of an override chain or
        // interface contract does not compile) and on the other operator of a pair the language requires.
        var candidates = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var dependencies = new Dictionary<IMethodSymbol, List<IMethodSymbol>>(SymbolEqualityComparer.Default);
        var rootReferences = new List<List<IMethodSymbol>>();
        var pending = new Queue<IMethodSymbol>();
        foreach (var (member, syntax) in roots)
        {
            if (member is IMethodSymbol rootMethod)
            {
                Enqueue(rootMethod);
            }

            var referenced = analysis.ReferencedGeneratedMethods(syntax).ToList();
            rootReferences.Add(referenced);
            foreach (var method in referenced)
            {
                Enqueue(method);
            }
        }

        while (pending.Count > 0)
        {
            var method = pending.Dequeue();
            var edges = analysis.RelatedMethods(method)
                .Concat(analysis.Syntaxes(method).SelectMany(analysis.ReferencedGeneratedMethods))
                .Concat(PairedOperators(method).Select(Normalize))
                .Distinct(SymbolEqualityComparer.Default)
                .Cast<IMethodSymbol>()
                .ToList();
            dependencies[method] = edges;
            foreach (var edge in edges)
            {
                Enqueue(edge);
            }
        }

        foreach (var contract in externalContracts)
        {
            foreach (var implementation in contract.Where(dependencies.ContainsKey))
            {
                dependencies[implementation].AddRange(contract.Where(other => !SymbolEqualityComparer.Default.Equals(other, implementation)));
            }
        }

        // Methods that assign properties whose setters become init are blocked, and so is everything that depends on them, transitively.
        var dependents = new Dictionary<IMethodSymbol, List<IMethodSymbol>>(SymbolEqualityComparer.Default);
        foreach (var pair in dependencies)
        {
            foreach (var dependency in pair.Value)
            {
                if (!dependents.TryGetValue(dependency, out var list))
                {
                    dependents[dependency] = list = [];
                }

                list.Add(pair.Key);
            }
        }

        var blockedBy = new Dictionary<IMethodSymbol, IMethodSymbol>(SymbolEqualityComparer.Default);
        var blockedQueue = new Queue<IMethodSymbol>();
        foreach (var method in candidates.Where(analysis.AssignsProperties))
        {
            blockedBy[method] = method;
            blockedQueue.Enqueue(method);
        }

        while (blockedQueue.Count > 0)
        {
            var method = blockedQueue.Dequeue();
            if (!dependents.TryGetValue(method, out var methodDependents))
            {
                continue;
            }

            foreach (var dependent in methodDependents.Where(dependent => !blockedBy.ContainsKey(dependent)))
            {
                blockedBy[dependent] = blockedBy[method];
                blockedQueue.Enqueue(dependent);
            }
        }

        var blocked = new List<BlockedMember>();
        for (var i = 0; i < roots.Count; i++)
        {
            var (member, syntax) = roots[i];
            var blocking = (member is IMethodSymbol method && blockedBy.TryGetValue(method, out var own) ? own : null)
                           ?? rootReferences[i].Where(blockedBy.ContainsKey).Select(m => blockedBy[m]).FirstOrDefault();
            if (blocking != null && (member == null || blocked.All(existing => !SymbolEqualityComparer.Default.Equals(existing.Member, member.OriginalDefinition))))
            {
                blocked.Add(new BlockedMember(member?.OriginalDefinition, blocking, GetLocation(member, syntax)));
            }
        }

        var transferred = new HashSet<IMethodSymbol>(candidates.Where(method => !blockedBy.ContainsKey(method)), SymbolEqualityComparer.Default);
        return new MemberTransferPlan(types, transferred, blocked, keepsSetters);

        void Enqueue(IMethodSymbol method)
        {
            // A method without source (an entity from another assembly) cannot be copied.
            var normalized = Normalize(method);
            if (IsTransferableKind(normalized)
                && !normalized.IsImplicitlyDeclared
                && normalized.DeclaringSyntaxReferences.Length > 0
                && normalized.ContainingType != null
                && types.Contains(normalized.ContainingType.OriginalDefinition)
                && candidates.Add(normalized))
            {
                pending.Enqueue(normalized);
            }
        }

        IEnumerable<IMethodSymbol> PairedOperators(IMethodSymbol method)
        {
            foreach (var (first, second) in OperatorPairs)
            {
                var partnerName = method.Name == first ? second : method.Name == second ? first : null;
                if (partnerName == null)
                {
                    continue;
                }

                foreach (var partner in method.ContainingType.GetMembers(partnerName).OfType<IMethodSymbol>()
                             .Where(partner => partner.Parameters.Select(p => p.Type)
                                 .SequenceEqual(method.Parameters.Select(p => p.Type), SymbolEqualityComparer.Default)))
                {
                    yield return partner;
                }
            }
        }
    }

    /// <summary>
    /// All methods that <paramref name="node"/> calls or refers to: invocations, method groups, operators,
    /// conversions (implicit too), increments and compound assignments, including inside lambdas.
    /// </summary>
    public static IEnumerable<IMethodSymbol> ReferencedMethods(SyntaxNode node, SemanticModel semanticModel)
    {
        foreach (var operation in Operations(node, semanticModel))
        {
            foreach (var descendant in operation.DescendantsAndSelf())
            {
                var method = descendant switch
                {
                    IInvocationOperation invocation => invocation.TargetMethod,
                    IMethodReferenceOperation reference => reference.Method,
                    IBinaryOperation binary => binary.OperatorMethod,
                    IUnaryOperation unary => unary.OperatorMethod,
                    IConversionOperation conversion => conversion.OperatorMethod,
                    IIncrementOrDecrementOperation increment => increment.OperatorMethod,
                    ICompoundAssignmentOperation compound => compound.OperatorMethod,
                    _ => null
                };

                if (method != null)
                {
                    yield return Normalize(method);
                }

                if (descendant is IRecursivePatternOperation { DeconstructSymbol: IMethodSymbol deconstruct })
                {
                    yield return Normalize(deconstruct);
                }

                // A call through an interface on a known receiver type also runs that type's implementation:
                // ((IEquatable<Order>)this).Equals(other) depends on Order's IEquatable<Order>.Equals.
                if (descendant is IInvocationOperation { TargetMethod.ContainingType.TypeKind: TypeKind.Interface } interfaceCall
                    && StripConversions(interfaceCall.Instance)?.Type is INamedTypeSymbol { TypeKind: not TypeKind.Interface } receiverType
                    && receiverType.FindImplementationForInterfaceMember(interfaceCall.TargetMethod) is IMethodSymbol implementation)
                {
                    yield return Normalize(implementation);
                }
            }
        }

        // Methods the compiler calls by pattern, which are not invocations in the operation tree.
        foreach (var syntax in node.DescendantNodesAndSelf())
        {
            foreach (var method in PatternMethods(syntax, semanticModel))
            {
                yield return Normalize(method);
            }
        }
    }

    private static IOperation StripConversions(IOperation operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }

    /// <summary><c>Deconstruct</c>, <c>GetEnumerator</c>/<c>MoveNext</c>/<c>Current</c>, <c>GetAwaiter</c>/<c>GetResult</c>.</summary>
    private static IEnumerable<IMethodSymbol> PatternMethods(SyntaxNode syntax, SemanticModel semanticModel)
    {
        if (syntax is AssignmentExpressionSyntax { Left: TupleExpressionSyntax or DeclarationExpressionSyntax } or ForEachVariableStatementSyntax)
        {
            var pending = new Stack<DeconstructionInfo>();
            pending.Push(syntax is AssignmentExpressionSyntax assignment
                ? semanticModel.GetDeconstructionInfo(assignment)
                : semanticModel.GetDeconstructionInfo((ForEachVariableStatementSyntax)syntax));
            while (pending.Count > 0)
            {
                var info = pending.Pop();
                if (info.Method != null)
                {
                    yield return info.Method;
                }

                foreach (var nested in info.Nested)
                {
                    pending.Push(nested);
                }
            }
        }

        if (syntax is CommonForEachStatementSyntax forEach)
        {
            var info = semanticModel.GetForEachStatementInfo(forEach);
            foreach (var method in new[] { info.GetEnumeratorMethod, info.MoveNextMethod, info.CurrentProperty?.GetMethod, info.DisposeMethod })
            {
                if (method != null)
                {
                    yield return method;
                }
            }
        }

        if (syntax is AwaitExpressionSyntax awaitExpression)
        {
            var info = semanticModel.GetAwaitExpressionInfo(awaitExpression);
            foreach (var method in new[] { info.GetAwaiterMethod, info.GetResultMethod, info.IsCompletedProperty?.GetMethod })
            {
                if (method != null)
                {
                    yield return method;
                }
            }
        }
    }

    /// <summary>The operations of the executable code in <paramref name="node"/>: bodies, initializers, statements.</summary>
    public static IEnumerable<IOperation> Operations(SyntaxNode node, SemanticModel semanticModel)
    {
        foreach (var region in ExecutableRegions(node))
        {
            var operation = semanticModel.GetOperation(region) ?? region switch
            {
                ArrowExpressionClauseSyntax arrow => semanticModel.GetOperation(arrow.Expression),
                EqualsValueClauseSyntax equalsValue => semanticModel.GetOperation(equalsValue.Value),
                _ => null
            };

            if (operation != null)
            {
                yield return operation;
            }
        }
    }

    private static IEnumerable<SyntaxNode> ExecutableRegions(SyntaxNode node)
    {
        if (node is StatementSyntax or ArrowExpressionClauseSyntax or EqualsValueClauseSyntax or ConstructorInitializerSyntax
            or ExpressionSyntax and not TypeSyntax)
        {
            yield return node;
            yield break;
        }

        foreach (var child in node.ChildNodes())
        {
            foreach (var region in ExecutableRegions(child))
            {
                yield return region;
            }
        }
    }

    /// <summary>
    /// The members an assignment-like operation writes: simple, compound and null-coalescing assignments,
    /// increments and (nested) deconstructions. Member assignments of object and <c>with</c> initializers are
    /// not included: they are allowed on <c>init</c> accessors.
    /// </summary>
    public static IEnumerable<IOperation> AssignmentTargets(IOperation operation)
    {
        switch (operation)
        {
            case ISimpleAssignmentOperation simple when simple.Parent is not IObjectOrCollectionInitializerOperation:
                return [simple.Target];
            case ICompoundAssignmentOperation compound:
                return [compound.Target];
            case ICoalesceAssignmentOperation coalesce:
                return [coalesce.Target];
            case IIncrementOrDecrementOperation increment:
                return [increment.Target];
            case IDeconstructionAssignmentOperation deconstruction:
                return Flatten(deconstruction.Target);
            default:
                return [];
        }

        static IEnumerable<IOperation> Flatten(IOperation target) =>
            target is ITupleOperation tuple ? tuple.Elements.SelectMany(Flatten) : [target];
    }

    private static Location GetLocation(ISymbol member, SyntaxNode syntax) =>
        syntax switch
        {
            PropertyDeclarationSyntax property => property.Identifier.GetLocation(),
            MethodDeclarationSyntax method => method.Identifier.GetLocation(),
            OperatorDeclarationSyntax @operator => @operator.OperatorToken.GetLocation(),
            ConversionOperatorDeclarationSyntax conversion => conversion.Type.GetLocation(),
            _ => member?.Locations.FirstOrDefault() ?? syntax.GetLocation()
        };

    private static bool IsRootMethod(IMethodSymbol method) =>
        method.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion
        || method.IsOverride && method.Name is "Equals" or "GetHashCode" or "ToString";

    private static bool IsTransferableKind(IMethodSymbol method) =>
        method.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation
            or MethodKind.UserDefinedOperator or MethodKind.Conversion;

    /// <summary>One symbol per method: extension calls, constructed generics and both parts of a partial method.</summary>
    private static IMethodSymbol Normalize(IMethodSymbol method)
    {
        method = (method.ReducedFrom ?? method).OriginalDefinition;
        return (method.PartialDefinitionPart ?? method).OriginalDefinition;
    }

    private sealed class Analysis(HashSet<ITypeSymbol> types, Compilation compilation, Func<ITypeSymbol, bool> keepsSetters)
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

        /// <summary>The declarations of a method, including the implementation part of a partial method.</summary>
        public IEnumerable<SyntaxNode> Syntaxes(IMethodSymbol method)
        {
            var parts = method.PartialImplementationPart is { } implementation ? new[] { method, implementation } : new[] { method };
            return parts.SelectMany(part => part.DeclaringSyntaxReferences).Select(reference => reference.GetSyntax()).Distinct();
        }

        public IEnumerable<IMethodSymbol> ReferencedGeneratedMethods(SyntaxNode syntax) =>
            ReferencedMethods(syntax, Model(syntax.SyntaxTree))
                .Where(method => IsTransferableKind(method)
                                 && method.ContainingType != null
                                 && types.Contains(method.ContainingType.OriginalDefinition));

        /// <summary>
        /// Methods bound to <paramref name="method"/> by dispatch: the declarations it overrides, its overrides,
        /// the interface members it implements and, for an interface member, its implementations. Each needs the
        /// others to compile, and a call to one may run another.
        /// </summary>
        public IEnumerable<IMethodSymbol> RelatedMethods(IMethodSymbol method)
        {
            for (var overridden = method.OverriddenMethod; overridden != null; overridden = overridden.OverriddenMethod)
            {
                yield return Normalize(overridden);
            }

            foreach (var implemented in method.ExplicitInterfaceImplementations)
            {
                yield return Normalize(implemented);
            }

            var containingType = method.ContainingType;
            if (containingType != null && containingType.TypeKind != TypeKind.Interface)
            {
                foreach (var interfaceMember in containingType.AllInterfaces.SelectMany(i => i.GetMembers(method.Name)).OfType<IMethodSymbol>())
                {
                    if (containingType.FindImplementationForInterfaceMember(interfaceMember) is IMethodSymbol implementation
                        && SymbolEqualityComparer.Default.Equals(Normalize(implementation), method))
                    {
                        yield return Normalize(interfaceMember);
                    }
                }
            }

            var isInterfaceMethod = containingType?.TypeKind == TypeKind.Interface;
            if (!method.IsVirtual && !method.IsAbstract && !method.IsOverride && !isInterfaceMethod)
            {
                yield break;
            }

            foreach (var type in types.OfType<INamedTypeSymbol>().Where(type => type.TypeKind != TypeKind.Interface))
            {
                if (isInterfaceMethod)
                {
                    // Every construction of a generic interface (IValue<int>, IValue<string>) has its implementation.
                    foreach (var constructedInterface in type.AllInterfaces.Where(i =>
                                 SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, containingType.OriginalDefinition)))
                    {
                        var constructedMember = constructedInterface.GetMembers(method.Name)
                            .FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, method));
                        if (constructedMember != null && type.FindImplementationForInterfaceMember(constructedMember) is IMethodSymbol implementation)
                        {
                            yield return Normalize(implementation);
                        }
                    }

                    continue;
                }

                foreach (var candidate in type.GetMembers(method.Name).OfType<IMethodSymbol>().Where(m => m.IsOverride))
                {
                    for (var overridden = candidate.OverriddenMethod; overridden != null; overridden = overridden.OverriddenMethod)
                    {
                        if (SymbolEqualityComparer.Default.Equals(Normalize(overridden), method))
                        {
                            yield return Normalize(candidate);
                            break;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Whether the method writes a property of a generated type that has a setter: setters become <c>init</c>
        /// accessors (unless the type keeps them), which a method cannot call. Object and <c>with</c> initializers are fine.
        /// </summary>
        public bool AssignsProperties(IMethodSymbol method)
        {
            foreach (var syntax in Syntaxes(method))
            {
                foreach (var operation in Operations(syntax, Model(syntax.SyntaxTree)).SelectMany(o => o.DescendantsAndSelf()))
                {
                    if (AssignmentTargets(operation).Any(target =>
                            target is IPropertyReferenceOperation { Property.SetMethod: { IsInitOnly: false } } reference
                            && types.Contains(reference.Property.ContainingType.OriginalDefinition)
                            && !keepsSetters(reference.Property.ContainingType)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
