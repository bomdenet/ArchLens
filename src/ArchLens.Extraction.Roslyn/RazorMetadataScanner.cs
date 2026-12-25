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
    [GeneratedRegex(@"^\s*@page\b", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex PageDirectiveRegex();

    [GeneratedRegex(@"^\s*@inherits\s+([A-Za-z_][A-Za-z0-9_\.<>,\s\?]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex InheritsDirectiveRegex();

    [GeneratedRegex(@"^\s*@implements\s+([A-Za-z_][A-Za-z0-9_\.<>,\s\?]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ImplementsDirectiveRegex();

    [GeneratedRegex(@"^\s*@layout\s+([A-Za-z_][A-Za-z0-9_\.]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex LayoutDirectiveRegex();

    [GeneratedRegex(@"<\s*([A-Z][A-Za-z0-9_]*)(?:\s|/|>)", RegexOptions.CultureInvariant)]
    private static partial Regex ComponentTagRegex();

    [GeneratedRegex(@"\b(?:typeof|nameof)\s*\(\s*([A-Za-z_][A-Za-z0-9_\.]*)", RegexOptions.CultureInvariant)]
    private static partial Regex TypeofNameofRegex();

    [GeneratedRegex(@"@\s*\(?\s*([A-Z][A-Za-z0-9_]*)\s*\.", RegexOptions.CultureInvariant)]
    private static partial Regex RazorStaticReceiverRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_\.])([A-Z][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)(\s*(?:<[^>\r\n]+>)?\s*\()?", RegexOptions.CultureInvariant)]
    private static partial Regex MarkupStaticMemberRegex();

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
        var importsByDir = CollectRazorImportsByDir(razorFiles, projectDir);

        foreach (var file in razorFiles)
        {
            var component = CreateRazorComponentInfo(
                file,
                projectDir,
                projectName,
                effectiveRootNs,
                outputKind,
                rootDir,
                importsByDir,
                extraGlobalUsings);
            if (component is not null)
            {
                components.Add(component);
            }
        }

        return new RazorProjectScanResult(components, razorFiles.Count);
    }

    private static Dictionary<string, List<string>> CollectRazorImportsByDir(List<string> razorFiles, string projectDir)
    {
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
                catch (Exception ex)
                {
                    // Ignore unreadable _Imports.razor
                    ArchLensDiagnostics.Report("razor", $"Failed to read Razor imports file '{file}'.", ex);
                }
            }
        }
        return importsByDir;
    }

    private static RazorComponentInfo? CreateRazorComponentInfo(
        string file,
        string projectDir,
        string projectName,
        string effectiveRootNs,
        string outputKind,
        string rootDir,
        Dictionary<string, List<string>> importsByDir,
        IReadOnlyList<string>? extraGlobalUsings)
    {
        var fileName = Path.GetFileName(file);
        if (fileName.Equals("_Imports.razor", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string content;
        try
        {
            content = File.ReadAllText(file);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("razor", $"Failed to read Razor component file '{file}'.", ex);
            return null;
        }

        var simpleName = Path.GetFileNameWithoutExtension(file);
        if (string.IsNullOrWhiteSpace(simpleName) || simpleName.StartsWith('_'))
        {
            return null;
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
        var isEntryPoint = IsRazorEntryPoint(content, simpleName);

        return new RazorComponentInfo(
            TypeId: typeId,
            SimpleName: simpleName,
            Namespace: ns,
            ProjectName: projectName,
            OutputKind: outputKind,
            RelativePath: relPath,
            LineCount: lineCount,
            IsEntryPoint: isEntryPoint,
            UsingNamespaces: usings,
            Content: content);
    }

    private static bool IsRazorEntryPoint(string content, string simpleName) =>
        PageDirectiveRegex().IsMatch(content) ||
        EntryPointFileNames.Contains(simpleName) ||
        content.Contains("LayoutComponentBase", StringComparison.Ordinal) ||
        content.Contains("[Route(", StringComparison.Ordinal);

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
        CollectInjectedMemberTypes(stripped, memberTypes);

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
            AnalyzeCodeBlockMembers(
                body,
                startLine,
                comp,
                memberTypes,
                ref totalCc,
                ref maxCc,
                ref totalCog,
                ref maxCog,
                ref memberCount,
                refTypes,
                methods,
                fieldOrPropNames,
                methodMemberUses,
                calledFromPropsAndFields,
                memberBodyCalls);
        }

        var (lcom4, lcom4Clusters) = ComputeCodeBlockLcom4WithClusters(methodMemberUses, fieldOrPropNames);
        var readonlyUses = methodMemberUses
            .Select(m => (m.Name, (IReadOnlySet<string>)m.Uses))
            .ToList();
        return new RazorCodeAnalysisResult(
            totalCc, maxCc, totalCog, maxCog, memberCount, lcom4, refTypes, methods,
            calledFromPropsAndFields, readonlyUses, fieldOrPropNames, memberTypes, memberBodyCalls, lcom4Clusters);
    }

    private static void CollectInjectedMemberTypes(string stripped, Dictionary<string, string> memberTypes)
    {
        foreach (Match m in RazorRegexes.InjectDirectiveRegex().Matches(stripped))
        {
            var injectType = m.Groups[1].Value.Trim().TrimEnd('?');
            var injectName = m.Groups[2].Value.Trim();
            if (!string.IsNullOrWhiteSpace(injectType) && !string.IsNullOrWhiteSpace(injectName))
            {
                memberTypes[injectName] = injectType;
            }
        }
    }

    private static void AnalyzeCodeBlockMembers(
        string body,
        int startLine,
        RazorComponentInfo comp,
        Dictionary<string, string> memberTypes,
        ref int totalCc,
        ref int maxCc,
        ref int totalCog,
        ref int maxCog,
        ref int memberCount,
        List<(string TypeName, int Line)> refTypes,
        List<RazorCodeMethodInfo> methods,
        HashSet<string> fieldOrPropNames,
        List<(string Name, HashSet<string> Uses)> methodMemberUses,
        HashSet<string> calledFromPropsAndFields,
        List<RazorQualifiedCall> memberBodyCalls)
    {
        var wrapped = "class __RazorCode {\n" + body + "\n}";
        var tree = CSharpSyntaxTree.ParseText(wrapped);
        var root = tree.GetRoot();
        var classDecl = root.DescendantNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault();
        if (classDecl is null)
        {
            return;
        }

        foreach (var member in classDecl.Members)
        {
            AnalyzeClassMember(
                member,
                startLine,
                comp,
                memberTypes,
                ref totalCc,
                ref maxCc,
                ref totalCog,
                ref maxCog,
                ref memberCount,
                methods,
                fieldOrPropNames,
                methodMemberUses,
                calledFromPropsAndFields,
                memberBodyCalls);
        }

        // Collect real C# AST type references (never string literals, comments, or right-hand member accesses)
        CollectAstTypeReferences(classDecl, startLine, refTypes);
    }

    private static void AnalyzeClassMember(
        MemberDeclarationSyntax member,
        int startLine,
        RazorComponentInfo comp,
        Dictionary<string, string> memberTypes,
        ref int totalCc,
        ref int maxCc,
        ref int totalCog,
        ref int maxCog,
        ref int memberCount,
        List<RazorCodeMethodInfo> methods,
        HashSet<string> fieldOrPropNames,
        List<(string Name, HashSet<string> Uses)> methodMemberUses,
        HashSet<string> calledFromPropsAndFields,
        List<RazorQualifiedCall> memberBodyCalls)
    {
        switch (member)
        {
            case FieldDeclarationSyntax f:
                AnalyzeFieldMember(
                    f,
                    startLine,
                    memberTypes,
                    ref memberCount,
                    fieldOrPropNames,
                    calledFromPropsAndFields,
                    memberBodyCalls);
                break;
            case PropertyDeclarationSyntax p:
                AnalyzePropertyMember(
                    p,
                    startLine,
                    memberTypes,
                    ref memberCount,
                    ref totalCc,
                    ref maxCc,
                    ref totalCog,
                    ref maxCog,
                    fieldOrPropNames,
                    calledFromPropsAndFields,
                    memberBodyCalls);
                break;
            case MethodDeclarationSyntax m:
                AnalyzeMethodMember(
                    m,
                    startLine,
                    comp,
                    memberTypes,
                    ref memberCount,
                    ref totalCc,
                    ref maxCc,
                    ref totalCog,
                    ref maxCog,
                    methods,
                    methodMemberUses,
                    memberBodyCalls);
                break;
            case BaseTypeDeclarationSyntax nestedType:
                AnalyzeNestedTypeMember(
                    nestedType,
                    startLine,
                    memberTypes,
                    ref memberCount,
                    calledFromPropsAndFields,
                    memberBodyCalls);
                break;
            case EventDeclarationSyntax or EventFieldDeclarationSyntax:
                memberCount++;
                break;
        }
    }

    private static void AnalyzeFieldMember(
        FieldDeclarationSyntax f,
        int startLine,
        Dictionary<string, string> memberTypes,
        ref int memberCount,
        HashSet<string> fieldOrPropNames,
        HashSet<string> calledFromPropsAndFields,
        List<RazorQualifiedCall> memberBodyCalls)
    {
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
                CollectCalledFromPropsAndFields(v.Initializer, calledFromPropsAndFields);
                CollectQualifiedCallsFromBody(v.Initializer, startLine, null, memberTypes, memberBodyCalls);
            }
        }
    }

    private static void AnalyzePropertyMember(
        PropertyDeclarationSyntax p,
        int startLine,
        Dictionary<string, string> memberTypes,
        ref int memberCount,
        ref int totalCc,
        ref int maxCc,
        ref int totalCog,
        ref int maxCog,
        HashSet<string> fieldOrPropNames,
        HashSet<string> calledFromPropsAndFields,
        List<RazorQualifiedCall> memberBodyCalls)
    {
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
            RecordComplexity(
                CyclomaticComplexityWalker.Calculate(p.ExpressionBody),
                CognitiveComplexityWalker.Calculate(p.ExpressionBody),
                ref totalCc,
                ref maxCc,
                ref totalCog,
                ref maxCog);
            CollectQualifiedCallsFromBody(p.ExpressionBody, startLine, null, memberTypes, memberBodyCalls);
        }
        if (p.AccessorList is not null)
        {
            AnalyzePropertyAccessors(p.AccessorList, ref totalCc, ref maxCc, ref totalCog, ref maxCog);
            CollectQualifiedCallsFromBody(p.AccessorList, startLine, null, memberTypes, memberBodyCalls);
        }
        if (p.Initializer is not null)
        {
            CollectQualifiedCallsFromBody(p.Initializer, startLine, null, memberTypes, memberBodyCalls);
        }
        CollectCalledFromPropsAndFields(p, calledFromPropsAndFields);
    }

    private static void AnalyzePropertyAccessors(
        AccessorListSyntax accessorList,
        ref int totalCc,
        ref int maxCc,
        ref int totalCog,
        ref int maxCog)
    {
        foreach (var acc in accessorList.Accessors)
        {
            SyntaxNode? accBody = (SyntaxNode?)acc.Body ?? acc.ExpressionBody;
            if (accBody is not null)
            {
                RecordComplexity(
                    CyclomaticComplexityWalker.Calculate(accBody),
                    CognitiveComplexityWalker.Calculate(accBody),
                    ref totalCc,
                    ref maxCc,
                    ref totalCog,
                    ref maxCog);
            }
        }
    }

    private static void AnalyzeMethodMember(
        MethodDeclarationSyntax m,
        int startLine,
        RazorComponentInfo comp,
        Dictionary<string, string> memberTypes,
        ref int memberCount,
        ref int totalCc,
        ref int maxCc,
        ref int totalCog,
        ref int maxCog,
        List<RazorCodeMethodInfo> methods,
        List<(string Name, HashSet<string> Uses)> methodMemberUses,
        List<RazorQualifiedCall> memberBodyCalls)
    {
        memberCount++;
        var cc = CyclomaticComplexityWalker.Calculate(m);
        var cog = CognitiveComplexityWalker.Calculate(m, m.Identifier.ValueText, m.ParameterList.Parameters.Count);
        RecordComplexity(cc, cog, ref totalCc, ref maxCc, ref totalCog, ref maxCog);

        var (mStartLine, mLines) = ComputeMethodLineSpan(m, startLine);
        var mName = m.Identifier.ValueText;
        var methodId = BuildMethodId(m, mName, comp.TypeId);
        var isStatic = m.Modifiers.Any(SyntaxKind.StaticKeyword);
        var isOverride = m.Modifiers.Any(SyntaxKind.OverrideKeyword);
        var isLifecycle = IsBlazorLifecycleMethod(m, mName, isOverride);
        var acc = MapSyntaxAccessibility(m.Modifiers);

        var calledNames = new HashSet<string>(StringComparer.Ordinal);
        var qualifiedCalls = new List<RazorQualifiedCall>();
        var idents = new HashSet<string>(StringComparer.Ordinal);
        var localTypes = CollectParameterTypes(m);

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
    }

    private static void AnalyzeNestedTypeMember(
        BaseTypeDeclarationSyntax nestedType,
        int startLine,
        Dictionary<string, string> memberTypes,
        ref int memberCount,
        HashSet<string> calledFromPropsAndFields,
        List<RazorQualifiedCall> memberBodyCalls)
    {
        memberCount++;
        CollectQualifiedCallsFromBody(nestedType, startLine, null, memberTypes, memberBodyCalls);
        CollectCalledFromPropsAndFields(nestedType, calledFromPropsAndFields);
    }

    private static void RecordComplexity(
        int cc,
        int cog,
        ref int totalCc,
        ref int maxCc,
        ref int totalCog,
        ref int maxCog)
    {
        totalCc += cc;
        totalCog += cog;
        if (cc > maxCc) maxCc = cc;
        if (cog > maxCog) maxCog = cog;
    }

    private static void CollectCalledFromPropsAndFields(SyntaxNode node, HashSet<string> calledFromPropsAndFields)
    {
        foreach (var id in node.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            calledFromPropsAndFields.Add(id.Identifier.ValueText);
        }
    }

    private static (int StartLine, int LineCount) ComputeMethodLineSpan(MethodDeclarationSyntax m, int startLine)
    {
        var span = m.GetLocation().GetLineSpan();
        // Subtract 1 for the synthetic "class __RazorCode {\n" wrapper line
        var mStartLine = startLine + Math.Max(0, span.StartLinePosition.Line - 1);
        var mLines = Math.Max(1, span.EndLinePosition.Line - span.StartLinePosition.Line + 1);
        return (mStartLine, mLines);
    }

    private static string BuildMethodId(MethodDeclarationSyntax m, string mName, string typeId)
    {
        var mTypeParams = m.TypeParameterList is { Parameters.Count: > 0 }
            ? $"<{string.Join(", ", m.TypeParameterList.Parameters.Select(tp => tp.Identifier.ValueText))}>"
            : string.Empty;
        var paramSig = string.Join(", ", m.ParameterList.Parameters.Select(p => p.Type?.ToString().Trim() ?? "object"));
        return $"{typeId}.{mName}{mTypeParams}({paramSig})";
    }

    private static bool IsBlazorLifecycleMethod(MethodDeclarationSyntax m, string mName, bool isOverride)
    {
        var hasJsInvokable = m.AttributeLists.SelectMany(a => a.Attributes)
            .Any(a => a.Name.ToString().Contains("JSInvokable", StringComparison.Ordinal));
        return isOverride || hasJsInvokable || BlazorLifecycleMethodNames.Contains(mName);
    }

    private static Dictionary<string, string> CollectParameterTypes(MethodDeclarationSyntax m)
    {
        var localTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var param in m.ParameterList.Parameters)
        {
            var pt = param.Type?.ToString().Trim().TrimEnd('?');
            if (!string.IsNullOrWhiteSpace(pt)) localTypes[param.Identifier.ValueText] = pt;
        }
        return localTypes;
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

        CollectLocalTypesFromParameters(bodyRoot, localTypes);
        CollectLocalTypesFromDeclarationPatterns(bodyRoot, localTypes);
        CollectLocalTypesFromVariableDeclarations(bodyRoot, localTypes, memberTypes, chainedLocalRoots);
        CollectLocalTypesFromIsPatterns(bodyRoot, localTypes, memberTypes, chainedLocalRoots);
        CollectCallsAndIdentifiers(
            bodyRoot,
            startLine,
            localTypes,
            memberTypes,
            chainedLocalRoots,
            qualifiedCalls,
            calledNames,
            idents);
    }

    private static ExpressionSyntax UnwrapExpression(ExpressionSyntax expr)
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

    private static string? TryExtractDiServiceResolutionType(ExpressionSyntax expr)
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

    private static InvocationExpressionSyntax? FindDirectMemberBindingInvocation(ExpressionSyntax expr)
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

    private static (string? RootType, bool IsChained, bool IsObjectCreation) ResolveReceiverChain(
        ExpressionSyntax expr,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots)
    {
        expr = UnwrapExpression(expr);
        if (TryExtractDiServiceResolutionType(expr) is { } diServiceType)
        {
            return (diServiceType, false, false);
        }

        if (expr is ObjectCreationExpressionSyntax objCreate)
        {
            return CreateReceiverResult(objCreate, isChained: false);
        }

        if (expr is IdentifierNameSyntax recvId)
        {
            return ResolveIdentifierReceiver(recvId.Identifier.ValueText, localTypes, memberTypes, chainedLocalRoots);
        }

        if (expr is MemberAccessExpressionSyntax or ConditionalAccessExpressionSyntax)
        {
            return ResolveMemberChainReceiver(expr, localTypes, memberTypes, chainedLocalRoots);
        }

        if (expr is InvocationExpressionSyntax invExpr && invExpr.Expression is MemberAccessExpressionSyntax invMa)
        {
            var (innerRoot, _, innerCreate) = ResolveReceiverChain(invMa.Expression, localTypes, memberTypes, chainedLocalRoots);
            if (innerRoot is not null)
            {
                return (innerRoot, true, innerCreate);
            }
        }

        return (null, false, false);
    }

    private static (string? RootType, bool IsChained, bool IsObjectCreation) CreateReceiverResult(
        ObjectCreationExpressionSyntax objCreate,
        bool isChained)
    {
        var createdType = objCreate.Type.ToString().Trim().TrimEnd('?');
        return string.IsNullOrWhiteSpace(createdType)
            ? (null, isChained, false)
            : (createdType, isChained, true);
    }

    private static (string? RootType, bool IsChained, bool IsObjectCreation) ResolveIdentifierReceiver(
        string recv,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots)
    {
        if (localTypes.TryGetValue(recv, out var lt)) return (lt, false, false);
        if (memberTypes.TryGetValue(recv, out var mt)) return (mt, false, false);
        if (chainedLocalRoots.TryGetValue(recv, out var cr)) return (cr, true, false);
        return (recv, false, false);
    }

    private static (string? RootType, bool IsChained, bool IsObjectCreation) ResolveMemberChainReceiver(
        ExpressionSyntax expr,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots)
    {
        var cur = UnrollToReceiverRoot(expr);
        if (cur is InvocationExpressionSyntax rootInv && rootInv.Expression is MemberAccessExpressionSyntax rootInvMa)
        {
            cur = UnwrapExpression(rootInvMa.Expression);
        }

        if (cur is ObjectCreationExpressionSyntax rootCreate)
        {
            return CreateReceiverResult(rootCreate, isChained: true);
        }

        if (cur is IdentifierNameSyntax rootId)
        {
            var resolved = ResolveChainIdentifier(rootId.Identifier.ValueText, localTypes, memberTypes, chainedLocalRoots);
            return (resolved, true, false);
        }

        return (null, false, false);
    }

    private static ExpressionSyntax UnrollToReceiverRoot(ExpressionSyntax expr)
    {
        ExpressionSyntax cur = expr;
        while (cur is MemberAccessExpressionSyntax || cur is ConditionalAccessExpressionSyntax)
        {
            cur = cur is MemberAccessExpressionSyntax ma
                ? ma.Expression
                : ((ConditionalAccessExpressionSyntax)cur).Expression;
            cur = UnwrapExpression(cur);
        }
        return cur;
    }

    private static string ResolveChainIdentifier(
        string recv,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots)
    {
        return localTypes.GetValueOrDefault(recv)
            ?? memberTypes.GetValueOrDefault(recv)
            ?? chainedLocalRoots.GetValueOrDefault(recv)
            ?? recv;
    }

    private static void CollectLocalTypesFromParameters(SyntaxNode bodyRoot, Dictionary<string, string> localTypes)
    {
        foreach (var param in bodyRoot.DescendantNodes().OfType<ParameterSyntax>())
        {
            var pt = param.Type?.ToString().Trim().TrimEnd('?');
            if (!string.IsNullOrWhiteSpace(pt))
            {
                localTypes.TryAdd(param.Identifier.ValueText, pt);
            }
        }
    }

    private static void CollectLocalTypesFromDeclarationPatterns(SyntaxNode bodyRoot, Dictionary<string, string> localTypes)
    {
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
    }

    private static void CollectLocalTypesFromVariableDeclarations(
        SyntaxNode bodyRoot,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots)
    {
        foreach (var vDecl in bodyRoot.DescendantNodes().OfType<VariableDeclarationSyntax>())
        {
            var declaredType = vDecl.Type.ToString().Trim().TrimEnd('?');
            foreach (var v in vDecl.Variables)
            {
                CollectLocalTypeFromVariable(v, declaredType, localTypes, memberTypes, chainedLocalRoots);
            }
        }
    }

    private static void CollectLocalTypeFromVariable(
        VariableDeclaratorSyntax v,
        string declaredType,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots)
    {
        if (!string.IsNullOrWhiteSpace(declaredType) && declaredType != "var")
        {
            localTypes[v.Identifier.ValueText] = declaredType;
            return;
        }
        if (v.Initializer?.Value is not { } initExpr)
        {
            return;
        }
        RecordInferredVariableType(v.Identifier.ValueText, initExpr, localTypes, memberTypes, chainedLocalRoots);
    }

    private static void RecordInferredVariableType(
        string varName,
        ExpressionSyntax initExpr,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots)
    {
        var unwrapped = UnwrapExpression(initExpr);
        if (unwrapped is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } coal)
        {
            unwrapped = UnwrapExpression(coal.Left);
        }

        if (TryExtractDiServiceResolutionType(unwrapped) is { } diServiceType)
        {
            localTypes[varName] = diServiceType;
            return;
        }
        if (unwrapped is ObjectCreationExpressionSyntax objCreate)
        {
            localTypes[varName] = objCreate.Type.ToString().Trim().TrimEnd('?');
            return;
        }

        var (rootType, isChained, _) = ResolveReceiverChain(unwrapped, localTypes, memberTypes, chainedLocalRoots);
        if (string.IsNullOrWhiteSpace(rootType))
        {
            return;
        }
        if (isChained)
        {
            chainedLocalRoots[varName] = rootType;
            return;
        }
        if (unwrapped is IdentifierNameSyntax idInit &&
            (localTypes.ContainsKey(idInit.Identifier.ValueText) || memberTypes.ContainsKey(idInit.Identifier.ValueText)))
        {
            localTypes[varName] = rootType;
        }
    }

    private static void CollectLocalTypesFromIsPatterns(
        SyntaxNode bodyRoot,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots)
    {
        foreach (var isPattern in bodyRoot.DescendantNodes().OfType<IsPatternExpressionSyntax>())
        {
            if (isPattern.Pattern is RecursivePatternSyntax recPat &&
                recPat.Designation is SingleVariableDesignationSyntax desig)
            {
                RecordPatternVariable(isPattern.Expression, recPat, desig, localTypes, memberTypes, chainedLocalRoots);
            }
        }
    }

    private static void RecordPatternVariable(
        ExpressionSyntax expression,
        RecursivePatternSyntax recPat,
        SingleVariableDesignationSyntax desig,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots)
    {
        var varName = desig.Identifier.ValueText;
        if (recPat.Type is not null)
        {
            var pt = recPat.Type.ToString().Trim().TrimEnd('?');
            if (!string.IsNullOrWhiteSpace(pt) && pt != "var")
            {
                localTypes.TryAdd(varName, pt);
            }
            return;
        }
        if (TryExtractDiServiceResolutionType(expression) is { } diServiceType)
        {
            localTypes.TryAdd(varName, diServiceType);
            return;
        }
        var (rootType, isChained, _) = ResolveReceiverChain(expression, localTypes, memberTypes, chainedLocalRoots);
        if (string.IsNullOrWhiteSpace(rootType))
        {
            return;
        }
        if (isChained)
        {
            chainedLocalRoots.TryAdd(varName, rootType);
        }
        else
        {
            localTypes.TryAdd(varName, rootType);
        }
    }

    private static void CollectCallsAndIdentifiers(
        SyntaxNode bodyRoot,
        int startLine,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots,
        List<RazorQualifiedCall> qualifiedCalls,
        HashSet<string>? calledNames,
        HashSet<string>? idents)
    {
        foreach (var n in bodyRoot.DescendantNodes())
        {
            ProcessCallNode(
                n,
                startLine,
                localTypes,
                memberTypes,
                chainedLocalRoots,
                qualifiedCalls,
                calledNames,
                idents);
        }
    }

    private static void ProcessCallNode(
        SyntaxNode node,
        int startLine,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots,
        List<RazorQualifiedCall> qualifiedCalls,
        HashSet<string>? calledNames,
        HashSet<string>? idents)
    {
        if (node is ConditionalAccessExpressionSyntax condAccess)
        {
            ProcessConditionalAccessCall(
                condAccess,
                startLine,
                localTypes,
                memberTypes,
                chainedLocalRoots,
                qualifiedCalls);
        }
        else if (node is InvocationExpressionSyntax inv)
        {
            ProcessInvocationCall(
                inv,
                startLine,
                localTypes,
                memberTypes,
                chainedLocalRoots,
                qualifiedCalls,
                calledNames);
        }
        else if (node is MemberAccessExpressionSyntax ma)
        {
            ProcessArgumentMemberAccess(
                ma,
                startLine,
                localTypes,
                memberTypes,
                chainedLocalRoots,
                qualifiedCalls);
        }
        else if (node is IdentifierNameSyntax idName)
        {
            ProcessIdentifierUse(idName, calledNames, idents);
        }
    }

    private static void ProcessConditionalAccessCall(
        ConditionalAccessExpressionSyntax condAccess,
        int startLine,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots,
        List<RazorQualifiedCall> qualifiedCalls)
    {
        if (FindDirectMemberBindingInvocation(condAccess.WhenNotNull) is not
            { Expression: MemberBindingExpressionSyntax { Name: SimpleNameSyntax condCallee } } condInv)
        {
            return;
        }

        var invLine = startLine + Math.Max(0, condInv.GetLocation().GetLineSpan().StartLinePosition.Line - 1);
        AddQualifiedCallIfResolvable(
            condAccess.Expression,
            condCallee.Identifier.ValueText,
            invLine,
            localTypes,
            memberTypes,
            chainedLocalRoots,
            qualifiedCalls);
    }

    private static void ProcessInvocationCall(
        InvocationExpressionSyntax inv,
        int startLine,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots,
        List<RazorQualifiedCall> qualifiedCalls,
        HashSet<string>? calledNames)
    {
        var callee = GetDirectCalleeName(inv);
        if (!string.IsNullOrEmpty(callee))
        {
            calledNames?.Add(callee);
            return;
        }

        if (inv.Expression is MemberAccessExpressionSyntax { Name: SimpleNameSyntax qualCallee } ma &&
            ma.Expression is not ThisExpressionSyntax)
        {
            var invLine = startLine + Math.Max(0, inv.GetLocation().GetLineSpan().StartLinePosition.Line - 1);
            AddQualifiedCallIfResolvable(
                ma.Expression,
                qualCallee.Identifier.ValueText,
                invLine,
                localTypes,
                memberTypes,
                chainedLocalRoots,
                qualifiedCalls);
        }
    }

    private static string? GetDirectCalleeName(InvocationExpressionSyntax inv)
    {
        return inv.Expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            GenericNameSyntax gn => gn.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: SimpleNameSyntax sn } => sn.Identifier.ValueText,
            _ => null
        };
    }

    private static void ProcessArgumentMemberAccess(
        MemberAccessExpressionSyntax ma,
        int startLine,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots,
        List<RazorQualifiedCall> qualifiedCalls)
    {
        if (ma.Name is not SimpleNameSyntax mgCallee ||
            ma.Expression is ThisExpressionSyntax ||
            ma.Parent is not ArgumentSyntax)
        {
            return;
        }

        var mgLine = startLine + Math.Max(0, ma.GetLocation().GetLineSpan().StartLinePosition.Line - 1);
        AddQualifiedCallIfResolvable(
            ma.Expression,
            mgCallee.Identifier.ValueText,
            mgLine,
            localTypes,
            memberTypes,
            chainedLocalRoots,
            qualifiedCalls);
    }

    private static void ProcessIdentifierUse(
        IdentifierNameSyntax idName,
        HashSet<string>? calledNames,
        HashSet<string>? idents)
    {
        if (idents is null && calledNames is null)
        {
            return;
        }

        var text = idName.Identifier.ValueText;
        idents?.Add(text);
        if (idName.Parent is not MemberAccessExpressionSyntax ma || ma.Expression is ThisExpressionSyntax)
        {
            calledNames?.Add(text);
        }
    }

    private static void AddQualifiedCallIfResolvable(
        ExpressionSyntax receiverExpr,
        string methodName,
        int line,
        Dictionary<string, string> localTypes,
        IReadOnlyDictionary<string, string> memberTypes,
        Dictionary<string, string> chainedLocalRoots,
        List<RazorQualifiedCall> qualifiedCalls)
    {
        var (rootType, isChained, isCreate) = ResolveReceiverChain(receiverExpr, localTypes, memberTypes, chainedLocalRoots);
        if (!string.IsNullOrWhiteSpace(rootType))
        {
            qualifiedCalls.Add(new RazorQualifiedCall(rootType, methodName, line, isChained, isCreate));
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
        var nameToIdx = BuildMethodNameIndex(methods);
        ConnectMethodsByName(methods, nameToIdx, parent);
        ConnectMethodsBySharedField(methods, fieldsAndProps, parent);

        var roots = new HashSet<int>();
        for (var i = 0; i < methods.Count; i++) roots.Add(FindRoot(parent, i));
        var lcom4 = roots.Count;
        if (lcom4 < 2)
        {
            return (lcom4, []);
        }

        var clusters = Lcom4Calculator.BuildDeterministicClusters(
            x => FindRoot(parent, x),
            methods.Count,
            i => methods[i].Name);
        return (lcom4, clusters);
    }

    private static int FindRoot(int[] parent, int x)
    {
        while (parent[x] != x)
        {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        return x;
    }

    private static void UnionRoots(int[] parent, int a, int b)
    {
        var ra = FindRoot(parent, a);
        var rb = FindRoot(parent, b);
        if (ra != rb)
        {
            parent[ra] = rb;
        }
    }

    private static Dictionary<string, List<int>> BuildMethodNameIndex(List<(string Name, HashSet<string> Uses)> methods)
    {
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
        return nameToIdx;
    }

    private static void ConnectMethodsByName(
        List<(string Name, HashSet<string> Uses)> methods,
        Dictionary<string, List<int>> nameToIdx,
        int[] parent)
    {
        for (var i = 0; i < methods.Count; i++)
        {
            foreach (var u in methods[i].Uses)
            {
                if (nameToIdx.TryGetValue(u, out var targets))
                {
                    foreach (var t in targets) UnionRoots(parent, i, t);
                }
            }
        }
    }

    private static void ConnectMethodsBySharedField(
        List<(string Name, HashSet<string> Uses)> methods,
        HashSet<string> fieldsAndProps,
        int[] parent)
    {
        for (var i = 0; i < methods.Count; i++)
        {
            for (var j = i + 1; j < methods.Count; j++)
            {
                if (methods[i].Uses.Any(u => fieldsAndProps.Contains(u) && methods[j].Uses.Contains(u)))
                {
                    UnionRoots(parent, i, j);
                }
            }
        }
    }

    private static void CollectAstTypeReferences(
        ClassDeclarationSyntax classDecl,
        int blockStartLine,
        List<(string TypeName, int Line)> output)
    {
        foreach (var node in classDecl.DescendantNodes())
        {
            if (TryCollectDeclarationAstType(node, blockStartLine, output))
            {
                continue;
            }
            TryCollectPatternAstType(node, blockStartLine, output);
        }
    }

    private static bool TryCollectDeclarationAstType(
        SyntaxNode node,
        int blockStartLine,
        List<(string TypeName, int Line)> output)
    {
        switch (node)
        {
            case VariableDeclarationSyntax vd when !vd.Type.IsVar:
                AddAstTypeSyntax(vd.Type, blockStartLine, output);
                return true;
            case ParameterSyntax p:
                AddAstTypeSyntax(p.Type, blockStartLine, output);
                return true;
            case PropertyDeclarationSyntax prop:
                AddAstTypeSyntax(prop.Type, blockStartLine, output);
                return true;
            case MethodDeclarationSyntax m:
                AddAstTypeSyntax(m.ReturnType, blockStartLine, output);
                return true;
            case ObjectCreationExpressionSyntax oc:
                AddAstTypeSyntax(oc.Type, blockStartLine, output);
                return true;
            case TypeOfExpressionSyntax tof:
                AddAstTypeSyntax(tof.Type, blockStartLine, output);
                return true;
            case CastExpressionSyntax cast:
                AddAstTypeSyntax(cast.Type, blockStartLine, output);
                return true;
            default:
                return false;
        }
    }

    private static bool TryCollectPatternAstType(
        SyntaxNode node,
        int blockStartLine,
        List<(string TypeName, int Line)> output)
    {
        switch (node)
        {
            case BinaryExpressionSyntax bin when bin.IsKind(SyntaxKind.AsExpression) || bin.IsKind(SyntaxKind.IsExpression):
                if (bin.Right is TypeSyntax rts)
                {
                    AddAstTypeSyntax(rts, blockStartLine, output);
                }
                return true;
            case DeclarationPatternSyntax dp:
                AddAstTypeSyntax(dp.Type, blockStartLine, output);
                return true;
            case TypePatternSyntax tp:
                AddAstTypeSyntax(tp.Type, blockStartLine, output);
                return true;
            case GenericNameSyntax gn:
                AddAstTypeSyntax(gn, blockStartLine, output);
                return true;
            case MemberAccessExpressionSyntax ma when ma.Expression is IdentifierNameSyntax leftId &&
                leftId.Identifier.ValueText.Length >= 2 && char.IsUpper(leftId.Identifier.ValueText[0]):
            {
                var line = blockStartLine + Math.Max(0, leftId.GetLocation().GetLineSpan().StartLinePosition.Line - 1);
                output.Add((leftId.Identifier.ValueText, line));
                return true;
            }
            default:
                return false;
        }
    }

    private static void AddAstTypeSyntax(
        TypeSyntax? ts,
        int blockStartLine,
        List<(string TypeName, int Line)> output)
    {
        if (ts is null) return;
        var line = blockStartLine + Math.Max(0, ts.GetLocation().GetLineSpan().StartLinePosition.Line - 1);
        switch (ts)
        {
            case GenericNameSyntax gn:
                AddGenericAstType(gn, line, blockStartLine, output);
                break;
            case QualifiedNameSyntax qn:
                AddQualifiedAstType(qn, line, blockStartLine, output);
                break;
            case IdentifierNameSyntax id when id.Identifier.ValueText.Length >= 2 && char.IsUpper(id.Identifier.ValueText[0]):
                output.Add((id.Identifier.ValueText, line));
                break;
            case NullableTypeSyntax nt:
                AddAstTypeSyntax(nt.ElementType, blockStartLine, output);
                break;
            case ArrayTypeSyntax at:
                AddAstTypeSyntax(at.ElementType, blockStartLine, output);
                break;
            case TupleTypeSyntax tt:
                foreach (var e in tt.Elements) AddAstTypeSyntax(e.Type, blockStartLine, output);
                break;
        }
    }

    private static void AddGenericAstType(
        GenericNameSyntax gn,
        int line,
        int blockStartLine,
        List<(string TypeName, int Line)> output)
    {
        output.Add((gn.Identifier.ValueText, line));
        foreach (var arg in gn.TypeArgumentList.Arguments)
        {
            AddAstTypeSyntax(arg, blockStartLine, output);
        }
    }

    private static void AddQualifiedAstType(
        QualifiedNameSyntax qn,
        int line,
        int blockStartLine,
        List<(string TypeName, int Line)> output)
    {
        output.Add((qn.ToString().Trim(), line));
        if (qn.Right is GenericNameSyntax rgn)
        {
            foreach (var arg in rgn.TypeArgumentList.Arguments)
            {
                AddAstTypeSyntax(arg, blockStartLine, output);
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
        var typesBySimpleName = BuildRazorSimpleTypeNameIndex(knownTypeIds);

        foreach (var comp in components)
        {
            if (!knownTypeIds.Contains(comp.TypeId))
            {
                continue;
            }

            ProcessRazorReferenceComponent(
                comp,
                knownTypeIds,
                typesBySimpleName,
                edgeAggregator,
                projectByTypeId,
                allowedProjectsByProject);
        }
    }

    private static Dictionary<string, List<string>> BuildRazorSimpleTypeNameIndex(HashSet<string> knownTypeIds)
    {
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
        return typesBySimpleName;
    }

    private static void ProcessRazorReferenceComponent(
        RazorComponentInfo comp,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typesBySimpleName,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectByTypeId,
        Dictionary<string, HashSet<string>>? allowedProjectsByProject)
    {
        HashSet<string>? allowedProjects = null;
        if (allowedProjectsByProject is not null && allowedProjectsByProject.TryGetValue(comp.ProjectName, out var ap))
        {
            allowedProjects = ap;
        }

        var stripped = RazorTextParser.StripComments(comp.Content);
        var markupOnly = RazorTextParser.BlankCodeBlocksPreservingLines(stripped);
        // Preserve quoted HTML attribute values containing `@` (e.g. title="@L10n[GameVisuals.FigureLabelKey(x)]")
        // while still stripping plain non-Razor string literals like href="https://...".
        var markupNoStrings = RazorTextParser.StripNonRazorStringLiteralsPreservingLines(markupOnly);
        var seenTargets = new HashSet<(string Target, DependencyKind Kind)>();

        RecordRazorDirectiveReferences(
            stripped,
            comp,
            knownTypeIds,
            typesBySimpleName,
            edgeAggregator,
            projectByTypeId,
            allowedProjects,
            seenTargets);
        RecordRazorMarkupReferences(
            markupNoStrings,
            comp,
            knownTypeIds,
            typesBySimpleName,
            edgeAggregator,
            projectByTypeId,
            allowedProjects,
            seenTargets);
        RecordRazorCodeBlockReferences(
            comp,
            knownTypeIds,
            typesBySimpleName,
            edgeAggregator,
            projectByTypeId,
            allowedProjects,
            seenTargets);
    }

    private static void RecordRazorDirectiveReferences(
        string stripped,
        RazorComponentInfo comp,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typesBySimpleName,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectByTypeId,
        HashSet<string>? allowedProjects,
        HashSet<(string Target, DependencyKind Kind)> seenTargets)
    {
        // 1. @inherits
        RecordRazorTokenizedDirective(
            InheritsDirectiveRegex().Matches(stripped),
            stripped,
            DependencyKind.Inherits,
            comp,
            knownTypeIds,
            typesBySimpleName,
            edgeAggregator,
            projectByTypeId,
            allowedProjects,
            seenTargets);

        // 2. @implements
        RecordRazorTokenizedDirective(
            ImplementsDirectiveRegex().Matches(stripped),
            stripped,
            DependencyKind.Implements,
            comp,
            knownTypeIds,
            typesBySimpleName,
            edgeAggregator,
            projectByTypeId,
            allowedProjects,
            seenTargets);

        // 3. @inject
        RecordRazorTokenizedDirective(
            RazorRegexes.InjectDirectiveRegex().Matches(stripped),
            stripped,
            DependencyKind.FieldOrProperty,
            comp,
            knownTypeIds,
            typesBySimpleName,
            edgeAggregator,
            projectByTypeId,
            allowedProjects,
            seenTargets);

        // 4. @layout
        foreach (Match m in LayoutDirectiveRegex().Matches(stripped))
        {
            var line = RazorTextParser.ComputeLineNumber(stripped, m.Index);
            TryRecordRazorCandidate(
                comp,
                knownTypeIds,
                typesBySimpleName,
                edgeAggregator,
                projectByTypeId,
                allowedProjects,
                seenTargets,
                m.Groups[1].Value,
                DependencyKind.TypeReference,
                line,
                allowUniqueFallback: true);
        }
    }

    private static void RecordRazorTokenizedDirective(
        MatchCollection matches,
        string stripped,
        DependencyKind kind,
        RazorComponentInfo comp,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typesBySimpleName,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectByTypeId,
        HashSet<string>? allowedProjects,
        HashSet<(string Target, DependencyKind Kind)> seenTargets)
    {
        foreach (Match m in matches)
        {
            var line = RazorTextParser.ComputeLineNumber(stripped, m.Index);
            foreach (var typeTok in RazorTextParser.SplitTypeTokens(m.Groups[1].Value))
            {
                TryRecordRazorCandidate(
                    comp,
                    knownTypeIds,
                    typesBySimpleName,
                    edgeAggregator,
                    projectByTypeId,
                    allowedProjects,
                    seenTargets,
                    typeTok,
                    kind,
                    line,
                    allowUniqueFallback: true);
            }
        }
    }

    private static void RecordRazorMarkupReferences(
        string markupNoStrings,
        RazorComponentInfo comp,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typesBySimpleName,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectByTypeId,
        HashSet<string>? allowedProjects,
        HashSet<(string Target, DependencyKind Kind)> seenTargets)
    {
        RecordRazorComponentTagReferences(
            markupNoStrings, comp, knownTypeIds, typesBySimpleName, edgeAggregator, projectByTypeId, allowedProjects, seenTargets);
        RecordRazorTypeofNameofReferences(
            markupNoStrings, comp, knownTypeIds, typesBySimpleName, edgeAggregator, projectByTypeId, allowedProjects, seenTargets);
        RecordRazorMarkupObjectCreationReferences(
            markupNoStrings, comp, knownTypeIds, typesBySimpleName, edgeAggregator, projectByTypeId, allowedProjects, seenTargets);
        RecordRazorStaticReceiverReferences(
            markupNoStrings, comp, knownTypeIds, typesBySimpleName, edgeAggregator, projectByTypeId, allowedProjects, seenTargets);
        RecordRazorStaticMemberReferences(
            markupNoStrings, comp, knownTypeIds, typesBySimpleName, edgeAggregator, projectByTypeId, allowedProjects, seenTargets);
    }

    private static void RecordRazorComponentTagReferences(
        string markupNoStrings,
        RazorComponentInfo comp,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typesBySimpleName,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectByTypeId,
        HashSet<string>? allowedProjects,
        HashSet<(string Target, DependencyKind Kind)> seenTargets)
    {
        // 5. Child Razor component tags <MyComponent ...> (markup only, outside @code and string literals)
        foreach (Match m in ComponentTagRegex().Matches(markupNoStrings))
        {
            var tagName = m.Groups[1].Value;
            if (CommonSystemOrHtmlIdentifiers.Contains(tagName)) continue;
            var line = RazorTextParser.ComputeLineNumber(markupNoStrings, m.Index);
            TryRecordRazorCandidate(
                comp,
                knownTypeIds,
                typesBySimpleName,
                edgeAggregator,
                projectByTypeId,
                allowedProjects,
                seenTargets,
                tagName,
                DependencyKind.TypeReference,
                line,
                allowUniqueFallback: true);
        }
    }

    private static void RecordRazorTypeofNameofReferences(
        string markupNoStrings,
        RazorComponentInfo comp,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typesBySimpleName,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectByTypeId,
        HashSet<string>? allowedProjects,
        HashSet<(string Target, DependencyKind Kind)> seenTargets)
    {
        // 6. typeof(...) / nameof(...) in markup (outside string literals)
        foreach (Match m in TypeofNameofRegex().Matches(markupNoStrings))
        {
            var line = RazorTextParser.ComputeLineNumber(markupNoStrings, m.Index);
            TryRecordRazorCandidate(
                comp,
                knownTypeIds,
                typesBySimpleName,
                edgeAggregator,
                projectByTypeId,
                allowedProjects,
                seenTargets,
                m.Groups[1].Value,
                DependencyKind.TypeReference,
                line,
                allowUniqueFallback: true);
        }
    }

    private static void RecordRazorMarkupObjectCreationReferences(
        string markupNoStrings,
        RazorComponentInfo comp,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typesBySimpleName,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectByTypeId,
        HashSet<string>? allowedProjects,
        HashSet<(string Target, DependencyKind Kind)> seenTargets)
    {
        // 7. new TypeName(...) in markup (outside string literals)
        foreach (Match m in RazorRegexes.ObjectCreationRegex().Matches(markupNoStrings))
        {
            var line = RazorTextParser.ComputeLineNumber(markupNoStrings, m.Index);
            TryRecordRazorCandidate(
                comp,
                knownTypeIds,
                typesBySimpleName,
                edgeAggregator,
                projectByTypeId,
                allowedProjects,
                seenTargets,
                m.Groups[1].Value,
                DependencyKind.ObjectCreation,
                line,
                allowUniqueFallback: true);
        }
    }

    private static void RecordRazorStaticReceiverReferences(
        string markupNoStrings,
        RazorComponentInfo comp,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typesBySimpleName,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectByTypeId,
        HashSet<string>? allowedProjects,
        HashSet<(string Target, DependencyKind Kind)> seenTargets)
    {
        // 8. Static-type receivers in Razor markup expressions, including nested inside attribute expressions.
        foreach (Match m in RazorStaticReceiverRegex().Matches(markupNoStrings))
        {
            var ident = m.Groups[1].Value;
            if (ident.Length < 2 || CommonSystemOrHtmlIdentifiers.Contains(ident)) continue;
            var line = RazorTextParser.ComputeLineNumber(markupNoStrings, m.Index);
            TryRecordRazorCandidate(
                comp,
                knownTypeIds,
                typesBySimpleName,
                edgeAggregator,
                projectByTypeId,
                allowedProjects,
                seenTargets,
                ident,
                DependencyKind.TypeReference,
                line,
                allowUniqueFallback: false);
        }
    }

    private static void RecordRazorStaticMemberReferences(
        string markupNoStrings,
        RazorComponentInfo comp,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typesBySimpleName,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectByTypeId,
        HashSet<string>? allowedProjects,
        HashSet<(string Target, DependencyKind Kind)> seenTargets)
    {
        // 8. Static calls in Razor markup expressions, including nested inside attribute expressions.
        foreach (Match m in MarkupStaticMemberRegex().Matches(markupNoStrings))
        {
            var ident = m.Groups[1].Value;
            if (ident.Length < 2 || CommonSystemOrHtmlIdentifiers.Contains(ident)) continue;
            var isCall = m.Groups[3].Success;
            var line = RazorTextParser.ComputeLineNumber(markupNoStrings, m.Index);
            TryRecordRazorCandidate(
                comp,
                knownTypeIds,
                typesBySimpleName,
                edgeAggregator,
                projectByTypeId,
                allowedProjects,
                seenTargets,
                ident,
                isCall ? DependencyKind.MethodCall : DependencyKind.TypeReference,
                line,
                allowUniqueFallback: isCall);
        }
    }

    private static void RecordRazorCodeBlockReferences(
        RazorComponentInfo comp,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typesBySimpleName,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectByTypeId,
        HashSet<string>? allowedProjects,
        HashSet<(string Target, DependencyKind Kind)> seenTargets)
    {
        // 9. Exact C# AST type references inside @code / @functions blocks (never HTML text, strings, or attribute/member names)
        var codeAnalysis = AnalyzeCodeBlocks(comp);
        foreach (var (typeName, line) in codeAnalysis.ReferencedTypes)
        {
            if (CommonSystemOrHtmlIdentifiers.Contains(typeName)) continue;
            TryRecordRazorCandidate(
                comp,
                knownTypeIds,
                typesBySimpleName,
                edgeAggregator,
                projectByTypeId,
                allowedProjects,
                seenTargets,
                typeName,
                DependencyKind.TypeReference,
                line,
                allowUniqueFallback: false);
        }
    }

    private static void TryRecordRazorCandidate(
        RazorComponentInfo comp,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typesBySimpleName,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectByTypeId,
        HashSet<string>? allowedProjects,
        HashSet<(string Target, DependencyKind Kind)> seenTargets,
        string rawName,
        DependencyKind kind,
        int line,
        bool allowUniqueFallback = false)
    {
        var resolved = ResolveTypeName(
            rawName,
            comp.Namespace,
            comp.UsingNamespaces,
            knownTypeIds,
            typesBySimpleName,
            x => IsRazorTargetAccessible(x, allowedProjects, projectByTypeId),
            allowUniqueFallback);
        if (resolved is null || string.Equals(resolved, comp.TypeId, StringComparison.Ordinal))
        {
            return;
        }

        if (seenTargets.Add((resolved, kind)))
        {
            SymbolDependencyExtractor.AddEdge(
                edgeAggregator,
                comp.TypeId,
                resolved,
                kind,
                new SourceLocation(comp.RelativePath, line, 1));
        }
    }

    private static bool IsRazorTargetAccessible(
        string targetTypeId,
        HashSet<string>? allowedProjects,
        Dictionary<string, string>? projectByTypeId)
    {
        if (allowedProjects is null || projectByTypeId is null) return true;
        return !projectByTypeId.TryGetValue(targetTypeId, out var targetProj) || allowedProjects.Contains(targetProj);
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

        var typeAdj = BuildMethodTypeAdjacency(edgeAggregator);
        var methodsByOwnerAndName = new Dictionary<(string OwnerTypeId, string MethodName), List<int>>();
        var emittedMethodIds = new HashSet<string>(StringComparer.Ordinal);
        BuildEmittedMethodIndex(nodes, methodsByOwnerAndName, emittedMethodIds);
        if (methodsByOwnerAndName.Count == 0)
        {
            return;
        }

        var knownTypes = knownTypeIds ?? nodes.Where(n => n.Kind == NodeKind.Type).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var bySimpleTypeName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        BuildMethodSimpleTypeNameIndex(knownTypes, bySimpleTypeName);
        var callersByMethodIndex = new Dictionary<int, HashSet<string>>();

        foreach (var comp in components)
        {
            ProcessMethodReferenceComponent(
                comp,
                nodes,
                edgeAggregator,
                typeAdj,
                methodsByOwnerAndName,
                emittedMethodIds,
                knownTypes,
                bySimpleTypeName,
                callersByMethodIndex);
        }

        ApplyMethodCallerMetadata(nodes, callersByMethodIndex);
    }

    private static Dictionary<string, HashSet<string>> BuildMethodTypeAdjacency(
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator)
    {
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
        return typeAdj;
    }

    private static void BuildEmittedMethodIndex(
        List<CodeNode> nodes,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        HashSet<string> emittedMethodIds)
    {
        // Index emitted Method nodes by (ContainingTypeId, MethodName) -> list of indices in `nodes`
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
    }

    private static void BuildMethodSimpleTypeNameIndex(
        HashSet<string> knownTypes,
        Dictionary<string, List<string>> bySimpleTypeName)
    {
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
    }

    private static string? ResolveMethodReceiverType(
        RazorComponentInfo comp,
        string rawType,
        HashSet<string> knownTypes,
        Dictionary<string, List<string>> bySimpleTypeName)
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

    private static void ProcessMethodReferenceComponent(
        RazorComponentInfo comp,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, HashSet<string>> typeAdj,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        HashSet<string> emittedMethodIds,
        HashSet<string> knownTypes,
        Dictionary<string, List<string>> bySimpleTypeName,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
    {
        var stripped = RazorTextParser.RemoveHeaderDirectives(RazorTextParser.StripComments(comp.Content));
        var markupOnly = RazorTextParser.BlankCodeBlocksPreservingLines(stripped);
        var codeStats = AnalyzeCodeBlocks(comp);

        ProcessMethodQualifiedCalls(
            comp,
            codeStats.Methods,
            nodes,
            edgeAggregator,
            typeAdj,
            methodsByOwnerAndName,
            emittedMethodIds,
            knownTypes,
            bySimpleTypeName,
            callersByMethodIndex);

        ProcessMethodMemberBodyCalls(
            comp,
            codeStats.MemberBodyCalls,
            nodes,
            edgeAggregator,
            typeAdj,
            methodsByOwnerAndName,
            knownTypes,
            bySimpleTypeName,
            callersByMethodIndex);

        ProcessMarkupMethodReferences(
            comp,
            markupOnly,
            typeAdj,
            methodsByOwnerAndName,
            knownTypes,
            bySimpleTypeName,
            callersByMethodIndex);
    }

    private static void ProcessMethodQualifiedCalls(
        RazorComponentInfo comp,
        IReadOnlyList<RazorCodeMethodInfo> methods,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, HashSet<string>> typeAdj,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        HashSet<string> emittedMethodIds,
        HashSet<string> knownTypes,
        Dictionary<string, List<string>> bySimpleTypeName,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
    {
        // Emit exact MethodCall edges for @code qualified invocations (`Svc.Do()`, `RazorOnlyHelper.Hit()`,
        // `Session.Lobby.CreateRoom()`, `var svc = Session?.Services.GetService<ISvc>(); Task.Run(() => svc.LoadAsync(id))`)
        foreach (var rm in methods)
        {
            var sourceMethodIds = ResolveMethodSourceIds(comp, rm, nodes, emittedMethodIds, methodsByOwnerAndName);
            foreach (var qc in rm.QualifiedCalls)
            {
                ProcessMethodQualifiedCall(
                    comp,
                    qc,
                    sourceMethodIds,
                    nodes,
                    edgeAggregator,
                    typeAdj,
                    methodsByOwnerAndName,
                    knownTypes,
                    bySimpleTypeName,
                    callersByMethodIndex);
            }
        }
    }

    private static List<string> ResolveMethodSourceIds(
        RazorComponentInfo comp,
        RazorCodeMethodInfo method,
        List<CodeNode> nodes,
        HashSet<string> emittedMethodIds,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName)
    {
        if (emittedMethodIds.Contains(method.MethodId))
        {
            return [method.MethodId];
        }
        if (methodsByOwnerAndName.TryGetValue((comp.TypeId, method.Name), out var ownerIndices) && ownerIndices.Count > 0)
        {
            return ownerIndices.Select(i => nodes[i].Id).ToList();
        }
        return [];
    }

    private static void ProcessMethodQualifiedCall(
        RazorComponentInfo comp,
        RazorQualifiedCall qc,
        List<string> sourceMethodIds,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, HashSet<string>> typeAdj,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        HashSet<string> knownTypes,
        Dictionary<string, List<string>> bySimpleTypeName,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
    {
        var resolvedReceiver = ResolveMethodReceiverType(comp, qc.ReceiverTypeOrName, knownTypes, bySimpleTypeName);
        if (resolvedReceiver is null) return;

        var targetTypes = BuildMethodTargetTypes(resolvedReceiver, qc.IsChained, typeAdj);
        var callLoc = new SourceLocation(comp.RelativePath, qc.Line, 1);
        if (qc.IsObjectCreation)
        {
            RecordMethodObjectCreationCall(
                comp,
                qc,
                resolvedReceiver,
                sourceMethodIds,
                callLoc,
                nodes,
                edgeAggregator,
                methodsByOwnerAndName,
                callersByMethodIndex);
        }

        foreach (var targetTypeId in targetTypes)
        {
            RecordMethodCallTarget(
                comp,
                qc,
                targetTypeId,
                sourceMethodIds,
                callLoc,
                nodes,
                edgeAggregator,
                methodsByOwnerAndName,
                callersByMethodIndex);
        }
    }

    private static HashSet<string> BuildMethodTargetTypes(
        string resolvedReceiver,
        bool isChained,
        Dictionary<string, HashSet<string>> typeAdj)
    {
        var targetTypes = new HashSet<string>(StringComparer.Ordinal);
        if (!isChained)
        {
            targetTypes.Add(resolvedReceiver);
        }
        else if (typeAdj.TryGetValue(resolvedReceiver, out var chainedTargets))
        {
            foreach (var ct in chainedTargets) targetTypes.Add(ct);
        }
        return targetTypes;
    }

    private static void RecordMethodObjectCreationCall(
        RazorComponentInfo comp,
        RazorQualifiedCall qc,
        string resolvedReceiver,
        List<string> sourceMethodIds,
        SourceLocation callLoc,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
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
                RecordMethodTargetCall(
                    comp,
                    idx,
                    sourceMethodIds,
                    DependencyKind.ObjectCreation,
                    callLoc,
                    nodes,
                    edgeAggregator,
                    callersByMethodIndex);
            }
        }
    }

    private static void RecordMethodTargetCall(
        RazorComponentInfo comp,
        int nodeIndex,
        List<string> sourceMethodIds,
        DependencyKind kind,
        SourceLocation callLoc,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
    {
        var targetNode = nodes[nodeIndex];
        if (sourceMethodIds.Count > 0)
        {
            foreach (var srcMethodId in sourceMethodIds)
            {
                if (!string.Equals(srcMethodId, targetNode.Id, StringComparison.Ordinal))
                {
                    SymbolDependencyExtractor.AddEdge(edgeAggregator, srcMethodId, targetNode.Id, kind, callLoc);
                }
            }
        }
        else
        {
            AddCaller(callersByMethodIndex, nodeIndex, comp.TypeId);
        }
    }

    private static void RecordMethodCallTarget(
        RazorComponentInfo comp,
        RazorQualifiedCall qc,
        string targetTypeId,
        List<string> sourceMethodIds,
        SourceLocation callLoc,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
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
                RecordMethodTargetCall(
                    comp,
                    idx,
                    sourceMethodIds,
                    DependencyKind.MethodCall,
                    callLoc,
                    nodes,
                    edgeAggregator,
                    callersByMethodIndex);
            }
        }
    }

    private static void ProcessMethodMemberBodyCalls(
        RazorComponentInfo comp,
        IReadOnlyList<RazorQualifiedCall>? memberBodyCalls,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, HashSet<string>> typeAdj,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        HashSet<string> knownTypes,
        Dictionary<string, List<string>> bySimpleTypeName,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
    {
        // Emit edges & member-body caller markers for qualified calls inside @code properties, field initializers,
        // and nested helper types (e.g. `public string Message => new FirstService().Do();`).
        if (memberBodyCalls is not { Count: > 0 }) return;
        foreach (var qc in memberBodyCalls)
        {
            ProcessMethodMemberBodyCall(
                comp,
                qc,
                nodes,
                edgeAggregator,
                typeAdj,
                methodsByOwnerAndName,
                knownTypes,
                bySimpleTypeName,
                callersByMethodIndex);
        }
    }

    private static void ProcessMethodMemberBodyCall(
        RazorComponentInfo comp,
        RazorQualifiedCall qc,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, HashSet<string>> typeAdj,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        HashSet<string> knownTypes,
        Dictionary<string, List<string>> bySimpleTypeName,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
    {
        var resolvedReceiver = ResolveMethodReceiverType(comp, qc.ReceiverTypeOrName, knownTypes, bySimpleTypeName);
        if (resolvedReceiver is null) return;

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

        var targetTypes = BuildMethodTargetTypes(resolvedReceiver, qc.IsChained, typeAdj);
        foreach (var targetTypeId in targetTypes)
        {
            RecordMemberBodyTargetCall(
                comp,
                qc,
                targetTypeId,
                callLoc,
                edgeAggregator,
                methodsByOwnerAndName,
                callersByMethodIndex);
        }
    }

    private static void RecordMemberBodyTargetCall(
        RazorComponentInfo comp,
        RazorQualifiedCall qc,
        string targetTypeId,
        SourceLocation callLoc,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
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

    private static void ProcessMarkupMethodReferences(
        RazorComponentInfo comp,
        string markupOnly,
        Dictionary<string, HashSet<string>> typeAdj,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        HashSet<string> knownTypes,
        Dictionary<string, List<string>> bySimpleTypeName,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
    {
        // Scan markup-only (outside @code blocks) for event handlers, direct static calls, & inline markup calls
        var memberCalls = new HashSet<string>(StringComparer.Ordinal);
        var selfCalls = new HashSet<string>(StringComparer.Ordinal);

        RecordMarkupStaticMethodCalls(
            comp,
            markupOnly,
            methodsByOwnerAndName,
            knownTypes,
            bySimpleTypeName,
            callersByMethodIndex);
        CollectMarkupCallNames(markupOnly, memberCalls, selfCalls);

        if (memberCalls.Count == 0 && selfCalls.Count == 0)
        {
            return;
        }

        // 1. Methods declared directly on this Razor component's code-behind class
        RecordSelfMethodCalls(comp, selfCalls, methodsByOwnerAndName, callersByMethodIndex);

        // 2. Methods on types within 2 hops of this Razor component (markup expressions like `@Session.Lobby.CreateRoom()`)
        RecordNeighborhoodMethodCalls(comp, memberCalls, typeAdj, methodsByOwnerAndName, callersByMethodIndex);
    }

    private static void RecordMarkupStaticMethodCalls(
        RazorComponentInfo comp,
        string markupOnly,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        HashSet<string> knownTypes,
        Dictionary<string, List<string>> bySimpleTypeName,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
    {
        foreach (Match m in MarkupStaticMemberRegex().Matches(markupOnly))
        {
            if (!m.Groups[3].Success) continue;
            var receiverName = m.Groups[1].Value;
            var methodName = m.Groups[2].Value;
            if (receiverName.Length < 2 || CommonSystemOrHtmlIdentifiers.Contains(receiverName)) continue;
            var resolvedStaticType = ResolveMethodReceiverType(comp, receiverName, knownTypes, bySimpleTypeName);
            if (resolvedStaticType is not null &&
                methodsByOwnerAndName.TryGetValue((resolvedStaticType, methodName), out var staticIndices))
            {
                foreach (var idx in staticIndices)
                {
                    AddCaller(callersByMethodIndex, idx, comp.TypeId);
                }
            }
        }
    }

    private static void CollectMarkupCallNames(
        string markupOnly,
        HashSet<string> memberCalls,
        HashSet<string> selfCalls)
    {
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
    }

    private static void RecordSelfMethodCalls(
        RazorComponentInfo comp,
        HashSet<string> selfCalls,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
    {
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
    }

    private static HashSet<string> CollectTypeNeighborhood(string typeId, Dictionary<string, HashSet<string>> typeAdj)
    {
        var neighborhood = new HashSet<string>(StringComparer.Ordinal);
        if (!typeAdj.TryGetValue(typeId, out var hop1))
        {
            return neighborhood;
        }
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
        return neighborhood;
    }

    private static void RecordNeighborhoodMethodCalls(
        RazorComponentInfo comp,
        HashSet<string> memberCalls,
        Dictionary<string, HashSet<string>> typeAdj,
        Dictionary<(string OwnerTypeId, string MethodName), List<int>> methodsByOwnerAndName,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
    {
        var neighborhood = CollectTypeNeighborhood(comp.TypeId, typeAdj);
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

    private static void ApplyMethodCallerMetadata(
        List<CodeNode> nodes,
        Dictionary<int, HashSet<string>> callersByMethodIndex)
    {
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
