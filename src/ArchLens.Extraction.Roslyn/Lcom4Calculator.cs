using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ArchLens.Extraction.Roslyn;

/// <summary>
/// Computes LCOM4 (Lack of Cohesion of Methods 4, Hitz &amp; Montazeri 1995) for a type.
/// Connects instance methods that share instance state (fields, properties, events, primary ctor params,
/// inherited accessible state, or transitively backed properties) or directly call each other.
/// Values: 0 = no instance methods, 1 = cohesive, &gt;= 2 = candidate for splitting.
/// </summary>
public static class Lcom4Calculator
{
    public static int Calculate(INamedTypeSymbol type, Func<SyntaxTree, SemanticModel> getSemanticModel, bool includeGenerated = false) =>
        CalculateWithClusters(type, getSemanticModel, includeGenerated).Lcom4;

    public static (int Lcom4, IReadOnlyList<IReadOnlyList<string>> Clusters) CalculateWithClusters(
        INamedTypeSymbol type,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated = false)
    {
        if (IsUnsupportedLcomType(type))
        {
            return (0, []);
        }

        var (methods, totalDeclaredInstanceMethods) = CollectInstanceMethods(type, includeGenerated);
        if (methods.Count <= 1)
        {
            var single = methods.Count == 0 && totalDeclaredInstanceMethods > 0 ? 1 : methods.Count;
            return (single, []);
        }

        var (instanceState, hasStoredInstanceState) = CollectInstanceState(type);
        if (instanceState.Count == 0 || !hasStoredInstanceState)
        {
            // Stateless types (e.g. pure delegating adapters/services with no own or inherited stored state,
            // even if they expose constant/computed expression-bodied properties) have no disjoint state clusters to split.
            return (1, []);
        }

        var methodIndices = BuildMethodIndexMap(methods);
        var inheritedBaseMethods = CollectInheritedInstanceMethods(type);
        var (propertyUnderlyingState, propertyCalledMethods, fieldPrimaryCtorLinks) =
            CollectMemberLinks(type, instanceState, methodIndices, getSemanticModel, includeGenerated);

        var dsu = new DisjointSet(methods.Count);
        var stateToMethods = new Dictionary<ISymbol, List<int>>(SymbolEqualityComparer.Default);

        // Computed properties with hand-written bodies act as cohesive connectors between the state they read
        // and the instance methods they invoke.
        RecordPropertyCalledMethods(propertyCalledMethods, propertyUnderlyingState, stateToMethods);

        for (var methodIdx = 0; methodIdx < methods.Count; methodIdx++)
        {
            AnalyzeMethodReferences(
                type, methods[methodIdx], methodIdx, methodIndices,
                instanceState, inheritedBaseMethods, propertyUnderlyingState, propertyCalledMethods,
                fieldPrimaryCtorLinks, getSemanticModel, dsu, stateToMethods, includeGenerated);
        }

        UnionStateAccessors(dsu, stateToMethods);

        var lcom4 = dsu.CountComponents();
        if (lcom4 < 2)
        {
            return (lcom4, []);
        }

        var clusters = BuildDeterministicClusters(dsu.Find, methods.Count, i => methods[i].Name);
        return (lcom4, clusters);
    }

    private static bool IsUnsupportedLcomType(INamedTypeSymbol type) =>
        type.IsStatic ||
        type.TypeKind is Microsoft.CodeAnalysis.TypeKind.Interface or Microsoft.CodeAnalysis.TypeKind.Enum or Microsoft.CodeAnalysis.TypeKind.Delegate;

    private static void RecordPropertyCalledMethods(
        Dictionary<ISymbol, List<int>> propertyCalledMethods,
        Dictionary<ISymbol, List<ISymbol>> propertyUnderlyingState,
        Dictionary<ISymbol, List<int>> stateToMethods)
    {
        foreach (var (propSym, calledMethods) in propertyCalledMethods)
        {
            foreach (var calledIdx in calledMethods)
            {
                RecordStateAccess(stateToMethods, propSym, calledIdx);
                if (propertyUnderlyingState.TryGetValue(propSym, out var underlying))
                {
                    foreach (var backing in underlying)
                    {
                        RecordStateAccess(stateToMethods, backing, calledIdx);
                    }
                }
            }
        }
    }

    private static void UnionStateAccessors(DisjointSet dsu, Dictionary<ISymbol, List<int>> stateToMethods)
    {
        foreach (var accessors in stateToMethods.Values)
        {
            for (var i = 1; i < accessors.Count; i++)
            {
                dsu.Union(accessors[0], accessors[i]);
            }
        }
    }

    private static (List<IMethodSymbol> NonTrivial, int TotalDeclared) CollectInstanceMethods(INamedTypeSymbol type, bool includeGenerated)
    {
        var result = new List<IMethodSymbol>();
        var totalDeclared = 0;
        foreach (var m in type.GetMembers().OfType<IMethodSymbol>())
        {
            var impl = GetCandidateInstanceMethod(m, includeGenerated);
            if (impl is null)
            {
                continue;
            }

            totalDeclared++;
            if (IsTrivialNoOpMethod(impl))
            {
                continue;
            }

            result.Add(impl);
        }
        return (result, totalDeclared);
    }

    private static IMethodSymbol? GetCandidateInstanceMethod(IMethodSymbol m, bool includeGenerated)
    {
        if (m.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation))
        {
            return null;
        }
        if (m.IsStatic || m.IsAbstract || m.IsExtern || m.IsImplicitlyDeclared)
        {
            return null;
        }

        if (m.PartialDefinitionPart is null && m.PartialImplementationPart is null &&
            m.DeclaringSyntaxReferences.All(r => r.GetSyntax() is MethodDeclarationSyntax { Body: null, ExpressionBody: null }))
        {
            return null;
        }

        var impl = m.PartialImplementationPart ?? m;
        if (impl.DeclaringSyntaxReferences.Length == 0)
        {
            return null;
        }

        if (!includeGenerated && IsGeneratedInstanceMethod(impl))
        {
            return null;
        }

        return impl;
    }

    private static bool IsGeneratedInstanceMethod(IMethodSymbol impl) =>
        impl.DeclaringSyntaxReferences.All(r =>
            GeneratedCodeClassifier.IsGeneratedSyntaxTree(r.SyntaxTree) ||
            GeneratedCodeClassifier.IsGeneratedSyntaxNode(r.GetSyntax()));

    public static int CalculateWithRazorCodeBlock(
        INamedTypeSymbol type,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated,
        IReadOnlyList<(string Name, IReadOnlySet<string> Uses)> razorMethods,
        IReadOnlySet<string> razorFieldsAndProps) =>
        CalculateWithRazorCodeBlockAndClusters(type, getSemanticModel, includeGenerated, razorMethods, razorFieldsAndProps).Lcom4;

    public static (int Lcom4, IReadOnlyList<IReadOnlyList<string>> Clusters) CalculateWithRazorCodeBlockAndClusters(
        INamedTypeSymbol type,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated,
        IReadOnlyList<(string Name, IReadOnlySet<string> Uses)> razorMethods,
        IReadOnlySet<string> razorFieldsAndProps)
    {
        if (razorMethods.Count == 0 && razorFieldsAndProps.Count == 0)
        {
            return CalculateWithClusters(type, getSemanticModel, includeGenerated);
        }

        if (IsUnsupportedLcomType(type))
        {
            return (0, []);
        }

        var (csharpMethods, totalDeclaredCsharp) = CollectInstanceMethods(type, includeGenerated);
        var csharpMethodNames = csharpMethods.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        var extraRazorMethods = razorMethods
            .Where(rm => !csharpMethodNames.Contains(rm.Name))
            .ToList();

        var totalMethodCount = csharpMethods.Count + extraRazorMethods.Count;
        if (totalMethodCount <= 1)
        {
            var single = totalMethodCount == 0 && totalDeclaredCsharp > 0 ? 1 : totalMethodCount;
            return (single, []);
        }

        var (instanceState, hasStoredInstanceState) = CollectInstanceState(type);
        var allStateNames = new HashSet<string>(razorFieldsAndProps, StringComparer.Ordinal);
        foreach (var s in instanceState)
        {
            allStateNames.Add(s.Name);
        }

        var hasAnyStoredState = hasStoredInstanceState || razorFieldsAndProps.Count > 0;
        if (allStateNames.Count == 0 || !hasAnyStoredState)
        {
            return (1, []);
        }

        var dsu = new DisjointSet(totalMethodCount);
        var stateNameToMethods = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var methodNameToIndices = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        RegisterMethodNames(csharpMethods, extraRazorMethods, methodNameToIndices);

        // First run exact Roslyn analysis for C# partial methods
        var methodIndices = BuildMethodIndexMap(csharpMethods);
        var inheritedBaseMethods = CollectInheritedInstanceMethods(type);
        var (propertyUnderlyingState, propertyCalledMethods, fieldPrimaryCtorLinks) =
            CollectMemberLinks(type, instanceState, methodIndices, getSemanticModel, includeGenerated);
        var stateToMethods = new Dictionary<ISymbol, List<int>>(SymbolEqualityComparer.Default);
        RecordPropertyCalledMethods(propertyCalledMethods, propertyUnderlyingState, stateToMethods);

        AnalyzeCsharpMethodsAndRazorReferences(
            type, csharpMethods, methodIndices, instanceState, inheritedBaseMethods,
            propertyUnderlyingState, propertyCalledMethods, fieldPrimaryCtorLinks, getSemanticModel,
            dsu, stateToMethods, includeGenerated, allStateNames, methodNameToIndices, stateNameToMethods);

        RegisterCsharpStateAccesses(stateToMethods, dsu, stateNameToMethods);
        ConnectRazorMethodUses(extraRazorMethods, csharpMethods.Count, allStateNames, methodNameToIndices, stateNameToMethods, dsu);
        UnionStateNameAccessors(dsu, stateNameToMethods);

        var lcom4 = dsu.CountComponents();
        if (lcom4 < 2)
        {
            return (lcom4, []);
        }

        var clusters = BuildDeterministicClusters(
            dsu.Find,
            totalMethodCount,
            i => i < csharpMethods.Count ? csharpMethods[i].Name : extraRazorMethods[i - csharpMethods.Count].Name);
        return (lcom4, clusters);
    }

    private static void AddIndexForName(Dictionary<string, List<int>> map, string name, int idx)
    {
        if (!map.TryGetValue(name, out var list))
        {
            list = [];
            map[name] = list;
        }
        list.Add(idx);
    }

    private static void RegisterMethodNames(
        List<IMethodSymbol> csharpMethods,
        List<(string Name, IReadOnlySet<string> Uses)> extraRazorMethods,
        Dictionary<string, List<int>> methodNameToIndices)
    {
        for (var i = 0; i < csharpMethods.Count; i++)
        {
            AddIndexForName(methodNameToIndices, csharpMethods[i].Name, i);
        }
        for (var i = 0; i < extraRazorMethods.Count; i++)
        {
            AddIndexForName(methodNameToIndices, extraRazorMethods[i].Name, csharpMethods.Count + i);
        }
    }

    private static void AnalyzeCsharpMethodsAndRazorReferences(
        INamedTypeSymbol type,
        List<IMethodSymbol> csharpMethods,
        Dictionary<ISymbol, int> methodIndices,
        HashSet<ISymbol> instanceState,
        HashSet<ISymbol> inheritedBaseMethods,
        Dictionary<ISymbol, List<ISymbol>> propertyUnderlyingState,
        Dictionary<ISymbol, List<int>> propertyCalledMethods,
        Dictionary<ISymbol, List<ISymbol>> fieldPrimaryCtorLinks,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        DisjointSet dsu,
        Dictionary<ISymbol, List<int>> stateToMethods,
        bool includeGenerated,
        HashSet<string> allStateNames,
        Dictionary<string, List<int>> methodNameToIndices,
        Dictionary<string, List<int>> stateNameToMethods)
    {
        for (var methodIdx = 0; methodIdx < csharpMethods.Count; methodIdx++)
        {
            AnalyzeMethodReferences(
                type, csharpMethods[methodIdx], methodIdx, methodIndices,
                instanceState, inheritedBaseMethods, propertyUnderlyingState, propertyCalledMethods,
                fieldPrimaryCtorLinks, getSemanticModel, dsu, stateToMethods, includeGenerated);

            // Also capture syntactic references from C# partial methods into @code fields/methods
            foreach (var syntaxRef in csharpMethods[methodIdx].DeclaringSyntaxReferences)
            {
                if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree)) continue;
                var syntax = syntaxRef.GetSyntax();
                foreach (var id in syntax.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    var text = id.Identifier.ValueText;
                    if (allStateNames.Contains(text))
                    {
                        AddIndexForName(stateNameToMethods, text, methodIdx);
                    }
                    if (methodNameToIndices.TryGetValue(text, out var targets))
                    {
                        foreach (var t in targets) dsu.Union(methodIdx, t);
                    }
                }
            }
        }
    }

    private static void RegisterCsharpStateAccesses(
        Dictionary<ISymbol, List<int>> stateToMethods,
        DisjointSet dsu,
        Dictionary<string, List<int>> stateNameToMethods)
    {
        foreach (var (sym, accessors) in stateToMethods)
        {
            for (var i = 1; i < accessors.Count; i++)
            {
                dsu.Union(accessors[0], accessors[i]);
            }
            foreach (var accIdx in accessors)
            {
                AddIndexForName(stateNameToMethods, sym.Name, accIdx);
            }
        }
    }

    // Now connect Razor @code methods via shared state names and direct calls
    private static void ConnectRazorMethodUses(
        List<(string Name, IReadOnlySet<string> Uses)> extraRazorMethods,
        int csharpMethodCount,
        HashSet<string> allStateNames,
        Dictionary<string, List<int>> methodNameToIndices,
        Dictionary<string, List<int>> stateNameToMethods,
        DisjointSet dsu)
    {
        for (var i = 0; i < extraRazorMethods.Count; i++)
        {
            var idx = csharpMethodCount + i;
            foreach (var u in extraRazorMethods[i].Uses)
            {
                if (allStateNames.Contains(u))
                {
                    AddIndexForName(stateNameToMethods, u, idx);
                }
                if (methodNameToIndices.TryGetValue(u, out var targets))
                {
                    foreach (var t in targets) dsu.Union(idx, t);
                }
            }
        }
    }

    private static void UnionStateNameAccessors(DisjointSet dsu, Dictionary<string, List<int>> stateNameToMethods)
    {
        foreach (var accessors in stateNameToMethods.Values)
        {
            for (var i = 1; i < accessors.Count; i++)
            {
                dsu.Union(accessors[0], accessors[i]);
            }
        }
    }

    internal static IReadOnlyList<IReadOnlyList<string>> BuildDeterministicClusters(
        Func<int, int> findRoot,
        int count,
        Func<int, string> getName)
    {
        var groups = new Dictionary<int, List<string>>();
        for (var i = 0; i < count; i++)
        {
            var root = findRoot(i);
            if (!groups.TryGetValue(root, out var list))
            {
                list = [];
                groups[root] = list;
            }
            list.Add(getName(i));
        }

        var result = new List<IReadOnlyList<string>>(groups.Count);
        foreach (var list in groups.Values)
        {
            var sorted = list
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
            result.Add(sorted);
        }

        result.Sort(static (a, b) =>
        {
            var countCmp = b.Count.CompareTo(a.Count);
            if (countCmp != 0) return countCmp;
            return string.CompareOrdinal(a[0], b[0]);
        });
        return result;
    }

    private static bool IsTrivialNoOpMethod(IMethodSymbol method)
    {
        if (method.DeclaringSyntaxReferences.Length != 1)
        {
            return false;
        }

        if (method.DeclaringSyntaxReferences[0].GetSyntax() is not MethodDeclarationSyntax decl)
        {
            return false;
        }

        return IsTrivialNoOpSyntax(decl);
    }

    internal static bool IsTrivialNoOpSyntax(MethodDeclarationSyntax decl)
    {
        if (IsEmptyOrAllEmptyBody(decl))
        {
            return true;
        }

        ExpressionSyntax? returnedExpr = decl.ExpressionBody?.Expression;
        if (returnedExpr is null && decl.Body is { Statements.Count: 1 })
        {
            if (decl.Body.Statements[0] is ReturnStatementSyntax ret)
            {
                if (ret.Expression is null) return true;
                returnedExpr = ret.Expression;
            }
        }

        return returnedExpr is not null && IsTrivialReturnedExpression(returnedExpr);
    }

    private static bool IsEmptyOrAllEmptyBody(MethodDeclarationSyntax decl) =>
        decl.Body is not null && decl.ExpressionBody is null &&
        decl.Body.Statements.All(s => s is EmptyStatementSyntax);

    private static bool IsTrivialReturnedExpression(ExpressionSyntax returnedExpr)
    {
        var text = returnedExpr.ToString().Trim();
        if (IsTrivialLiteralExpression(text))
        {
            return true;
        }
        return IsStaticSentinelExpression(returnedExpr, text);
    }

    private static bool IsTrivialLiteralExpression(string text) =>
        text is "Task.CompletedTask" or "System.Threading.Tasks.Task.CompletedTask"
            or "ValueTask.CompletedTask" or "System.Threading.Tasks.ValueTask.CompletedTask"
            or "default" or "null" or "true" or "false" or "\"\"" or "string.Empty"
            || text.StartsWith("default(", StringComparison.Ordinal);

    private static bool IsStaticSentinelExpression(ExpressionSyntax expression, string text)
    {
        // Only treat static type singletons/sentinels (e.g. Guid.Empty, ImmutableArray<int>.Empty, Foo.Instance)
        // as trivial no-ops — never instance fields/properties like `this.Empty` or `_holder.Empty`.
        return (text.EndsWith(".Instance", StringComparison.Ordinal) ||
                text.EndsWith(".Empty", StringComparison.Ordinal)) &&
               expression is MemberAccessExpressionSyntax ma &&
               ma.Expression is not ThisExpressionSyntax &&
               ma.Expression is not BaseExpressionSyntax &&
               IsUpperStartIdentifier(ma.Expression.ToString().Trim());
    }

    private static bool IsUpperStartIdentifier(string text) => text.Length > 0 && char.IsUpper(text[0]);

    private static Dictionary<ISymbol, int> BuildMethodIndexMap(List<IMethodSymbol> methods)
    {
        var map = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
        for (var i = 0; i < methods.Count; i++)
        {
            map[methods[i].OriginalDefinition] = i;
            if (methods[i].PartialDefinitionPart is { } defPart)
            {
                map[defPart.OriginalDefinition] = i;
            }
        }
        return map;
    }

    private static (HashSet<ISymbol> State, bool HasStoredState) CollectInstanceState(INamedTypeSymbol type)
    {
        var state = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var hasStoredState = false;

        // Walk the type and its base types (excluding System.Object / System.ValueType)
        for (var current = type; current is not null && current.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); current = current.BaseType)
        {
            var isSelf = SymbolEqualityComparer.Default.Equals(current, type);
            var backingFieldProps = CollectBackingFieldProperties(current);
            foreach (var member in current.GetMembers())
            {
                if (!isSelf && member.DeclaredAccessibility == Accessibility.Private)
                {
                    continue;
                }

                CollectInstanceStateMember(member, isSelf, backingFieldProps, state, ref hasStoredState);
            }
        }

        // Include C# 12+ primary constructor parameters captured as instance state
        foreach (var ctor in type.InstanceConstructors)
        {
            if (ctor.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax))
            {
                foreach (var param in ctor.Parameters)
                {
                    state.Add(param.OriginalDefinition);
                    hasStoredState = true;
                }
            }
        }

        return (state, hasStoredState);
    }

    private static HashSet<ISymbol> CollectBackingFieldProperties(INamedTypeSymbol current)
    {
        var backingFieldProps = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var f in current.GetMembers().OfType<IFieldSymbol>())
        {
            if (!f.IsStatic && !f.IsConst && f.AssociatedSymbol is IPropertySymbol assocProp)
            {
                backingFieldProps.Add(assocProp.OriginalDefinition);
            }
        }
        return backingFieldProps;
    }

    private static void CollectInstanceStateMember(
        ISymbol member,
        bool isSelf,
        HashSet<ISymbol> backingFieldProps,
        HashSet<ISymbol> state,
        ref bool hasStoredState)
    {
        if (member is IFieldSymbol { IsStatic: false, IsConst: false } field)
        {
            state.Add(NormalizeSymbol(field)!);
            if (isSelf || field.DeclaringSyntaxReferences.Length > 0)
            {
                hasStoredState = true;
            }
        }
        else if (member is IPropertySymbol { IsStatic: false } prop)
        {
            state.Add(NormalizeSymbol(prop)!);
            if (backingFieldProps.Contains(prop.OriginalDefinition))
            {
                hasStoredState = true;
            }
        }
        else if (member is IEventSymbol { IsStatic: false } ev)
        {
            state.Add(NormalizeSymbol(ev)!);
            if (isSelf || ev.DeclaringSyntaxReferences.Length > 0)
            {
                hasStoredState = true;
            }
        }
    }

    private static HashSet<ISymbol> CollectInheritedInstanceMethods(INamedTypeSymbol type)
    {
        var baseMethods = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        for (var current = type.BaseType;
             current is not null && current.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType);
             current = current.BaseType)
        {
            foreach (var member in current.GetMembers().OfType<IMethodSymbol>())
            {
                if (member.IsStatic || member.DeclaredAccessibility == Accessibility.Private ||
                    member.MethodKind != MethodKind.Ordinary)
                {
                    continue;
                }

                baseMethods.Add(NormalizeSymbol(member)!);
            }
        }

        return baseMethods;
    }

    private static (
        Dictionary<ISymbol, List<ISymbol>> PropertyUnderlyingState,
        Dictionary<ISymbol, List<int>> PropertyCalledMethods,
        Dictionary<ISymbol, List<ISymbol>> FieldPrimaryCtorLinks)
        CollectMemberLinks(
        INamedTypeSymbol type,
        HashSet<ISymbol> instanceState,
        Dictionary<ISymbol, int> methodIndices,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated)
    {
        var stateLinks = new Dictionary<ISymbol, List<ISymbol>>(SymbolEqualityComparer.Default);
        var methodLinks = new Dictionary<ISymbol, List<int>>(SymbolEqualityComparer.Default);
        var fieldCtorLinks = new Dictionary<ISymbol, List<ISymbol>>(SymbolEqualityComparer.Default);

        foreach (var prop in type.GetMembers().OfType<IPropertySymbol>())
        {
            CollectPropertyMemberLinks(prop, instanceState, methodIndices, getSemanticModel, includeGenerated, stateLinks, methodLinks);
        }

        // Link instance fields initialized directly from primary constructor parameters so methods using
        // the field and methods using the captured parameter share the same state cluster.
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
        {
            CollectFieldPrimaryCtorLinks(field, instanceState, getSemanticModel, includeGenerated, fieldCtorLinks);
        }

        return (stateLinks, methodLinks, fieldCtorLinks);
    }

    private static void CollectPropertyMemberLinks(
        IPropertySymbol prop,
        HashSet<ISymbol> instanceState,
        Dictionary<ISymbol, int> methodIndices,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated,
        Dictionary<ISymbol, List<ISymbol>> stateLinks,
        Dictionary<ISymbol, List<int>> methodLinks)
    {
        var effectiveProp = prop.PartialImplementationPart ?? prop;
        if (effectiveProp.IsStatic || effectiveProp.DeclaringSyntaxReferences.Length == 0)
        {
            return;
        }

        var propKey = NormalizeSymbol(prop)!;
        foreach (var syntaxRef in effectiveProp.DeclaringSyntaxReferences)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }

            var syntax = syntaxRef.GetSyntax();
            var semanticModel = getSemanticModel(syntaxRef.SyntaxTree);
            foreach (var node in EnumerateIdentifierNodesSkippingNameof(syntax))
            {
                RecordPropertyIdentifierLink(node, semanticModel, propKey, instanceState, methodIndices, stateLinks, methodLinks);
            }
        }
    }

    private static void RecordPropertyIdentifierLink(
        SyntaxNode node,
        SemanticModel semanticModel,
        ISymbol propKey,
        HashSet<ISymbol> instanceState,
        Dictionary<ISymbol, int> methodIndices,
        Dictionary<ISymbol, List<ISymbol>> stateLinks,
        Dictionary<ISymbol, List<int>> methodLinks)
    {
        var sym = NormalizeSymbol(semanticModel.GetSymbolInfo(node).Symbol);
        if (sym is null)
        {
            return;
        }

        if (methodIndices.TryGetValue(sym, out var calledMethodIdx))
        {
            AddMethodLink(methodLinks, propKey, calledMethodIdx);
        }
        else if (!SymbolEqualityComparer.Default.Equals(sym, propKey) && instanceState.Contains(sym))
        {
            AddStateLink(stateLinks, propKey, sym);
        }
    }

    private static void AddMethodLink(Dictionary<ISymbol, List<int>> methodLinks, ISymbol propKey, int calledMethodIdx)
    {
        if (!methodLinks.TryGetValue(propKey, out var mList))
        {
            mList = [];
            methodLinks[propKey] = mList;
        }
        if (!mList.Contains(calledMethodIdx))
        {
            mList.Add(calledMethodIdx);
        }
    }

    private static void AddStateLink(Dictionary<ISymbol, List<ISymbol>> links, ISymbol key, ISymbol symbol)
    {
        if (!links.TryGetValue(key, out var list))
        {
            list = [];
            links[key] = list;
        }
        list.Add(symbol);
    }

    private static void CollectFieldPrimaryCtorLinks(
        IFieldSymbol field,
        HashSet<ISymbol> instanceState,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated,
        Dictionary<ISymbol, List<ISymbol>> fieldCtorLinks)
    {
        if (field.IsStatic || field.IsConst || field.IsImplicitlyDeclared || field.DeclaringSyntaxReferences.Length == 0)
        {
            return;
        }

        var fieldKey = NormalizeSymbol(field)!;
        foreach (var syntaxRef in field.DeclaringSyntaxReferences)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }

            if (syntaxRef.GetSyntax() is VariableDeclaratorSyntax { Initializer: not null } declarator)
            {
                var semanticModel = getSemanticModel(syntaxRef.SyntaxTree);
                CollectFieldInitializerLinks(declarator.Initializer, fieldKey, instanceState, semanticModel, fieldCtorLinks);
            }
        }
    }

    private static void CollectFieldInitializerLinks(
        SyntaxNode initializer,
        ISymbol fieldKey,
        HashSet<ISymbol> instanceState,
        SemanticModel semanticModel,
        Dictionary<ISymbol, List<ISymbol>> fieldCtorLinks)
    {
        foreach (var node in EnumerateIdentifierNodesSkippingNameof(initializer))
        {
            var sym = NormalizeSymbol(semanticModel.GetSymbolInfo(node).Symbol);
            if (sym is IParameterSymbol && instanceState.Contains(sym))
            {
                AddStateLink(fieldCtorLinks, fieldKey, sym);
            }
        }
    }

    private static void AnalyzeMethodReferences(
        INamedTypeSymbol type,
        IMethodSymbol method,
        int methodIdx,
        Dictionary<ISymbol, int> methodIndices,
        HashSet<ISymbol> instanceState,
        HashSet<ISymbol> inheritedBaseMethods,
        Dictionary<ISymbol, List<ISymbol>> propertyUnderlyingState,
        Dictionary<ISymbol, List<int>> propertyCalledMethods,
        Dictionary<ISymbol, List<ISymbol>> fieldPrimaryCtorLinks,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        DisjointSet dsu,
        Dictionary<ISymbol, List<int>> stateToMethods,
        bool includeGenerated)
    {
        foreach (var syntaxRef in method.DeclaringSyntaxReferences)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }

            var syntax = syntaxRef.GetSyntax();
            var semanticModel = getSemanticModel(syntaxRef.SyntaxTree);
            foreach (var node in EnumerateIdentifierNodesSkippingNameof(syntax))
            {
                AnalyzeMethodIdentifierNode(
                    type, methodIdx, node, semanticModel, methodIndices, instanceState, inheritedBaseMethods,
                    propertyUnderlyingState, propertyCalledMethods, fieldPrimaryCtorLinks, dsu, stateToMethods);
            }
        }
    }

    private static void AnalyzeMethodIdentifierNode(
        INamedTypeSymbol type,
        int methodIdx,
        SyntaxNode node,
        SemanticModel semanticModel,
        Dictionary<ISymbol, int> methodIndices,
        HashSet<ISymbol> instanceState,
        HashSet<ISymbol> inheritedBaseMethods,
        Dictionary<ISymbol, List<ISymbol>> propertyUnderlyingState,
        Dictionary<ISymbol, List<int>> propertyCalledMethods,
        Dictionary<ISymbol, List<ISymbol>> fieldPrimaryCtorLinks,
        DisjointSet dsu,
        Dictionary<ISymbol, List<int>> stateToMethods)
    {
        var rawSymbol = semanticModel.GetSymbolInfo(node).Symbol;
        if (rawSymbol is IMethodSymbol rawMethod &&
            TryUnionDirectMethodCall(rawMethod, methodIdx, methodIndices, dsu))
        {
            return;
        }

        var symbol = ResolveMappedIdentifierSymbol(type, node, rawSymbol);
        if (symbol is null)
        {
            return;
        }

        if (methodIndices.TryGetValue(symbol, out var calledIdx) && calledIdx != methodIdx)
        {
            dsu.Union(methodIdx, calledIdx);
        }
        else if (instanceState.Contains(symbol))
        {
            HandleInstanceStateSymbol(
                symbol, methodIdx, propertyUnderlyingState, propertyCalledMethods,
                fieldPrimaryCtorLinks, dsu, stateToMethods);
        }
        else if (inheritedBaseMethods.Contains(symbol))
        {
            RecordStateAccess(stateToMethods, symbol, methodIdx);
        }
    }

    private static bool TryUnionDirectMethodCall(
        IMethodSymbol rawMethod,
        int methodIdx,
        Dictionary<ISymbol, int> methodIndices,
        DisjointSet dsu)
    {
        var directOrig = (rawMethod.ReducedFrom ?? rawMethod).OriginalDefinition;
        if (!methodIndices.TryGetValue(directOrig, out var directCalledIdx))
        {
            return false;
        }
        if (directCalledIdx != methodIdx)
        {
            dsu.Union(methodIdx, directCalledIdx);
        }
        return true;
    }

    private static ISymbol? ResolveMappedIdentifierSymbol(INamedTypeSymbol type, SyntaxNode node, ISymbol? rawSymbol)
    {
        var symbol = NormalizeSymbol(rawSymbol);
        if (symbol is null)
        {
            return null;
        }

        // Map interface calls on 'this' (implicit or cast of 'this') to explicit interface implementations if present;
        // never map calls on another receiver like `_inner.DoA()` in a decorator class.
        if (symbol is IMethodSymbol { ContainingType.TypeKind: Microsoft.CodeAnalysis.TypeKind.Interface } ifaceMethod &&
            IsReceiverThisOrImplicit(node))
        {
            var impl = type.FindImplementationForInterfaceMember(ifaceMethod);
            if (impl is not null)
            {
                return impl.OriginalDefinition;
            }
        }
        return symbol;
    }

    private static void HandleInstanceStateSymbol(
        ISymbol symbol,
        int methodIdx,
        Dictionary<ISymbol, List<ISymbol>> propertyUnderlyingState,
        Dictionary<ISymbol, List<int>> propertyCalledMethods,
        Dictionary<ISymbol, List<ISymbol>> fieldPrimaryCtorLinks,
        DisjointSet dsu,
        Dictionary<ISymbol, List<int>> stateToMethods)
    {
        RecordStateAccess(stateToMethods, symbol, methodIdx);
        if (propertyUnderlyingState.ContainsKey(symbol))
        {
            PropagateNestedStateAccesses(
                symbol, methodIdx, propertyUnderlyingState, propertyCalledMethods,
                fieldPrimaryCtorLinks, dsu, stateToMethods);
        }
        else
        {
            ApplyDirectPropertyAndCtorLinks(
                symbol, methodIdx, propertyCalledMethods, fieldPrimaryCtorLinks, dsu, stateToMethods);
        }
    }

    private static void PropagateNestedStateAccesses(
        ISymbol symbol,
        int methodIdx,
        Dictionary<ISymbol, List<ISymbol>> propertyUnderlyingState,
        Dictionary<ISymbol, List<int>> propertyCalledMethods,
        Dictionary<ISymbol, List<ISymbol>> fieldPrimaryCtorLinks,
        DisjointSet dsu,
        Dictionary<ISymbol, List<int>> stateToMethods)
    {
        var visitedState = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { symbol };
        var stateQueue = new Queue<ISymbol>();
        stateQueue.Enqueue(symbol);
        while (stateQueue.Count > 0)
        {
            var currState = stateQueue.Dequeue();
            PropagateStateUnderlying(currState, visitedState, stateQueue, methodIdx, propertyUnderlyingState, stateToMethods);
            ApplyDirectPropertyAndCtorLinks(
                currState, methodIdx, propertyCalledMethods, fieldPrimaryCtorLinks, dsu, stateToMethods);
        }
    }

    private static void PropagateStateUnderlying(
        ISymbol currState,
        HashSet<ISymbol> visitedState,
        Queue<ISymbol> stateQueue,
        int methodIdx,
        Dictionary<ISymbol, List<ISymbol>> propertyUnderlyingState,
        Dictionary<ISymbol, List<int>> stateToMethods)
    {
        if (!propertyUnderlyingState.TryGetValue(currState, out var underlying))
        {
            return;
        }
        foreach (var backing in underlying)
        {
            if (visitedState.Add(backing))
            {
                RecordStateAccess(stateToMethods, backing, methodIdx);
                stateQueue.Enqueue(backing);
            }
        }
    }

    private static void ApplyDirectPropertyAndCtorLinks(
        ISymbol symbol,
        int methodIdx,
        Dictionary<ISymbol, List<int>> propertyCalledMethods,
        Dictionary<ISymbol, List<ISymbol>> fieldPrimaryCtorLinks,
        DisjointSet dsu,
        Dictionary<ISymbol, List<int>> stateToMethods)
    {
        if (propertyCalledMethods.TryGetValue(symbol, out var propMethods))
        {
            foreach (var propMethodIdx in propMethods)
            {
                dsu.Union(methodIdx, propMethodIdx);
            }
        }
        if (fieldPrimaryCtorLinks.TryGetValue(symbol, out var ctorParams))
        {
            foreach (var paramSym in ctorParams)
            {
                RecordStateAccess(stateToMethods, paramSym, methodIdx);
            }
        }
    }

    private static ISymbol? NormalizeSymbol(ISymbol? symbol)
    {
        if (symbol is null)
        {
            return null;
        }

        if (symbol is IFieldSymbol { AssociatedSymbol: IPropertySymbol assocProp })
        {
            symbol = assocProp;
        }

        if (symbol is IPropertySymbol prop)
        {
            while (prop.OverriddenProperty is not null)
            {
                prop = prop.OverriddenProperty;
            }
            symbol = prop;
        }
        else if (symbol is IMethodSymbol m)
        {
            if (m.ReducedFrom is not null)
            {
                m = m.ReducedFrom;
            }
            while (m.OverriddenMethod is not null)
            {
                m = m.OverriddenMethod;
            }
            symbol = m;
        }

        return symbol.OriginalDefinition;
    }

    private static void RecordStateAccess(Dictionary<ISymbol, List<int>> map, ISymbol stateSymbol, int methodIdx)
    {
        if (!map.TryGetValue(stateSymbol, out var list))
        {
            list = [];
            map[stateSymbol] = list;
        }
        list.Add(methodIdx);
    }

    private static IEnumerable<SyntaxNode> EnumerateIdentifierNodesSkippingNameof(SyntaxNode root)
    {
        foreach (var node in root.DescendantNodes(descendIntoChildren: n => !IsNameofInvocation(n)))
        {
            if (node is IdentifierNameSyntax or GenericNameSyntax)
            {
                yield return node;
            }
        }
    }

    private static bool IsReceiverThisOrImplicit(SyntaxNode node)
    {
        if (node.Parent is MemberBindingExpressionSyntax)
        {
            return false;
        }

        if (node.Parent is MemberAccessExpressionSyntax ma && ma.Name == node)
        {
            ExpressionSyntax? receiver = ma.Expression;
            while (receiver is not null)
            {
                switch (receiver)
                {
                    case ThisExpressionSyntax:
                        return true;
                    case ParenthesizedExpressionSyntax p:
                        receiver = p.Expression;
                        continue;
                    case CastExpressionSyntax c:
                        receiver = c.Expression;
                        continue;
                    case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AsExpression):
                        receiver = b.Left;
                        continue;
                    default:
                        return false;
                }
            }
            return false;
        }

        return true;
    }

    private static bool IsNameofInvocation(SyntaxNode node) =>
        node is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } };

    private sealed class DisjointSet(int size)
    {
        private readonly int[] _parent = Enumerable.Range(0, size).ToArray();

        public int Find(int x)
        {
            while (_parent[x] != x)
            {
                _parent[x] = _parent[_parent[x]];
                x = _parent[x];
            }
            return x;
        }

        public void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb)
            {
                _parent[ra] = rb;
            }
        }

        public int CountComponents()
        {
            var roots = new HashSet<int>();
            for (var i = 0; i < _parent.Length; i++)
            {
                roots.Add(Find(i));
            }
            return roots.Count;
        }
    }
}
