using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ArchLens.Extraction.Roslyn;

internal static class PureDiExtractor
{
    private const string NamespacePrefix = "Pure.DI";
    private const string MarkerTypeMetadataName = "Pure.DI.DI";
    private const string DefaultSetupName = "default";

    public static List<DiRegistration> Extract(
        Compilation compilation,
        string projectName,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated)
    {
        var state = new ExtractionState(projectName, rootDir);
        if (!IsPureDiAvailable(compilation))
        {
            return state.Registrations;
        }

        foreach (var tree in compilation.SyntaxTrees)
        {
            if (ShouldSkipTree(tree, includeGenerated))
            {
                continue;
            }

            var semanticModel = getSemanticModel(tree);
            foreach (var setupInvocation in FindSetupInvocations(tree, semanticModel))
            {
                ProcessSetup(setupInvocation, semanticModel, state);
            }
        }

        return state.Registrations;
    }

    private sealed class ExtractionState(string projectName, string rootDir)
    {
        public List<DiRegistration> Registrations { get; } = [];
        public HashSet<(string Service, string Impl, ServiceLifetimeKind Lifetime, string? Key, string? Scope, string? RegisteredBy)> Seen { get; } = [];
        public string ProjectName { get; } = projectName;
        public string RootDir { get; } = rootDir;
    }

    private sealed class BindingState
    {
        public List<INamedTypeSymbol> ServiceTypes { get; } = [];
        public List<string> ServiceKeys { get; } = [];
        public ServiceLifetimeKind Lifetime { get; set; } = ServiceLifetimeKind.Transient;

        public void Reset()
        {
            ServiceTypes.Clear();
            ServiceKeys.Clear();
            Lifetime = ServiceLifetimeKind.Transient;
        }
    }

    private static bool IsPureDiAvailable(Compilation compilation)
    {
        foreach (var identity in compilation.ReferencedAssemblyNames)
        {
            if (identity.Name.Equals(NamespacePrefix, StringComparison.OrdinalIgnoreCase) ||
                identity.Name.StartsWith(NamespacePrefix + ".", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return compilation.GetTypeByMetadataName(MarkerTypeMetadataName) is not null;
    }

    private static bool ShouldSkipTree(SyntaxTree tree, bool includeGenerated)
    {
        if (includeGenerated)
        {
            return false;
        }

        if (GeneratedCodeClassifier.IsGeneratedSyntaxTree(tree) ||
            GeneratedCodeClassifier.IsNuGetContentFilePath(tree.FilePath))
        {
            return true;
        }

        var normalized = tree.FilePath.Replace('\\', '/');
        return normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("obj/", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("/.nuget/", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(".nuget/", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<InvocationExpressionSyntax> FindSetupInvocations(
        SyntaxTree tree,
        SemanticModel semanticModel)
    {
        foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (DiSyntaxHelpers.GetInvokedMethodName(invocation) != "Setup")
            {
                continue;
            }

            if (IsPureDiSetupCall(invocation, semanticModel))
            {
                yield return invocation;
            }
        }
    }

    private static bool IsPureDiSetupCall(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        var method = GetInvokedMethodSymbol(invocation, semanticModel);
        if (method is not null)
        {
            return IsPureDiType(method.ContainingType);
        }

        return invocation.Expression is MemberAccessExpressionSyntax memberAccess &&
               IsPureDiType(semanticModel.GetTypeInfo(memberAccess.Expression).Type as INamedTypeSymbol);
    }

    private static bool IsPureDiType(INamedTypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        var ns = type.ContainingNamespace;
        var fullName = ns is null || ns.IsGlobalNamespace
            ? type.Name
            : $"{ns.ToDisplayString()}.{type.Name}";
        return fullName.Equals("Pure.DI.DI", StringComparison.Ordinal) ||
               NamespaceMatchesPrefix(ns, NamespacePrefix);
    }

    private static bool NamespaceMatchesPrefix(INamespaceSymbol? ns, string prefix)
    {
        if (ns is null || ns.IsGlobalNamespace)
        {
            return false;
        }

        var name = ns.ToDisplayString();
        return name.Equals(prefix, StringComparison.Ordinal) ||
               name.StartsWith(prefix + ".", StringComparison.Ordinal);
    }

    private static void ProcessSetup(
        InvocationExpressionSyntax setupInvocation,
        SemanticModel semanticModel,
        ExtractionState state)
    {
        var setupName = ExtractSetupName(setupInvocation, semanticModel);
        var containerScope = "pure.di:" + setupName;
        var bindingState = new BindingState();
        var chain = GetFluentChain(setupInvocation);
        for (var i = 1; i < chain.Count; i++)
        {
            ProcessChainedInvocation(chain[i], semanticModel, bindingState, containerScope, state);
        }

        if (!TryGetSetupLocalVariable(chain[^1], semanticModel, out var declarator, out var local))
        {
            return;
        }

        foreach (var statement in GetFollowingStatements(declarator))
        {
            foreach (var localChain in GetLocalChains(statement, local, semanticModel))
            {
                foreach (var invocation in localChain)
                {
                    ProcessChainedInvocation(invocation, semanticModel, bindingState, containerScope, state);
                }
            }
        }
    }

    private static string ExtractSetupName(InvocationExpressionSyntax setupInvocation, SemanticModel semanticModel)
    {
        foreach (var argument in setupInvocation.ArgumentList.Arguments)
        {
            var constant = semanticModel.GetConstantValue(argument.Expression);
            if (constant.HasValue && constant.Value is string name)
            {
                return name;
            }
        }

        return GetEnclosingNamedType(setupInvocation, semanticModel)?.Name ?? DefaultSetupName;
    }

    private static void ProcessChainedInvocation(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        BindingState bindingState,
        string containerScope,
        ExtractionState state)
    {
        var methodName = DiSyntaxHelpers.GetInvokedMethodName(invocation);
        switch (methodName)
        {
            case "Bind":
                HandleBind(invocation, semanticModel, bindingState, extractTags: true);
                break;
            case "RootBind":
                HandleBind(invocation, semanticModel, bindingState, extractTags: false);
                break;
            case "As":
                HandleAs(invocation, semanticModel, bindingState);
                break;
            case "To":
                HandleTo(invocation, semanticModel, bindingState, containerScope, state);
                break;
        }
    }

    private static void HandleBind(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        BindingState bindingState,
        bool extractTags)
    {
        bindingState.Reset();
        var methodSymbol = GetInvokedMethodSymbol(invocation, semanticModel);
        var typeArguments = DiSyntaxHelpers.GetGenericTypeArguments(invocation, methodSymbol, semanticModel);
        if (typeArguments.Count > 0)
        {
            bindingState.ServiceTypes.AddRange(typeArguments);
            if (extractTags)
            {
                AddConstantServiceKeys(
                    invocation.ArgumentList.Arguments, semanticModel, bindingState.ServiceKeys);
            }
            return;
        }

        AddTypeOfServiceTypes(invocation, semanticModel, bindingState.ServiceTypes);
        if (!extractTags)
        {
            return;
        }

        var tagArguments = invocation.ArgumentList.Arguments
            .Where(argument => argument.Expression is not TypeOfExpressionSyntax);
        AddConstantServiceKeys(tagArguments, semanticModel, bindingState.ServiceKeys);
    }

    private static void AddTypeOfServiceTypes(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        List<INamedTypeSymbol> target)
    {
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            if (argument.Expression is not TypeOfExpressionSyntax typeOfExpression)
            {
                continue;
            }

            var type = semanticModel.GetTypeInfo(typeOfExpression.Type).Type as INamedTypeSymbol
                ?? semanticModel.GetSymbolInfo(typeOfExpression.Type).Symbol as INamedTypeSymbol;
            if (type is not null && type.TypeKind != Microsoft.CodeAnalysis.TypeKind.Error)
            {
                target.Add(type);
            }
        }
    }

    private static void AddConstantServiceKeys(
        IEnumerable<ArgumentSyntax> arguments,
        SemanticModel semanticModel,
        List<string> target)
    {
        foreach (var argument in arguments)
        {
            if (argument.Expression is TypeOfExpressionSyntax)
            {
                continue;
            }

            var constant = semanticModel.GetConstantValue(argument.Expression);
            if (!constant.HasValue)
            {
                continue;
            }

            var expressionType = semanticModel.GetTypeInfo(argument.Expression).Type;
            var key = DiSyntaxHelpers.FormatServiceKeyConstant(constant.Value, expressionType);
            if (key is not null && !target.Contains(key))
            {
                target.Add(key);
            }
        }
    }

    private static void HandleAs(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        BindingState bindingState)
    {
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            if (TryParseLifetime(argument.Expression, semanticModel, out var lifetime))
            {
                bindingState.Lifetime = lifetime;
                return;
            }
        }
    }

    private static bool TryParseLifetime(
        ExpressionSyntax expression,
        SemanticModel semanticModel,
        out ServiceLifetimeKind lifetime)
    {
        var name = GetLifetimeMemberName(expression, semanticModel);
        switch (name)
        {
            case "Singleton":
                lifetime = ServiceLifetimeKind.Singleton;
                return true;
            case "Scoped":
            case "PerResolve":
                lifetime = ServiceLifetimeKind.Scoped;
                return true;
            case "PerBlock":
            case "Transient":
                lifetime = ServiceLifetimeKind.Transient;
                return true;
            default:
                lifetime = default;
                return false;
        }
    }

    private static string? GetLifetimeMemberName(ExpressionSyntax expression, SemanticModel semanticModel)
    {
        var symbol = semanticModel.GetSymbolInfo(expression).Symbol;
        if (symbol is IFieldSymbol or IPropertySymbol)
        {
            var containingType = symbol.ContainingType;
            if (containingType is not null &&
                NamespaceMatchesPrefix(containingType.ContainingNamespace, NamespacePrefix) &&
                containingType.Name == "Lifetime")
            {
                return symbol.Name;
            }

            return null;
        }

        if (expression is MemberAccessExpressionSyntax memberAccess &&
            memberAccess.Expression is IdentifierNameSyntax receiver &&
            receiver.Identifier.ValueText == "Lifetime")
        {
            return memberAccess.Name.Identifier.ValueText;
        }

        return null;
    }

    private static void HandleTo(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        BindingState bindingState,
        string containerScope,
        ExtractionState state)
    {
        var methodSymbol = GetInvokedMethodSymbol(invocation, semanticModel);
        var typeArguments = DiSyntaxHelpers.GetGenericTypeArguments(invocation, methodSymbol, semanticModel);
        var implementationType = typeArguments.Count > 0 ? typeArguments[0] : null;
        var isFactory = HasLambdaArgument(invocation);
        var registeredByType = GetEnclosingNamedType(invocation, semanticModel);
        var registeredById = registeredByType is null ? null : SymbolDependencyExtractor.GetTypeId(registeredByType);
        var location = GetInvocationLocation(invocation, state.RootDir);

        if (implementationType is not null)
        {
            EmitForImplementation(
                implementationType, isFactory, bindingState, location, registeredById, containerScope, state);
        }
        else if (isFactory && bindingState.ServiceTypes.Count == 0)
        {
            EmitInferredFactory(
                invocation, semanticModel, bindingState, location, registeredById, containerScope, state);
        }
        else if (isFactory)
        {
            EmitForServiceTypes(isFactory, bindingState, location, registeredById, containerScope, state);
        }

        bindingState.Reset();
    }

    private static void EmitInferredFactory(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        BindingState bindingState,
        SourceLocation? location,
        string? registeredById,
        string containerScope,
        ExtractionState state)
    {
        var inferredType = InferLambdaReturnType(invocation, semanticModel);
        if (inferredType is null)
        {
            return;
        }

        AddRegistrationsForKeys(
            inferredType, inferredType, isFactory: true, bindingState,
            location, registeredById, containerScope, state);
    }

    private static void EmitForServiceTypes(
        bool isFactory,
        BindingState bindingState,
        SourceLocation? location,
        string? registeredById,
        string containerScope,
        ExtractionState state)
    {
        foreach (var serviceType in bindingState.ServiceTypes)
        {
            AddRegistrationsForKeys(
                serviceType, serviceType, isFactory, bindingState,
                location, registeredById, containerScope, state);
        }
    }

    private static void EmitForImplementation(
        INamedTypeSymbol implementationType,
        bool isFactory,
        BindingState bindingState,
        SourceLocation? location,
        string? registeredById,
        string containerScope,
        ExtractionState state)
    {
        if (bindingState.ServiceTypes.Count == 0)
        {
            AddRegistrationsForKeys(
                implementationType, implementationType, isFactory, bindingState,
                location, registeredById, containerScope, state);
            return;
        }

        foreach (var serviceType in bindingState.ServiceTypes)
        {
            AddRegistrationsForKeys(
                serviceType, implementationType, isFactory, bindingState,
                location, registeredById, containerScope, state);
        }
    }

    private static void AddRegistrationsForKeys(
        INamedTypeSymbol serviceType,
        INamedTypeSymbol implementationType,
        bool isFactory,
        BindingState bindingState,
        SourceLocation? location,
        string? registeredById,
        string containerScope,
        ExtractionState state)
    {
        foreach (var serviceKey in EnumerateServiceKeys(bindingState))
        {
            AddRegistration(
                serviceType, implementationType, bindingState.Lifetime, serviceKey,
                isFactory, location, registeredById, containerScope, state);
        }
    }

    private static IEnumerable<string?> EnumerateServiceKeys(BindingState bindingState)
    {
        if (bindingState.ServiceKeys.Count == 0)
        {
            yield return null;
            yield break;
        }

        foreach (var key in bindingState.ServiceKeys)
        {
            yield return key;
        }
    }

    private static void AddRegistration(
        INamedTypeSymbol serviceType,
        INamedTypeSymbol implementationType,
        ServiceLifetimeKind lifetime,
        string? serviceKey,
        bool isFactoryOrInstance,
        SourceLocation? location,
        string? registeredById,
        string containerScope,
        ExtractionState state)
    {
        if (serviceType.TypeKind == Microsoft.CodeAnalysis.TypeKind.Error ||
            implementationType.TypeKind == Microsoft.CodeAnalysis.TypeKind.Error)
        {
            return;
        }

        var serviceId = SymbolDependencyExtractor.GetTypeId(serviceType);
        var implementationId = SymbolDependencyExtractor.GetTypeId(implementationType);
        if (string.IsNullOrWhiteSpace(serviceId) || string.IsNullOrWhiteSpace(implementationId))
        {
            return;
        }

        var key = (serviceId, implementationId, lifetime, serviceKey, containerScope, registeredById);
        if (!state.Seen.Add(key))
        {
            return;
        }

        state.Registrations.Add(new DiRegistration(
            ServiceTypeId: serviceId,
            ImplementationTypeId: implementationId,
            Lifetime: lifetime,
            RegisteredByTypeId: registeredById,
            Location: location,
            ProjectName: state.ProjectName,
            ServiceKey: serviceKey,
            IsFactoryOrInstance: isFactoryOrInstance,
            ContainerScope: containerScope));
    }

    private static bool HasLambdaArgument(InvocationExpressionSyntax invocation) =>
        invocation.ArgumentList.Arguments.Any(argument =>
            argument.Expression is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax);

    private static INamedTypeSymbol? InferLambdaReturnType(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            if (argument.Expression is not AnonymousFunctionExpressionSyntax lambda)
            {
                continue;
            }

            var inferred = InferFromLambda(lambda, semanticModel);
            if (inferred is not null)
            {
                return inferred;
            }
        }

        return null;
    }

    private static INamedTypeSymbol? InferFromLambda(
        AnonymousFunctionExpressionSyntax lambda,
        SemanticModel semanticModel)
    {
        if (lambda.ExpressionBody is { } expression)
        {
            return semanticModel.GetTypeInfo(expression).Type as INamedTypeSymbol;
        }

        if (lambda.Block is { } block &&
            FindFirstReturnStatement(block)?.Expression is { } returnExpression)
        {
            return semanticModel.GetTypeInfo(returnExpression).Type as INamedTypeSymbol;
        }

        return null;
    }

    private static ReturnStatementSyntax? FindFirstReturnStatement(BlockSyntax block)
    {
        foreach (var node in block.DescendantNodes(
            descendIntoChildren: child => child is not AnonymousFunctionExpressionSyntax))
        {
            if (node is ReturnStatementSyntax returnStatement)
            {
                return returnStatement;
            }
        }

        return null;
    }

    private static SourceLocation? GetInvocationLocation(InvocationExpressionSyntax invocation, string rootDir)
    {
        var location = invocation.Expression is MemberAccessExpressionSyntax memberAccess
            ? memberAccess.Name.GetLocation()
            : invocation.GetLocation();
        return SymbolDependencyExtractor.ToSourceLocation(location, rootDir);
    }

    private static INamedTypeSymbol? GetEnclosingNamedType(SyntaxNode node, SemanticModel semanticModel)
    {
        var enclosing = semanticModel.GetEnclosingSymbol(node.SpanStart);
        var enclosingType = enclosing as INamedTypeSymbol ?? enclosing?.ContainingType;
        if (enclosingType is not null &&
            enclosingType.IsImplicitlyDeclared &&
            (enclosingType.Name == "Program" || enclosingType.Name == "<Main>$"))
        {
            return null;
        }

        return enclosingType;
    }

    private static IMethodSymbol? GetInvokedMethodSymbol(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        var symbolInfo = semanticModel.GetSymbolInfo(invocation);
        return symbolInfo.Symbol as IMethodSymbol
            ?? symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
    }

    private static List<InvocationExpressionSyntax> GetFluentChain(InvocationExpressionSyntax start)
    {
        var chain = new List<InvocationExpressionSyntax> { start };
        var current = (SyntaxNode)start;
        while (TryGetOuterInvocation(current, out var outer))
        {
            chain.Add(outer);
            current = outer;
        }

        return chain;
    }

    private static bool TryGetOuterInvocation(SyntaxNode current, out InvocationExpressionSyntax outer)
    {
        outer = null!;
        if (current.Parent is MemberAccessExpressionSyntax access &&
            access.Parent is InvocationExpressionSyntax invocation &&
            ReferenceEquals(access.Expression, current) &&
            ReferenceEquals(invocation.Expression, access))
        {
            outer = invocation;
            return true;
        }

        return false;
    }

    private static InvocationExpressionSyntax GetInnermostInvocation(InvocationExpressionSyntax invocation)
    {
        var current = invocation;
        while (current.Expression is MemberAccessExpressionSyntax memberAccess &&
               memberAccess.Expression is InvocationExpressionSyntax inner)
        {
            current = inner;
        }

        return current;
    }

    private static bool TryGetSetupLocalVariable(
        InvocationExpressionSyntax outermostInvocation,
        SemanticModel semanticModel,
        out VariableDeclaratorSyntax declarator,
        out ILocalSymbol local)
    {
        declarator = null!;
        local = null!;
        if (outermostInvocation.Parent is not EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax foundDeclarator })
        {
            return false;
        }

        if (semanticModel.GetDeclaredSymbol(foundDeclarator) is not ILocalSymbol localSymbol)
        {
            return false;
        }

        declarator = foundDeclarator;
        local = localSymbol;
        return true;
    }

    private static IEnumerable<StatementSyntax> GetFollowingStatements(VariableDeclaratorSyntax declarator)
    {
        if (declarator.Parent?.Parent is not LocalDeclarationStatementSyntax localDeclaration)
        {
            yield break;
        }

        if (localDeclaration.Parent is BlockSyntax block)
        {
            foreach (var statement in StatementsAfter(block.Statements, localDeclaration))
            {
                yield return statement;
            }
            yield break;
        }

        if (localDeclaration.Parent is SwitchSectionSyntax section)
        {
            foreach (var statement in StatementsAfter(section.Statements, localDeclaration))
            {
                yield return statement;
            }
            yield break;
        }

        if (localDeclaration.Parent is GlobalStatementSyntax globalStatement &&
            globalStatement.Parent is CompilationUnitSyntax compilationUnit)
        {
            foreach (var statement in GlobalStatementsAfter(compilationUnit.Members, globalStatement))
            {
                yield return statement;
            }
        }
    }

    private static IEnumerable<StatementSyntax> StatementsAfter(
        SyntaxList<StatementSyntax> statements,
        StatementSyntax target)
    {
        var found = false;
        foreach (var statement in statements)
        {
            if (ReferenceEquals(statement, target))
            {
                found = true;
                continue;
            }

            if (found)
            {
                yield return statement;
            }
        }
    }

    private static IEnumerable<StatementSyntax> GlobalStatementsAfter(
        SyntaxList<MemberDeclarationSyntax> members,
        GlobalStatementSyntax target)
    {
        var found = false;
        foreach (var member in members)
        {
            if (ReferenceEquals(member, target))
            {
                found = true;
                continue;
            }

            if (found && member is GlobalStatementSyntax later)
            {
                yield return later.Statement;
            }
        }
    }

    private static IEnumerable<List<InvocationExpressionSyntax>> GetLocalChains(
        StatementSyntax statement,
        ILocalSymbol local,
        SemanticModel semanticModel)
    {
        foreach (var invocation in statement.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (TryGetOuterInvocation(invocation, out _))
            {
                continue;
            }

            if (!IsChainRootedAtLocal(invocation, local, semanticModel))
            {
                continue;
            }

            var innermost = GetInnermostInvocation(invocation);
            yield return GetFluentChain(innermost);
        }
    }

    private static bool IsChainRootedAtLocal(
        InvocationExpressionSyntax invocation,
        ILocalSymbol local,
        SemanticModel semanticModel)
    {
        var innermost = GetInnermostInvocation(invocation);
        if (innermost.Expression is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax receiver })
        {
            return false;
        }

        var symbol = semanticModel.GetSymbolInfo(receiver).Symbol;
        return SymbolEqualityComparer.Default.Equals(symbol, local);
    }
}
