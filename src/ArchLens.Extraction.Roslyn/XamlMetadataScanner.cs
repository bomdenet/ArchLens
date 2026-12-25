using System.Text.RegularExpressions;
using System.Xml.Linq;
using ArchLens.Model;

namespace ArchLens.Extraction.Roslyn;

internal sealed record XamlProjectScanResult(
    HashSet<string> UiEntryPointTypeIds,
    HashSet<string> XamlClassTypeIds,
    List<(string FromTypeId, string ToTypeId, SourceLocation Location)> TypeReferences,
    Dictionary<string, HashSet<string>> EventHandlerNamesByTypeId);

/// <summary>
/// Scans WPF / Avalonia / WinUI / MAUI XAML files (*.xaml, *.axaml) in a project directory to discover:
/// - Application x:Class and StartupUri targets (entry points for dead-code reachability)
/// - Cross-type references declared in XAML via clr-namespace prefixes and {x:Type ...} markup extensions.
/// </summary>
internal static partial class XamlMetadataScanner
{
    private static readonly XNamespace Xaml2006Ns = "http://schemas.microsoft.com/winfx/2006/xaml";

    [GeneratedRegex(@"\{x:Type\s+(?:TypeName\s*=\s*)?([A-Za-z_][A-Za-z0-9_]*):([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex XTypeMarkupRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_:])([A-Za-z_][A-Za-z0-9_]*):([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant)]
    private static partial Regex AttachedPropertyRefRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SimpleIdentifierRegex();

    [GeneratedRegex(@"^([A-Za-z_][A-Za-z0-9_]*):([A-Za-z_][A-Za-z0-9_]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex BarePrefixedTypeRegex();

    private static readonly HashSet<string> NonEventAttributeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Class", "Name", "Key", "Uid", "FieldModifier", "Subclass", "TypeArguments",
        "Title", "Content", "Text", "Header", "ToolTip", "Tag", "Style", "Template",
        "Background", "Foreground", "BorderBrush", "Fill", "Stroke", "Cursor", "Visibility",
        "Orientation", "HorizontalAlignment", "VerticalAlignment", "HorizontalContentAlignment",
        "VerticalContentAlignment", "WindowStartupLocation", "ResizeMode", "WindowStyle",
        "Stretch", "FontFamily", "FontWeight", "FontStyle", "TextWrapping", "TextAlignment",
        "Dock", "StartupUri", "Source", "UriSource", "DataType", "TargetType", "Property",
        "Value", "Mode", "UpdateSourceTrigger", "SelectionMode", "ScrollBarVisibility",
        "AutomationId", "HelpText", "ItemStatus", "ItemType", "AcceleratorKey", "AccessKey",
        "LabeledBy", "PlaceholderText", "Description", "Label", "GroupName", "Category",
        "Format", "StringFormat", "DisplayMemberPath", "SelectedValuePath", "ValueMemberPath",
        "Path", "ElementName", "CommandParameter", "Icon", "Glyph", "ResourceKey", "TargetName",
        "StateName", "ItemTemplate", "HeaderTemplate", "ContentTemplate", "DataContext"
    };

    private static readonly HashSet<string> KnownRoutedEventOwners = new(StringComparer.OrdinalIgnoreCase)
    {
        "ButtonBase", "UIElement", "FrameworkElement", "Keyboard", "Mouse", "Stylus", "Touch",
        "DragDrop", "FocusManager", "TextBoxBase", "Selector", "MenuItem", "TreeViewItem",
        "Hyperlink", "NavigationService", "CommandManager", "Validation", "ScrollViewer", "GridViewColumnHeader"
    };

    public static XamlProjectScanResult ScanProjectDirectory(string? projectFilePath, string rootDir, string? projectName = null)
    {
        var entryPoints = new HashSet<string>(StringComparer.Ordinal);
        var xamlClasses = new HashSet<string>(StringComparer.Ordinal);
        var typeRefs = new List<(string FromTypeId, string ToTypeId, SourceLocation Location)>();
        var eventHandlersByType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        var projectDir = ResolveProjectDirectory(projectFilePath);
        if (projectDir is null)
        {
            return new XamlProjectScanResult(entryPoints, xamlClasses, typeRefs, eventHandlersByType);
        }

        var xamlFiles = EnumerateXamlFiles(projectDir);
        if (xamlFiles.Count == 0)
        {
            return new XamlProjectScanResult(entryPoints, xamlClasses, typeRefs, eventHandlersByType);
        }

        var classByRelPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var relPathsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parsedDocs = LoadXamlDocuments(xamlFiles, projectDir, xamlClasses, classByRelPath, relPathsSet);

        // Build transitive merged-dictionary ownership map so code-behindless ResourceDictionaries
        // (e.g. Resources/Templates.xaml merged from App.xaml) link back to their merging x:Class owner(s).
        var directMergedParents = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, relToProj, doc, _) in parsedDocs)
        {
            CollectMergedParentsForDocument(relToProj, doc, relPathsSet, directMergedParents);
        }

        var fallbackProjectNodeId = !string.IsNullOrWhiteSpace(projectName) ? $"project:{projectName}" : null;

        foreach (var (fullPath, relToProj, doc, xClass) in parsedDocs)
        {
            var relFromRoot = SymbolDependencyExtractor.MakeRelativePath(rootDir, fullPath);
            ProcessApplicationRoot(doc, xClass, relToProj, relFromRoot, classByRelPath, entryPoints, typeRefs);
            ProcessResourceDictionaryReferences(doc, xClass, relToProj, relFromRoot, classByRelPath, entryPoints, typeRefs);
            CollectEventHandlersForDocument(doc, xClass, eventHandlersByType);

            var (prefixToClrNamespace, xmlNsToClrNs) = CollectNamespaceMappings(doc);
            if (prefixToClrNamespace.Count == 0)
            {
                continue;
            }

            var mergingOwners = string.IsNullOrWhiteSpace(xClass)
                ? ResolveMergingOwners(relToProj, directMergedParents, classByRelPath)
                : null;
            ProcessXamlElements(
                doc, xClass, relFromRoot, prefixToClrNamespace, xmlNsToClrNs, mergingOwners, fallbackProjectNodeId,
                entryPoints, typeRefs, eventHandlersByType);
        }

        return new XamlProjectScanResult(entryPoints, xamlClasses, typeRefs, eventHandlersByType);
    }

    private static string? ResolveProjectDirectory(string? projectFilePath)
    {
        if (string.IsNullOrWhiteSpace(projectFilePath))
        {
            return null;
        }
        var projectDir = Path.GetDirectoryName(Path.GetFullPath(projectFilePath));
        if (string.IsNullOrWhiteSpace(projectDir) || !Directory.Exists(projectDir))
        {
            return null;
        }
        return projectDir;
    }

    private static List<(string FullPath, string RelToProj, XDocument Doc, string? XClass)> LoadXamlDocuments(
        List<string> xamlFiles,
        string projectDir,
        HashSet<string> xamlClasses,
        Dictionary<string, string> classByRelPath,
        HashSet<string> relPathsSet)
    {
        var parsedDocs = new List<(string FullPath, string RelToProj, XDocument Doc, string? XClass)>();
        foreach (var file in xamlFiles)
        {
            try
            {
                var doc = XDocument.Load(file, LoadOptions.SetLineInfo);
                var root = doc.Root;
                if (root is null)
                {
                    continue;
                }

                var xClass = root.Attribute(Xaml2006Ns + "Class")?.Value?.Trim();
                var relToProj = Path.GetRelativePath(projectDir, file).Replace('\\', '/');
                parsedDocs.Add((file, relToProj, doc, xClass));
                relPathsSet.Add(relToProj);

                if (!string.IsNullOrWhiteSpace(xClass))
                {
                    xamlClasses.Add(xClass);
                    classByRelPath[relToProj] = xClass;
                }
            }
            catch (Exception ex)
            {
                // Ignore malformed or non-standard XAML files
                ArchLensDiagnostics.Report("xaml", $"Failed to load XAML file '{file}'.", ex);
            }
        }
        return parsedDocs;
    }

    private static void CollectMergedParentsForDocument(
        string relToProj,
        XDocument doc,
        HashSet<string> relPathsSet,
        Dictionary<string, HashSet<string>> directMergedParents)
    {
        foreach (var el in doc.Descendants())
        {
            if (!IsResourceDictionaryElement(el))
            {
                continue;
            }
            var srcUri = el.Attribute("Source")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(srcUri)) continue;
            var targetRel = ResolveRelativeXamlPath(srcUri, relToProj, relPathsSet);
            if (targetRel is null || string.Equals(targetRel, relToProj, StringComparison.OrdinalIgnoreCase)) continue;
            if (!directMergedParents.TryGetValue(targetRel, out var parents))
            {
                parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                directMergedParents[targetRel] = parents;
            }
            parents.Add(relToProj);
        }
    }

    private static HashSet<string> ResolveMergingOwners(
        string relToProj,
        Dictionary<string, HashSet<string>> directMergedParents,
        Dictionary<string, string> classByRelPath)
    {
        var owners = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { relToProj };
        var queue = new Queue<string>();
        queue.Enqueue(relToProj);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!directMergedParents.TryGetValue(cur, out var parents)) continue;
            foreach (var parentRel in parents)
            {
                if (!visited.Add(parentRel)) continue;
                if (classByRelPath.TryGetValue(parentRel, out var parentClass))
                {
                    owners.Add(parentClass);
                }
                else
                {
                    queue.Enqueue(parentRel);
                }
            }
        }
        return owners;
    }

    private static bool IsResourceDictionaryElement(XElement element) =>
        element.Name.LocalName.Equals("ResourceDictionary", StringComparison.OrdinalIgnoreCase);

    private static int GetXmlLine(XObject node, int fallback = 1) =>
        node is System.Xml.IXmlLineInfo li && li.HasLineInfo() ? li.LineNumber : fallback;

    private static void ProcessApplicationRoot(
        XDocument doc,
        string? xClass,
        string relToProj,
        string relFromRoot,
        Dictionary<string, string> classByRelPath,
        HashSet<string> entryPoints,
        List<(string FromTypeId, string ToTypeId, SourceLocation Location)> typeRefs)
    {
        var root = doc.Root!;
        // <Application x:Class="..." StartupUri="MainWindow.xaml">
        if (!root.Name.LocalName.Equals("Application", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (!string.IsNullOrWhiteSpace(xClass))
        {
            entryPoints.Add(xClass);
        }

        var startupUri = root.Attribute("StartupUri")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(startupUri))
        {
            return;
        }
        var resolvedTarget = ResolveStartupUriClass(startupUri, relToProj, classByRelPath);
        if (string.IsNullOrWhiteSpace(resolvedTarget))
        {
            return;
        }
        entryPoints.Add(resolvedTarget);
        if (!string.IsNullOrWhiteSpace(xClass) && !string.Equals(xClass, resolvedTarget, StringComparison.Ordinal))
        {
            typeRefs.Add((xClass, resolvedTarget, new SourceLocation(relFromRoot, 1, 1)));
        }
    }

    private static void ProcessResourceDictionaryReferences(
        XDocument doc,
        string? xClass,
        string relToProj,
        string relFromRoot,
        Dictionary<string, string> classByRelPath,
        HashSet<string> entryPoints,
        List<(string FromTypeId, string ToTypeId, SourceLocation Location)> typeRefs)
    {
        var rootIsApplication = doc.Root?.Name.LocalName.Equals("Application", StringComparison.OrdinalIgnoreCase) == true;
        // Connect merged <ResourceDictionary Source="..." /> references so referenced dictionaries with x:Class stay reachable
        foreach (var el in doc.Descendants())
        {
            if (!IsResourceDictionaryElement(el))
            {
                continue;
            }

            var srcUri = el.Attribute("Source")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(srcUri))
            {
                continue;
            }

            var targetDictClass = ResolveStartupUriClass(srcUri, relToProj, classByRelPath);
            if (string.IsNullOrWhiteSpace(targetDictClass))
            {
                continue;
            }
            var line = GetXmlLine(el);
            if (rootIsApplication || string.IsNullOrWhiteSpace(xClass))
            {
                entryPoints.Add(targetDictClass);
            }
            if (!string.IsNullOrWhiteSpace(xClass) && !string.Equals(xClass, targetDictClass, StringComparison.Ordinal))
            {
                typeRefs.Add((xClass, targetDictClass, new SourceLocation(relFromRoot, line, 1)));
            }
        }
    }

    private static void CollectEventHandlersForDocument(
        XDocument doc,
        string? xClass,
        Dictionary<string, HashSet<string>> eventHandlersByType)
    {
        if (string.IsNullOrWhiteSpace(xClass))
        {
            return;
        }
        // Collect candidate event-handler method names wired from XAML attributes (e.g. Click="OnSaveClick",
        // MouseLeftButtonDown="OnHeaderMouseDown", EventSetter Handler="OnRowClick").
        if (!eventHandlersByType.TryGetValue(xClass, out var handlerNames))
        {
            handlerNames = new HashSet<string>(StringComparer.Ordinal);
            eventHandlersByType[xClass] = handlerNames;
        }
        foreach (var el in doc.Descendants())
        {
            foreach (var attr in el.Attributes())
            {
                if (attr.IsNamespaceDeclaration)
                {
                    continue;
                }

                var attrLocal = attr.Name.LocalName;
                var dotPos = attrLocal.LastIndexOf('.');
                var leafAttr = dotPos >= 0 ? attrLocal[(dotPos + 1)..] : attrLocal;
                if (NonEventAttributeNames.Contains(leafAttr))
                {
                    continue;
                }
                if (dotPos >= 0)
                {
                    var ownerType = attrLocal[..dotPos];
                    if (!KnownRoutedEventOwners.Contains(ownerType))
                    {
                        continue;
                    }
                }

                var val = attr.Value.Trim();
                if (val.Length >= 2 && SimpleIdentifierRegex().IsMatch(val))
                {
                    handlerNames.Add(val);
                }
            }
        }
    }

    private static (Dictionary<string, string> PrefixToClrNamespace, Dictionary<string, string> XmlNsToClrNs)
        CollectNamespaceMappings(XDocument doc)
    {
        // Map xmlns:prefix="clr-namespace:Foo.Bar..." or "using:Foo.Bar"
        var prefixToClrNamespace = new Dictionary<string, string>(StringComparer.Ordinal);
        var xmlNsToClrNs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var el in doc.Descendants())
        {
            foreach (var attr in el.Attributes())
            {
                if (!attr.IsNamespaceDeclaration)
                {
                    continue;
                }

                var clrNs = TryParseClrNamespace(attr.Value);
                if (!string.IsNullOrWhiteSpace(clrNs))
                {
                    var prefix = attr.Name.NamespaceName.Length > 0 ? attr.Name.LocalName : string.Empty;
                    prefixToClrNamespace[prefix] = clrNs;
                    xmlNsToClrNs[attr.Value] = clrNs;
                }
            }
        }
        return (prefixToClrNamespace, xmlNsToClrNs);
    }

    private static void ProcessXamlElements(
        XDocument doc,
        string? xClass,
        string relFromRoot,
        Dictionary<string, string> prefixToClrNamespace,
        Dictionary<string, string> xmlNsToClrNs,
        HashSet<string>? mergingOwners,
        string? fallbackProjectNodeId,
        HashSet<string> entryPoints,
        List<(string FromTypeId, string ToTypeId, SourceLocation Location)> typeRefs,
        Dictionary<string, HashSet<string>> eventHandlersByType)
    {
        var seenTargets = new HashSet<(string From, string To)>();
        foreach (var el in doc.Descendants())
        {
            var line = GetXmlLine(el);
            ProcessElementTag(
                el, line, xClass, relFromRoot, xmlNsToClrNs, mergingOwners, fallbackProjectNodeId,
                entryPoints, typeRefs, eventHandlersByType, seenTargets);
            ProcessElementAttributes(
                el, line, xClass, relFromRoot, prefixToClrNamespace, xmlNsToClrNs, mergingOwners, fallbackProjectNodeId,
                entryPoints, typeRefs, eventHandlersByType, seenTargets);

            // Inside <DataTemplate DataType="{x:Type vm:FooViewModel}"> ... <views:FooView /> ... </DataTemplate>,
            // link View -> ViewModel (MVVM-safe direction) so template bindings appear in the dependency graph.
            if (el.Name.LocalName is "DataTemplate" or "HierarchicalDataTemplate")
            {
                ProcessDataTemplate(el, line, relFromRoot, prefixToClrNamespace, xmlNsToClrNs, typeRefs, seenTargets);
            }
        }
    }

    private static void ProcessElementTag(
        XElement el,
        int line,
        string? xClass,
        string relFromRoot,
        Dictionary<string, string> xmlNsToClrNs,
        HashSet<string>? mergingOwners,
        string? fallbackProjectNodeId,
        HashSet<string> entryPoints,
        List<(string FromTypeId, string ToTypeId, SourceLocation Location)> typeRefs,
        Dictionary<string, HashSet<string>> eventHandlersByType,
        HashSet<(string From, string To)> seenTargets)
    {
        // Element tags like <views:MyControl /> or <local:MyConverter x:Key="..." />
        if (string.IsNullOrEmpty(el.Name.NamespaceName) ||
            !xmlNsToClrNs.TryGetValue(el.Name.NamespaceName, out var targetNs))
        {
            return;
        }

        var localName = el.Name.LocalName;
        var dotIdx = localName.IndexOf('.');
        var typeName = dotIdx > 0 ? localName[..dotIdx] : localName;
        var targetTypeId = $"{targetNs}.{typeName}";
        RecordXamlTarget(
            xClass, targetTypeId, line, relFromRoot, mergingOwners, fallbackProjectNodeId, entryPoints, typeRefs, seenTargets);
        if (dotIdx > 0 && dotIdx + 1 < localName.Length)
        {
            RecordAttachedPropertyAccessors(targetTypeId, localName[(dotIdx + 1)..], eventHandlersByType);
        }
    }

    private static void ProcessElementAttributes(
        XElement el,
        int line,
        string? xClass,
        string relFromRoot,
        Dictionary<string, string> prefixToClrNamespace,
        Dictionary<string, string> xmlNsToClrNs,
        HashSet<string>? mergingOwners,
        string? fallbackProjectNodeId,
        HashSet<string> entryPoints,
        List<(string FromTypeId, string ToTypeId, SourceLocation Location)> typeRefs,
        Dictionary<string, HashSet<string>> eventHandlersByType,
        HashSet<(string From, string To)> seenTargets)
    {
        foreach (var attr in el.Attributes())
        {
            if (attr.IsNamespaceDeclaration)
            {
                continue;
            }

            ProcessAttachedPropertyAttribute(
                attr, line, xClass, relFromRoot, xmlNsToClrNs, mergingOwners, fallbackProjectNodeId,
                entryPoints, typeRefs, eventHandlersByType, seenTargets);
            ProcessAttributeTypeReferences(
                attr, line, xClass, relFromRoot, prefixToClrNamespace, mergingOwners, fallbackProjectNodeId,
                entryPoints, typeRefs, seenTargets);
            ProcessAttachedPropertyValueReferences(
                attr, line, xClass, relFromRoot, prefixToClrNamespace, mergingOwners, fallbackProjectNodeId,
                entryPoints, typeRefs, eventHandlersByType, seenTargets);
        }
    }

    private static void ProcessAttachedPropertyAttribute(
        XAttribute attr,
        int line,
        string? xClass,
        string relFromRoot,
        Dictionary<string, string> xmlNsToClrNs,
        HashSet<string>? mergingOwners,
        string? fallbackProjectNodeId,
        HashSet<string> entryPoints,
        List<(string FromTypeId, string ToTypeId, SourceLocation Location)> typeRefs,
        Dictionary<string, HashSet<string>> eventHandlersByType,
        HashSet<(string From, string To)> seenTargets)
    {
        // Attached property attributes like local:AttachedProperties.Header="..."
        if (string.IsNullOrEmpty(attr.Name.NamespaceName) ||
            !xmlNsToClrNs.TryGetValue(attr.Name.NamespaceName, out var attrTargetNs))
        {
            return;
        }
        var attrLocal = attr.Name.LocalName;
        var dotIdx = attrLocal.IndexOf('.');
        if (dotIdx <= 0)
        {
            return;
        }
        var ownerTypeId = $"{attrTargetNs}.{attrLocal[..dotIdx]}";
        RecordXamlTarget(
            xClass, ownerTypeId, line, relFromRoot, mergingOwners, fallbackProjectNodeId, entryPoints, typeRefs, seenTargets);
        if (dotIdx + 1 < attrLocal.Length)
        {
            RecordAttachedPropertyAccessors(ownerTypeId, attrLocal[(dotIdx + 1)..], eventHandlersByType);
        }
    }

    private static void ProcessAttributeTypeReferences(
        XAttribute attr,
        int line,
        string? xClass,
        string relFromRoot,
        Dictionary<string, string> prefixToClrNamespace,
        HashSet<string>? mergingOwners,
        string? fallbackProjectNodeId,
        HashSet<string> entryPoints,
        List<(string FromTypeId, string ToTypeId, SourceLocation Location)> typeRefs,
        HashSet<(string From, string To)> seenTargets)
    {
        var attrVal = attr.Value;
        if (attrVal.Contains("x:Type", StringComparison.Ordinal))
        {
            // Attribute values like DataType="{x:Type vm:MainViewModel}" or TargetType="{x:Type local:Card}"
            foreach (Match match in XTypeMarkupRegex().Matches(attrVal))
            {
                var prefix = match.Groups[1].Value;
                var typeName = match.Groups[2].Value;
                if (prefixToClrNamespace.TryGetValue(prefix, out var clrNs))
                {
                    RecordXamlTarget(
                        xClass, $"{clrNs}.{typeName}", line, relFromRoot, mergingOwners, fallbackProjectNodeId,
                        entryPoints, typeRefs, seenTargets);
                }
            }
        }
        else if (attr.Name.LocalName is "DataType" or "TargetType")
        {
            // Avalonia compiled bindings use bare `x:DataType="vm:Model"` without `{x:Type ...}`
            var bareMatch = BarePrefixedTypeRegex().Match(attrVal.Trim());
            if (bareMatch.Success &&
                prefixToClrNamespace.TryGetValue(bareMatch.Groups[1].Value, out var clrNs))
            {
                RecordXamlTarget(
                    xClass, $"{clrNs}.{bareMatch.Groups[2].Value}", line, relFromRoot, mergingOwners, fallbackProjectNodeId,
                    entryPoints, typeRefs, seenTargets);
            }
        }
    }

    private static void ProcessAttachedPropertyValueReferences(
        XAttribute attr,
        int line,
        string? xClass,
        string relFromRoot,
        Dictionary<string, string> prefixToClrNamespace,
        HashSet<string>? mergingOwners,
        string? fallbackProjectNodeId,
        HashSet<string> entryPoints,
        List<(string FromTypeId, string ToTypeId, SourceLocation Location)> typeRefs,
        Dictionary<string, HashSet<string>> eventHandlersByType,
        HashSet<(string From, string To)> seenTargets)
    {
        // Attached property or static member references in values like
        // Property="app:AttachedProperties.IconType" or {TemplateBinding app:AttachedProperties.Header}
        var attrVal = attr.Value;
        if (!attrVal.Contains(':', StringComparison.Ordinal) || !attrVal.Contains('.', StringComparison.Ordinal))
        {
            return;
        }
        foreach (Match match in AttachedPropertyRefRegex().Matches(attrVal))
        {
            var prefix = match.Groups[1].Value;
            var typeName = match.Groups[2].Value;
            var propName = match.Groups[3].Value;
            if (prefixToClrNamespace.TryGetValue(prefix, out var clrNs))
            {
                var ownerTypeId = $"{clrNs}.{typeName}";
                RecordXamlTarget(
                    xClass, ownerTypeId, line, relFromRoot, mergingOwners, fallbackProjectNodeId, entryPoints, typeRefs, seenTargets);
                RecordAttachedPropertyAccessors(ownerTypeId, propName, eventHandlersByType);
            }
        }
    }

    private static string? ResolveTemplateDataTypeId(
        string dtVal,
        Dictionary<string, string> prefixToClrNamespace)
    {
        var dtMatch = XTypeMarkupRegex().Match(dtVal);
        if (dtMatch.Success && prefixToClrNamespace.TryGetValue(dtMatch.Groups[1].Value, out var dtNs))
        {
            return $"{dtNs}.{dtMatch.Groups[2].Value}";
        }
        var bareDt = BarePrefixedTypeRegex().Match(dtVal);
        if (bareDt.Success && prefixToClrNamespace.TryGetValue(bareDt.Groups[1].Value, out var bareNs))
        {
            return $"{bareNs}.{bareDt.Groups[2].Value}";
        }
        return null;
    }

    private static void ProcessDataTemplate(
        XElement el,
        int line,
        string relFromRoot,
        Dictionary<string, string> prefixToClrNamespace,
        Dictionary<string, string> xmlNsToClrNs,
        List<(string FromTypeId, string ToTypeId, SourceLocation Location)> typeRefs,
        HashSet<(string From, string To)> seenTargets)
    {
        var dtAttr = el.Attributes().FirstOrDefault(a => a.Name.LocalName == "DataType");
        if (dtAttr is null)
        {
            return;
        }
        var dataTypeId = ResolveTemplateDataTypeId(dtAttr.Value.Trim(), prefixToClrNamespace);
        if (string.IsNullOrWhiteSpace(dataTypeId))
        {
            return;
        }
        foreach (var child in el.Descendants())
        {
            if (string.IsNullOrEmpty(child.Name.NamespaceName) ||
                !xmlNsToClrNs.TryGetValue(child.Name.NamespaceName, out var viewNs))
            {
                continue;
            }
            var childLocal = child.Name.LocalName;
            var dotIdx = childLocal.IndexOf('.');
            var viewTypeName = dotIdx > 0 ? childLocal[..dotIdx] : childLocal;
            var viewTypeId = $"{viewNs}.{viewTypeName}";
            if (!string.Equals(viewTypeId, dataTypeId, StringComparison.Ordinal) &&
                seenTargets.Add((viewTypeId, dataTypeId)))
            {
                var childLine = GetXmlLine(child, line);
                typeRefs.Add((viewTypeId, dataTypeId, new SourceLocation(relFromRoot, childLine, 1)));
            }
        }
    }

    private static void RecordXamlTarget(
        string? xClass,
        string targetId,
        int line,
        string relFromRoot,
        HashSet<string>? mergingOwners,
        string? fallbackProjectNodeId,
        HashSet<string> entryPoints,
        List<(string FromTypeId, string ToTypeId, SourceLocation Location)> typeRefs,
        HashSet<(string From, string To)> seenTargets)
    {
        if (string.IsNullOrWhiteSpace(xClass))
        {
            // ResourceDictionary / code-behindless XAML templates and styles instantiate/use these types at runtime
            entryPoints.Add(targetId);
            if (mergingOwners is { Count: > 0 })
            {
                foreach (var owner in mergingOwners)
                {
                    if (!string.Equals(owner, targetId, StringComparison.Ordinal) && seenTargets.Add((owner, targetId)))
                    {
                        typeRefs.Add((owner, targetId, new SourceLocation(relFromRoot, line, 1)));
                    }
                }
            }
            else if (fallbackProjectNodeId is not null && seenTargets.Add((fallbackProjectNodeId, targetId)))
            {
                typeRefs.Add((fallbackProjectNodeId, targetId, new SourceLocation(relFromRoot, line, 1)));
            }
            return;
        }

        if (!string.Equals(xClass, targetId, StringComparison.Ordinal) && seenTargets.Add((xClass, targetId)))
        {
            typeRefs.Add((xClass, targetId, new SourceLocation(relFromRoot, line, 1)));
        }
    }

    private static void RecordAttachedPropertyAccessors(
        string ownerTypeId,
        string propName,
        Dictionary<string, HashSet<string>> eventHandlersByType)
    {
        if (string.IsNullOrWhiteSpace(ownerTypeId) || string.IsNullOrWhiteSpace(propName))
        {
            return;
        }
        if (!eventHandlersByType.TryGetValue(ownerTypeId, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            eventHandlersByType[ownerTypeId] = set;
        }
        set.Add("Set" + propName);
        set.Add("Get" + propName);
    }

    private static string? ResolveRelativeXamlPath(
        string sourceUri,
        string ownerRelPath,
        HashSet<string> knownRelPaths)
    {
        var normalized = sourceUri.Replace('\\', '/');
        var componentIdx = normalized.IndexOf(";component/", StringComparison.OrdinalIgnoreCase);
        if (componentIdx >= 0)
        {
            normalized = normalized[(componentIdx + ";component/".Length)..];
        }
        normalized = normalized.TrimStart('/');

        if (knownRelPaths.Contains(normalized))
        {
            return normalized;
        }

        var ownerDir = Path.GetDirectoryName(ownerRelPath)?.Replace('\\', '/');
        if (!string.IsNullOrEmpty(ownerDir))
        {
            var combined = $"{ownerDir}/{normalized}";
            if (knownRelPaths.Contains(combined))
            {
                return combined;
            }
        }

        return knownRelPaths.FirstOrDefault(p =>
            p.EndsWith("/" + normalized, StringComparison.OrdinalIgnoreCase) ||
            p.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static string? ResolveStartupUriClass(
        string startupUri,
        string appRelPath,
        Dictionary<string, string> classByRelPath)
    {
        var normalized = startupUri.Replace('\\', '/');

        // Handle WPF pack URIs like "/MyApp;component/Views/MainWindow.xaml"
        var componentIdx = normalized.IndexOf(";component/", StringComparison.OrdinalIgnoreCase);
        if (componentIdx >= 0)
        {
            normalized = normalized[(componentIdx + ";component/".Length)..];
        }

        normalized = normalized.TrimStart('/');

        if (classByRelPath.TryGetValue(normalized, out var direct))
        {
            return direct;
        }

        var appDir = Path.GetDirectoryName(appRelPath)?.Replace('\\', '/');
        if (!string.IsNullOrEmpty(appDir))
        {
            var combined = $"{appDir}/{normalized}";
            if (classByRelPath.TryGetValue(combined, out var relativeMatch))
            {
                return relativeMatch;
            }
        }

        // Fallback: match by suffix (e.g. "MainWindow.xaml")
        var suffixMatch = classByRelPath.FirstOrDefault(kvp =>
            kvp.Key.EndsWith("/" + normalized, StringComparison.OrdinalIgnoreCase) ||
            kvp.Key.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        return suffixMatch.Value;
    }

    private static string? TryParseClrNamespace(string xmlNsValue)
    {
        if (xmlNsValue.StartsWith("clr-namespace:", StringComparison.OrdinalIgnoreCase))
        {
            var rest = xmlNsValue["clr-namespace:".Length..];
            var semi = rest.IndexOf(';');
            return (semi >= 0 ? rest[..semi] : rest).Trim();
        }

        if (xmlNsValue.StartsWith("using:", StringComparison.OrdinalIgnoreCase))
        {
            return xmlNsValue["using:".Length..].Trim();
        }

        return null;
    }

    private static List<string> EnumerateXamlFiles(string projectDir)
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
                    if (file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) ||
                        file.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(file);
                    }
                }

                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    stack.Push(sub);
                }
            }
            catch (Exception ex)
            {
                // Ignore inaccessible directories
                ArchLensDiagnostics.Report("xaml", $"Failed to enumerate XAML directory '{dir}'.", ex);
            }
        }

        return results;
    }
}
