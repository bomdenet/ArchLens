using System.Text.RegularExpressions;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ArchLens.Extraction.Roslyn;

internal sealed record RazorQualifiedCall(
    string ReceiverTypeOrName,
    string MethodName,
    int Line,
    bool IsChained,
    bool IsObjectCreation = false);

internal sealed record RazorCodeMethodInfo(
    string MethodId,
    string Name,
    AccessibilityKind Accessibility,
    bool IsStatic,
    bool IsOverride,
    bool IsBlazorLifecycle,
    int StartLine,
    int LineCount,
    int CyclomaticComplexity,
    int CognitiveComplexity,
    IReadOnlyList<string> CalledMethodNames,
    IReadOnlyList<RazorQualifiedCall> QualifiedCalls);

internal sealed record RazorCodeAnalysisResult(
    int TotalCyclomatic,
    int MaxMethodCyclomatic,
    int TotalCognitive,
    int MaxMethodCognitive,
    int MemberCount,
    int Lcom4,
    IReadOnlyList<(string TypeName, int Line)> ReferencedTypes,
    IReadOnlyList<RazorCodeMethodInfo> Methods,
    IReadOnlySet<string> CalledFromPropertiesAndFields,
    IReadOnlyList<(string Name, IReadOnlySet<string> Uses)> InstanceMethodUses,
    IReadOnlySet<string> FieldOrPropNames,
    IReadOnlyDictionary<string, string> MemberTypes,
    IReadOnlyList<RazorQualifiedCall>? MemberBodyCalls = null,
    IReadOnlyList<IReadOnlyList<string>>? Lcom4Clusters = null);

internal sealed record RazorComponentInfo(
    string TypeId,
    string SimpleName,
    string Namespace,
    string ProjectName,
    string OutputKind,
    string RelativePath,
    int LineCount,
    bool IsEntryPoint,
    IReadOnlyList<string> UsingNamespaces,
    string Content);

internal sealed record RazorProjectScanResult(
    List<RazorComponentInfo> Components,
    int TotalRazorFiles);

/// <summary>
/// Scans Blazor / Razor component files (*.razor) in a project directory to discover:
/// - Component type nodes (including markup-only components without .razor.cs code-behind)
/// - Entry points (@page routes, App/Routes/MainLayout, LayoutComponentBase)
/// - Type references (&lt;Component /&gt;, @inject, @inherits, @implements, @typeof, nameof, and C# type usage in markup/@code).
/// </summary>
internal static partial class RazorMetadataScanner
{
    [GeneratedRegex(@"^\s*@namespace\s+([A-Za-z_][A-Za-z0-9_\.]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex NamespaceDirectiveRegex();

    [GeneratedRegex(@"^\s*@using\s+(?:static\s+)?(?:[A-Za-z_][A-Za-z0-9_]*\s*=\s*)?([A-Za-z_][A-Za-z0-9_\.]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex UsingDirectiveRegex();

    [GeneratedRegex(@"^\s*@page\b", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex PageDirectiveRegex();

    [GeneratedRegex(@"^\s*@inherits\s+([A-Za-z_][A-Za-z0-9_\.<>,\s\?]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex InheritsDirectiveRegex();

    [GeneratedRegex(@"^\s*@implements\s+([A-Za-z_][A-Za-z0-9_\.<>,\s\?]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ImplementsDirectiveRegex();

    [GeneratedRegex(@"^\s*@inject\s+([A-Za-z_][A-Za-z0-9_\.<>,\s\?]*?)\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex InjectDirectiveRegex();

    [GeneratedRegex(@"^\s*@layout\s+([A-Za-z_][A-Za-z0-9_\.]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex LayoutDirectiveRegex();

    [GeneratedRegex(@"^\s*@typeparam\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex TypeParamDirectiveRegex();

    [GeneratedRegex(@"<\s*([A-Z][A-Za-z0-9_]*)(?:\s|/|>)", RegexOptions.CultureInvariant)]
    private static partial Regex ComponentTagRegex();

    [GeneratedRegex(@"\b(?:typeof|nameof)\s*\(\s*([A-Za-z_][A-Za-z0-9_\.]*)", RegexOptions.CultureInvariant)]
    private static partial Regex TypeofNameofRegex();

    [GeneratedRegex(@"\bnew\s+([A-Z][A-Za-z0-9_\.]*)\s*(?:<|\(|\{)", RegexOptions.CultureInvariant)]
    private static partial Regex ObjectCreationRegex();

    [GeneratedRegex(@"@\s*\(?\s*([A-Z][A-Za-z0-9_]*)\s*\.", RegexOptions.CultureInvariant)]
    private static partial Regex RazorStaticReceiverRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_\.])([A-Z][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)(\s*(?:<[^>\r\n]+>)?\s*\()?", RegexOptions.CultureInvariant)]
    private static partial Regex MarkupStaticMemberRegex();

    [GeneratedRegex(@"<\s*([a-z][a-z0-9-]*)(?=[\s/>])", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagNameRegex();

    [GeneratedRegex(@"@(?:code|functions)\s*\{", RegexOptions.CultureInvariant)]
    private static partial Regex CodeBlockStartRegex();

    [GeneratedRegex(@"(?:@""(?:""""|[^""])*""|""(?:\\.|[^""\\\r\n])*"")", RegexOptions.CultureInvariant)]
    private static partial Regex CSharpStringLiteralRegex();

    [GeneratedRegex(@"(?:\.|\?\.)\s*([A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^>\r\n]+>)?\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex MemberCallRegex();

    [GeneratedRegex(@"\b([A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^>\r\n]+>)?\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex DirectCallRegex();

    [GeneratedRegex(@"@on[a-z]+(?::[a-z]+)?\s*=\s*""\s*@?(?:\(\s*)?([A-Za-z_][A-Za-z0-9_]*)(?:\s*\))?\s*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RazorEventHandlerRegex();

    [GeneratedRegex(@"@on[a-z]+(?::[a-z]+)?\s*=\s*""\s*@?(?:\(\s*)?(?:[A-Za-z_][A-Za-z0-9_]*\.)+([A-Za-z_][A-Za-z0-9_]*)(?:\s*\))?\s*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RazorQualifiedEventHandlerRegex();

    // Match Blazor component parameter / directive attributes (PascalCase parameters like OnClick="..." or @bind/@ref),
    // excluding plain lowercase HTML attributes such as title="Unused" or class="Foo".
    [GeneratedRegex(@"(?:@bind[A-Za-z0-9_:-]*|@ref|\b[A-Z][A-Za-z0-9_]*)\s*=\s*""\s*@?([A-Za-z_][A-Za-z0-9_]*)\s*""", RegexOptions.CultureInvariant)]
    private static partial Regex RazorAttributeIdentifierRegex();

    [GeneratedRegex(@"@\*\s*[\s\S]*?\*@", RegexOptions.CultureInvariant)]
    private static partial Regex RazorCommentRegex();

    [GeneratedRegex(@"<!--[\s\S]*?-->", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"//[^\r\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex SingleLineCommentRegex();

    [GeneratedRegex(@"/\*[\s\S]*?\*/", RegexOptions.CultureInvariant)]
    private static partial Regex MultiLineCommentRegex();

    private static readonly HashSet<string> EntryPointFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "App", "Routes", "MainLayout", "NavMenu", "HeadOutlet", "ReconnectModal"
    };

    private static readonly HashSet<string> CommonSystemOrHtmlIdentifiers = new(StringComparer.Ordinal)
    {
        "String", "Object", "Int32", "Int64", "Boolean", "Decimal", "Double", "Single", "Byte", "Char",
        "DateTime", "DateTimeOffset", "TimeSpan", "Guid", "Uri", "Type", "Exception", "Task", "ValueTask",
        "Action", "Func", "List", "Dictionary", "HashSet", "IEnumerable", "IReadOnlyList", "IReadOnlyDictionary",
        "CancellationToken", "EventCallback", "RenderFragment", "MarkupString", "ElementReference",
        "Parameter", "CascadingParameter", "Inject", "Layout", "NavigationManager", "IJSRuntime",
        "ComponentBase", "LayoutComponentBase", "OwningComponentBase", "ErrorBoundary", "CascadingValue",
        "AuthorizeView", "AuthorizeRouteView", "RouteView", "Router", "FocusOnNavigate", "PageTitle",
        "SectionOutlet", "SectionContent", "EditForm", "InputText", "InputNumber", "InputSelect",
        "InputCheckbox", "DataAnnotationsValidator", "ValidationSummary", "ValidationMessage",
        "NavLink", "Virtualize", "DynamicComponent", "Found", "NotFound", "ChildContent", "Body",
        "True", "False", "Null", "Console", "Math", "Enum", "Array", "Enumerable", "Path", "File",
        "DOCTYPE", "HTML", "HEAD", "BODY", "SVG", "DIV", "SPAN", "UTF"
    };

    public static RazorProjectScanResult ScanProjectDirectory(
        string? projectFilePath,
        string projectName,
        string? rootNamespace,
        string outputKind,
        string rootDir,
        IReadOnlyList<string>? extraGlobalUsings = null)
    {
        var components = new List<RazorComponentInfo>();
        if (string.IsNullOrWhiteSpace(projectFilePath))
        {
            return new RazorProjectScanResult(components, 0);
        }

        var projectDir = Path.GetDirectoryName(Path.GetFullPath(projectFilePath));
        if (string.IsNullOrWhiteSpace(projectDir) || !Directory.Exists(projectDir))
        {
            return new RazorProjectScanResult(components, 0);
        }

        var razorFiles = EnumerateRazorFiles(projectDir);
        if (razorFiles.Count == 0)
        {
            return new RazorProjectScanResult(components, 0);
        }

        var effectiveRootNs = string.IsNullOrWhiteSpace(rootNamespace) ? projectName : rootNamespace.Trim();

        // Collect _Imports.razor files per directory
        var importsByDir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in razorFiles)
        {
            if (Path.GetFileName(file).Equals("_Imports.razor", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var text = File.ReadAllText(file);
                    var dir = Path.GetDirectoryName(file) ?? projectDir;
                    importsByDir[dir] = ExtractUsings(text);
                }
                catch
                {
                    // Ignore unreadable _Imports.razor
                }
            }
        }

        foreach (var file in razorFiles)
        {
            var fileName = Path.GetFileName(file);
            if (fileName.Equals("_Imports.razor", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string content;
            try
            {
                content = File.ReadAllText(file);
            }
            catch
            {
                continue;
            }

            var simpleName = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrWhiteSpace(simpleName) || simpleName.StartsWith('_'))
            {
                continue;
            }

            var ns = ResolveComponentNamespace(content, file, projectDir, effectiveRootNs);
            var typeParams = ExtractTypeParameters(content);
            var genericSuffix = typeParams.Count > 0 ? $"<{string.Join(", ", typeParams)}>" : string.Empty;
            var typeId = string.IsNullOrWhiteSpace(ns)
                ? $"{simpleName}{genericSuffix}"
                : $"{ns}.{simpleName}{genericSuffix}";
            var relPath = SymbolDependencyExtractor.MakeRelativePath(rootDir, file);
            var lineCount = CountLines(content);

            var usings = CollectEffectiveUsings(file, projectDir, importsByDir, content, extraGlobalUsings);
            var isEntryPoint = PageDirectiveRegex().IsMatch(content) ||
                               EntryPointFileNames.Contains(simpleName) ||
                               content.Contains("LayoutComponentBase", StringComparison.Ordinal) ||
                               content.Contains("[Route(", StringComparison.Ordinal);

            components.Add(new RazorComponentInfo(
                TypeId: typeId,
                SimpleName: simpleName,
                Namespace: ns,
                ProjectName: projectName,
                OutputKind: outputKind,
                RelativePath: relPath,
                LineCount: lineCount,
                IsEntryPoint: isEntryPoint,
                UsingNamespaces: usings,
                Content: content));
        }

        return new RazorProjectScanResult(components, razorFiles.Count);
    }

    private static readonly HashSet<string> BlazorLifecycleMethodNames = new(StringComparer.Ordinal)
    {
        "OnInitialized", "OnInitializedAsync", "OnParametersSet", "OnParametersSetAsync",
        "OnAfterRender", "OnAfterRenderAsync", "ShouldRender", "SetParametersAsync",
        "Dispose", "DisposeAsync", "BuildRenderTree"
    };

    public static RazorCodeAnalysisResult AnalyzeCodeBlocks(RazorComponentInfo comp)
    {
        var stripped = StripComments(comp.Content);
        var markupOnly = BlankCodeBlocksPreservingLines(stripped);
        var (markupCc, markupCog) = ComputeMarkupComplexity(markupOnly);
        var memberTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in InjectDirectiveRegex().Matches(stripped))
        {
            var injectType = m.Groups[1].Value.Trim().TrimEnd('?');
            var injectName = m.Groups[2].Value.Trim();
            if (!string.IsNullOrWhiteSpace(injectType) && !string.IsNullOrWhiteSpace(injectName))
            {
                memberTypes[injectName] = injectType;
            }
        }

        var blocks = ExtractCodeBlocks(stripped);
        if (blocks.Count == 0)
        {
            return new RazorCodeAnalysisResult(
                markupCc, 0, markupCog, 0, 0, 0, [], [],
                new HashSet<string>(StringComparer.Ordinal),
                [],
                new HashSet<string>(StringComparer.Ordinal),
                memberTypes);
        }

        // Keep totalCc/totalCog inclusive of markup, but do not let synthetic BuildRenderTree markup
        // branching inflate MaxMethodCyclomatic / MaxMethodCognitive (score @code methods only for peaks).
        var totalCc = markupCc;
        var maxCc = 0;
        var totalCog = markupCog;
        var maxCog = 0;
        var memberCount = 0;
        var refTypes = new List<(string TypeName, int Line)>();
        var methods = new List<RazorCodeMethodInfo>();
        var fieldOrPropNames = new HashSet<string>(StringComparer.Ordinal);
        var methodMemberUses = new List<(string Name, HashSet<string> Uses)>();
        var calledFromPropsAndFields = new HashSet<string>(StringComparer.Ordinal);
        var memberBodyCalls = new List<RazorQualifiedCall>();

        foreach (var (body, startLine) in blocks)
        {
            var wrapped = "class __RazorCode {\n" + body + "\n}";
            var tree = CSharpSyntaxTree.ParseText(wrapped);
            var root = tree.GetRoot();
            var classDecl = root.DescendantNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault();
            if (classDecl is null)
            {
                continue;
            }

            foreach (var member in classDecl.Members)
            {
                switch (member)
                {
                    case FieldDeclarationSyntax f:
                        memberCount += f.Declaration.Variables.Count;
                        var fieldTypeStr = f.Declaration.Type.ToString().Trim().TrimEnd('?');
                        foreach (var v in f.Declaration.Variables)
                        {
                            var fName = v.Identifier.ValueText;
                            fieldOrPropNames.Add(fName);
                            if (!string.IsNullOrWhiteSpace(fieldTypeStr) && fieldTypeStr != "var")
                            {
                                memberTypes[fName] = fieldTypeStr;
                            }
                            if (v.Initializer is not null)
                            {
                                foreach (var id in v.Initializer.DescendantNodes().OfType<IdentifierNameSyntax>())
                                {
                                    calledFromPropsAndFields.Add(id.Identifier.ValueText);
                                }
                                CollectQualifiedCallsFromBody(v.Initializer, startLine, null, memberTypes, memberBodyCalls);
                            }
                        }
                        break;
                    case PropertyDeclarationSyntax p:
                        memberCount++;
                        var propName = p.Identifier.ValueText;
                        fieldOrPropNames.Add(propName);
                        var propTypeStr = p.Type.ToString().Trim().TrimEnd('?');
                        if (!string.IsNullOrWhiteSpace(propTypeStr) && propTypeStr != "var")
                        {
                            memberTypes[propName] = propTypeStr;
                        }
                        if (p.ExpressionBody is not null)
                        {
                            var cc = CyclomaticComplexityWalker.Calculate(p.ExpressionBody);
                            var cog = CognitiveComplexityWalker.Calculate(p.ExpressionBody);
                            totalCc += cc; totalCog += cog;
                            if (cc > maxCc) maxCc = cc;
                            if (cog > maxCog) maxCog = cog;
                            CollectQualifiedCallsFromBody(p.ExpressionBody, startLine, null, memberTypes, memberBodyCalls);
                        }
                        if (p.AccessorList is not null)
                        {
                            foreach (var acc in p.AccessorList.Accessors)
                            {
                                SyntaxNode? accBody = (SyntaxNode?)acc.Body ?? acc.ExpressionBody;
                                if (accBody is not null)
                                {
                                    var cc = CyclomaticComplexityWalker.Calculate(accBody);
                                    var cog = CognitiveComplexityWalker.Calculate(accBody);
                                    totalCc += cc; totalCog += cog;
                                    if (cc > maxCc) maxCc = cc;
                                    if (cog > maxCog) maxCog = cog;
                                }
                            }
                            CollectQualifiedCallsFromBody(p.AccessorList, startLine, null, memberTypes, memberBodyCalls);
                        }
                        if (p.Initializer is not null)
                        {
                            CollectQualifiedCallsFromBody(p.Initializer, startLine, null, memberTypes, memberBodyCalls);
                        }
                        foreach (var id in p.DescendantNodes().OfType<IdentifierNameSyntax>())
                        {
                            calledFromPropsAndFields.Add(id.Identifier.ValueText);
                        }
                        break;
                    case MethodDeclarationSyntax m:
                    {
                        memberCount++;
                        var cc = CyclomaticComplexityWalker.Calculate(m);
                        var cog = CognitiveComplexityWalker.Calculate(m, m.Identifier.ValueText, m.ParameterList.Parameters.Count);
                        totalCc += cc; totalCog += cog;
                        if (cc > maxCc) maxCc = cc;
                        if (cog > maxCog) maxCog = cog;

                        var span = m.GetLocation().GetLineSpan();
                        // Subtract 1 for the synthetic "class __RazorCode {\n" wrapper line
                        var mStartLine = startLine + Math.Max(0, span.StartLinePosition.Line - 1);
                        var mLines = Math.Max(1, span.EndLinePosition.Line - span.StartLinePosition.Line + 1);
                        var mName = m.Identifier.ValueText;
                        var mTypeParams = m.TypeParameterList is { Parameters.Count: > 0 }
                            ? $"<{string.Join(", ", m.TypeParameterList.Parameters.Select(tp => tp.Identifier.ValueText))}>"
                            : string.Empty;
                        var paramSig = string.Join(", ", m.ParameterList.Parameters.Select(p => p.Type?.ToString().Trim() ?? "object"));
                        var methodId = $"{comp.TypeId}.{mName}{mTypeParams}({paramSig})";
                        var isStatic = m.Modifiers.Any(SyntaxKind.StaticKeyword);
                        var isOverride = m.Modifiers.Any(SyntaxKind.OverrideKeyword);
                        var hasJsInvokable = m.AttributeLists.SelectMany(a => a.Attributes)
                            .Any(a => a.Name.ToString().Contains("JSInvokable", StringComparison.Ordinal));
                        var isLifecycle = isOverride || hasJsInvokable || BlazorLifecycleMethodNames.Contains(mName);
                        var acc = MapSyntaxAccessibility(m.Modifiers);

                        var calledNames = new HashSet<string>(StringComparer.Ordinal);
                        var qualifiedCalls = new List<RazorQualifiedCall>();
                        var idents = new HashSet<string>(StringComparer.Ordinal);
                        var localTypes = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var param in m.ParameterList.Parameters)
                        {
                            var pt = param.Type?.ToString().Trim().TrimEnd('?');
                            if (!string.IsNullOrWhiteSpace(pt)) localTypes[param.Identifier.ValueText] = pt;
                        }

                        SyntaxNode? bodyRoot = (SyntaxNode?)m.Body ?? m.ExpressionBody;
                        if (bodyRoot is not null)
                        {
                            CollectQualifiedCallsFromBody(bodyRoot, startLine, localTypes, memberTypes, qualifiedCalls, calledNames, idents);
                        }

                        if (!isStatic && !Lcom4Calculator.IsTrivialNoOpSyntax(m))
                        {
                            methodMemberUses.Add((mName, idents));
                        }

                        methods.Add(new RazorCodeMethodInfo(
                            MethodId: methodId,
                            Name: mName,
                            Accessibility: acc,
                            IsStatic: isStatic,
                            IsOverride: isOverride,
                            IsBlazorLifecycle: isLifecycle,
                            StartLine: mStartLine,
                            LineCount: mLines,
                            CyclomaticComplexity: cc,
                            CognitiveComplexity: cog,
                            CalledMethodNames: calledNames.ToList(),
                            QualifiedCalls: qualifiedCalls));
                        break;
                    }
                    case BaseTypeDeclarationSyntax nestedType:
                        memberCount++;
                        CollectQualifiedCallsFromBody(nestedType, startLine, null, memberTypes, memberBodyCalls);
                        foreach (var id in nestedType.DescendantNodes().OfType<IdentifierNameSyntax>())
                        {
                            calledFromPropsAndFields.Add(id.Identifier.ValueText);
                        }
                        break;
                    case EventDeclarationSyntax or EventFieldDeclarationSyntax:
                        memberCount++;
                        break;
                }
            }

            // Collect real C# AST type references (never string literals, comments, or right-hand member accesses)
            CollectAstTypeReferences(classDecl, startLine, refTypes);
        }

        var (lcom4, lcom4Clusters) = ComputeCodeBlockLcom4WithClusters(methodMemberUses, fieldOrPropNames);
        var readonlyUses = methodMemberUses
            .Select(m => (m.Name, (IReadOnlySet<string>)m.Uses))
            .ToList();
        return new RazorCodeAnalysisResult(
            totalCc, maxCc, totalCog, maxCog, memberCount, lcom4, refTypes, methods,
            calledFromPropsAndFields, readonlyUses, fieldOrPropNames, memberTypes, memberBodyCalls, lcom4Clusters);
    }

    private static readonly HashSet<string> DiServiceGetterMethods = new(StringComparer.Ordinal)
    {
        "GetService",
        "GetRequiredService",
        "GetKeyedService",
        "GetRequiredKeyedService"
    };

    private static void CollectQualifiedCallsFromBody(
        SyntaxNode bodyRoot,
        int startLine,
        Dictionary<string, string>? initialLocalTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        List<RazorQualifiedCall> qualifiedCalls,
        HashSet<string>? calledNames = null,
        HashSet<string>? idents = null)
    {
        var localTypes = initialLocalTypes is not null
            ? new Dictionary<string, string>(initialLocalTypes, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        // Tracks `var lobby = RequiredSession.Lobby;` or `if (Session.Lobby is { } lobby)` back to the root owner type.
        var chainedLocalRoots = new Dictionary<string, string>(StringComparer.Ordinal);

        static ExpressionSyntax UnwrapExpression(ExpressionSyntax expr)
        {
            while (true)
            {
                switch (expr)
                {
                    case ParenthesizedExpressionSyntax paren:
                        expr = paren.Expression;
                        break;
                    case AwaitExpressionSyntax awaitExpr:
                        expr = awaitExpr.Expression;
                        break;
                    case PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                        expr = postfix.Operand;
                        break;
                    default:
                        return expr;
                }
            }
        }

        static string? TryExtractDiServiceResolutionType(ExpressionSyntax expr)
        {
            expr = UnwrapExpression(expr);
            if (expr is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } coal)
            {
                return TryExtractDiServiceResolutionType(coal.Left) ?? TryExtractDiServiceResolutionType(coal.Right);
            }

            while (expr is ConditionalAccessExpressionSyntax cond)
            {
                expr = UnwrapExpression(cond.WhenNotNull);
            }

            if (expr is InvocationExpressionSyntax inv)
            {
                GenericNameSyntax? genericName = inv.Expression switch
                {
                    GenericNameSyntax gn => gn,
                    MemberAccessExpressionSyntax { Name: GenericNameSyntax maGn } => maGn,
                    MemberBindingExpressionSyntax { Name: GenericNameSyntax mbGn } => mbGn,
                    _ => null
                };

                if (genericName is not null &&
                    DiServiceGetterMethods.Contains(genericName.Identifier.ValueText) &&
                    genericName.TypeArgumentList.Arguments.Count == 1)
                {
                    var typeArg = genericName.TypeArgumentList.Arguments[0].ToString().Trim().TrimEnd('?');
                    if (!string.IsNullOrWhiteSpace(typeArg))
                    {
                        return typeArg;
                    }
                }
            }

            return null;
        }

        static InvocationExpressionSyntax? FindDirectMemberBindingInvocation(ExpressionSyntax expr)
        {
            expr = UnwrapExpression(expr);
            while (true)
            {
                if (expr is InvocationExpressionSyntax inv)
                {
                    if (inv.Expression is MemberBindingExpressionSyntax)
                    {
                        return inv;
                    }
                    if (inv.Expression is MemberAccessExpressionSyntax ma)
                    {
                        expr = UnwrapExpression(ma.Expression);
                        continue;
                    }
                }
                return null;
            }
        }

        (string? RootType, bool IsChained, bool IsObjectCreation) ResolveReceiverChain(ExpressionSyntax expr)
        {
            expr = UnwrapExpression(expr);
            if (TryExtractDiServiceResolutionType(expr) is { } diServiceType)
            {
                return (diServiceType, false, false);
            }

            if (expr is ObjectCreationExpressionSyntax objCreate)
            {
                var createdType = objCreate.Type.ToString().Trim().TrimEnd('?');
                return string.IsNullOrWhiteSpace(createdType) ? (null, false, false) : (createdType, false, true);
            }

            if (expr is IdentifierNameSyntax recvId)
            {
                var recv = recvId.Identifier.ValueText;
                if (localTypes.TryGetValue(recv, out var lt)) return (lt, false, false);
                if (memberTypes.TryGetValue(recv, out var mt)) return (mt, false, false);
                if (chainedLocalRoots.TryGetValue(recv, out var cr)) return (cr, true, false);
                return (recv, false, false);
            }

            if (expr is MemberAccessExpressionSyntax or ConditionalAccessExpressionSyntax)
            {
                ExpressionSyntax cur = expr;
                while (cur is MemberAccessExpressionSyntax maInner || cur is ConditionalAccessExpressionSyntax caInner)
                {
                    cur = cur is MemberAccessExpressionSyntax ma2 ? ma2.Expression : ((ConditionalAccessExpressionSyntax)cur).Expression;
                    cur = UnwrapExpression(cur);
                }

                if (cur is InvocationExpressionSyntax rootInv && rootInv.Expression is MemberAccessExpressionSyntax rootInvMa)
                {
                    cur = UnwrapExpression(rootInvMa.Expression);
                }

                if (cur is ObjectCreationExpressionSyntax rootCreate)
                {
                    var createdType = rootCreate.Type.ToString().Trim().TrimEnd('?');
                    return string.IsNullOrWhiteSpace(createdType) ? (null, true, false) : (createdType, true, true);
                }

                if (cur is IdentifierNameSyntax rootId)
                {
                    var recv = rootId.Identifier.ValueText;
                    var resolved = localTypes.GetValueOrDefault(recv)
                        ?? memberTypes.GetValueOrDefault(recv)
                        ?? chainedLocalRoots.GetValueOrDefault(recv)
                        ?? recv;
                    return (resolved, true, false);
                }
            }

            if (expr is InvocationExpressionSyntax invExpr && invExpr.Expression is MemberAccessExpressionSyntax invMa)
            {
                var (innerRoot, _, innerCreate) = ResolveReceiverChain(invMa.Expression);
                if (innerRoot is not null)
                {
                    return (innerRoot, true, innerCreate);
                }
            }

            return (null, false, false);
        }

        foreach (var param in bodyRoot.DescendantNodes().OfType<ParameterSyntax>())
        {
            var pt = param.Type?.ToString().Trim().TrimEnd('?');
            if (!string.IsNullOrWhiteSpace(pt))
            {
                localTypes.TryAdd(param.Identifier.ValueText, pt);
            }
        }

        foreach (var declPat in bodyRoot.DescendantNodes().OfType<DeclarationPatternSyntax>())
        {
            if (declPat.Designation is SingleVariableDesignationSyntax desig)
            {
                var pt = declPat.Type.ToString().Trim().TrimEnd('?');
                if (!string.IsNullOrWhiteSpace(pt) && pt != "var")
                {
                    localTypes.TryAdd(desig.Identifier.ValueText, pt);
                }
            }
        }

        foreach (var vDecl in bodyRoot.DescendantNodes().OfType<VariableDeclarationSyntax>())
        {
            var declaredType = vDecl.Type.ToString().Trim().TrimEnd('?');
            foreach (var v in vDecl.Variables)
            {
                if (!string.IsNullOrWhiteSpace(declaredType) && declaredType != "var")
                {
                    localTypes[v.Identifier.ValueText] = declaredType;
                }
                else if (v.Initializer?.Value is { } initExpr)
                {
                    var unwrapped = UnwrapExpression(initExpr);
                    if (unwrapped is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } coal)
                    {
                        unwrapped = UnwrapExpression(coal.Left);
                    }

                    if (TryExtractDiServiceResolutionType(unwrapped) is { } diServiceType)
                    {
                        localTypes[v.Identifier.ValueText] = diServiceType;
                    }
                    else if (unwrapped is ObjectCreationExpressionSyntax objCreate)
                    {
                        localTypes[v.Identifier.ValueText] = objCreate.Type.ToString().Trim().TrimEnd('?');
                    }
                    else
                    {
                        var (rootType, isChained, _) = ResolveReceiverChain(unwrapped);
                        if (!string.IsNullOrWhiteSpace(rootType))
                        {
                            if (isChained)
                            {
                                chainedLocalRoots[v.Identifier.ValueText] = rootType;
                            }
                            else if (unwrapped is IdentifierNameSyntax idInit &&
                                     (localTypes.ContainsKey(idInit.Identifier.ValueText) || memberTypes.ContainsKey(idInit.Identifier.ValueText)))
                            {
                                localTypes[v.Identifier.ValueText] = rootType;
                            }
                        }
                    }
                }
            }
        }

        foreach (var isPattern in bodyRoot.DescendantNodes().OfType<IsPatternExpressionSyntax>())
        {
            if (isPattern.Pattern is RecursivePatternSyntax recPat &&
                recPat.Designation is SingleVariableDesignationSyntax desig)
            {
                var varName = desig.Identifier.ValueText;
                if (recPat.Type is not null)
                {
                    var pt = recPat.Type.ToString().Trim().TrimEnd('?');
                    if (!string.IsNullOrWhiteSpace(pt) && pt != "var")
                    {
                        localTypes.TryAdd(varName, pt);
                    }
                }
                else if (TryExtractDiServiceResolutionType(isPattern.Expression) is { } diServiceType)
                {
                    localTypes.TryAdd(varName, diServiceType);
                }
                else
                {
                    var (rootType, isChained, _) = ResolveReceiverChain(isPattern.Expression);
                    if (!string.IsNullOrWhiteSpace(rootType))
                    {
                        if (isChained) chainedLocalRoots.TryAdd(varName, rootType);
                        else localTypes.TryAdd(varName, rootType);
                    }
                }
            }
        }

        foreach (var n in bodyRoot.DescendantNodes())
        {
            if (n is ConditionalAccessExpressionSyntax condAccess &&
                FindDirectMemberBindingInvocation(condAccess.WhenNotNull) is { Expression: MemberBindingExpressionSyntax { Name: SimpleNameSyntax condCallee } } condInv)
            {
                var invLine = startLine + Math.Max(0, condInv.GetLocation().GetLineSpan().StartLinePosition.Line - 1);
                var (rootType, isChained, isCreate) = ResolveReceiverChain(condAccess.Expression);
                if (!string.IsNullOrWhiteSpace(rootType))
                {
                    qualifiedCalls.Add(new RazorQualifiedCall(rootType, condCallee.Identifier.ValueText, invLine, isChained, isCreate));
                }
            }
            else if (n is InvocationExpressionSyntax inv)
            {
                var callee = inv.Expression switch
                {
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    GenericNameSyntax gn => gn.Identifier.ValueText,
                    MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: SimpleNameSyntax sn } => sn.Identifier.ValueText,
                    _ => null
                };
                if (!string.IsNullOrEmpty(callee))
                {
                    calledNames?.Add(callee);
                }
                else if (inv.Expression is MemberAccessExpressionSyntax { Name: SimpleNameSyntax qualCallee } ma &&
                         ma.Expression is not ThisExpressionSyntax)
                {
                    var invLine = startLine + Math.Max(0, inv.GetLocation().GetLineSpan().StartLinePosition.Line - 1);
                    var (rootType, isChained, isCreate) = ResolveReceiverChain(ma.Expression);
                    if (!string.IsNullOrWhiteSpace(rootType))
                    {
                        qualifiedCalls.Add(new RazorQualifiedCall(rootType, qualCallee.Identifier.ValueText, invLine, isChained, isCreate));
                    }
                }
            }
            else if (n is MemberAccessExpressionSyntax { Name: SimpleNameSyntax mgCallee } mgMa &&
                     mgMa.Expression is not ThisExpressionSyntax &&
                     mgMa.Parent is ArgumentSyntax)
            {
                var mgLine = startLine + Math.Max(0, mgMa.GetLocation().GetLineSpan().StartLinePosition.Line - 1);
                var (rootType, isChained, isCreate) = ResolveReceiverChain(mgMa.Expression);
                if (!string.IsNullOrWhiteSpace(rootType))
                {
                    qualifiedCalls.Add(new RazorQualifiedCall(rootType, mgCallee.Identifier.ValueText, mgLine, isChained, isCreate));
                }
            }
            else if (n is IdentifierNameSyntax idName && (idents is not null || calledNames is not null))
            {
                var text = idName.Identifier.ValueText;
                idents?.Add(text);
                if (idName.Parent is not MemberAccessExpressionSyntax ma || ma.Expression is ThisExpressionSyntax)
                {
                    calledNames?.Add(text);
                }
            }
        }
    }

    private static (int Cyclomatic, int Cognitive) ComputeMarkupComplexity(string markup)
    {
        if (string.IsNullOrWhiteSpace(markup))
        {
            return (0, 0);
        }

        var decisions = 0;
        var cognitive = 0;
        var braceStack = new Stack<byte>(); // 0 = plain block, 1 = control-flow nesting block, 2 = @{ ... } inline code block
        var nestingDepth = 0;
        var inlineCodeBlockDepth = 0;
        var pendingControlBrace = false;

        int i = 0;
        var len = markup.Length;

        bool MatchKeywordAt(int pos, string kw)
        {
            if (pos < 0 || pos + kw.Length > len) return false;
            if (!markup.AsSpan(pos, kw.Length).Equals(kw, StringComparison.Ordinal)) return false;
            if (pos + kw.Length < len && (char.IsLetterOrDigit(markup[pos + kw.Length]) || markup[pos + kw.Length] == '_'))
            {
                return false;
            }
            return true;
        }

        void CountConditionOperators(int openParenIdx, out int closeParenIdx)
        {
            var pDepth = 0;
            var inStr = false;
            var inChar = false;
            string? lastLogical = null;
            closeParenIdx = openParenIdx;

            for (var j = openParenIdx; j < len; j++)
            {
                var ch = markup[j];
                if (inStr)
                {
                    if (ch == '\\') { j++; continue; }
                    if (ch == '"') inStr = false;
                    continue;
                }
                if (inChar)
                {
                    if (ch == '\\') { j++; continue; }
                    if (ch == '\'') inChar = false;
                    continue;
                }
                if (ch == '"') { inStr = true; continue; }
                if (ch == '\'') { inChar = true; continue; }

                if (ch == '(') { pDepth++; continue; }
                if (ch == ')')
                {
                    pDepth--;
                    if (pDepth == 0)
                    {
                        closeParenIdx = j;
                        return;
                    }
                    continue;
                }

                if (j + 1 < len)
                {
                    var two = markup.AsSpan(j, 2);
                    if (two.Equals("&&", StringComparison.Ordinal) || two.Equals("||", StringComparison.Ordinal))
                    {
                        decisions++;
                        var op = two.ToString();
                        if (!string.Equals(lastLogical, op, StringComparison.Ordinal))
                        {
                            cognitive++;
                            lastLogical = op;
                        }
                        j++;
                        continue;
                    }
                    if (two.Equals("??", StringComparison.Ordinal))
                    {
                        decisions++;
                        j++;
                        continue;
                    }
                }
                if (ch == '?' && j + 1 < len && markup[j + 1] != '?' && markup[j + 1] != '.' && markup[j + 1] != '[')
                {
                    decisions++;
                    cognitive += 1 + nestingDepth;
                }
            }
        }

        while (i < len)
        {
            var c = markup[i];

            if (c == '"')
            {
                i++;
                while (i < len)
                {
                    if (markup[i] == '\\') { i += 2; continue; }
                    if (markup[i] == '"') { i++; break; }
                    i++;
                }
                continue;
            }

            if (c == '{')
            {
                braceStack.Push(pendingControlBrace ? (byte)1 : (byte)0);
                if (pendingControlBrace)
                {
                    nestingDepth++;
                    pendingControlBrace = false;
                }
                i++;
                continue;
            }

            if (c == '}')
            {
                if (braceStack.Count > 0)
                {
                    var popped = braceStack.Pop();
                    if (popped == 1)
                    {
                        nestingDepth = Math.Max(0, nestingDepth - 1);
                    }
                    else if (popped == 2)
                    {
                        inlineCodeBlockDepth = Math.Max(0, inlineCodeBlockDepth - 1);
                    }
                }
                i++;
                // Check for trailing `else if (...)` or `else {` or `catch (...)` right after `}`
                var k = i;
                while (k < len && char.IsWhiteSpace(markup[k])) k++;
                if (MatchKeywordAt(k, "else"))
                {
                    var afterElse = k + 4;
                    while (afterElse < len && char.IsWhiteSpace(markup[afterElse])) afterElse++;
                    if (MatchKeywordAt(afterElse, "if"))
                    {
                        decisions++;
                        cognitive++;
                        var p = afterElse + 2;
                        while (p < len && char.IsWhiteSpace(markup[p])) p++;
                        if (p < len && markup[p] == '(')
                        {
                            CountConditionOperators(p, out var closeP);
                            i = closeP + 1;
                        }
                        else
                        {
                            i = afterElse + 2;
                        }
                        pendingControlBrace = true;
                        continue;
                    }
                    else if (afterElse < len && markup[afterElse] == '{')
                    {
                        cognitive++;
                        i = afterElse;
                        pendingControlBrace = true;
                        continue;
                    }
                }
                else if (MatchKeywordAt(k, "catch"))
                {
                    decisions++;
                    cognitive += 1 + nestingDepth;
                    var p = k + 5;
                    while (p < len && char.IsWhiteSpace(markup[p])) p++;
                    if (p < len && markup[p] == '(')
                    {
                        CountConditionOperators(p, out var closeP);
                        i = closeP + 1;
                    }
                    else
                    {
                        i = k + 5;
                    }
                    pendingControlBrace = true;
                    continue;
                }
                continue;
            }

            if (c == '@')
            {
                if (i + 1 < len && markup[i + 1] == '@')
                {
                    i += 2;
                    continue;
                }

                var kwStart = i + 1;
                string? matchedKw = null;
                if (MatchKeywordAt(kwStart, "foreach")) matchedKw = "foreach";
                else if (MatchKeywordAt(kwStart, "switch")) matchedKw = "switch";
                else if (MatchKeywordAt(kwStart, "while")) matchedKw = "while";
                else if (MatchKeywordAt(kwStart, "for")) matchedKw = "for";
                else if (MatchKeywordAt(kwStart, "if")) matchedKw = "if";
                else if (MatchKeywordAt(kwStart, "do")) matchedKw = "do";
                else if (MatchKeywordAt(kwStart, "try")) matchedKw = "try";

                if (matchedKw is not null)
                {
                    if (matchedKw != "try")
                    {
                        if (matchedKw != "switch") decisions++;
                        cognitive += 1 + nestingDepth;
                    }
                    var p = kwStart + matchedKw.Length;
                    while (p < len && char.IsWhiteSpace(markup[p])) p++;
                    if (p < len && markup[p] == '(')
                    {
                        CountConditionOperators(p, out var closeP);
                        i = closeP + 1;
                    }
                    else
                    {
                        i = kwStart + matchedKw.Length;
                    }
                    pendingControlBrace = matchedKw != "try";
                    continue;
                }

                // Explicit Razor expression `@(a && b ? x : y)`
                if (i + 1 < len && markup[i + 1] == '(')
                {
                    CountConditionOperators(i + 1, out var closeP);
                    i = closeP + 1;
                    continue;
                }

                // Razor inline code block `@{ ... }`
                if (i + 1 < len && markup[i + 1] == '{')
                {
                    braceStack.Push(2);
                    inlineCodeBlockDepth++;
                    i += 2;
                    continue;
                }
            }

            if ((nestingDepth > 0 || inlineCodeBlockDepth > 0) && (i == 0 || !char.IsLetterOrDigit(markup[i - 1]) && markup[i - 1] != '_' && markup[i - 1] != '@'))
            {
                if (MatchKeywordAt(i, "case"))
                {
                    var afterCase = i + 4;
                    if (afterCase < len && char.IsWhiteSpace(markup[afterCase]))
                    {
                        decisions++;
                        i = afterCase;
                        continue;
                    }
                }

                // Bare (non-@-prefixed) C# control-flow statements inside @if/@foreach/@{...} code blocks
                string? bareKw = null;
                if (MatchKeywordAt(i, "foreach")) bareKw = "foreach";
                else if (MatchKeywordAt(i, "switch")) bareKw = "switch";
                else if (MatchKeywordAt(i, "while")) bareKw = "while";
                else if (MatchKeywordAt(i, "for")) bareKw = "for";
                else if (MatchKeywordAt(i, "if")) bareKw = "if";
                else if (MatchKeywordAt(i, "do")) bareKw = "do";
                else if (MatchKeywordAt(i, "try")) bareKw = "try";

                if (bareKw is not null)
                {
                    var afterKw = i + bareKw.Length;
                    var p = afterKw;
                    while (p < len && char.IsWhiteSpace(markup[p])) p++;
                    var looksLikeControlStmt = bareKw is "do" or "try"
                        ? (p < len && markup[p] == '{')
                        : (p < len && markup[p] == '(');
                    if (looksLikeControlStmt)
                    {
                        if (bareKw != "try")
                        {
                            if (bareKw != "switch") decisions++;
                            cognitive += 1 + nestingDepth;
                        }
                        if (p < len && markup[p] == '(')
                        {
                            CountConditionOperators(p, out var closeP);
                            i = closeP + 1;
                        }
                        else
                        {
                            i = afterKw;
                        }
                        pendingControlBrace = bareKw != "try";
                        continue;
                    }
                }
            }

            i++;
        }

        return decisions == 0 && cognitive == 0 ? (0, 0) : (1 + decisions, cognitive);
    }

    private static AccessibilityKind MapSyntaxAccessibility(SyntaxTokenList modifiers)
    {
        var hasPublic = modifiers.Any(SyntaxKind.PublicKeyword);
        var hasInternal = modifiers.Any(SyntaxKind.InternalKeyword);
        var hasProtected = modifiers.Any(SyntaxKind.ProtectedKeyword);
        var hasPrivate = modifiers.Any(SyntaxKind.PrivateKeyword);
        if (hasPublic) return AccessibilityKind.Public;
        if (hasProtected && hasInternal) return AccessibilityKind.ProtectedInternal;
        if (hasPrivate && hasProtected) return AccessibilityKind.PrivateProtected;
        if (hasInternal) return AccessibilityKind.Internal;
        if (hasProtected) return AccessibilityKind.Protected;
        return AccessibilityKind.Private;
    }

    private static (int Lcom4, IReadOnlyList<IReadOnlyList<string>> Clusters) ComputeCodeBlockLcom4WithClusters(
        List<(string Name, HashSet<string> Uses)> methods,
        HashSet<string> fieldsAndProps)
    {
        if (methods.Count <= 1) return (methods.Count, []);
        if (fieldsAndProps.Count == 0) return (1, []);

        var parent = Enumerable.Range(0, methods.Count).ToArray();
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        void Union(int a, int b) { var ra = Find(a); var rb = Find(b); if (ra != rb) parent[ra] = rb; }

        var nameToIdx = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < methods.Count; i++)
        {
            if (!nameToIdx.TryGetValue(methods[i].Name, out var list))
            {
                list = [];
                nameToIdx[methods[i].Name] = list;
            }
            list.Add(i);
        }

        for (var i = 0; i < methods.Count; i++)
        {
            foreach (var u in methods[i].Uses)
            {
                if (nameToIdx.TryGetValue(u, out var targets))
                {
                    foreach (var t in targets) Union(i, t);
                }
            }
            for (var j = i + 1; j < methods.Count; j++)
            {
                if (methods[i].Uses.Any(u => fieldsAndProps.Contains(u) && methods[j].Uses.Contains(u)))
                {
                    Union(i, j);
                }
            }
        }

        var roots = new HashSet<int>();
        for (var i = 0; i < methods.Count; i++) roots.Add(Find(i));
        var lcom4 = roots.Count;
        if (lcom4 < 2)
        {
            return (lcom4, []);
        }

        var clusters = Lcom4Calculator.BuildDeterministicClusters(Find, methods.Count, i => methods[i].Name);
        return (lcom4, clusters);
    }

    private static void CollectAstTypeReferences(
        ClassDeclarationSyntax classDecl,
        int blockStartLine,
        List<(string TypeName, int Line)> output)
    {
        void AddTypeSyntax(TypeSyntax? ts)
        {
            if (ts is null) return;
            var line = blockStartLine + Math.Max(0, ts.GetLocation().GetLineSpan().StartLinePosition.Line - 1);
            switch (ts)
            {
                case GenericNameSyntax gn:
                    output.Add((gn.Identifier.ValueText, line));
                    foreach (var arg in gn.TypeArgumentList.Arguments) AddTypeSyntax(arg);
                    break;
                case QualifiedNameSyntax qn:
                    output.Add((qn.ToString().Trim(), line));
                    if (qn.Right is GenericNameSyntax rgn)
                    {
                        foreach (var arg in rgn.TypeArgumentList.Arguments) AddTypeSyntax(arg);
                    }
                    break;
                case IdentifierNameSyntax id when id.Identifier.ValueText.Length >= 2 && char.IsUpper(id.Identifier.ValueText[0]):
                    output.Add((id.Identifier.ValueText, line));
                    break;
                case NullableTypeSyntax nt:
                    AddTypeSyntax(nt.ElementType);
                    break;
                case ArrayTypeSyntax at:
                    AddTypeSyntax(at.ElementType);
                    break;
                case TupleTypeSyntax tt:
                    foreach (var e in tt.Elements) AddTypeSyntax(e.Type);
                    break;
            }
        }

        foreach (var node in classDecl.DescendantNodes())
        {
            switch (node)
            {
                case VariableDeclarationSyntax vd when !vd.Type.IsVar:
                    AddTypeSyntax(vd.Type);
                    break;
                case ParameterSyntax p:
                    AddTypeSyntax(p.Type);
                    break;
                case PropertyDeclarationSyntax prop:
                    AddTypeSyntax(prop.Type);
                    break;
                case MethodDeclarationSyntax m:
                    AddTypeSyntax(m.ReturnType);
                    break;
                case ObjectCreationExpressionSyntax oc:
                    AddTypeSyntax(oc.Type);
                    break;
                case TypeOfExpressionSyntax tof:
                    AddTypeSyntax(tof.Type);
                    break;
                case CastExpressionSyntax cast:
                    AddTypeSyntax(cast.Type);
                    break;
                case BinaryExpressionSyntax bin when bin.IsKind(SyntaxKind.AsExpression) || bin.IsKind(SyntaxKind.IsExpression):
                    if (bin.Right is TypeSyntax rts) AddTypeSyntax(rts);
                    break;
                case DeclarationPatternSyntax dp:
                    AddTypeSyntax(dp.Type);
                    break;
                case TypePatternSyntax tp:
                    AddTypeSyntax(tp.Type);
                    break;
                case GenericNameSyntax gn:
                    AddTypeSyntax(gn);
                    break;
                case MemberAccessExpressionSyntax ma when ma.Expression is IdentifierNameSyntax leftId &&
                    leftId.Identifier.ValueText.Length >= 2 && char.IsUpper(leftId.Identifier.ValueText[0]):
                {
                    var line = blockStartLine + Math.Max(0, leftId.GetLocation().GetLineSpan().StartLinePosition.Line - 1);
                    output.Add((leftId.Identifier.ValueText, line));
                    break;
                }
            }
        }
    }

    private static List<(string Body, int StartLine)> ExtractCodeBlocks(string stripped)
    {
        var blocks = new List<(string Body, int StartLine)>();
        foreach (Match m in CodeBlockStartRegex().Matches(stripped))
        {
            var openBrace = m.Index + m.Length - 1;
            var endBrace = FindMatchingCodeBlockBrace(stripped, openBrace);

            if (endBrace > openBrace)
            {
                var body = stripped[(openBrace + 1)..endBrace];
                var startLine = ComputeLineNumber(stripped, openBrace + 1);
                blocks.Add((body, startLine));
            }
        }
        return blocks;
    }

    private static string BlankCodeBlocksPreservingLines(string stripped)
    {
        var chars = stripped.ToCharArray();
        foreach (Match m in CodeBlockStartRegex().Matches(stripped))
        {
            var openBrace = m.Index + m.Length - 1;
            var endBrace = FindMatchingCodeBlockBrace(stripped, openBrace);

            if (endBrace > openBrace)
            {
                for (var k = m.Index; k <= endBrace; k++)
                {
                    if (chars[k] != '\n' && chars[k] != '\r') chars[k] = ' ';
                }
            }
        }
        return new string(chars);
    }

    private static int FindMatchingCodeBlockBrace(string text, int openBrace)
    {
        var depth = 0;
        var i = openBrace;
        while (i < text.Length)
        {
            var c = text[i];

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                i += 2;
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i = i + 1 < text.Length ? i + 2 : text.Length;
                continue;
            }

            if (TrySkipCSharpStringOrChar(text, ref i))
            {
                continue;
            }

            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
            i++;
        }
        return -1;
    }

    private static bool TrySkipCSharpStringOrChar(string text, ref int i)
    {
        var c = text[i];

        // Raw string literal: one or more '$' followed by 3+ '"' or bare 3+ '"'
        if (c is '$' or '"')
        {
            var p = i;
            while (p < text.Length && text[p] == '$') p++;
            var quoteStart = p;
            while (p < text.Length && text[p] == '"') p++;
            var quoteCount = p - quoteStart;
            if (quoteCount >= 3)
            {
                i = p;
                while (i < text.Length)
                {
                    if (text[i] == '"')
                    {
                        var runStart = i;
                        while (i < text.Length && text[i] == '"') i++;
                        if (i - runStart >= quoteCount) return true;
                        continue;
                    }
                    i++;
                }
                return true;
            }
        }

        // Verbatim, interpolated, and regular string literals (tracking { ... } holes for C# 11+ interpolated strings)
        var isVerbatim = false;
        var isInterpolated = false;
        if (c == '@' && i + 1 < text.Length && text[i + 1] == '"')
        {
            isVerbatim = true;
            i += 2;
        }
        else if ((c == '$' && i + 2 < text.Length && text[i + 1] == '@' && text[i + 2] == '"') ||
                 (c == '@' && i + 2 < text.Length && text[i + 1] == '$' && text[i + 2] == '"'))
        {
            isVerbatim = true;
            isInterpolated = true;
            i += 3;
        }
        else if (c == '$' && i + 1 < text.Length && text[i + 1] == '"')
        {
            isInterpolated = true;
            i += 2;
        }
        else if (c == '"')
        {
            i += 1;
        }
        else if (c == '\'')
        {
            i++;
            while (i < text.Length)
            {
                if (text[i] == '\\') { i += 2; continue; }
                if (text[i] == '\'') { i++; return true; }
                if (text[i] == '\n') { return true; }
                i++;
            }
            return true;
        }
        else
        {
            return false;
        }

        while (i < text.Length)
        {
            if (isInterpolated && text[i] == '{')
            {
                if (i + 1 < text.Length && text[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }
                i++;
                var holeDepth = 1;
                while (i < text.Length && holeDepth > 0)
                {
                    if (TrySkipCSharpStringOrChar(text, ref i))
                    {
                        continue;
                    }
                    if (text[i] == '{') holeDepth++;
                    else if (text[i] == '}') holeDepth--;
                    i++;
                }
                continue;
            }

            if (isVerbatim)
            {
                if (text[i] == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { i += 2; continue; }
                    i++;
                    return true;
                }
                i++;
            }
            else
            {
                if (text[i] == '\\') { i += 2; continue; }
                if (text[i] == '"') { i++; return true; }
                if (text[i] == '\n') { return true; }
                i++;
            }
        }

        return true;
    }

    public static void ResolveAndRecordReferences(
        IReadOnlyList<RazorComponentInfo> components,
        HashSet<string> knownTypeIds,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectByTypeId = null,
        Dictionary<string, HashSet<string>>? allowedProjectsByProject = null)
    {
        if (components.Count == 0 || knownTypeIds.Count == 0)
        {
            return;
        }

        // Build lookup indexes over all known solution types (Roslyn types + Razor components)
        var typesBySimpleName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var id in knownTypeIds)
        {
            var simple = ExtractSimpleName(id);
            if (string.IsNullOrEmpty(simple))
            {
                continue;
            }

            if (!typesBySimpleName.TryGetValue(simple, out var list))
            {
                list = [];
                typesBySimpleName[simple] = list;
            }
            list.Add(id);
        }

        foreach (var comp in components)
        {
            if (!knownTypeIds.Contains(comp.TypeId))
            {
                continue;
            }

            HashSet<string>? allowedProjects = null;
            if (allowedProjectsByProject is not null && allowedProjectsByProject.TryGetValue(comp.ProjectName, out var ap))
            {
                allowedProjects = ap;
            }

            bool IsTargetAccessible(string targetTypeId)
            {
                if (allowedProjects is null || projectByTypeId is null) return true;
                return !projectByTypeId.TryGetValue(targetTypeId, out var targetProj) || allowedProjects.Contains(targetProj);
            }

            var stripped = StripComments(comp.Content);
            var markupOnly = BlankCodeBlocksPreservingLines(stripped);
            // Preserve quoted HTML attribute values containing `@` (e.g. title="@L10n[GameVisuals.FigureLabelKey(x)]")
            // while still stripping plain non-Razor string literals like href="https://...".
            var markupNoStrings = StripNonRazorStringLiteralsPreservingLines(markupOnly);
            var seenTargets = new HashSet<(string Target, DependencyKind Kind)>();

            void TryRecordCandidate(string rawName, DependencyKind kind, int line, bool allowUniqueFallback = false)
            {
                var resolved = ResolveTypeName(
                    rawName, comp.Namespace, comp.UsingNamespaces, knownTypeIds, typesBySimpleName,
                    IsTargetAccessible, allowUniqueFallback);
                if (resolved is null || string.Equals(resolved, comp.TypeId, StringComparison.Ordinal))
                {
                    return;
                }

                if (seenTargets.Add((resolved, kind)))
                {
                    SymbolDependencyExtractor.AddEdge(edgeAggregator, comp.TypeId, resolved, kind, new SourceLocation(comp.RelativePath, line, 1));
                }
            }

            // 1. @inherits
            foreach (Match m in InheritsDirectiveRegex().Matches(stripped))
            {
                var line = ComputeLineNumber(stripped, m.Index);
                foreach (var typeTok in SplitTypeTokens(m.Groups[1].Value))
                {
                    TryRecordCandidate(typeTok, DependencyKind.Inherits, line, allowUniqueFallback: true);
                }
            }

            // 2. @implements
            foreach (Match m in ImplementsDirectiveRegex().Matches(stripped))
            {
                var line = ComputeLineNumber(stripped, m.Index);
                foreach (var typeTok in SplitTypeTokens(m.Groups[1].Value))
                {
                    TryRecordCandidate(typeTok, DependencyKind.Implements, line, allowUniqueFallback: true);
                }
            }

            // 3. @inject
            foreach (Match m in InjectDirectiveRegex().Matches(stripped))
            {
                var line = ComputeLineNumber(stripped, m.Index);
                foreach (var typeTok in SplitTypeTokens(m.Groups[1].Value))
                {
                    TryRecordCandidate(typeTok, DependencyKind.FieldOrProperty, line, allowUniqueFallback: true);
                }
            }

            // 4. @layout
            foreach (Match m in LayoutDirectiveRegex().Matches(stripped))
            {
                var line = ComputeLineNumber(stripped, m.Index);
                TryRecordCandidate(m.Groups[1].Value, DependencyKind.TypeReference, line, allowUniqueFallback: true);
            }

            // 5. Child Razor component tags <MyComponent ...> (markup only, outside @code and string literals)
            foreach (Match m in ComponentTagRegex().Matches(markupNoStrings))
            {
                var tagName = m.Groups[1].Value;
                if (CommonSystemOrHtmlIdentifiers.Contains(tagName)) continue;
                var line = ComputeLineNumber(markupNoStrings, m.Index);
                TryRecordCandidate(tagName, DependencyKind.TypeReference, line, allowUniqueFallback: true);
            }

            // 6. typeof(...) / nameof(...) in markup (outside string literals)
            foreach (Match m in TypeofNameofRegex().Matches(markupNoStrings))
            {
                var line = ComputeLineNumber(markupNoStrings, m.Index);
                TryRecordCandidate(m.Groups[1].Value, DependencyKind.TypeReference, line, allowUniqueFallback: true);
            }

            // 7. new TypeName(...) in markup (outside string literals)
            foreach (Match m in ObjectCreationRegex().Matches(markupNoStrings))
            {
                var line = ComputeLineNumber(markupNoStrings, m.Index);
                TryRecordCandidate(m.Groups[1].Value, DependencyKind.ObjectCreation, line, allowUniqueFallback: true);
            }

            // 8. Static-type receivers and static calls in Razor markup expressions, including nested inside
            // attribute expressions like `title="@L10n[GameVisuals.FigureLabelKey(player.Symbol)]"`.
            foreach (Match m in RazorStaticReceiverRegex().Matches(markupNoStrings))
            {
                var ident = m.Groups[1].Value;
                if (ident.Length < 2 || CommonSystemOrHtmlIdentifiers.Contains(ident)) continue;
                var line = ComputeLineNumber(markupNoStrings, m.Index);
                TryRecordCandidate(ident, DependencyKind.TypeReference, line, allowUniqueFallback: false);
            }

            foreach (Match m in MarkupStaticMemberRegex().Matches(markupNoStrings))
            {
                var ident = m.Groups[1].Value;
                if (ident.Length < 2 || CommonSystemOrHtmlIdentifiers.Contains(ident)) continue;
                var isCall = m.Groups[3].Success;
                var line = ComputeLineNumber(markupNoStrings, m.Index);
                TryRecordCandidate(
                    ident,
                    isCall ? DependencyKind.MethodCall : DependencyKind.TypeReference,
                    line,
                    allowUniqueFallback: isCall);
            }

            // 9. Exact C# AST type references inside @code / @functions blocks (never HTML text, strings, or attribute/member names)
            var codeAnalysis = AnalyzeCodeBlocks(comp);
            foreach (var (typeName, line) in codeAnalysis.ReferencedTypes)
            {
                if (CommonSystemOrHtmlIdentifiers.Contains(typeName)) continue;
                TryRecordCandidate(typeName, DependencyKind.TypeReference, line, allowUniqueFallback: false);
            }
        }
    }

    private static string StripNonRazorStringLiteralsPreservingLines(string text)
    {
        return CSharpStringLiteralRegex().Replace(text, m =>
        {
            // Keep HTML attribute values that contain Razor `@` expressions (e.g. title="@L10n[GameVisuals.Key()]")
            if (m.Value.Contains('@', StringComparison.Ordinal))
            {
                return m.Value;
            }
            var nlCount = 0;
            foreach (var ch in m.Value) if (ch == '\n') nlCount++;
            return nlCount == 0 ? "\"\"" : "\"" + new string('\n', nlCount) + "\"";
        });
    }

    /// <summary>
    /// Links methods invoked in .razor markup/@code/@on* handlers back to their calling Razor component
    /// (via `calledFromMemberBodyBy`) so method-scope dead-code analysis traces reachability through Blazor components.
    /// </summary>
    public static void ResolveMethodReferences(
        IReadOnlyList<RazorComponentInfo> components,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        HashSet<string>? knownTypeIds = null)
    {
        if (components.Count == 0)
        {
            return;
        }

        // Build outgoing type adjacency so component -> @inject state -> service interface (2 hops) is covered.
        var typeAdj = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (from, to, kind) in edgeAggregator.Keys)
        {
            if (kind == DependencyKind.ProjectReference)
            {
                continue;
            }

            if (!typeAdj.TryGetValue(from, out var targets))
            {
                targets = new HashSet<string>(StringComparer.Ordinal);
                typeAdj[from] = targets;
            }
            targets.Add(to);
        }

        // Index emitted Method nodes by (ContainingTypeId, MethodName) -> list of indices in `nodes`
        var methodsByOwnerAndName = new Dictionary<(string OwnerTypeId, string MethodName), List<int>>();
        var emittedMethodIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n.Kind != NodeKind.Method || string.IsNullOrEmpty(n.ContainingTypeId))
            {
                continue;
            }

            emittedMethodIds.Add(n.Id);
            var key = (n.ContainingTypeId, n.Name);
            if (!methodsByOwnerAndName.TryGetValue(key, out var list))
            {
                list = [];
                methodsByOwnerAndName[key] = list;
            }
            list.Add(i);
        }

        if (methodsByOwnerAndName.Count == 0)
        {
            return;
        }

        var knownTypes = knownTypeIds ?? nodes.Where(n => n.Kind == NodeKind.Type).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var bySimpleTypeName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var tid in knownTypes)
        {
            var raw = tid.Contains("::", StringComparison.Ordinal) ? tid[(tid.IndexOf("::", StringComparison.Ordinal) + 2)..] : tid;
            var dot = raw.LastIndexOf('.');
            var simple = dot >= 0 ? raw[(dot + 1)..] : raw;
            var lt = simple.IndexOf('<');
            if (lt > 0) simple = simple[..lt];
            if (!bySimpleTypeName.TryGetValue(simple, out var list))
            {
                list = [];
                bySimpleTypeName[simple] = list;
            }
            list.Add(tid);
        }

        string? ResolveReceiverType(RazorComponentInfo comp, string rawType)
        {
            var candidate = rawType.Trim().TrimEnd('?');
            var lt = candidate.IndexOf('<');
            if (lt > 0) candidate = candidate[..lt].Trim();
            if (string.IsNullOrWhiteSpace(candidate)) return null;

            if (knownTypes.Contains(candidate)) return candidate;
            if (!string.IsNullOrWhiteSpace(comp.Namespace))
            {
                var sameNs = $"{comp.Namespace}.{candidate}";
                if (knownTypes.Contains(sameNs)) return sameNs;
            }
            foreach (var u in comp.UsingNamespaces)
            {
                var qualified = $"{u}.{candidate}";
                if (knownTypes.Contains(qualified)) return qualified;
            }
            if (bySimpleTypeName.TryGetValue(candidate, out var matches) && matches.Count == 1)
            {
                return matches[0];
            }
            return null;
        }

        var callersByMethodIndex = new Dictionary<int, HashSet<string>>();

        foreach (var comp in components)
        {
            var stripped = RemoveHeaderDirectives(StripComments(comp.Content));
            var markupOnly = BlankCodeBlocksPreservingLines(stripped);
            var codeStats = AnalyzeCodeBlocks(comp);

            // Emit exact MethodCall edges for @code qualified invocations (`Svc.Do()`, `RazorOnlyHelper.Hit()`, `Session.Lobby.CreateRoom()`, `var svc = Session?.Services.GetService<ISvc>(); Task.Run(() => svc.LoadAsync(id))`)
            foreach (var rm in codeStats.Methods)
            {
                List<string> sourceMethodIds;
                if (emittedMethodIds.Contains(rm.MethodId))
                {
                    sourceMethodIds = [rm.MethodId];
                }
                else if (methodsByOwnerAndName.TryGetValue((comp.TypeId, rm.Name), out var ownerIndices) && ownerIndices.Count > 0)
                {
                    sourceMethodIds = ownerIndices.Select(i => nodes[i].Id).ToList();
                }
                else
                {
                    sourceMethodIds = [];
                }

                foreach (var qc in rm.QualifiedCalls)
                {
                    var resolvedReceiver = ResolveReceiverType(comp, qc.ReceiverTypeOrName);
                    if (resolvedReceiver is null) continue;

                    var targetTypes = new HashSet<string>(StringComparer.Ordinal);
                    if (!qc.IsChained)
                    {
                        targetTypes.Add(resolvedReceiver);
                    }
                    else if (typeAdj.TryGetValue(resolvedReceiver, out var chainedTargets))
                    {
                        foreach (var ct in chainedTargets) targetTypes.Add(ct);
                    }

                    var callLoc = new SourceLocation(comp.RelativePath, qc.Line, 1);
                    if (qc.IsObjectCreation)
                    {
                        SymbolDependencyExtractor.AddEdge(
                            edgeAggregator,
                            comp.TypeId,
                            resolvedReceiver,
                            DependencyKind.ObjectCreation,
                            callLoc);
                        if (methodsByOwnerAndName.TryGetValue((resolvedReceiver, ".ctor"), out var ctorIndices))
                        {
                            foreach (var idx in ctorIndices)
                            {
                                var ctorNode = nodes[idx];
                                if (sourceMethodIds.Count > 0)
                                {
                                    foreach (var srcMethodId in sourceMethodIds)
                                    {
                                        if (!string.Equals(srcMethodId, ctorNode.Id, StringComparison.Ordinal))
                                        {
                                            SymbolDependencyExtractor.AddEdge(
                                                edgeAggregator,
                                                srcMethodId,
                                                ctorNode.Id,
                                                DependencyKind.ObjectCreation,
                                                callLoc);
                                        }
                                    }
                                }
                                else
                                {
                                    AddCaller(callersByMethodIndex, idx, comp.TypeId);
                                }
                            }
                        }
                    }

                    foreach (var targetTypeId in targetTypes)
                    {
                        if (!string.Equals(comp.TypeId, targetTypeId, StringComparison.Ordinal))
                        {
                            SymbolDependencyExtractor.AddEdge(
                                edgeAggregator,
                                comp.TypeId,
                                targetTypeId,
                                DependencyKind.MethodCall,
                                callLoc);
                        }

                        if (methodsByOwnerAndName.TryGetValue((targetTypeId, qc.MethodName), out var targetIndices))
                        {
                            foreach (var idx in targetIndices)
                            {
                                var targetNode = nodes[idx];
                                if (sourceMethodIds.Count > 0)
                                {
                                    foreach (var srcMethodId in sourceMethodIds)
                                    {
                                        if (!string.Equals(srcMethodId, targetNode.Id, StringComparison.Ordinal))
                                        {
                                            SymbolDependencyExtractor.AddEdge(
                                                edgeAggregator,
                                                srcMethodId,
                                                targetNode.Id,
                                                DependencyKind.MethodCall,
                                                callLoc);
                                        }
                                    }
                                }
                                else
                                {
                                    AddCaller(callersByMethodIndex, idx, comp.TypeId);
                                }
                            }
                        }
                    }
                }
            }

            // Emit edges & member-body caller markers for qualified calls inside @code properties, field initializers,
            // and nested helper types (e.g. `public string Message => new FirstService().Do();`).
            if (codeStats.MemberBodyCalls is { Count: > 0 })
            {
                foreach (var qc in codeStats.MemberBodyCalls)
                {
                    var resolvedReceiver = ResolveReceiverType(comp, qc.ReceiverTypeOrName);
                    if (resolvedReceiver is null) continue;

                    var callLoc = new SourceLocation(comp.RelativePath, qc.Line, 1);
                    if (qc.IsObjectCreation)
                    {
                        SymbolDependencyExtractor.AddEdge(
                            edgeAggregator,
                            comp.TypeId,
                            resolvedReceiver,
                            DependencyKind.ObjectCreation,
                            callLoc);
                        if (methodsByOwnerAndName.TryGetValue((resolvedReceiver, ".ctor"), out var ctorIndices))
                        {
                            foreach (var idx in ctorIndices)
                            {
                                AddCaller(callersByMethodIndex, idx, comp.TypeId);
                            }
                        }
                    }

                    var targetTypes = new HashSet<string>(StringComparer.Ordinal);
                    if (!qc.IsChained)
                    {
                        targetTypes.Add(resolvedReceiver);
                    }
                    else if (typeAdj.TryGetValue(resolvedReceiver, out var chainedTargets))
                    {
                        foreach (var ct in chainedTargets) targetTypes.Add(ct);
                    }

                    foreach (var targetTypeId in targetTypes)
                    {
                        if (!string.Equals(comp.TypeId, targetTypeId, StringComparison.Ordinal))
                        {
                            SymbolDependencyExtractor.AddEdge(
                                edgeAggregator,
                                comp.TypeId,
                                targetTypeId,
                                DependencyKind.MethodCall,
                                callLoc);
                        }

                        if (methodsByOwnerAndName.TryGetValue((targetTypeId, qc.MethodName), out var targetIndices))
                        {
                            foreach (var idx in targetIndices)
                            {
                                AddCaller(callersByMethodIndex, idx, comp.TypeId);
                            }
                        }
                    }
                }
            }

            // Scan markup-only (outside @code blocks) for event handlers, direct static calls, & inline markup calls
            var memberCalls = new HashSet<string>(StringComparer.Ordinal);
            var selfCalls = new HashSet<string>(StringComparer.Ordinal);

            foreach (Match m in MarkupStaticMemberRegex().Matches(markupOnly))
            {
                if (!m.Groups[3].Success) continue;
                var receiverName = m.Groups[1].Value;
                var methodName = m.Groups[2].Value;
                if (receiverName.Length < 2 || CommonSystemOrHtmlIdentifiers.Contains(receiverName)) continue;
                var resolvedStaticType = ResolveReceiverType(comp, receiverName);
                if (resolvedStaticType is not null &&
                    methodsByOwnerAndName.TryGetValue((resolvedStaticType, methodName), out var staticIndices))
                {
                    foreach (var idx in staticIndices)
                    {
                        AddCaller(callersByMethodIndex, idx, comp.TypeId);
                    }
                }
            }

            foreach (Match m in MemberCallRegex().Matches(markupOnly))
            {
                memberCalls.Add(m.Groups[1].Value);
            }

            foreach (Match m in DirectCallRegex().Matches(markupOnly))
            {
                var name = m.Groups[1].Value;
                selfCalls.Add(name);
                memberCalls.Add(name);
            }

            foreach (Match m in RazorEventHandlerRegex().Matches(markupOnly))
            {
                selfCalls.Add(m.Groups[1].Value);
            }

            foreach (Match m in RazorQualifiedEventHandlerRegex().Matches(markupOnly))
            {
                memberCalls.Add(m.Groups[1].Value);
            }

            foreach (Match m in RazorAttributeIdentifierRegex().Matches(markupOnly))
            {
                selfCalls.Add(m.Groups[1].Value);
            }

            if (memberCalls.Count == 0 && selfCalls.Count == 0)
            {
                continue;
            }

            // 1. Methods declared directly on this Razor component's code-behind class
            foreach (var name in selfCalls)
            {
                if (methodsByOwnerAndName.TryGetValue((comp.TypeId, name), out var indices))
                {
                    foreach (var idx in indices)
                    {
                        AddCaller(callersByMethodIndex, idx, comp.TypeId);
                    }
                }
            }

            // 2. Methods on types within 2 hops of this Razor component (markup expressions like `@Session.Lobby.CreateRoom()`)
            var neighborhood = new HashSet<string>(StringComparer.Ordinal);
            if (typeAdj.TryGetValue(comp.TypeId, out var hop1))
            {
                foreach (var t1 in hop1)
                {
                    neighborhood.Add(t1);
                    if (typeAdj.TryGetValue(t1, out var hop2))
                    {
                        foreach (var t2 in hop2)
                        {
                            neighborhood.Add(t2);
                        }
                    }
                }
            }

            foreach (var targetTypeId in neighborhood)
            {
                foreach (var name in memberCalls)
                {
                    if (methodsByOwnerAndName.TryGetValue((targetTypeId, name), out var indices))
                    {
                        foreach (var idx in indices)
                        {
                            AddCaller(callersByMethodIndex, idx, comp.TypeId);
                        }
                    }
                }
            }
        }

        foreach (var (nodeIdx, callers) in callersByMethodIndex)
        {
            var existing = nodes[nodeIdx];
            var updatedMeta = existing.Metadata is not null
                ? new Dictionary<string, string>(existing.Metadata, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);

            var mergedCallers = new HashSet<string>(callers, StringComparer.Ordinal);
            if (updatedMeta.TryGetValue(MetadataKeys.CalledFromMemberBodyBy, out var prev) && !string.IsNullOrWhiteSpace(prev))
            {
                foreach (var item in prev.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    mergedCallers.Add(item);
                }
            }

            updatedMeta[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", mergedCallers);
            if (existing.ContainingTypeId is not null && mergedCallers.Contains(existing.ContainingTypeId))
            {
                updatedMeta[MetadataKeys.CalledFromMemberBody] = "true";
            }

            nodes[nodeIdx] = existing with { Metadata = updatedMeta };
        }
    }

    private static void AddCaller(Dictionary<int, HashSet<string>> map, int nodeIdx, string callerTypeId)
    {
        if (!map.TryGetValue(nodeIdx, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            map[nodeIdx] = set;
        }
        set.Add(callerTypeId);
    }

    private static string? ResolveTypeName(
        string rawName,
        string componentNamespace,
        IReadOnlyList<string> usings,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typesBySimpleName,
        Func<string, bool> isTargetAccessible,
        bool allowUniqueFallback)
    {
        var cleaned = rawName.Trim().TrimEnd('?');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return null;
        }

        if (knownTypeIds.Contains(cleaned) && isTargetAccessible(cleaned))
        {
            return cleaned;
        }

        var simple = ExtractSimpleName(cleaned);
        if (!typesBySimpleName.TryGetValue(simple, out var rawCandidates))
        {
            return null;
        }

        var candidates = rawCandidates.Where(isTargetAccessible).ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        // If rawName was qualified (e.g. Sub.MyType), prefer suffix match
        if (cleaned.Contains('.', StringComparison.Ordinal))
        {
            var suffix = "." + cleaned;
            var suffixMatch = candidates.FirstOrDefault(c => c.EndsWith(suffix, StringComparison.Ordinal) || c.Equals(cleaned, StringComparison.Ordinal));
            if (suffixMatch is not null)
            {
                return suffixMatch;
            }
        }

        return ResolveFromCandidates(simple, componentNamespace, usings, candidates, allowUniqueFallback);
    }

    private static string? ResolveFromCandidates(
        string simpleName,
        string componentNamespace,
        IReadOnlyList<string> usings,
        List<string> candidates,
        bool allowUniqueFallback)
    {
        // 1. Same namespace (or ancestor namespace)
        if (!string.IsNullOrWhiteSpace(componentNamespace))
        {
            var exactSameNs = $"{componentNamespace}.{simpleName}";
            if (candidates.Contains(exactSameNs, StringComparer.Ordinal))
            {
                return exactSameNs;
            }

            // Generic type in same namespace (e.g. MyNs.MyType<T>)
            var genericSameNs = candidates.FirstOrDefault(c =>
                c.StartsWith(exactSameNs + "<", StringComparison.Ordinal));
            if (genericSameNs is not null)
            {
                return genericSameNs;
            }
        }

        // 2. Imported @using namespaces (including from _Imports.razor)
        foreach (var ns in usings)
        {
            var qualified = $"{ns}.{simpleName}";
            if (candidates.Contains(qualified, StringComparer.Ordinal))
            {
                return qualified;
            }

            var genericMatch = candidates.FirstOrDefault(c => c.StartsWith(qualified + "<", StringComparison.Ordinal));
            if (genericMatch is not null)
            {
                return genericMatch;
            }
        }

        // 3. Ancestor namespace walk (C# namespace lookup rules)
        if (!string.IsNullOrWhiteSpace(componentNamespace))
        {
            var ns = componentNamespace;
            while (ns.Contains('.', StringComparison.Ordinal))
            {
                ns = ns[..ns.LastIndexOf('.')];
                var qualified = $"{ns}.{simpleName}";
                if (candidates.Contains(qualified, StringComparer.Ordinal))
                {
                    return qualified;
                }
            }
        }

        // 4. Unambiguous unique match across the solution
        if (allowUniqueFallback && candidates.Count == 1)
        {
            return candidates[0];
        }

        return null;
    }

    private static IEnumerable<string> SplitTypeTokens(string rawTypeExpr)
    {
        // Splits generic expressions like "IRepository<Order, Guid>" into ["IRepository", "Order", "Guid"]
        foreach (var part in rawTypeExpr.Split(['<', '>', ',', ' ', '\t', '\r', '\n', '[', ']', '?'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && char.IsLetter(trimmed[0]))
            {
                yield return trimmed;
            }
        }
    }

    private static string ResolveComponentNamespace(string content, string filePath, string projectDir, string rootNamespace)
    {
        var nsMatch = NamespaceDirectiveRegex().Match(content);
        if (nsMatch.Success)
        {
            return nsMatch.Groups[1].Value.Trim();
        }

        var relDir = Path.GetDirectoryName(Path.GetRelativePath(projectDir, filePath));
        if (string.IsNullOrWhiteSpace(relDir) || relDir == ".")
        {
            return rootNamespace;
        }

        var segments = relDir
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            .Select(SanitizeNamespaceSegment)
            .Where(s => !string.IsNullOrWhiteSpace(s));

        var suffix = string.Join('.', segments);
        return string.IsNullOrWhiteSpace(suffix) ? rootNamespace : $"{rootNamespace}.{suffix}";
    }

    private static string SanitizeNamespaceSegment(string segment)
    {
        var chars = segment.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        var cleaned = new string(chars);
        return cleaned.Length > 0 && char.IsDigit(cleaned[0]) ? "_" + cleaned : cleaned;
    }

    private static List<string> CollectEffectiveUsings(
        string filePath,
        string projectDir,
        Dictionary<string, List<string>> importsByDir,
        string content,
        IReadOnlyList<string>? extraGlobalUsings = null)
    {
        var usings = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (extraGlobalUsings is { Count: > 0 })
        {
            foreach (var gu in extraGlobalUsings)
            {
                if (!string.IsNullOrWhiteSpace(gu) && seen.Add(gu))
                {
                    usings.Add(gu);
                }
            }
        }

        // Walk from projectDir down to file's directory collecting _Imports.razor
        var dirs = new List<string>();
        var current = Path.GetDirectoryName(filePath);
        var normProjectDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDir));

        while (!string.IsNullOrWhiteSpace(current))
        {
            dirs.Add(current);
            if (Path.TrimEndingDirectorySeparator(Path.GetFullPath(current)).Equals(normProjectDir, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            current = Path.GetDirectoryName(current);
        }

        dirs.Reverse();
        foreach (var d in dirs)
        {
            if (importsByDir.TryGetValue(d, out var list))
            {
                foreach (var u in list)
                {
                    if (seen.Add(u)) usings.Add(u);
                }
            }
        }

        foreach (var u in ExtractUsings(content))
        {
            if (seen.Add(u)) usings.Add(u);
        }

        return usings;
    }

    private static List<string> ExtractUsings(string content)
    {
        var result = new List<string>();
        foreach (Match m in UsingDirectiveRegex().Matches(content))
        {
            var ns = m.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(ns))
            {
                result.Add(ns);
            }
        }
        return result;
    }

    private static List<string> ExtractTypeParameters(string content)
    {
        var result = new List<string>();
        foreach (Match m in TypeParamDirectiveRegex().Matches(content))
        {
            var name = m.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(name) && !result.Contains(name, StringComparer.Ordinal))
            {
                result.Add(name);
            }
        }
        return result;
    }

    private static string StripComments(string content)
    {
        if (string.IsNullOrEmpty(content)) return content;

        // First identify @code/@functions block ranges (quote- and C#-comment-aware) so we strip
        // C# // and /* */ comments only inside C# code blocks without corrupting URLs like https:// in markup or strings.
        var chars = content.ToCharArray();
        var codeRanges = new List<(int Start, int End)>();
        foreach (Match m in CodeBlockStartRegex().Matches(content))
        {
            var openBrace = m.Index + m.Length - 1;
            var endBrace = FindMatchingCodeBlockBrace(content, openBrace);
            if (endBrace > openBrace)
            {
                codeRanges.Add((openBrace + 1, endBrace));
            }
        }

        // Strip Razor comments (@* ... *@) and HTML comments (<!-- ... -->) outside C# string literals
        static void BlankRangePreservingNewlines(char[] buffer, int start, int endExclusive)
        {
            for (var k = start; k < endExclusive && k < buffer.Length; k++)
            {
                if (buffer[k] != '\n' && buffer[k] != '\r')
                {
                    buffer[k] = ' ';
                }
            }
        }

        bool IsInsideCodeBlock(int idx)
        {
            foreach (var (s, e) in codeRanges)
            {
                if (idx >= s && idx < e) return true;
            }
            return false;
        }

        // Strip C# comments inside @code / @functions blocks while preserving string/char literals
        foreach (var (start, end) in codeRanges)
        {
            var i = start;
            while (i < end)
            {
                if (content[i] == '/' && i + 1 < end && content[i + 1] == '/')
                {
                    var cStart = i;
                    i += 2;
                    while (i < end && content[i] != '\n') i++;
                    BlankRangePreservingNewlines(chars, cStart, i);
                    continue;
                }
                if (content[i] == '/' && i + 1 < end && content[i + 1] == '*')
                {
                    var cStart = i;
                    i += 2;
                    while (i + 1 < end && !(content[i] == '*' && content[i + 1] == '/')) i++;
                    i = i + 1 < end ? i + 2 : end;
                    BlankRangePreservingNewlines(chars, cStart, i);
                    continue;
                }
                if (TrySkipCSharpStringOrChar(content, ref i))
                {
                    continue;
                }
                i++;
            }
        }

        // Strip @* ... *@ and <!-- ... --> in markup regions (outside C# code blocks)
        var pos = 0;
        while (pos < content.Length)
        {
            if (IsInsideCodeBlock(pos))
            {
                pos++;
                continue;
            }

            if (content[pos] == '@' && pos + 1 < content.Length && content[pos + 1] == '*')
            {
                var cStart = pos;
                pos += 2;
                while (pos + 1 < content.Length && !(content[pos] == '*' && content[pos + 1] == '@')) pos++;
                pos = pos + 1 < content.Length ? pos + 2 : content.Length;
                BlankRangePreservingNewlines(chars, cStart, pos);
                continue;
            }

            if (content[pos] == '<' && pos + 3 < content.Length &&
                content[pos + 1] == '!' && content[pos + 2] == '-' && content[pos + 3] == '-')
            {
                var cStart = pos;
                pos += 4;
                while (pos + 2 < content.Length && !(content[pos] == '-' && content[pos + 1] == '-' && content[pos + 2] == '>')) pos++;
                pos = pos + 2 < content.Length ? pos + 3 : content.Length;
                BlankRangePreservingNewlines(chars, cStart, pos);
                continue;
            }

            pos++;
        }

        return new string(chars);
    }

    private static int ComputeLineNumber(string text, int index)
    {
        var line = 1;
        var limit = Math.Min(index, text.Length);
        for (var i = 0; i < limit; i++)
        {
            if (text[i] == '\n') line++;
        }
        return line;
    }

    private static string RemoveHeaderDirectives(string content)
    {
        var lines = content.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("@using ", StringComparison.Ordinal) ||
                trimmed.StartsWith("@namespace ", StringComparison.Ordinal) ||
                trimmed.StartsWith("@page ", StringComparison.Ordinal))
            {
                lines[i] = string.Empty;
            }
        }
        return string.Join('\n', lines);
    }

    private static string ExtractSimpleName(string typeId)
    {
        var scopeSep = typeId.IndexOf("::", StringComparison.Ordinal);
        var unscoped = scopeSep >= 0 ? typeId[(scopeSep + 2)..] : typeId;
        var lt = unscoped.IndexOf('<');
        var withoutGeneric = lt > 0 ? unscoped[..lt] : unscoped;
        var dot = withoutGeneric.LastIndexOf('.');
        return dot >= 0 ? withoutGeneric[(dot + 1)..] : withoutGeneric;
    }

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var count = 1;
        foreach (var ch in text)
        {
            if (ch == '\n') count++;
        }
        if (text[^1] == '\n') count--;
        return Math.Max(1, count);
    }

    public static void MarkCshtmlViewReferences(
        IReadOnlyList<(string ProjectName, string? ProjectFilePath)> projects,
        List<CodeNode> nodes,
        HashSet<string> knownTypeIds,
        string? rootDir = null,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator = null,
        IReadOnlyDictionary<string, List<(string TypeId, string? Namespace)>>? staticExtensionOwnersByMethodName = null,
        IReadOnlyDictionary<string, List<string>>? tagHelpersByTagName = null,
        IReadOnlyDictionary<string, List<string>>? tagHelpersByAttrName = null)
    {
        if (projects.Count == 0 || nodes.Count == 0)
        {
            return;
        }

        var typeIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        var typeIdsBySimpleName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var methodIndicesByOwnerAndName = new Dictionary<(string OwnerId, string Name), List<int>>();
        var methodIndicesByOwner = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var methodIndicesByName = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n.Kind == NodeKind.Type)
            {
                typeIndexById[n.Id] = i;
                var simple = n.Name;
                var lt = simple.IndexOf('<');
                if (lt > 0) simple = simple[..lt];
                if (!typeIdsBySimpleName.TryGetValue(simple, out var list))
                {
                    list = [];
                    typeIdsBySimpleName[simple] = list;
                }
                list.Add(n.Id);
            }
            else if (n.Kind == NodeKind.Method && !string.IsNullOrEmpty(n.ContainingTypeId))
            {
                var key = (n.ContainingTypeId, n.Name);
                if (!methodIndicesByOwnerAndName.TryGetValue(key, out var list))
                {
                    list = [];
                    methodIndicesByOwnerAndName[key] = list;
                }
                list.Add(i);
                if (!methodIndicesByOwner.TryGetValue(n.ContainingTypeId, out var ownerMethods))
                {
                    ownerMethods = [];
                    methodIndicesByOwner[n.ContainingTypeId] = ownerMethods;
                }
                ownerMethods.Add(i);
                if (!methodIndicesByName.TryGetValue(n.Name, out var byName))
                {
                    byName = [];
                    methodIndicesByName[n.Name] = byName;
                }
                byName.Add(i);
            }
        }

        var markedNodeIndices = new HashSet<int>();

        foreach (var (_, projectFilePath) in projects)
        {
            if (string.IsNullOrWhiteSpace(projectFilePath)) continue;
            var projectDir = Path.GetDirectoryName(Path.GetFullPath(projectFilePath));
            if (string.IsNullOrWhiteSpace(projectDir) || !Directory.Exists(projectDir)) continue;

            var cshtmlFiles = EnumerateFilesByExtension(projectDir, ".cshtml");
            if (cshtmlFiles.Count == 0) continue;

            var viewImportsByDir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in cshtmlFiles)
            {
                if (Path.GetFileName(f).Equals("_ViewImports.cshtml", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var dir = Path.GetDirectoryName(f) ?? projectDir;
                        viewImportsByDir[dir] = ExtractUsings(File.ReadAllText(f));
                    }
                    catch { }
                }
            }

            foreach (var file in cshtmlFiles)
            {
                if (Path.GetFileName(file).Equals("_ViewImports.cshtml", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string content;
                try { content = File.ReadAllText(file); }
                catch { continue; }

                var relCshtmlPath = rootDir is not null
                    ? SymbolDependencyExtractor.MakeRelativePath(rootDir, file)
                    : Path.GetFileName(file);
                var usings = CollectEffectiveUsings(file, projectDir, viewImportsByDir, content);

                string? ResolveCshtmlType(string rawType)
                {
                    var candidate = rawType.Trim().TrimEnd('?');
                    var lt = candidate.IndexOf('<');
                    if (lt > 0) candidate = candidate[..lt].Trim();
                    if (string.IsNullOrWhiteSpace(candidate)) return null;
                    if (knownTypeIds.Contains(candidate)) return candidate;
                    foreach (var u in usings)
                    {
                        var qualified = $"{u}.{candidate}";
                        if (knownTypeIds.Contains(qualified)) return qualified;
                    }
                    if (typeIdsBySimpleName.TryGetValue(candidate, out var matches) && matches.Count == 1)
                    {
                        return matches[0];
                    }
                    return null;
                }

                var modelTypes = new HashSet<string>(StringComparer.Ordinal);
                foreach (Match m in System.Text.RegularExpressions.Regex.Matches(content, @"@model\s+([A-Za-z_][A-Za-z0-9_.<>,\s]*)", RegexOptions.CultureInvariant))
                {
                    var resolved = ResolveCshtmlType(m.Groups[1].Value);
                    if (resolved is not null && typeIndexById.TryGetValue(resolved, out var tidx))
                    {
                        markedNodeIndices.Add(tidx);
                        modelTypes.Add(resolved);
                    }
                }

                void RecordModelToTargetEdge(string targetTypeId, DependencyKind kind, int line)
                {
                    if (edgeAggregator is null || modelTypes.Count == 0) return;
                    var loc = new SourceLocation(relCshtmlPath, line, 1);
                    foreach (var mt in modelTypes)
                    {
                        if (!string.Equals(mt, targetTypeId, StringComparison.Ordinal))
                        {
                            SymbolDependencyExtractor.AddEdge(edgeAggregator, mt, targetTypeId, kind, loc);
                        }
                    }
                }

                foreach (Match m in InjectDirectiveRegex().Matches(content))
                {
                    var resolved = ResolveCshtmlType(m.Groups[1].Value);
                    if (resolved is not null && typeIndexById.TryGetValue(resolved, out var tidx))
                    {
                        markedNodeIndices.Add(tidx);
                        RecordModelToTargetEdge(resolved, DependencyKind.FieldOrProperty, ComputeLineNumber(content, m.Index));
                    }
                }

                // Static or type-qualified accesses and extension method calls in .cshtml
                // (e.g. @Html.FormBlock(...), ManageNavPages.IndexNavClass(ViewContext), ViewData.AddActivePage(...))
                foreach (Match m in System.Text.RegularExpressions.Regex.Matches(content, @"\b([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^>\r\n]+>)?\s*(\()?", RegexOptions.CultureInvariant))
                {
                    var receiver = m.Groups[1].Value;
                    var member = m.Groups[2].Value;
                    var isCall = m.Groups[3].Success;
                    var line = ComputeLineNumber(content, m.Index);
                    if (receiver == "Model")
                    {
                        if (isCall)
                        {
                            foreach (var mt in modelTypes)
                            {
                                if (methodIndicesByOwnerAndName.TryGetValue((mt, member), out var mIndices))
                                {
                                    foreach (var mi in mIndices) markedNodeIndices.Add(mi);
                                }
                            }
                        }
                        continue;
                    }

                    var resolved = char.IsUpper(receiver[0]) ? ResolveCshtmlType(receiver) : null;
                    if (resolved is not null && typeIndexById.TryGetValue(resolved, out var tidx))
                    {
                        markedNodeIndices.Add(tidx);
                        RecordModelToTargetEdge(resolved, isCall ? DependencyKind.MethodCall : DependencyKind.TypeReference, line);
                        if (isCall && methodIndicesByOwnerAndName.TryGetValue((resolved, member), out var mIndices))
                        {
                            foreach (var mi in mIndices) markedNodeIndices.Add(mi);
                        }
                    }
                    else if (isCall)
                    {
                        var matchedOwnerIds = new HashSet<string>(StringComparer.Ordinal);

                        if (methodIndicesByName.TryGetValue(member, out var extCandidates))
                        {
                            var staticMatches = new List<int>();
                            foreach (var mi in extCandidates)
                            {
                                var mn = nodes[mi];
                                if (!mn.IsStatic) continue;
                                if (mn.Namespace is not null && usings.Contains(mn.Namespace))
                                {
                                    staticMatches.Add(mi);
                                }
                            }

                            if (staticMatches.Count == 0 && extCandidates.Count <= 3)
                            {
                                foreach (var mi in extCandidates)
                                {
                                    if (nodes[mi].IsStatic) staticMatches.Add(mi);
                                }
                            }

                            foreach (var mi in staticMatches)
                            {
                                markedNodeIndices.Add(mi);
                                if (nodes[mi].ContainingTypeId is { } ownerId)
                                {
                                    matchedOwnerIds.Add(ownerId);
                                }
                            }
                        }

                        // Type-scope fallback when IncludeMethods == false: resolve static/extension methods from Roslyn symbols
                        if (matchedOwnerIds.Count == 0 &&
                            staticExtensionOwnersByMethodName is not null &&
                            staticExtensionOwnersByMethodName.TryGetValue(member, out var extOwners))
                        {
                            var inUsingOwners = extOwners
                                .Where(o => o.Namespace is not null && usings.Contains(o.Namespace))
                                .Select(o => o.TypeId)
                                .ToList();
                            var chosenOwners = inUsingOwners.Count > 0
                                ? inUsingOwners
                                : (extOwners.Count <= 3 ? extOwners.Select(o => o.TypeId).ToList() : []);
                            foreach (var ownerId in chosenOwners)
                            {
                                matchedOwnerIds.Add(ownerId);
                            }
                        }

                        foreach (var ownerId in matchedOwnerIds)
                        {
                            if (typeIndexById.TryGetValue(ownerId, out var ownerIdx))
                            {
                                markedNodeIndices.Add(ownerIdx);
                            }
                            RecordModelToTargetEdge(ownerId, DependencyKind.MethodCall, line);
                        }
                    }
                }

                // Custom TagHelper elements (<display-label-tag ...>) and attributes
                if (tagHelpersByTagName is { Count: > 0 })
                {
                    foreach (Match m in HtmlTagNameRegex().Matches(content))
                    {
                        var tagName = m.Groups[1].Value;
                        if (tagHelpersByTagName.TryGetValue(tagName, out var helperIds))
                        {
                            var line = ComputeLineNumber(content, m.Index);
                            foreach (var helperId in helperIds)
                            {
                                if (typeIndexById.TryGetValue(helperId, out var hIdx))
                                {
                                    markedNodeIndices.Add(hIdx);
                                }
                                if (methodIndicesByOwner.TryGetValue(helperId, out var hMethods))
                                {
                                    foreach (var mi in hMethods) markedNodeIndices.Add(mi);
                                }
                                RecordModelToTargetEdge(helperId, DependencyKind.TypeReference, line);
                            }
                        }
                    }
                }

                if (tagHelpersByAttrName is { Count: > 0 })
                {
                    foreach (var (attrName, helperIds) in tagHelpersByAttrName)
                    {
                        var attrIdx = content.IndexOf(attrName, StringComparison.OrdinalIgnoreCase);
                        if (attrIdx >= 0)
                        {
                            var line = ComputeLineNumber(content, attrIdx);
                            foreach (var helperId in helperIds)
                            {
                                if (typeIndexById.TryGetValue(helperId, out var hIdx))
                                {
                                    markedNodeIndices.Add(hIdx);
                                }
                                if (methodIndicesByOwner.TryGetValue(helperId, out var hMethods))
                                {
                                    foreach (var mi in hMethods) markedNodeIndices.Add(mi);
                                }
                                RecordModelToTargetEdge(helperId, DependencyKind.TypeReference, line);
                            }
                        }
                    }
                }

                // Chained calls on Model properties (e.g. @Model.BasketModel.Total())
                if (modelTypes.Count > 0)
                {
                    foreach (Match m in System.Text.RegularExpressions.Regex.Matches(content, @"\bModel(?:\.[A-Za-z_][A-Za-z0-9_]*)+\.([A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.CultureInvariant))
                    {
                        var methodName = m.Groups[1].Value;
                        if (methodIndicesByName.TryGetValue(methodName, out var mIndices) && mIndices.Count <= 3)
                        {
                            foreach (var mi in mIndices) markedNodeIndices.Add(mi);
                        }
                    }
                }

                // Direct object instantiations in .cshtml code blocks (e.g. new MyViewModel() or new Ns.MyViewModel())
                foreach (Match m in ObjectCreationRegex().Matches(content))
                {
                    var resolved = ResolveCshtmlType(m.Groups[1].Value);
                    if (resolved is not null && typeIndexById.TryGetValue(resolved, out var tidx))
                    {
                        markedNodeIndices.Add(tidx);
                        RecordModelToTargetEdge(resolved, DependencyKind.ObjectCreation, ComputeLineNumber(content, m.Index));
                    }
                }
            }
        }

        foreach (var idx in markedNodeIndices)
        {
            var n = nodes[idx];
            var updatedMeta = n.Metadata is not null
                ? new Dictionary<string, string>(n.Metadata, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            updatedMeta["referencedByRazorView"] = "true";
            nodes[idx] = n with { Metadata = updatedMeta };
        }
    }

    /// <summary>
    /// Remaps edge locations originating from Razor components that still point into generated
    /// <c>obj/.../*_razor.g.cs</c> files back to the real <c>.razor</c> source file and line.
    /// </summary>
    public static void RemapRazorGeneratedEdgeLocations(
        IReadOnlyList<RazorComponentInfo> components,
        IReadOnlyList<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator)
    {
        if (components.Count == 0 || edgeAggregator.Count == 0)
        {
            return;
        }

        var compByTypeId = new Dictionary<string, RazorComponentInfo>(StringComparer.Ordinal);
        foreach (var comp in components)
        {
            compByTypeId.TryAdd(comp.TypeId, comp);
            compByTypeId.TryAdd($"{comp.ProjectName}::{comp.TypeId}", comp);
        }

        var ownerTypeByMethodId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            if (n.Kind == NodeKind.Method && !string.IsNullOrEmpty(n.ContainingTypeId))
            {
                ownerTypeByMethodId[n.Id] = n.ContainingTypeId;
            }
        }

        var linesByComp = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string[] GetLines(RazorComponentInfo comp)
        {
            if (!linesByComp.TryGetValue(comp.TypeId, out var lines))
            {
                lines = comp.Content.Split('\n');
                linesByComp[comp.TypeId] = lines;
            }
            return lines;
        }

        List<((string From, string To, DependencyKind Kind) Key, int Weight, SourceLocation Remapped)>? updates = null;
        foreach (var kvp in edgeAggregator)
        {
            var loc = kvp.Value.Location;
            if (loc is null || !GeneratedCodeClassifier.IsRazorGeneratedFilePath(loc.FilePath))
            {
                continue;
            }

            if (!compByTypeId.TryGetValue(kvp.Key.From, out var comp) &&
                !(ownerTypeByMethodId.TryGetValue(kvp.Key.From, out var ownerId) && compByTypeId.TryGetValue(ownerId, out comp)))
            {
                continue;
            }

            var targetSimple = ExtractSimpleName(kvp.Key.To);
            var line = FindTargetLineInRazorLines(GetLines(comp), targetSimple);
            updates ??= [];
            updates.Add((kvp.Key, kvp.Value.Weight, new SourceLocation(comp.RelativePath, line, 1)));
        }

        if (updates is not null)
        {
            foreach (var (key, weight, remapped) in updates)
            {
                edgeAggregator[key] = (weight, remapped);
            }
        }
    }

    internal static int FindTargetLineInRazorLines(string[] lines, string targetSimpleName)
    {
        if (string.IsNullOrWhiteSpace(targetSimpleName) || lines.Length == 0)
        {
            return 1;
        }

        var tagPrefix = "<" + targetSimpleName;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var idx = line.IndexOf(tagPrefix, StringComparison.Ordinal);
            while (idx >= 0)
            {
                var nextIdx = idx + tagPrefix.Length;
                if (nextIdx >= line.Length || char.IsWhiteSpace(line[nextIdx]) || line[nextIdx] is '/' or '>' or '.')
                {
                    return i + 1;
                }
                idx = line.IndexOf(tagPrefix, idx + 1, StringComparison.Ordinal);
            }
        }

        var wordPattern = new Regex($@"(?<![A-Za-z0-9_]){Regex.Escape(targetSimpleName)}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant);
        for (var i = 0; i < lines.Length; i++)
        {
            if (wordPattern.IsMatch(lines[i]))
            {
                return i + 1;
            }
        }

        return 1;
    }

    private static List<string> EnumerateRazorFiles(string projectDir) =>
        EnumerateFilesByExtension(projectDir, ".razor");

    private static List<string> EnumerateFilesByExtension(string projectDir, string extension)
    {
        var results = new List<string>();
        var stack = new Stack<string>();
        stack.Push(projectDir);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (file.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(file);
                    }
                }

                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("wwwroot", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    stack.Push(sub);
                }
            }
            catch
            {
                // Ignore inaccessible directories
            }
        }

        return results;
    }
}
