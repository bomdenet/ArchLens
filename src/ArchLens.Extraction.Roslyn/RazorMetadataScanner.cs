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

        var razorFiles = RazorTextParser.EnumerateRazorFiles(projectDir);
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
                    importsByDir[dir] = RazorTextParser.ExtractUsings(text);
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

            var ns = RazorTextParser.ResolveComponentNamespace(content, file, projectDir, effectiveRootNs);
            var typeParams = RazorTextParser.ExtractTypeParameters(content);
            var genericSuffix = typeParams.Count > 0 ? $"<{string.Join(", ", typeParams)}>" : string.Empty;
            var typeId = string.IsNullOrWhiteSpace(ns)
                ? $"{simpleName}{genericSuffix}"
                : $"{ns}.{simpleName}{genericSuffix}";
            var relPath = SymbolDependencyExtractor.MakeRelativePath(rootDir, file);
            var lineCount = RazorTextParser.CountLines(content);

            var usings = RazorTextParser.CollectEffectiveUsings(file, projectDir, importsByDir, content, extraGlobalUsings);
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
        var stripped = RazorTextParser.StripComments(comp.Content);
        var markupOnly = RazorTextParser.BlankCodeBlocksPreservingLines(stripped);
        var (markupCc, markupCog) = RazorMarkupComplexityCalculator.ComputeMarkupComplexity(markupOnly);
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

        var blocks = RazorTextParser.ExtractCodeBlocks(stripped);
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
            var simple = RazorTextParser.ExtractSimpleName(id);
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

            var stripped = RazorTextParser.StripComments(comp.Content);
            var markupOnly = RazorTextParser.BlankCodeBlocksPreservingLines(stripped);
            // Preserve quoted HTML attribute values containing `@` (e.g. title="@L10n[GameVisuals.FigureLabelKey(x)]")
            // while still stripping plain non-Razor string literals like href="https://...".
            var markupNoStrings = RazorTextParser.StripNonRazorStringLiteralsPreservingLines(markupOnly);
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
                var line = RazorTextParser.ComputeLineNumber(stripped, m.Index);
                foreach (var typeTok in RazorTextParser.SplitTypeTokens(m.Groups[1].Value))
                {
                    TryRecordCandidate(typeTok, DependencyKind.Inherits, line, allowUniqueFallback: true);
                }
            }

            // 2. @implements
            foreach (Match m in ImplementsDirectiveRegex().Matches(stripped))
            {
                var line = RazorTextParser.ComputeLineNumber(stripped, m.Index);
                foreach (var typeTok in RazorTextParser.SplitTypeTokens(m.Groups[1].Value))
                {
                    TryRecordCandidate(typeTok, DependencyKind.Implements, line, allowUniqueFallback: true);
                }
            }

            // 3. @inject
            foreach (Match m in InjectDirectiveRegex().Matches(stripped))
            {
                var line = RazorTextParser.ComputeLineNumber(stripped, m.Index);
                foreach (var typeTok in RazorTextParser.SplitTypeTokens(m.Groups[1].Value))
                {
                    TryRecordCandidate(typeTok, DependencyKind.FieldOrProperty, line, allowUniqueFallback: true);
                }
            }

            // 4. @layout
            foreach (Match m in LayoutDirectiveRegex().Matches(stripped))
            {
                var line = RazorTextParser.ComputeLineNumber(stripped, m.Index);
                TryRecordCandidate(m.Groups[1].Value, DependencyKind.TypeReference, line, allowUniqueFallback: true);
            }

            // 5. Child Razor component tags <MyComponent ...> (markup only, outside @code and string literals)
            foreach (Match m in ComponentTagRegex().Matches(markupNoStrings))
            {
                var tagName = m.Groups[1].Value;
                if (CommonSystemOrHtmlIdentifiers.Contains(tagName)) continue;
                var line = RazorTextParser.ComputeLineNumber(markupNoStrings, m.Index);
                TryRecordCandidate(tagName, DependencyKind.TypeReference, line, allowUniqueFallback: true);
            }

            // 6. typeof(...) / nameof(...) in markup (outside string literals)
            foreach (Match m in TypeofNameofRegex().Matches(markupNoStrings))
            {
                var line = RazorTextParser.ComputeLineNumber(markupNoStrings, m.Index);
                TryRecordCandidate(m.Groups[1].Value, DependencyKind.TypeReference, line, allowUniqueFallback: true);
            }

            // 7. new TypeName(...) in markup (outside string literals)
            foreach (Match m in ObjectCreationRegex().Matches(markupNoStrings))
            {
                var line = RazorTextParser.ComputeLineNumber(markupNoStrings, m.Index);
                TryRecordCandidate(m.Groups[1].Value, DependencyKind.ObjectCreation, line, allowUniqueFallback: true);
            }

            // 8. Static-type receivers and static calls in Razor markup expressions, including nested inside
            // attribute expressions like `title="@L10n[GameVisuals.FigureLabelKey(player.Symbol)]"`.
            foreach (Match m in RazorStaticReceiverRegex().Matches(markupNoStrings))
            {
                var ident = m.Groups[1].Value;
                if (ident.Length < 2 || CommonSystemOrHtmlIdentifiers.Contains(ident)) continue;
                var line = RazorTextParser.ComputeLineNumber(markupNoStrings, m.Index);
                TryRecordCandidate(ident, DependencyKind.TypeReference, line, allowUniqueFallback: false);
            }

            foreach (Match m in MarkupStaticMemberRegex().Matches(markupNoStrings))
            {
                var ident = m.Groups[1].Value;
                if (ident.Length < 2 || CommonSystemOrHtmlIdentifiers.Contains(ident)) continue;
                var isCall = m.Groups[3].Success;
                var line = RazorTextParser.ComputeLineNumber(markupNoStrings, m.Index);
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
            var stripped = RazorTextParser.RemoveHeaderDirectives(RazorTextParser.StripComments(comp.Content));
            var markupOnly = RazorTextParser.BlankCodeBlocksPreservingLines(stripped);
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

        var simple = RazorTextParser.ExtractSimpleName(cleaned);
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


    public static void MarkCshtmlViewReferences(
        IReadOnlyList<(string ProjectName, string? ProjectFilePath)> projects,
        List<CodeNode> nodes,
        HashSet<string> knownTypeIds,
        string? rootDir = null,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator = null,
        IReadOnlyDictionary<string, List<(string TypeId, string? Namespace)>>? staticExtensionOwnersByMethodName = null,
        IReadOnlyDictionary<string, List<string>>? tagHelpersByTagName = null,
        IReadOnlyDictionary<string, List<string>>? tagHelpersByAttrName = null) =>
        RazorCshtmlReferenceScanner.MarkCshtmlViewReferences(projects, nodes, knownTypeIds, rootDir, edgeAggregator, staticExtensionOwnersByMethodName, tagHelpersByTagName, tagHelpersByAttrName);

    public static void RemapRazorGeneratedEdgeLocations(
        IReadOnlyList<RazorComponentInfo> components,
        IReadOnlyList<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator) =>
        RazorCshtmlReferenceScanner.RemapRazorGeneratedEdgeLocations(components, nodes, edgeAggregator);

    internal static int FindTargetLineInRazorLines(string[] lines, string targetSimpleName) =>
        RazorCshtmlReferenceScanner.FindTargetLineInRazorLines(lines, targetSimpleName);
}
