using System.Reflection;
using System.Reflection.Metadata;
using ArchLens.Model;
using ModelTypeKind = ArchLens.Model.TypeKind;

namespace ArchLens.Extraction.Metadata;

internal static class MetadataTypeClassifier
{
    internal static (SourceLocation? Location, int LineSpan) TryGetMethodSourceLocation(
        MetadataReader? pdbReader,
        MethodDefinitionHandle mh,
        string rootDir)
    {
        if (pdbReader is null) return (null, 0);

        try
        {
            var debugInfo = pdbReader.GetMethodDebugInformation(mh);
            string? docPath = null;
            var minLine = int.MaxValue;
            var maxLine = 0;
            var firstCol = 1;

            foreach (var sp in debugInfo.GetSequencePoints())
            {
                if (sp.IsHidden) continue;

                if (docPath is null && !sp.Document.IsNil)
                {
                    docPath = pdbReader.GetString(pdbReader.GetDocument(sp.Document).Name);
                }

                if (sp.StartLine < minLine)
                {
                    minLine = sp.StartLine;
                    firstCol = Math.Max(1, sp.StartColumn);
                }

                if (sp.EndLine > maxLine) maxLine = sp.EndLine;
            }

            if (docPath is not null && minLine < int.MaxValue)
            {
                var rel = MakeRelativePath(rootDir, docPath);
                return (new SourceLocation(rel, minLine, firstCol), Math.Max(1, maxLine - minLine + 1));
            }
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-metadata", "Failed to read method source location from PDB metadata.", ex);
        }

        return (null, 0);
    }

    internal static bool IsSynthesizedTopLevelProgram(MetadataReader reader, TypeDefinition td) =>
        !td.IsNested &&
        string.IsNullOrEmpty(reader.GetString(td.Namespace)) &&
        reader.GetString(td.Name) == "Program" &&
        HasTopLevelMain(reader, td);

    internal static string GetCanonicalTypeId(LoadedAssembly asm, TypeDefinitionHandle th, TypeDefinition td, string projectName, string rootDir)
    {
        if (IsSynthesizedTopLevelProgram(asm.Reader, td))
        {
            return $"{projectName}.Program";
        }
        var raw = MetadataNameFormatter.FormatTypeDefinition(asm.Reader, th);
        if (!raw.Contains("__", StringComparison.Ordinal) || !raw.Contains('<'))
        {
            return raw;
        }

        string? pdbFileTag = null;
        if (asm.PdbReader is not null)
        {
            foreach (var mh in td.GetMethods())
            {
                var doc = TryGetMethodRawPdbDocumentPath(asm.PdbReader, mh);
                if (!string.IsNullOrWhiteSpace(doc))
                {
                    pdbFileTag = ComputeFileLocalTag(doc, asm.AssemblyName, rootDir);
                    break;
                }
            }
        }

        return DemangleFileLocalTypeId(raw, fileLocalRawToCanonical: null, overrideFileTag: pdbFileTag);
    }

    internal static string ComputeFileLocalTag(string rawDocPath, string assemblyName, string rootDir)
    {
        var normalized = MakeRelativePath(rootDir, rawDocPath).Replace('\\', '/');
        var name = Path.GetFileNameWithoutExtension(normalized);
        var diskPath = TryResolveDiskPath(rawDocPath, normalized, rootDir);
        var projRoot = FindProjectRoot(diskPath);
        var relKey = ComputeFileLocalRelativeKey(normalized, assemblyName, projRoot, diskPath);

        var hashInput = $"{assemblyName}:{relKey}".ToLowerInvariant();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(hashInput)))[..6];
        return $"{name}:{hash}";
    }

    private static string? TryResolveDiskPath(string rawDocPath, string normalized, string rootDir)
    {
        try
        {
            if (File.Exists(rawDocPath)) return Path.GetFullPath(rawDocPath);
            if (!string.IsNullOrWhiteSpace(rootDir))
            {
                var combined = Path.GetFullPath(Path.Combine(rootDir, normalized));
                if (File.Exists(combined)) return combined;
            }
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-metadata", $"Failed to resolve source document disk path '{rawDocPath}'.", ex);
        }
        return null;
    }

    private static string? FindProjectRoot(string? diskPath)
    {
        if (diskPath is null) return null;

        var cur = Path.GetDirectoryName(diskPath);
        for (var depth = 0; depth < 12 && !string.IsNullOrEmpty(cur); depth++)
        {
            if (Directory.Exists(cur) && Directory.EnumerateFiles(cur, "*.csproj").Any())
            {
                return cur;
            }
            cur = Path.GetDirectoryName(cur);
        }
        return null;
    }

    private static string ComputeFileLocalRelativeKey(string normalized, string assemblyName, string? projRoot, string? diskPath)
    {
        if (projRoot is not null && diskPath is not null)
        {
            return Path.GetRelativePath(projRoot, diskPath).Replace('\\', '/');
        }

        if (!string.IsNullOrWhiteSpace(assemblyName))
        {
            var marker = "/" + assemblyName + "/";
            var idx = normalized.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            return idx >= 0 ? normalized[(idx + marker.Length)..] : Path.GetFileName(normalized);
        }

        return Path.GetFileName(normalized);
    }

    internal static string DemangleFileLocalTypeId(
        string formattedTypeId,
        Dictionary<string, string>? fileLocalRawToCanonical = null,
        string? overrideFileTag = null)
    {
        if (!formattedTypeId.Contains("__", StringComparison.Ordinal) || !formattedTypeId.Contains('<'))
        {
            return formattedTypeId;
        }

        if (fileLocalRawToCanonical is not null &&
            fileLocalRawToCanonical.TryGetValue(formattedTypeId, out var mapped))
        {
            return mapped;
        }

        // FormatTypeDefinition joins namespace/declaring segments with '.'; demangle any file-local segment
        // `<FileStem>F<64-hex>__<TypeName>` -> `<TypeName>@<FileStem>:<6-hex>` matching Roslyn's file-local convention.
        var parts = formattedTypeId.Split('.');
        var changed = false;
        for (var i = 0; i < parts.Length; i++)
        {
            if (TryDemangleFileLocalSegment(parts[i], out var simpleName, out var fileStem, out var hash6))
            {
                parts[i] = overrideFileTag is not null
                    ? $"{simpleName}@{overrideFileTag}"
                    : $"{simpleName}@{fileStem}:{hash6}";
                changed = true;
            }
        }
        return changed ? string.Join('.', parts) : formattedTypeId;
    }

    internal static bool TryDemangleFileLocalSegment(string segment, out string simpleName, out string fileStem, out string hash6)
    {
        simpleName = string.Empty;
        fileStem = string.Empty;
        hash6 = string.Empty;
        if (!IsFileLocalMetadataTypeName(segment))
        {
            return false;
        }
        var close = segment.IndexOf('>', 1);
        fileStem = segment[1..close];
        hash6 = segment[(close + 2)..(close + 8)].ToUpperInvariant();
        simpleName = segment[(close + 68)..];
        return simpleName.Length > 0;
    }

    internal static bool HasTopLevelMain(MetadataReader reader, TypeDefinition td) =>
        td.GetMethods().Any(mh => reader.GetString(reader.GetMethodDefinition(mh).Name) == "<Main>$");

    internal static bool IsCompilerGeneratedHelperType(MetadataReader reader, TypeDefinition td)
    {
        var name = reader.GetString(td.Name);
        return name.StartsWith('<') || HasCompilerGeneratedAttribute(reader, td);
    }

    internal static string? TryExtractOriginMethodName(string compilerGeneratedName)
    {
        // Handles "<MethodName>d__5", "<MethodName>b__0", "<MethodName>g__Local|1_0",
        // "<<Main>$>d__0", "<<<Main>$>g__Local|0_0>d__1", and "<<MethodName>b__0>d" (async lambdas).
        if (compilerGeneratedName.Length > 2 && compilerGeneratedName[0] == '<')
        {
            if (compilerGeneratedName.StartsWith("<<Main>$>", StringComparison.Ordinal) ||
                compilerGeneratedName.StartsWith("<<<Main>$>", StringComparison.Ordinal))
            {
                return "<Main>$";
            }

            if (compilerGeneratedName.StartsWith("<<", StringComparison.Ordinal))
            {
                var innerClose = compilerGeneratedName.IndexOf('>', 2);
                if (innerClose > 2)
                {
                    var inner = compilerGeneratedName[2..innerClose];
                    if (!string.IsNullOrEmpty(inner) && !inner.Contains('<'))
                    {
                        return inner;
                    }
                }
            }

            var close = compilerGeneratedName.IndexOf('>', 1);
            if (close > 1)
            {
                var extracted = compilerGeneratedName[1..close];
                if (!string.IsNullOrEmpty(extracted) && !extracted.Contains('<'))
                {
                    return extracted;
                }
            }
        }
        return null;
    }

    internal static bool IsFileLocalMetadataTypeName(string name)
    {
        // C# 11+ file-local types use `<FileName>F<64-hex-chars>__<TypeName>`
        if (name.Length < 70 || name[0] != '<')
        {
            return false;
        }
        var close = name.IndexOf('>', 1);
        if (close <= 1 || close + 67 >= name.Length)
        {
            return false;
        }
        if (name[close + 1] != 'F' || name[close + 66] != '_' || name[close + 67] != '_')
        {
            return false;
        }
        for (var i = close + 2; i < close + 66; i++)
        {
            if (!Uri.IsHexDigit(name[i]))
            {
                return false;
            }
        }
        return true;
    }

    internal static bool ShouldSkipType(
        LoadedAssembly asm,
        TypeDefinition td,
        bool includeGenerated,
        Dictionary<string, bool> generatedPathCache,
        string rootDir)
    {
        var reader = asm.Reader;
        var name = reader.GetString(td.Name);
        if (IsSyntheticTypeName(name)) return true;

        // Preserve synthesized top-level statements Program class (which has [CompilerGenerated] + <Main>$)
        if (name == "Program" && HasTopLevelMain(reader, td)) return false;

        if (td.IsNested && ShouldSkipDeclaringType(asm, td, includeGenerated, generatedPathCache, rootDir))
        {
            return true;
        }

        return !includeGenerated && ShouldSkipTypeWhenExcludingGenerated(asm, td, reader, name, generatedPathCache, rootDir);
    }

    private static bool IsSyntheticTypeName(string name) =>
        name == "<Module>" || (name.StartsWith('<') && !IsFileLocalMetadataTypeName(name));

    private static bool ShouldSkipDeclaringType(
        LoadedAssembly asm,
        TypeDefinition td,
        bool includeGenerated,
        Dictionary<string, bool> generatedPathCache,
        string rootDir)
    {
        var declHandle = td.GetDeclaringType();
        return !declHandle.IsNil &&
               ShouldSkipType(asm, asm.Reader.GetTypeDefinition(declHandle), includeGenerated, generatedPathCache, rootDir);
    }

    private static bool ShouldSkipTypeWhenExcludingGenerated(
        LoadedAssembly asm,
        TypeDefinition td,
        MetadataReader reader,
        string name,
        Dictionary<string, bool> generatedPathCache,
        string rootDir)
    {
        var (hasHardGenerated, hasGeneratedCodeAttr) = InspectGeneratedTypeAttributes(reader, td);
        if (hasHardGenerated) return true;

        var ns = reader.GetString(td.Namespace);
        if (IsGeneratedNamespaceOrTypeName(ns, name) ||
            (name == "_Imports" && !HasAnyUserPdbDocument(asm, td, generatedPathCache, rootDir)) ||
            IsSystemPolyfillType(asm, td, ns, name, generatedPathCache, rootDir))
        {
            return true;
        }

        // Preserve user-authored partial types decorated with [GeneratedCode] by source generators (e.g. Vogen)
        // when their Portable PDB contains at least one non-generated user source document.
        if (hasGeneratedCodeAttr)
        {
            return asm.PdbReader is null || !HasAnyUserPdbDocument(asm, td, generatedPathCache, rootDir);
        }

        return asm.PdbReader is not null && IsTypeAllGeneratedInPdb(asm, td, generatedPathCache, rootDir, ignoreMethodOnlyGenerators: true);
    }

    private static bool IsGeneratedNamespaceOrTypeName(string ns, string name) =>
        ns.StartsWith("AspNetCoreGeneratedDocument", StringComparison.Ordinal) ||
        ns.StartsWith("__Blazor", StringComparison.Ordinal) ||
        ns.StartsWith("TUnit.Generated", StringComparison.Ordinal) ||
        ns.Equals("Zomp.SyncMethodGenerator", StringComparison.Ordinal) ||
        ns.Equals("Mediator.Internals", StringComparison.Ordinal) ||
        ((ns.Length == 0 || ns == "Vogen") && name.StartsWith("IVogen", StringComparison.Ordinal)) ||
        (ns == "Microsoft.CodeAnalysis" && name == "EmbeddedAttribute");

    internal static bool IsSystemPolyfillType(
        LoadedAssembly asm,
        TypeDefinition td,
        string ns,
        string name,
        Dictionary<string, bool> generatedPathCache,
        string rootDir)
    {
        if (IsCompilerServicesPolyfillAttribute(ns, name)) return true;
        if (IsSystemProjectName(asm.ProjectName)) return false;
        if (!IsPolyfillNamespace(ns, name)) return false;
        if (IsPublicType(td)) return false;
        return !HasAnyUserPdbDocument(asm, td, generatedPathCache, rootDir);
    }

    private static bool IsCompilerServicesPolyfillAttribute(string ns, string name) =>
        ns == "System.Runtime.CompilerServices" &&
        name is "RefSafetyRulesAttribute" or "IsExternalInit" or "RequiredMemberAttribute" or "CompilerFeatureRequiredAttribute";

    private static bool IsSystemProjectName(string projectName) =>
        projectName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        projectName.Equals("System", StringComparison.OrdinalIgnoreCase);

    private static bool IsPolyfillNamespace(string ns, string name) =>
        ns is "System.Diagnostics.CodeAnalysis" or "System.Runtime.CompilerServices" or "System.Runtime.InteropServices" ||
        (ns == "System.Diagnostics" && name == "DebuggerDisableUserUnhandledExceptionsAttribute");

    private static bool IsPublicType(TypeDefinition td)
    {
        var visibility = td.Attributes & TypeAttributes.VisibilityMask;
        return visibility is TypeAttributes.Public or TypeAttributes.NestedPublic;
    }

    internal static bool HasAnyUserPdbDocument(
        LoadedAssembly asm,
        TypeDefinition td,
        Dictionary<string, bool> generatedPathCache,
        string rootDir)
    {
        var pdbReader = asm.PdbReader;
        if (pdbReader is null) return false;

        foreach (var mh in td.GetMethods())
        {
            var rawDoc = TryGetMethodRawPdbDocumentPath(pdbReader, mh);
            if (rawDoc is null) continue;
            if (!IsGeneratedPdbDocumentPath(rawDoc, rootDir, generatedPathCache))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsTypeAllGeneratedInPdb(
        LoadedAssembly asm,
        TypeDefinition td,
        Dictionary<string, bool> generatedPathCache,
        string rootDir,
        bool ignoreMethodOnlyGenerators = false)
    {
        var pdbReader = asm.PdbReader;
        if (pdbReader is null) return false;

        var sawDoc = false;
        foreach (var mh in td.GetMethods())
        {
            var rawDoc = TryGetMethodRawPdbDocumentPath(pdbReader, mh);
            if (rawDoc is null) continue;
            sawDoc = true;
            if (!IsGeneratedPdbDocumentPath(rawDoc, rootDir, generatedPathCache))
            {
                return false;
            }
            if (ignoreMethodOnlyGenerators && IsMethodAugmentingGeneratorPath(rawDoc))
            {
                return false;
            }
        }

        return sawDoc;
    }

    internal static bool IsMethodAugmentingGeneratorPath(string rawDocPath)
    {
        var normalized = rawDocPath.Replace('\\', '/');
        return normalized.Contains("Microsoft.Extensions.Logging.Generators", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("System.Text.RegularExpressions.Generator", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("LibraryImportGenerator", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("Microsoft.Interop.", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? TryGetMethodRawPdbDocumentPath(MetadataReader? pdbReader, MethodDefinitionHandle mh)
    {
        if (pdbReader is null) return null;
        try
        {
            var debugInfo = pdbReader.GetMethodDebugInformation(mh);
            foreach (var sp in debugInfo.GetSequencePoints())
            {
                if (!sp.IsHidden && !sp.Document.IsNil)
                {
                    return pdbReader.GetString(pdbReader.GetDocument(sp.Document).Name);
                }
            }
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-metadata", "Failed to read PDB document path for method.", ex);
        }
        return null;
    }

    internal static bool IsGeneratedPdbDocumentPath(string? rawDocPath, string rootDir, Dictionary<string, bool> cache)
    {
        if (string.IsNullOrWhiteSpace(rawDocPath)) return false;
        if (cache.TryGetValue(rawDocPath, out var cached)) return cached;

        var normalized = rawDocPath.Replace('\\', '/');
        var isGen = IsGeneratedPathPattern(normalized) ||
                    HasAutoGeneratedHeader(rawDocPath, rootDir);
        cache[rawDocPath] = isGen;
        return isGen;
    }

    private static bool IsGeneratedPathPattern(string normalized) =>
        normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
        normalized.StartsWith("obj/", StringComparison.OrdinalIgnoreCase) ||
        normalized.Contains("/.nuget/packages/", StringComparison.OrdinalIgnoreCase) ||
        normalized.Contains("/contentfiles/", StringComparison.OrdinalIgnoreCase) ||
        normalized.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase) ||
        normalized.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
        normalized.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase) ||
        normalized.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase) ||
        normalized.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase) ||
        normalized.EndsWith(".i.cs", StringComparison.OrdinalIgnoreCase);

    private static bool HasAutoGeneratedHeader(string rawDocPath, string rootDir)
    {
        // Check <auto-generated> header if source file is accessible on disk (catches Polyfill and source-generator outputs without .g.cs).
        var diskPath = ResolveExistingSourcePath(rawDocPath, rootDir);
        if (diskPath is null) return false;

        try
        {
            using var sr = new StreamReader(diskPath);
            for (var lineIdx = 0; lineIdx < 12; lineIdx++)
            {
                var line = sr.ReadLine();
                if (line is null) break;
                if (line.Contains("<auto-generated", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("<autogenerated", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-metadata", $"Failed to inspect source file header for '{diskPath}'.", ex);
        }
        return false;
    }

    private static string? ResolveExistingSourcePath(string rawDocPath, string rootDir)
    {
        if (File.Exists(rawDocPath)) return rawDocPath;
        if (string.IsNullOrWhiteSpace(rootDir)) return null;

        var rel = MakeRelativePath(rootDir, rawDocPath);
        var combined = Path.Combine(rootDir, rel);
        return File.Exists(combined) ? combined : null;
    }

    internal static (bool HasHardGenerated, bool HasGeneratedCodeAttribute) InspectGeneratedTypeAttributes(MetadataReader reader, TypeDefinition td)
    {
        var hasHard = false;
        var hasGeneratedCode = false;
        foreach (var ah in td.GetCustomAttributes())
        {
            var attr = reader.GetCustomAttribute(ah);
            string? parentName = null;
            if (attr.Constructor.Kind == HandleKind.MemberReference)
            {
                parentName = MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent);
            }
            else if (attr.Constructor.Kind == HandleKind.MethodDefinition)
            {
                var declType = reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor).GetDeclaringType();
                if (!declType.IsNil)
                {
                    parentName = MetadataNameFormatter.FormatTypeDefinition(reader, declType);
                }
            }

            if (parentName is null) continue;

            if (parentName.EndsWith("CompilerGeneratedAttribute", StringComparison.Ordinal) ||
                parentName.EndsWith("TestSDKAutoGeneratedCode", StringComparison.Ordinal) ||
                parentName.EndsWith("TestSDKAutoGeneratedCodeAttribute", StringComparison.Ordinal) ||
                parentName.EndsWith("RazorCompiledItemMetadataAttribute", StringComparison.Ordinal) ||
                parentName.EndsWith("RazorSourceChecksumAttribute", StringComparison.Ordinal) ||
                string.Equals(parentName, "Microsoft.CodeAnalysis.EmbeddedAttribute", StringComparison.Ordinal))
            {
                hasHard = true;
                break;
            }

            if (parentName.EndsWith("GeneratedCodeAttribute", StringComparison.Ordinal))
            {
                hasGeneratedCode = true;
            }
        }
        return (hasHard, hasGeneratedCode);
    }

    internal static bool HasCompilerGeneratedAttribute(MetadataReader reader, CustomAttributeHandleCollection attrs)
    {
        foreach (var ah in attrs)
        {
            var attr = reader.GetCustomAttribute(ah);
            string? attrTypeId = null;
            if (attr.Constructor.Kind == HandleKind.MemberReference)
            {
                var mr = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                attrTypeId = MetadataNameFormatter.FormatEntityHandleType(reader, mr.Parent);
            }
            else if (attr.Constructor.Kind == HandleKind.MethodDefinition)
            {
                var md = reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor);
                attrTypeId = MetadataNameFormatter.FormatTypeDefinition(reader, md.GetDeclaringType());
            }
            if (attrTypeId is not null && attrTypeId.EndsWith("CompilerGeneratedAttribute", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool HasCompilerGeneratedAttribute(MetadataReader reader, TypeDefinition td)
    {
        var (hard, gen) = InspectGeneratedTypeAttributes(reader, td);
        return hard || gen;
    }

    internal static bool IsTrackableMethod(MetadataReader reader, MethodDefinition md, bool isDelegate = false)
    {
        var name = reader.GetString(md.Name);
        if (isDelegate)
        {
            return name == "Invoke";
        }

        if (md.ImplAttributes.HasFlag(MethodImplAttributes.Runtime))
        {
            return false;
        }

        if (name.StartsWith('<') && name != "<Main>$")
        {
            return false;
        }

        if (md.Attributes.HasFlag(MethodAttributes.SpecialName) &&
            name is not (".ctor" or ".cctor") &&
            !name.StartsWith("op_", StringComparison.Ordinal))
        {
            return false;
        }

        if (name.StartsWith("op_", StringComparison.Ordinal) && HasCompilerGeneratedAttribute(reader, md.GetCustomAttributes()))
        {
            return false;
        }

        return true;
    }

    internal static ModelTypeKind DetermineTypeKind(MetadataReader reader, TypeDefinition td)
    {
        if (td.Attributes.HasFlag(TypeAttributes.Interface)) return ModelTypeKind.Interface;

        if (!td.BaseType.IsNil)
        {
            var baseName = MetadataNameFormatter.FormatEntityHandleType(reader, td.BaseType);
            if (baseName == "System.Enum") return ModelTypeKind.Enum;
            if (baseName == "System.ValueType")
            {
                // Detect C# record struct via compiler-synthesized PrintMembers(StringBuilder)
                if (td.GetMethods().Any(mh =>
                    {
                        var md = reader.GetMethodDefinition(mh);
                        return reader.GetString(md.Name) == "PrintMembers" && HasCompilerGeneratedAttribute(reader, md.GetCustomAttributes());
                    }))
                {
                    return ModelTypeKind.Record;
                }
                return ModelTypeKind.Struct;
            }
            if (baseName is "System.MulticastDelegate" or "System.Delegate") return ModelTypeKind.Delegate;
        }

        // Detect C# record types via compiler-synthesized <Clone>$ or EqualityContract
        if (td.GetMethods().Any(mh => reader.GetString(reader.GetMethodDefinition(mh).Name) is "<Clone>$" or "get_EqualityContract"))
        {
            return ModelTypeKind.Record;
        }

        return ModelTypeKind.Class;
    }

    internal static string ResolveNamespace(MetadataReader reader, TypeDefinition td)
    {
        while (td.IsNested) td = reader.GetTypeDefinition(td.GetDeclaringType());
        var ns = reader.GetString(td.Namespace);
        return string.IsNullOrEmpty(ns) ? "(global)" : ns;
    }

    internal static AccessibilityKind MapTypeAccessibility(TypeAttributes attrs) => (attrs & TypeAttributes.VisibilityMask) switch
    {
        TypeAttributes.Public or TypeAttributes.NestedPublic => AccessibilityKind.Public,
        TypeAttributes.NestedFamily => AccessibilityKind.Protected,
        TypeAttributes.NestedFamORAssem => AccessibilityKind.ProtectedInternal,
        TypeAttributes.NestedFamANDAssem => AccessibilityKind.PrivateProtected,
        TypeAttributes.NestedPrivate => AccessibilityKind.Private,
        _ => AccessibilityKind.Internal
    };

    internal static AccessibilityKind MapMethodAccessibility(MethodAttributes attrs) => (attrs & MethodAttributes.MemberAccessMask) switch
    {
        MethodAttributes.Public => AccessibilityKind.Public,
        MethodAttributes.Family => AccessibilityKind.Protected,
        MethodAttributes.FamORAssem => AccessibilityKind.ProtectedInternal,
        MethodAttributes.FamANDAssem => AccessibilityKind.PrivateProtected,
        MethodAttributes.Assembly => AccessibilityKind.Internal,
        _ => AccessibilityKind.Private
    };

    internal static string ExtractSimpleNameFromTypeId(string typeId)
    {
        var span = typeId.AsSpan();
        var projSep = span.IndexOf("::", StringComparison.Ordinal);
        if (projSep >= 0) span = span[(projSep + 2)..];

        var atIdx = span.IndexOf('@');
        if (atIdx >= 0) span = span[..atIdx];

        var lastDot = -1;
        var angleDepth = 0;
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] == '<') angleDepth++;
            else if (span[i] == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (span[i] == '.' && angleDepth == 0) lastDot = i;
        }

        var tail = lastDot >= 0 ? span[(lastDot + 1)..] : span;
        var lt = tail.IndexOf('<');
        if (lt > 0) tail = tail[..lt];
        return tail.ToString();
    }


    internal static bool IsTestAttributeName(string attrName) =>
        attrName is "FactAttribute" or "TheoryAttribute" or "TestAttribute" or "TestCaseAttribute" or "TestMethodAttribute" or "DataTestMethodAttribute";

    internal static bool IsBenchmarkAttributeName(string attrName) =>
        attrName is "BenchmarkAttribute" or "GlobalSetupAttribute" or "GlobalCleanupAttribute" or "IterationSetupAttribute" or "IterationCleanupAttribute";

    internal static bool IsEndpointAttributeName(string attrName) =>
        attrName is "HttpGetAttribute" or "HttpPostAttribute" or "HttpPutAttribute" or "HttpDeleteAttribute" or "HttpPatchAttribute" or
                    "HttpHeadAttribute" or "HttpOptionsAttribute" or "AcceptVerbsAttribute" or "RouteAttribute" or
                    "McpServerToolAttribute" or "McpServerPromptAttribute" or "McpServerResourceAttribute";

    internal static string MakeRelativePath(string rootDir, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        var normalized = path.Replace('\\', '/');
        // Strip Roslyn deterministic / SourceLink path-map prefixes (e.g. "/_/src/Foo.cs" or "/_1/src/Foo.cs")
        if (normalized.StartsWith("/_/", StringComparison.Ordinal))
        {
            return normalized[3..];
        }
        if (normalized.StartsWith("/_", StringComparison.Ordinal))
        {
            var nextSlash = normalized.IndexOf('/', 2);
            if (nextSlash > 2 && normalized.AsSpan(2, nextSlash - 2).ToString().All(char.IsAsciiDigit))
            {
                return normalized[(nextSlash + 1)..];
            }
        }
        try { return Path.GetRelativePath(rootDir, path).Replace('\\', '/'); }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-metadata", $"Failed to compute relative path for '{path}'.", ex);
            return normalized;
        }
    }
}
