using System.Text.Json;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using ModelTypeKind = ArchLens.Model.TypeKind;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynGraphRazorEmitPhase
{
    internal static void Run(RoslynGraphExtractionState state)
    {
        // Pass 2c: Emit markup-only Razor (.razor) component nodes AND merge inline @code metrics/methods into hybrid (.razor + .razor.cs) partial types
        var existingTypeIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        if (state.AllRazorComponents.Count > 0)
        {
            IndexExistingTypeNodes(state.Nodes, existingTypeIndexById);
        }

        foreach (var comp in state.AllRazorComponents)
        {
            ProcessRazorComponent(comp, existingTypeIndexById, state);
        }
    }

    private static void IndexExistingTypeNodes(List<CodeNode> nodes, Dictionary<string, int> existingTypeIndexById)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Kind == NodeKind.Type)
            {
                existingTypeIndexById[nodes[i].Id] = i;
            }
        }
    }

    private static void ProcessRazorComponent(
        RazorComponentInfo comp,
        Dictionary<string, int> existingTypeIndexById,
        RoslynGraphExtractionState state)
    {
        var codeStats = RazorMetadataScanner.AnalyzeCodeBlocks(comp);
        var isHybrid = state.EmittedRoslynTypeIds.Contains(comp.TypeId);

        if (isHybrid)
        {
            if (existingTypeIndexById.TryGetValue(comp.TypeId, out var typeIdx))
            {
                MergeHybridRazorComponent(comp, codeStats, typeIdx, state);
            }
        }
        else
        {
            EmitMarkupOnlyRazorComponent(comp, codeStats, state);
        }

        if (state.Options.IncludeMethods && codeStats.Methods.Count > 0)
        {
            EmitRazorCodeMethods(comp, codeStats, state);
        }
    }

    private static void MergeHybridRazorComponent(
        RazorComponentInfo comp,
        RazorCodeAnalysisResult codeStats,
        int typeIdx,
        RoslynGraphExtractionState state)
    {
        var existing = state.Nodes[typeIdx];
        var mergedMeta = CloneMetadata(existing);
        ApplyHybridRoleFlags(mergedMeta, comp);
        ApplyHybridComplexityMetadata(mergedMeta, codeStats);
        MergeHybridMethodSummaries(mergedMeta, comp, codeStats);
        var (mergedLcom4, mergedClusters) = ResolveHybridLcom4(existing, comp, codeStats, state);
        ApplyLcom4Clusters(mergedMeta, mergedLcom4, mergedClusters);
        var effectiveLoc = ResolveHybridLocation(existing, comp);

        state.Nodes[typeIdx] = existing with
        {
            Location = effectiveLoc,
            LineCount = existing.LineCount + comp.LineCount,
            CyclomaticComplexity = existing.CyclomaticComplexity + codeStats.TotalCyclomatic,
            CognitiveComplexity = existing.CognitiveComplexity + codeStats.TotalCognitive,
            MemberCount = existing.MemberCount + codeStats.MemberCount,
            Lcom4 = mergedLcom4,
            Metadata = mergedMeta
        };
    }

    private static Dictionary<string, string> CloneMetadata(CodeNode node) =>
        node.Metadata is not null
            ? new Dictionary<string, string>(node.Metadata, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

    private static void ApplyHybridRoleFlags(Dictionary<string, string> mergedMeta, RazorComponentInfo comp)
    {
        mergedMeta[MetadataKeys.IsRazorComponent] = "true";
        if (comp.IsEntryPoint)
        {
            mergedMeta[MetadataKeys.IsUiEntryPoint] = "true";
        }
    }

    private static void ApplyHybridComplexityMetadata(
        Dictionary<string, string> mergedMeta,
        RazorCodeAnalysisResult codeStats)
    {
        var prevMaxCc = mergedMeta.TryGetValue(MetadataKeys.MaxMethodComplexity, out var rawMaxCc) && int.TryParse(rawMaxCc, out var pmc) ? pmc : 0;
        var prevMaxCog = mergedMeta.TryGetValue(MetadataKeys.MaxMethodCognitiveComplexity, out var rawMaxCog) && int.TryParse(rawMaxCog, out var pmcog) ? pmcog : 0;
        mergedMeta[MetadataKeys.MaxMethodComplexity] = Math.Max(prevMaxCc, codeStats.MaxMethodCyclomatic).ToString();
        mergedMeta[MetadataKeys.MaxMethodCognitiveComplexity] = Math.Max(prevMaxCog, codeStats.MaxMethodCognitive).ToString();
    }

    private static void MergeHybridMethodSummaries(
        Dictionary<string, string> mergedMeta,
        RazorComponentInfo comp,
        RazorCodeAnalysisResult codeStats)
    {
        if (codeStats.Methods.Count == 0)
        {
            return;
        }

        var mergedMethods = new List<MethodSummaryInfo>();
        AppendExistingMethodSummaries(mergedMeta, mergedMethods);
        var existingNames = mergedMethods.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var rm in codeStats.Methods)
        {
            if (!existingNames.Contains(rm.Name))
            {
                mergedMethods.Add(new MethodSummaryInfo(
                    rm.MethodId,
                    rm.Name,
                    rm.CyclomaticComplexity,
                    rm.CognitiveComplexity,
                    rm.LineCount,
                    new SourceLocation(comp.RelativePath, rm.StartLine, 1)));
            }
        }
        RoslynSymbolMetadataHelper.ApplyMethodSummaryMetadata(mergedMeta, mergedMethods);
    }

    private static void AppendExistingMethodSummaries(
        Dictionary<string, string> mergedMeta,
        List<MethodSummaryInfo> mergedMethods)
    {
        if (!mergedMeta.TryGetValue(MetadataKeys.TopMethods, out var rawExistingTop) ||
            string.IsNullOrWhiteSpace(rawExistingTop))
        {
            return;
        }
        try
        {
            var parsedExisting = JsonSerializer.Deserialize<List<MethodSummaryInfo>>(rawExistingTop);
            if (parsedExisting is not null) mergedMethods.AddRange(parsedExisting);
        }
        catch (Exception ex)
        {
            // Ignore malformed method summary metadata
            ArchLensDiagnostics.Report("razor", "Failed to parse existing method summary metadata.", ex);
        }
    }

    private static (int Lcom4, IReadOnlyList<IReadOnlyList<string>> Clusters) ResolveHybridLcom4(
        CodeNode existing,
        RazorComponentInfo comp,
        RazorCodeAnalysisResult codeStats,
        RoslynGraphExtractionState state)
    {
        if (state.RazorHybridTypeSymbols.TryGetValue(comp.TypeId, out var hybridInfo) &&
            (codeStats.InstanceMethodUses.Count > 0 || codeStats.FieldOrPropNames.Count > 0))
        {
            return Lcom4Calculator.CalculateWithRazorCodeBlockAndClusters(
                hybridInfo.Type, hybridInfo.GetModel, state.Options.IncludeGeneratedCode,
                codeStats.InstanceMethodUses, codeStats.FieldOrPropNames);
        }
        if (existing.Lcom4 == 0 && codeStats.Lcom4 > 0)
        {
            return (codeStats.Lcom4, codeStats.Lcom4Clusters ?? []);
        }
        return (existing.Lcom4, []);
    }

    private static void ApplyLcom4Clusters(
        Dictionary<string, string> mergedMeta,
        int mergedLcom4,
        IReadOnlyList<IReadOnlyList<string>> mergedClusters)
    {
        if (mergedLcom4 >= 2 && mergedClusters.Count >= 2)
        {
            mergedMeta[MetadataKeys.Lcom4Clusters] = JsonSerializer.Serialize(mergedClusters);
        }
        else if (mergedLcom4 < 2)
        {
            mergedMeta.Remove(MetadataKeys.Lcom4Clusters);
        }
    }

    private static SourceLocation? ResolveHybridLocation(CodeNode existing, RazorComponentInfo comp)
    {
        return existing.Location is { } exLoc && GeneratedCodeClassifier.IsRazorGeneratedFilePath(exLoc.FilePath)
            ? new SourceLocation(comp.RelativePath, 1, 1)
            : existing.Location;
    }

    private static void EmitMarkupOnlyRazorComponent(
        RazorComponentInfo comp,
        RazorCodeAnalysisResult codeStats,
        RoslynGraphExtractionState state)
    {
        if (state.NamespacesSeen.Add(comp.Namespace))
        {
            state.Nodes.Add(RoslynSymbolMetadataHelper.CreateNamespaceNode(comp.Namespace, comp.ProjectName));
        }

        var compMeta = BuildMarkupRazorMetadata(comp, codeStats, state);
        state.Nodes.Add(new CodeNode
        {
            Id = comp.TypeId,
            Name = comp.SimpleName,
            FullName = comp.TypeId,
            Kind = NodeKind.Type,
            ProjectName = comp.ProjectName,
            Namespace = comp.Namespace,
            TypeKind = ModelTypeKind.Class,
            Accessibility = AccessibilityKind.Public,
            IsAbstract = false,
            IsStatic = false,
            Location = new SourceLocation(comp.RelativePath, 1, 1),
            LineCount = comp.LineCount,
            CyclomaticComplexity = codeStats.TotalCyclomatic,
            MemberCount = codeStats.MemberCount,
            Metadata = compMeta,
            CognitiveComplexity = codeStats.TotalCognitive,
            Lcom4 = codeStats.Lcom4
        });
    }

    private static Dictionary<string, string> BuildMarkupRazorMetadata(
        RazorComponentInfo comp,
        RazorCodeAnalysisResult codeStats,
        RoslynGraphExtractionState state)
    {
        var compMeta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.OutputKind] = comp.OutputKind,
            [MetadataKeys.IsRazorComponent] = "true",
            [MetadataKeys.BaseTypes] = "Microsoft.AspNetCore.Components.ComponentBase",
            [MetadataKeys.MaxMethodComplexity] = codeStats.MaxMethodCyclomatic.ToString(),
            [MetadataKeys.MaxMethodCognitiveComplexity] = codeStats.MaxMethodCognitive.ToString()
        };
        if (codeStats.Lcom4 >= 2 && codeStats.Lcom4Clusters is { Count: >= 2 })
        {
            compMeta[MetadataKeys.Lcom4Clusters] = JsonSerializer.Serialize(codeStats.Lcom4Clusters);
        }
        if (codeStats.Methods.Count > 0)
        {
            var razorSummaries = codeStats.Methods
                .Select(rm => new MethodSummaryInfo(
                    rm.MethodId,
                    rm.Name,
                    rm.CyclomaticComplexity,
                    rm.CognitiveComplexity,
                    rm.LineCount,
                    new SourceLocation(comp.RelativePath, rm.StartLine, 1)))
                .ToList();
            RoslynSymbolMetadataHelper.ApplyMethodSummaryMetadata(compMeta, razorSummaries);
        }
        if (comp.IsEntryPoint)
        {
            compMeta[MetadataKeys.IsUiEntryPoint] = "true";
        }
        if (state.DirectTestProjects.Contains(comp.ProjectName)) compMeta[MetadataKeys.IsTestProject] = "true";
        if (state.TestSupportProjects.Contains(comp.ProjectName)) compMeta[MetadataKeys.IsTestSupportProject] = "true";
        if (state.ReusableLibraryProjects.Contains(comp.ProjectName)) compMeta[MetadataKeys.IsReusableLibrary] = "true";
        return compMeta;
    }

    private static void EmitRazorCodeMethods(
        RazorComponentInfo comp,
        RazorCodeAnalysisResult codeStats,
        RoslynGraphExtractionState state)
    {
        var emittedMethodIds = new HashSet<string>(StringComparer.Ordinal);
        var razorMethodIdsByName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        IndexExistingRazorMethods(comp, state.Nodes, emittedMethodIds, razorMethodIdsByName);

        var newlyAddedMethods = new List<RazorCodeMethodInfo>();
        foreach (var rm in codeStats.Methods)
        {
            if (!emittedMethodIds.Add(rm.MethodId))
            {
                continue;
            }
            state.KnownMethodIds.Add(rm.MethodId);
            newlyAddedMethods.Add(rm);
            AddMethodIdByName(razorMethodIdsByName, rm.Name, rm.MethodId);

            var mMeta = BuildRazorMethodMetadata(comp, rm, codeStats, state);
            state.Nodes.Add(new CodeNode
            {
                Id = rm.MethodId,
                Name = rm.Name,
                FullName = rm.MethodId,
                Kind = NodeKind.Method,
                ProjectName = comp.ProjectName,
                Namespace = comp.Namespace,
                Accessibility = rm.Accessibility,
                IsAbstract = false,
                IsStatic = rm.IsStatic,
                Location = new SourceLocation(comp.RelativePath, rm.StartLine, 1),
                LineCount = rm.LineCount,
                CyclomaticComplexity = rm.CyclomaticComplexity,
                Metadata = mMeta,
                CognitiveComplexity = rm.CognitiveComplexity,
                ContainingTypeId = comp.TypeId
            });
        }

        // Wire intra-@code calls (and @code -> .razor.cs calls) so helpers called by live @code methods stay reachable
        WireIntraRazorCodeCalls(newlyAddedMethods, razorMethodIdsByName, comp.RelativePath, state.EdgeAggregator);
    }

    private static void IndexExistingRazorMethods(
        RazorComponentInfo comp,
        List<CodeNode> nodes,
        HashSet<string> emittedMethodIds,
        Dictionary<string, List<string>> razorMethodIdsByName)
    {
        foreach (var existingNode in nodes)
        {
            if (existingNode.Kind == NodeKind.Method &&
                string.Equals(existingNode.ContainingTypeId, comp.TypeId, StringComparison.Ordinal))
            {
                emittedMethodIds.Add(existingNode.Id);
                AddMethodIdByName(razorMethodIdsByName, existingNode.Name, existingNode.Id);
            }
        }
    }

    private static void AddMethodIdByName(
        Dictionary<string, List<string>> razorMethodIdsByName,
        string methodName,
        string methodId)
    {
        if (!razorMethodIdsByName.TryGetValue(methodName, out var list))
        {
            list = [];
            razorMethodIdsByName[methodName] = list;
        }
        list.Add(methodId);
    }

    private static Dictionary<string, string> BuildRazorMethodMetadata(
        RazorComponentInfo comp,
        RazorCodeMethodInfo rm,
        RazorCodeAnalysisResult codeStats,
        RoslynGraphExtractionState state)
    {
        var mMeta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.ContainingType] = comp.TypeId,
            [MetadataKeys.MethodKind] = "Ordinary",
            [MetadataKeys.OutputKind] = comp.OutputKind
        };
        if (state.ReusableLibraryProjects.Contains(comp.ProjectName))
        {
            mMeta[MetadataKeys.IsReusableLibrary] = "true";
        }
        if (rm.IsOverride || rm.IsBlazorLifecycle)
        {
            mMeta[MetadataKeys.IsOverride] = "true";
        }

        var extraCallers = new HashSet<string>(StringComparer.Ordinal);
        if (codeStats.CalledFromPropertiesAndFields.Contains(rm.Name))
        {
            extraCallers.Add(comp.TypeId);
            mMeta[MetadataKeys.CalledFromMemberBody] = "true";
        }
        if (state.RazorMethodCallersFromRoslyn.TryGetValue((comp.TypeId, rm.Name), out var roslynCallers))
        {
            extraCallers.UnionWith(roslynCallers);
        }
        if (extraCallers.Count > 0)
        {
            mMeta[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", extraCallers);
        }
        return mMeta;
    }

    private static void WireIntraRazorCodeCalls(
        List<RazorCodeMethodInfo> newlyAddedMethods,
        Dictionary<string, List<string>> razorMethodIdsByName,
        string relativePath,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator)
    {
        foreach (var rm in newlyAddedMethods)
        {
            foreach (var callee in rm.CalledMethodNames)
            {
                if (!razorMethodIdsByName.TryGetValue(callee, out var targets))
                {
                    continue;
                }
                foreach (var targetId in targets)
                {
                    if (!string.Equals(targetId, rm.MethodId, StringComparison.Ordinal))
                    {
                        SymbolDependencyExtractor.AddEdge(
                            edgeAggregator, rm.MethodId, targetId, DependencyKind.MethodCall,
                            new SourceLocation(relativePath, rm.StartLine, 1));
                    }
                }
            }
        }
    }
}
