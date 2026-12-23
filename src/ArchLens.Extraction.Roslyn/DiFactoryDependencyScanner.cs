using System.Globalization;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;


namespace ArchLens.Extraction.Roslyn;

internal static class DiFactoryDependencyScanner
{
    private static readonly HashSet<string> ServiceResolutionMethods = new(StringComparer.Ordinal)
    {
        "GetService", "GetRequiredService", "GetServices",
        "GetKeyedService", "GetRequiredKeyedService", "GetKeyedServices"
    };

    private static readonly HashSet<string> CollectionResolutionMethods = new(StringComparer.Ordinal)
    {
        "GetServices", "GetKeyedServices"
    };

    private static readonly HashSet<string> KeyedResolutionMethods = new(StringComparer.Ordinal)
    {
        "GetKeyedService", "GetRequiredKeyedService", "GetKeyedServices"
    };

    private static readonly HashSet<string> ScopeTerminatingCalls = new(StringComparer.Ordinal)
    {
        "CreateScope", "CreateAsyncScope"
    };

    internal static List<string> ExtractFactoryLambdaDependencies(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        Func<SyntaxTree, SemanticModel> getSemanticModel) =>
        ExtractFactoryLambdaDependenciesFromArgs(invocation.ArgumentList.Arguments, semanticModel, getSemanticModel);

    internal static List<string> ExtractFactoryLambdaDependenciesFromArgs(
        SeparatedSyntaxList<ArgumentSyntax> arguments,
        SemanticModel semanticModel,
        Func<SyntaxTree, SemanticModel> getSemanticModel)
    {
        var deps = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var visitedMethods = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);

        foreach (var arg in arguments)
        {
            ProcessFactoryArgument(arg.Expression, semanticModel, getSemanticModel, deps, seen, visitedMethods);
        }

        return deps;
    }

    private static void ProcessFactoryArgument(
        ExpressionSyntax expression,
        SemanticModel semanticModel,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        List<string> deps,
        HashSet<string> seen,
        HashSet<IMethodSymbol> visitedMethods)
    {
        if (expression is LambdaExpressionSyntax lambda)
        {
            var rootProviderParamSymbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var rootProviderParamNames = new HashSet<string>(StringComparer.Ordinal);
            AddFirstLambdaParameter(lambda, semanticModel, rootProviderParamSymbols, rootProviderParamNames);
            ScanFactoryBody(lambda.Body, rootProviderParamSymbols, rootProviderParamNames, semanticModel, getSemanticModel, deps, seen, visitedMethods, depth: 0);
            return;
        }

        if (expression is AnonymousMethodExpressionSyntax anonMethod)
        {
            var rootProviderParamSymbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var rootProviderParamNames = new HashSet<string>(StringComparer.Ordinal);
            AddAnonymousMethodParameter(anonMethod, semanticModel, rootProviderParamSymbols, rootProviderParamNames);
            ScanFactoryBody(anonMethod.Block, rootProviderParamSymbols, rootProviderParamNames, semanticModel, getSemanticModel, deps, seen, visitedMethods, depth: 0);
            return;
        }

        if (expression is IdentifierNameSyntax or MemberAccessExpressionSyntax)
        {
            TryScanFactoryHelperArgument(expression, semanticModel, getSemanticModel, deps, seen, visitedMethods);
        }
    }

    private static void AddFirstLambdaParameter(
        LambdaExpressionSyntax lambda,
        SemanticModel semanticModel,
        HashSet<ISymbol> rootProviderParamSymbols,
        HashSet<string> rootProviderParamNames)
    {
        switch (lambda)
        {
            case SimpleLambdaExpressionSyntax simple:
                if (semanticModel.GetDeclaredSymbol(simple.Parameter) is { } sSym) rootProviderParamSymbols.Add(sSym);
                rootProviderParamNames.Add(simple.Parameter.Identifier.ValueText);
                break;
            case ParenthesizedLambdaExpressionSyntax paren when paren.ParameterList.Parameters.Count > 0:
                var firstParam = paren.ParameterList.Parameters[0];
                if (semanticModel.GetDeclaredSymbol(firstParam) is { } pSym) rootProviderParamSymbols.Add(pSym);
                rootProviderParamNames.Add(firstParam.Identifier.ValueText);
                break;
        }
    }

    private static void AddAnonymousMethodParameter(
        AnonymousMethodExpressionSyntax anonMethod,
        SemanticModel semanticModel,
        HashSet<ISymbol> rootProviderParamSymbols,
        HashSet<string> rootProviderParamNames)
    {
        if (anonMethod.ParameterList is { Parameters.Count: > 0 })
        {
            var firstParam = anonMethod.ParameterList.Parameters[0];
            if (semanticModel.GetDeclaredSymbol(firstParam) is { } aSym) rootProviderParamSymbols.Add(aSym);
            rootProviderParamNames.Add(firstParam.Identifier.ValueText);
        }
    }

    private static void TryScanFactoryHelperArgument(
        ExpressionSyntax expression,
        SemanticModel semanticModel,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        List<string> deps,
        HashSet<string> seen,
        HashSet<IMethodSymbol> visitedMethods)
    {
        var symInfo = semanticModel.GetSymbolInfo(expression);
        var methodSym = symInfo.Symbol as IMethodSymbol
            ?? symInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        if (methodSym is not null && methodSym.Parameters.Length > 0 && IsServiceProviderType(methodSym.Parameters[0].Type))
        {
            ScanFactoryHelperMethod(methodSym, providerParamIndex: 0, semanticModel.Compilation, getSemanticModel, deps, seen, visitedMethods, depth: 0);
        }
    }

    internal static void ScanFactoryHelperMethod(
        IMethodSymbol helperMethod,
        int providerParamIndex,
        Compilation compilation,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        List<string> deps,
        HashSet<string> seen,
        HashSet<IMethodSymbol> visitedMethods,
        int depth)
    {
        if (depth > 3) return;
        var target = (helperMethod.ReducedFrom ?? helperMethod).OriginalDefinition;
        if (providerParamIndex < 0 || providerParamIndex >= target.Parameters.Length) return;
        if (target.DeclaringSyntaxReferences.Length == 0 || !visitedMethods.Add(target)) return;

        try
        {
            foreach (var syntaxRef in target.DeclaringSyntaxReferences)
            {
                if (!compilation.ContainsSyntaxTree(syntaxRef.SyntaxTree)) continue;
                var syntax = syntaxRef.GetSyntax();
                SyntaxNode? body = syntax switch
                {
                    MethodDeclarationSyntax m => (SyntaxNode?)m.Body ?? m.ExpressionBody,
                    LocalFunctionStatementSyntax lf => (SyntaxNode?)lf.Body ?? lf.ExpressionBody,
                    _ => null
                };
                if (body is null) continue;

                var model = getSemanticModel(syntaxRef.SyntaxTree);
                var paramSym = target.Parameters[providerParamIndex];
                var providerSymbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { paramSym };
                var providerNames = new HashSet<string>(StringComparer.Ordinal) { paramSym.Name };
                ScanFactoryBody(body, providerSymbols, providerNames, model, getSemanticModel, deps, seen, visitedMethods, depth + 1);
            }
        }
        finally
        {
            visitedMethods.Remove(target);
        }
    }

    internal static void ScanFactoryBody(
        SyntaxNode body,
        HashSet<ISymbol> rootProviderParamSymbols,
        HashSet<string> rootProviderParamNames,
        SemanticModel semanticModel,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        List<string> deps,
        HashSet<string> seen,
        HashSet<IMethodSymbol> visitedMethods,
        int depth)
    {
        PropagateProviderAliases(body, semanticModel, rootProviderParamSymbols, rootProviderParamNames);

        foreach (var innerInv in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            var name = DiSyntaxHelpers.GetInvokedMethodName(innerInv);
            if (name is null) continue;

            if (ServiceResolutionMethods.Contains(name))
            {
                // Only treat resolutions against the factory's root IServiceProvider (or its local aliases) as captured;
                // resolutions via an explicit scope (`using var scope = sp.CreateScope(); scope.ServiceProvider.GetRequiredService<T>()`) are scope-safe.
                CollectServiceResolutionDependency(
                    innerInv, name, semanticModel, rootProviderParamSymbols, rootProviderParamNames, deps, seen);
                continue;
            }

            // ActivatorUtilities.CreateInstance<T>(sp, ...) / CreateInstance(sp, typeof(T), ...) resolves T's constructor via root sp
            if (name == "CreateInstance")
            {
                CollectActivatorCreatedDependency(
                    innerInv, semanticModel, rootProviderParamSymbols, rootProviderParamNames, deps, seen);
                continue;
            }

            // Follow same-compilation helper method calls that receive the root IServiceProvider (e.g. sp => CreateViaHelper(sp))
            TryFollowFactoryHelperCall(
                innerInv, name, depth, semanticModel, getSemanticModel, rootProviderParamSymbols, rootProviderParamNames,
                deps, seen, visitedMethods);
        }
    }

    private static bool IsRootProviderExpr(
        ExpressionSyntax expr,
        SemanticModel semanticModel,
        HashSet<ISymbol> rootProviderParamSymbols,
        HashSet<string> rootProviderParamNames)
    {
        while (expr is ParenthesizedExpressionSyntax paren) expr = paren.Expression;
        if (expr is CastExpressionSyntax cast) expr = cast.Expression;
        var recvSym = semanticModel.GetSymbolInfo(expr).Symbol;
        if (recvSym is not null)
        {
            return rootProviderParamSymbols.Contains(recvSym);
        }
        return expr is IdentifierNameSyntax recvId && rootProviderParamNames.Contains(recvId.Identifier.ValueText);
    }

    // Propagate local provider aliases (e.g. `var p = sp; p.GetRequiredService<IScoped>()`)
    private static void PropagateProviderAliases(
        SyntaxNode body,
        SemanticModel semanticModel,
        HashSet<ISymbol> rootProviderParamSymbols,
        HashSet<string> rootProviderParamNames)
    {
        var aliasAdded = true;
        while (aliasAdded)
        {
            aliasAdded = PropagateVariableAliases(body, semanticModel, rootProviderParamSymbols, rootProviderParamNames);
            if (PropagateAssignmentAliases(body, semanticModel, rootProviderParamSymbols, rootProviderParamNames))
            {
                aliasAdded = true;
            }
        }
    }

    private static bool PropagateVariableAliases(
        SyntaxNode body,
        SemanticModel semanticModel,
        HashSet<ISymbol> rootProviderParamSymbols,
        HashSet<string> rootProviderParamNames)
    {
        var aliasAdded = false;
        foreach (var decl in body.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (decl.Initializer?.Value is null) continue;
            if (!IsRootProviderExpr(decl.Initializer.Value, semanticModel, rootProviderParamSymbols, rootProviderParamNames)) continue;
            var localSym = semanticModel.GetDeclaredSymbol(decl);
            if (localSym is not null && rootProviderParamSymbols.Add(localSym))
            {
                aliasAdded = true;
            }
            if (rootProviderParamNames.Add(decl.Identifier.ValueText))
            {
                aliasAdded = true;
            }
        }
        return aliasAdded;
    }

    private static bool PropagateAssignmentAliases(
        SyntaxNode body,
        SemanticModel semanticModel,
        HashSet<ISymbol> rootProviderParamSymbols,
        HashSet<string> rootProviderParamNames)
    {
        var aliasAdded = false;
        foreach (var assign in body.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (assign.Left is not IdentifierNameSyntax leftId ||
                !IsRootProviderExpr(assign.Right, semanticModel, rootProviderParamSymbols, rootProviderParamNames))
            {
                continue;
            }
            var leftSym = semanticModel.GetSymbolInfo(leftId).Symbol;
            if (leftSym is not null && rootProviderParamSymbols.Add(leftSym))
            {
                aliasAdded = true;
            }
            if (rootProviderParamNames.Add(leftId.Identifier.ValueText))
            {
                aliasAdded = true;
            }
        }
        return aliasAdded;
    }

    private static IMethodSymbol? ResolveInvocationMethodSymbol(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        var symInfo = semanticModel.GetSymbolInfo(invocation);
        return symInfo.Symbol as IMethodSymbol
            ?? symInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
    }

    private static INamedTypeSymbol? ResolveInvocationTypeArgument(
        InvocationExpressionSyntax invocation,
        List<INamedTypeSymbol> typeArgs,
        SemanticModel semanticModel)
    {
        if (typeArgs.Count >= 1)
        {
            return typeArgs[0];
        }
        var typeofArg = invocation.ArgumentList.Arguments
            .Select(a => a.Expression as TypeOfExpressionSyntax)
            .FirstOrDefault(t => t is not null);
        if (typeofArg is null)
        {
            return null;
        }
        return semanticModel.GetTypeInfo(typeofArg.Type).Type as INamedTypeSymbol;
    }

    private static void CollectServiceResolutionDependency(
        InvocationExpressionSyntax innerInv,
        string name,
        SemanticModel semanticModel,
        HashSet<ISymbol> rootProviderParamSymbols,
        HashSet<string> rootProviderParamNames,
        List<string> deps,
        HashSet<string> seen)
    {
        if (innerInv.Expression is MemberAccessExpressionSyntax ma &&
            !IsRootProviderExpr(ma.Expression, semanticModel, rootProviderParamSymbols, rootProviderParamNames))
        {
            return;
        }

        var isCollection = CollectionResolutionMethods.Contains(name);
        var isKeyed = KeyedResolutionMethods.Contains(name);
        var sym = ResolveInvocationMethodSymbol(innerInv, semanticModel);
        var typeArgs = DiSyntaxHelpers.GetGenericTypeArguments(innerInv, sym, semanticModel);
        var resolvedType = ResolveInvocationTypeArgument(innerInv, typeArgs, semanticModel);
        if (resolvedType is null)
        {
            return;
        }

        string? depKey = null;
        if (isKeyed)
        {
            depKey = DiSyntaxHelpers.TryExtractServiceKey(innerInv, name, typeArgs.Count > 0, semanticModel);
        }

        var id = SymbolDependencyExtractor.GetConstructedTypeId(resolvedType);
        var core = depKey is not null
            ? $"key:{depKey.Replace("%", "%25", StringComparison.Ordinal).Replace(";", "%3B", StringComparison.Ordinal).Replace("|", "%7C", StringComparison.Ordinal)}|{id}"
            : id;
        var entry = isCollection ? $"many:{core}" : core;
        if (seen.Add(entry))
        {
            deps.Add(entry);
        }
    }

    private static void CollectActivatorCreatedDependency(
        InvocationExpressionSyntax innerInv,
        SemanticModel semanticModel,
        HashSet<ISymbol> rootProviderParamSymbols,
        HashSet<string> rootProviderParamNames,
        List<string> deps,
        HashSet<string> seen)
    {
        var sym = ResolveInvocationMethodSymbol(innerInv, semanticModel);
        var receiverText = innerInv.Expression is MemberAccessExpressionSyntax ma ? ma.Expression.ToString() : string.Empty;
        var isActivator = sym?.ContainingType?.Name == "ActivatorUtilities" ||
                          receiverText.EndsWith("ActivatorUtilities", StringComparison.Ordinal);
        if (!isActivator ||
            !innerInv.ArgumentList.Arguments.Any(a =>
                IsRootProviderExpr(a.Expression, semanticModel, rootProviderParamSymbols, rootProviderParamNames)))
        {
            return;
        }

        var typeArgs = DiSyntaxHelpers.GetGenericTypeArguments(innerInv, sym, semanticModel);
        var createdType = ResolveInvocationTypeArgument(innerInv, typeArgs, semanticModel);
        if (createdType is null)
        {
            return;
        }

        var suppliedTypes = DiSyntaxHelpers.CollectActivatorSuppliedArgTypes(
            innerInv, semanticModel,
            expr => IsRootProviderExpr(expr, semanticModel, rootProviderParamSymbols, rootProviderParamNames));
        var targetId = SymbolDependencyExtractor.GetConstructedTypeId(createdType);
        var entry = suppliedTypes.Count > 0
            ? $"activate:{targetId}|supplied:{string.Join(",", suppliedTypes)}"
            : $"activate:{targetId}";
        if (seen.Add(entry))
        {
            deps.Add(entry);
        }
    }

    private static void TryFollowFactoryHelperCall(
        InvocationExpressionSyntax innerInv,
        string name,
        int depth,
        SemanticModel semanticModel,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        HashSet<ISymbol> rootProviderParamSymbols,
        HashSet<string> rootProviderParamNames,
        List<string> deps,
        HashSet<string> seen,
        HashSet<IMethodSymbol> visitedMethods)
    {
        if (depth >= 3 || ScopeTerminatingCalls.Contains(name))
        {
            return;
        }

        var receiverIsRoot = innerInv.Expression is MemberAccessExpressionSyntax extMa &&
                             IsRootProviderExpr(extMa.Expression, semanticModel, rootProviderParamSymbols, rootProviderParamNames);
        var matchingArgIdx = FindRootProviderArgumentIndex(innerInv, semanticModel, rootProviderParamSymbols, rootProviderParamNames);
        if (!receiverIsRoot && matchingArgIdx < 0)
        {
            return;
        }

        var sym = ResolveInvocationMethodSymbol(innerInv, semanticModel);
        if (sym is null)
        {
            return;
        }
        var targetParamIdx = sym.ReducedFrom is not null
            ? (receiverIsRoot ? 0 : matchingArgIdx + 1)
            : matchingArgIdx;
        if (targetParamIdx < 0)
        {
            return;
        }
        ScanFactoryHelperMethod(sym, targetParamIdx, semanticModel.Compilation, getSemanticModel, deps, seen, visitedMethods, depth);
    }

    private static int FindRootProviderArgumentIndex(
        InvocationExpressionSyntax innerInv,
        SemanticModel semanticModel,
        HashSet<ISymbol> rootProviderParamSymbols,
        HashSet<string> rootProviderParamNames)
    {
        for (var a = 0; a < innerInv.ArgumentList.Arguments.Count; a++)
        {
            if (IsRootProviderExpr(
                innerInv.ArgumentList.Arguments[a].Expression, semanticModel, rootProviderParamSymbols, rootProviderParamNames))
            {
                return a;
            }
        }
        return -1;
    }

    internal static bool IsServiceProviderType(ITypeSymbol type) =>
        type.Name is "IServiceProvider" or "IKeyedServiceProvider" or "ServiceProvider" ||
        type.AllInterfaces.Any(i => i.Name == "IServiceProvider");

}
