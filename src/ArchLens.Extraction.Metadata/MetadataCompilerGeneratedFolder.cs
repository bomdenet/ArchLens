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
            catch { }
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
            if (string.IsNullOrEmpty(originName))
            {
                continue;
            }

            var rawDocPath = MetadataTypeClassifier.TryGetMethodRawPdbDocumentPath(asm.PdbReader, mh);
            if (MetadataTypeClassifier.IsGeneratedPdbDocumentPath(rawDocPath, ctx.RootDir, ctx.GeneratedPathCache))
            {
                continue;
            }

            var (loc, lines) = MetadataTypeClassifier.TryGetMethodSourceLocation(asm.PdbReader, mh, ctx.RootDir);
            if (loc is not null)
            {
                sourceDocuments.Add(loc.FilePath);
                stats.RecordLocation(loc, lines);
            }

            if (!foldedHelpers.TryGetValue(originName, out var contrib))
            {
                contrib = new FoldedMethodContribution();
                foldedHelpers[originName] = contrib;
            }

            if (loc is not null)
            {
                contrib.Locations.Add((loc, lines));
            }

            // If this local function itself is async/iterator, fold its state machine into the outer origin method
            if (stateMachineTypeByMethod.TryGetValue(mh, out var ownSmType) &&
                foldedByStateMachineType.TryGetValue(ownSmType, out var smContrib))
            {
                contrib.ExtraComplexity += smContrib.ExtraComplexity;
                contrib.Locations.AddRange(smContrib.Locations);
                contrib.IlReferences.AddRange(smContrib.IlReferences);
                contrib.LocalFields.UnionWith(smContrib.LocalFields);
                contrib.LocalMethods.UnionWith(smContrib.LocalMethods);
            }

            if (md.RelativeVirtualAddress == 0)
            {
                continue;
            }

            try
            {
                var body = asm.PeReader.GetMethodBody(md.RelativeVirtualAddress);
                var ilResult = IlBodyAnalyzer.Analyze(body, asm.Reader, ownerHandle, ownerStructuralKey, isStateMachine: false, baseTypeStructuralKey);
                foreach (var (token, depKind) in ilResult.References)
                {
                    MetadataTokenResolver.ResolveAndRecordIlToken(asm.Reader, ownerTypeId, token, depKind, loc ?? stats.PrimaryLocation, ctx);
                }

                contrib.ExtraComplexity += Math.Max(0, ilResult.CyclomaticComplexity - 1);
                contrib.IlReferences.AddRange(ilResult.References);
                contrib.LocalFields.UnionWith(ilResult.AccessedLocalFields);
                contrib.LocalMethods.UnionWith(ilResult.CalledLocalMethods);
            }
            catch
            {
                // Skip unreadable IL body
            }
        }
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

        foreach (var nestedHandle in ownerTd.GetNestedTypes())
        {
            var nestedTd = asm.Reader.GetTypeDefinition(nestedHandle);
            if (MetadataTypeClassifier.IsCompilerGeneratedHelperType(asm.Reader, nestedTd))
            {
                queue.Enqueue(nestedHandle);
            }
        }

        while (queue.Count > 0)
        {
            var helperHandle = queue.Dequeue();
            var helperTd = asm.Reader.GetTypeDefinition(helperHandle);
            var helperName = asm.Reader.GetString(helperTd.Name);
            var isAttributedStateMachine = attributedStateMachineTypes.Contains(helperName);
            var isStateMachineType = isAttributedStateMachine || helperName.Contains(">d__", StringComparison.Ordinal);
            var originMethodName = MetadataTypeClassifier.TryExtractOriginMethodName(helperName);

            foreach (var deeper in helperTd.GetNestedTypes())
            {
                var deeperTd = asm.Reader.GetTypeDefinition(deeper);
                if (MetadataTypeClassifier.IsCompilerGeneratedHelperType(asm.Reader, deeperTd))
                {
                    queue.Enqueue(deeper);
                }
            }

            foreach (var mh in helperTd.GetMethods())
            {
                var md = asm.Reader.GetMethodDefinition(mh);
                var mName = asm.Reader.GetString(md.Name);
                if (mName is ".ctor" or ".cctor" or "SetStateMachine")
                {
                    continue;
                }

                // On async/iterator/async-iterator state machines, only MoveNext contains the user's method body;
                // compiler-synthesized plumbing (MoveNextAsync, DisposeAsync, GetAsyncEnumerator, IValueTaskSource.*, etc.)
                // would otherwise severely inflate cyclomatic complexity.
                var isMoveNext = mName == "MoveNext" || mName.EndsWith(".MoveNext", StringComparison.Ordinal);
                if (isStateMachineType && !isMoveNext)
                {
                    continue;
                }

                var rawDocPath = MetadataTypeClassifier.TryGetMethodRawPdbDocumentPath(asm.PdbReader, mh);
                var isGeneratedHelperDoc = !ctx.Options.IncludeGeneratedCode &&
                    MetadataTypeClassifier.IsGeneratedPdbDocumentPath(rawDocPath, ctx.RootDir, ctx.GeneratedPathCache);
                if (isGeneratedHelperDoc)
                {
                    continue;
                }

                var effectiveOrigin = originMethodName ?? MetadataTypeClassifier.TryExtractOriginMethodName(mName);
                var (loc, lines) = MetadataTypeClassifier.TryGetMethodSourceLocation(asm.PdbReader, mh, ctx.RootDir);
                if (loc is not null)
                {
                    sourceDocuments.Add(loc.FilePath);
                    stats.RecordLocation(loc, lines);
                }

                if (md.RelativeVirtualAddress == 0)
                {
                    continue;
                }

                try
                {
                    var body = asm.PeReader.GetMethodBody(md.RelativeVirtualAddress);
                    var isStateMachine = isStateMachineType && isMoveNext;
                    var ilResult = IlBodyAnalyzer.Analyze(body, asm.Reader, ownerHandle, ownerStructuralKey, isStateMachine, baseTypeStructuralKey);

                    foreach (var (token, depKind) in ilResult.References)
                    {
                        MetadataTokenResolver.ResolveAndRecordIlToken(asm.Reader, ownerTypeId, token, depKind, loc ?? stats.PrimaryLocation, ctx);
                    }

                    if (isAttributedStateMachine)
                    {
                        if (!byStateMachineType.TryGetValue(helperName, out var smContrib))
                        {
                            smContrib = new FoldedMethodContribution();
                            byStateMachineType[helperName] = smContrib;
                        }
                        smContrib.ExtraComplexity += Math.Max(0, ilResult.CyclomaticComplexity - 1);
                        smContrib.Locations.Add((loc, lines));
                        smContrib.IlReferences.AddRange(ilResult.References);
                        smContrib.LocalFields.UnionWith(ilResult.AccessedLocalFields);
                        smContrib.LocalMethods.UnionWith(ilResult.CalledLocalMethods);
                    }
                    else if (!string.IsNullOrEmpty(effectiveOrigin))
                    {
                        if (!byOriginMethod.TryGetValue(effectiveOrigin, out var contrib))
                        {
                            contrib = new FoldedMethodContribution();
                            byOriginMethod[effectiveOrigin] = contrib;
                        }
                        contrib.ExtraComplexity += Math.Max(0, ilResult.CyclomaticComplexity - 1);
                        contrib.Locations.Add((loc, lines));
                        contrib.IlReferences.AddRange(ilResult.References);
                        contrib.LocalFields.UnionWith(ilResult.AccessedLocalFields);
                        contrib.LocalMethods.UnionWith(ilResult.CalledLocalMethods);
                    }
                    else
                    {
                        // Unattributed lambda (e.g. static <>c): fold extra CC into type total
                        var extra = Math.Max(0, ilResult.CyclomaticComplexity - 1);
                        stats.TotalCc += extra;
                        if (ilResult.CyclomaticComplexity > stats.MaxMethodCc)
                        {
                            stats.MaxMethodCc = ilResult.CyclomaticComplexity;
                        }
                    }
                }
                catch
                {
                    // Skip unreadable IL body
                }
            }
        }

        return byOriginMethod;
    }

}
