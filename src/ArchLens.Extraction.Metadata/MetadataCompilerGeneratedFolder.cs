using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using ArchLens.Model;

namespace ArchLens.Extraction.Metadata;

internal static class MetadataCompilerGeneratedFolder
{
    internal static string? TryGetStateMachineNestedTypeName(MetadataReader reader, MethodDefinition md)
    {
        foreach (var ah in md.GetCustomAttributes())
        {
            var attr = reader.GetCustomAttribute(ah);
            if (attr.Constructor.Kind != HandleKind.MemberReference) continue;
            var parent = MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent);
            if (!parent.EndsWith("AsyncStateMachineAttribute", StringComparison.Ordinal) &&
                !parent.EndsWith("IteratorStateMachineAttribute", StringComparison.Ordinal) &&
                !parent.EndsWith("AsyncIteratorStateMachineAttribute", StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                var blob = reader.GetBlobReader(attr.Value);
                if (blob.ReadUInt16() != 1) continue;
                var typeName = blob.ReadSerializedString();
                if (string.IsNullOrWhiteSpace(typeName)) continue;
                var comma = typeName.IndexOf(',');
                if (comma > 0) typeName = typeName[..comma];
                var bracket = typeName.IndexOf('[');
                if (bracket > 0) typeName = typeName[..bracket];
                var plus = typeName.LastIndexOf('+');
                return plus >= 0 ? typeName[(plus + 1)..] : typeName;
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("il-metadata", "Failed to decode state machine type name from custom attribute metadata.", ex);
            }
        }
        return null;
    }

    internal static void FoldDirectCompilerGeneratedMethods(
        LoadedAssembly asm,
        TypeDefinitionHandle ownerHandle,
        TypeDefinition ownerTd,
        string ownerTypeId,
        string ownerStructuralKey,
        string? baseTypeStructuralKey,
        ExtractionContext ctx,
        TypeStatsAccumulator stats,
        HashSet<string> sourceDocuments,
        Dictionary<MethodDefinitionHandle, string> stateMachineTypeByMethod,
        Dictionary<string, FoldedMethodContribution> foldedByStateMachineType,
        Dictionary<string, FoldedMethodContribution> foldedHelpers)
    {
        if (ctx.Options.IncludeGeneratedCode)
        {
            return;
        }

        foreach (var mh in ownerTd.GetMethods())
        {
            var md = asm.Reader.GetMethodDefinition(mh);
            var mName = asm.Reader.GetString(md.Name);
            if (mName == "<Main>$" || !MetadataTypeClassifier.HasCompilerGeneratedAttribute(asm.Reader, md.GetCustomAttributes()))
            {
                continue;
            }

            // Only fold compiler-generated local functions / lambdas (names like "<Origin>g__Local|0_0", "<<Main>$>g__Foo|0_0", "<Origin>b__0_0")
            var originName = MetadataTypeClassifier.TryExtractOriginMethodName(mName);
            if (string.IsNullOrEmpty(originName)) continue;

            var rawDocPath = MetadataTypeClassifier.TryGetMethodRawPdbDocumentPath(asm.PdbReader, mh);
            if (MetadataTypeClassifier.IsGeneratedPdbDocumentPath(rawDocPath, ctx.RootDir, ctx.GeneratedPathCache)) continue;

            var (loc, lines) = MetadataTypeClassifier.TryGetMethodSourceLocation(asm.PdbReader, mh, ctx.RootDir);
            if (loc is not null)
            {
                sourceDocuments.Add(loc.FilePath);
                stats.RecordLocation(loc, lines);
            }

            var contrib = GetOrCreateContribution(foldedHelpers, originName);
            if (loc is not null)
            {
                contrib.Locations.Add((loc, lines));
            }

            // If this local function itself is async/iterator, fold its state machine into the outer origin method
            MergeOwnStateMachineContribution(stateMachineTypeByMethod, foldedByStateMachineType, mh, contrib);

            if (md.RelativeVirtualAddress == 0) continue;

            AnalyzeAndFoldDirectMethodBody(
                asm, md, ownerHandle, ownerTypeId, ownerStructuralKey, baseTypeStructuralKey,
                ctx, stats, contrib, loc);
        }
    }

    private static FoldedMethodContribution GetOrCreateContribution(
        Dictionary<string, FoldedMethodContribution> contributions,
        string key)
    {
        if (!contributions.TryGetValue(key, out var contribution))
        {
            contribution = new FoldedMethodContribution();
            contributions[key] = contribution;
        }
        return contribution;
    }

    private static void MergeOwnStateMachineContribution(
        Dictionary<MethodDefinitionHandle, string> stateMachineTypeByMethod,
        Dictionary<string, FoldedMethodContribution> foldedByStateMachineType,
        MethodDefinitionHandle mh,
        FoldedMethodContribution contrib)
    {
        if (stateMachineTypeByMethod.TryGetValue(mh, out var ownSmType) &&
            foldedByStateMachineType.TryGetValue(ownSmType, out var smContrib))
        {
            AccumulateContribution(contrib, smContrib.ExtraComplexity, smContrib.Locations, smContrib.IlReferences, smContrib.LocalFields, smContrib.LocalMethods);
        }
    }

    private static void AnalyzeAndFoldDirectMethodBody(
        LoadedAssembly asm,
        MethodDefinition md,
        TypeDefinitionHandle ownerHandle,
        string ownerTypeId,
        string ownerStructuralKey,
        string? baseTypeStructuralKey,
        ExtractionContext ctx,
        TypeStatsAccumulator stats,
        FoldedMethodContribution contrib,
        SourceLocation? loc)
    {
        try
        {
            var body = asm.PeReader.GetMethodBody(md.RelativeVirtualAddress);
            var ilResult = IlBodyAnalyzer.Analyze(body, asm.Reader, ownerHandle, ownerStructuralKey, isStateMachine: false, baseTypeStructuralKey);
            RecordIlReferences(asm, ownerTypeId, ilResult.References, loc ?? stats.PrimaryLocation, ctx);
            AccumulateIlContribution(contrib, ilResult);
        }
        catch (Exception ex)
        {
            // Skip unreadable IL body
            ArchLensDiagnostics.Report("il-metadata", $"Failed to analyze compiler-generated method body for type '{ownerTypeId}'.", ex);
        }
    }

    private static void AccumulateIlContribution(FoldedMethodContribution contrib, IlMethodAnalysisResult ilResult)
    {
        contrib.ExtraComplexity += Math.Max(0, ilResult.CyclomaticComplexity - 1);
        contrib.IlReferences.AddRange(ilResult.References);
        contrib.LocalFields.UnionWith(ilResult.AccessedLocalFields);
        contrib.LocalMethods.UnionWith(ilResult.CalledLocalMethods);
    }

    /// <summary>
    /// Walks compiler-generated nested state machines (&lt;Method&gt;d__N) and lambda/closure classes (&lt;&gt;c*),
    /// folding their IL dependencies, cyclomatic complexity, field/method accesses, and PDB locations
    /// back into the declaring type and originating methods.
    /// </summary>
    internal static Dictionary<string, FoldedMethodContribution> FoldCompilerGeneratedNestedTypes(
        LoadedAssembly asm,
        TypeDefinitionHandle ownerHandle,
        TypeDefinition ownerTd,
        string ownerTypeId,
        string ownerStructuralKey,
        string? baseTypeStructuralKey,
        ExtractionContext ctx,
        TypeStatsAccumulator stats,
        HashSet<string> sourceDocuments,
        HashSet<string> attributedStateMachineTypes,
        out Dictionary<string, FoldedMethodContribution> byStateMachineType)
    {
        var byOriginMethod = new Dictionary<string, FoldedMethodContribution>(StringComparer.Ordinal);
        byStateMachineType = new Dictionary<string, FoldedMethodContribution>(StringComparer.Ordinal);
        var queue = new Queue<TypeDefinitionHandle>();
        EnqueueGeneratedNestedTypes(asm, ownerTd, queue);

        while (queue.Count > 0)
        {
            var helperHandle = queue.Dequeue();
            var helperTd = asm.Reader.GetTypeDefinition(helperHandle);
            var helperName = asm.Reader.GetString(helperTd.Name);
            var isAttributedStateMachine = attributedStateMachineTypes.Contains(helperName);
            var isStateMachineType = isAttributedStateMachine || helperName.Contains(">d__", StringComparison.Ordinal);
            var originMethodName = MetadataTypeClassifier.TryExtractOriginMethodName(helperName);

            EnqueueGeneratedNestedTypes(asm, helperTd, queue);

            foreach (var mh in helperTd.GetMethods())
            {
                FoldNestedHelperMethod(
                    asm, mh, ownerHandle, ownerTypeId, ownerStructuralKey, baseTypeStructuralKey,
                    ctx, stats, sourceDocuments, byOriginMethod, byStateMachineType,
                    helperName, isAttributedStateMachine, isStateMachineType, originMethodName);
            }
        }

        return byOriginMethod;
    }

    private static void EnqueueGeneratedNestedTypes(
        LoadedAssembly asm,
        TypeDefinition ownerTd,
        Queue<TypeDefinitionHandle> queue)
    {
        foreach (var nestedHandle in ownerTd.GetNestedTypes())
        {
            var nestedTd = asm.Reader.GetTypeDefinition(nestedHandle);
            if (MetadataTypeClassifier.IsCompilerGeneratedHelperType(asm.Reader, nestedTd))
            {
                queue.Enqueue(nestedHandle);
            }
        }
    }

    private static void FoldNestedHelperMethod(
        LoadedAssembly asm,
        MethodDefinitionHandle mh,
        TypeDefinitionHandle ownerHandle,
        string ownerTypeId,
        string ownerStructuralKey,
        string? baseTypeStructuralKey,
        ExtractionContext ctx,
        TypeStatsAccumulator stats,
        HashSet<string> sourceDocuments,
        Dictionary<string, FoldedMethodContribution> byOriginMethod,
        Dictionary<string, FoldedMethodContribution> byStateMachineType,
        string helperName,
        bool isAttributedStateMachine,
        bool isStateMachineType,
        string? originMethodName)
    {
        var md = asm.Reader.GetMethodDefinition(mh);
        var mName = asm.Reader.GetString(md.Name);
        if (IsSkippedHelperMethod(mName, isStateMachineType)) return;

        var rawDocPath = MetadataTypeClassifier.TryGetMethodRawPdbDocumentPath(asm.PdbReader, mh);
        var isGeneratedHelperDoc = !ctx.Options.IncludeGeneratedCode &&
            MetadataTypeClassifier.IsGeneratedPdbDocumentPath(rawDocPath, ctx.RootDir, ctx.GeneratedPathCache);
        if (isGeneratedHelperDoc) return;

        var effectiveOrigin = originMethodName ?? MetadataTypeClassifier.TryExtractOriginMethodName(mName);
        var (loc, lines) = MetadataTypeClassifier.TryGetMethodSourceLocation(asm.PdbReader, mh, ctx.RootDir);
        if (loc is not null)
        {
            sourceDocuments.Add(loc.FilePath);
            stats.RecordLocation(loc, lines);
        }

        if (md.RelativeVirtualAddress == 0) return;

        AnalyzeAndFoldNestedHelperBody(
            asm, md, ownerHandle, ownerTypeId, ownerStructuralKey, baseTypeStructuralKey,
            ctx, stats, byOriginMethod, byStateMachineType,
            helperName, isAttributedStateMachine, isStateMachineType, effectiveOrigin, loc, lines);
    }

    private static bool IsSkippedHelperMethod(string mName, bool isStateMachineType)
    {
        if (mName is ".ctor" or ".cctor" or "SetStateMachine") return true;

        // On async/iterator/async-iterator state machines, only MoveNext contains the user's method body;
        // compiler-synthesized plumbing (MoveNextAsync, DisposeAsync, GetAsyncEnumerator, IValueTaskSource.*, etc.)
        // would otherwise severely inflate cyclomatic complexity.
        var isMoveNext = mName == "MoveNext" || mName.EndsWith(".MoveNext", StringComparison.Ordinal);
        return isStateMachineType && !isMoveNext;
    }

    private static void AnalyzeAndFoldNestedHelperBody(
        LoadedAssembly asm,
        MethodDefinition md,
        TypeDefinitionHandle ownerHandle,
        string ownerTypeId,
        string ownerStructuralKey,
        string? baseTypeStructuralKey,
        ExtractionContext ctx,
        TypeStatsAccumulator stats,
        Dictionary<string, FoldedMethodContribution> byOriginMethod,
        Dictionary<string, FoldedMethodContribution> byStateMachineType,
        string helperName,
        bool isAttributedStateMachine,
        bool isStateMachineType,
        string? effectiveOrigin,
        SourceLocation? loc,
        int lines)
    {
        try
        {
            var body = asm.PeReader.GetMethodBody(md.RelativeVirtualAddress);
            var isMoveNext = IsMoveNextMethod(asm.Reader.GetString(md.Name));
            var isStateMachine = isStateMachineType && isMoveNext;
            var ilResult = IlBodyAnalyzer.Analyze(body, asm.Reader, ownerHandle, ownerStructuralKey, isStateMachine, baseTypeStructuralKey);
            RecordIlReferences(asm, ownerTypeId, ilResult.References, loc ?? stats.PrimaryLocation, ctx);
            FoldNestedMethodContribution(
                ilResult, isAttributedStateMachine, effectiveOrigin, helperName,
                byStateMachineType, byOriginMethod, stats, loc, lines);
        }
        catch (Exception ex)
        {
            // Skip unreadable IL body
            ArchLensDiagnostics.Report("il-metadata", $"Failed to analyze nested helper method '{helperName}' for type '{ownerTypeId}'.", ex);
        }
    }

    private static bool IsMoveNextMethod(string mName) =>
        mName == "MoveNext" || mName.EndsWith(".MoveNext", StringComparison.Ordinal);

    private static void FoldNestedMethodContribution(
        IlMethodAnalysisResult ilResult,
        bool isAttributedStateMachine,
        string? effectiveOrigin,
        string helperName,
        Dictionary<string, FoldedMethodContribution> byStateMachineType,
        Dictionary<string, FoldedMethodContribution> byOriginMethod,
        TypeStatsAccumulator stats,
        SourceLocation? loc,
        int lines)
    {
        var extra = Math.Max(0, ilResult.CyclomaticComplexity - 1);
        if (isAttributedStateMachine)
        {
            var smContrib = GetOrCreateContribution(byStateMachineType, helperName);
            AccumulateContribution(smContrib, extra, new (SourceLocation? Loc, int Lines)[] { (loc, lines) }, ilResult);
        }
        else if (!string.IsNullOrEmpty(effectiveOrigin))
        {
            var contrib = GetOrCreateContribution(byOriginMethod, effectiveOrigin);
            AccumulateContribution(contrib, extra, new (SourceLocation? Loc, int Lines)[] { (loc, lines) }, ilResult);
        }
        else
        {
            // Unattributed lambda (e.g. static <>c): fold extra CC into type total
            stats.TotalCc += extra;
            if (ilResult.CyclomaticComplexity > stats.MaxMethodCc)
            {
                stats.MaxMethodCc = ilResult.CyclomaticComplexity;
            }
        }
    }

    private static void RecordIlReferences(
        LoadedAssembly asm,
        string ownerTypeId,
        List<(EntityHandle Token, DependencyKind Kind)> references,
        SourceLocation? location,
        ExtractionContext ctx)
    {
        foreach (var (token, depKind) in references)
        {
            MetadataTokenResolver.ResolveAndRecordIlToken(asm.Reader, ownerTypeId, token, depKind, location, ctx);
        }
    }

    private static void AccumulateContribution(
        FoldedMethodContribution target,
        int extraComplexity,
        IEnumerable<(SourceLocation? Loc, int Lines)> locations,
        IEnumerable<(EntityHandle Token, DependencyKind Kind)> ilReferences,
        HashSet<string> localFields,
        HashSet<string> localMethods)
    {
        target.ExtraComplexity += extraComplexity;
        target.Locations.AddRange(locations);
        target.IlReferences.AddRange(ilReferences);
        target.LocalFields.UnionWith(localFields);
        target.LocalMethods.UnionWith(localMethods);
    }

    private static void AccumulateContribution(
        FoldedMethodContribution target,
        int extraComplexity,
        IEnumerable<(SourceLocation? Loc, int Lines)> locations,
        IlMethodAnalysisResult ilResult)
    {
        AccumulateContribution(
            target,
            extraComplexity,
            locations,
            ilResult.References,
            ilResult.AccessedLocalFields,
            ilResult.CalledLocalMethods);
    }

}
