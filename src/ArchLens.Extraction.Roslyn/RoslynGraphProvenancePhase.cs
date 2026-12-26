using ArchLens.Model;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynGraphProvenancePhase
{
    internal static void Run(RoslynGraphExtractionState state)
    {
        // Apply cross-project provenance metadata across all nodes (including preserved nodes during incremental runs)
        if (!HasProvenance(state))
        {
            return;
        }

        for (var i = 0; i < state.Nodes.Count; i++)
        {
            var existing = state.Nodes[i];
            var mergedMeta = MergeNodeProvenance(existing, state);
            if (mergedMeta is not null)
            {
                state.Nodes[i] = existing with { Metadata = mergedMeta };
            }
        }
    }

    private static bool HasProvenance(RoslynGraphExtractionState state) =>
        state.AssemblyAttrProjectsByTarget.Count > 0 ||
        state.MinimalApiProjectsByTarget.Count > 0 ||
        state.CalledFromMemberBodyByTarget.Count > 0 ||
        state.GeneratedCalledMethodProjects.Count > 0 ||
        state.GeneratedCalledTypeProjects.Count > 0 ||
        state.RazorReferencedByGeneratorProjects.Count > 0;

    private static Dictionary<string, string>? MergeNodeProvenance(
        CodeNode existing,
        RoslynGraphExtractionState state)
    {
        Dictionary<string, string>? mergedMeta = null;
        Dictionary<string, string> EnsureMeta() => mergedMeta ??= existing.Metadata is not null
            ? new Dictionary<string, string>(existing.Metadata, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        var rawId = existing.Id.Contains("::", StringComparison.Ordinal)
            ? existing.Id[(existing.Id.IndexOf("::", StringComparison.Ordinal) + 2)..]
            : existing.Id;

        if (existing.Kind == NodeKind.Type)
        {
            MergeTypeProvenance(existing, rawId, state, EnsureMeta);
        }
        else if (existing.Kind == NodeKind.Method)
        {
            MergeMethodProvenance(existing, rawId, state, EnsureMeta);
        }
        return mergedMeta;
    }

    private static void MergeTypeProvenance(
        CodeNode node,
        string rawId,
        RoslynGraphExtractionState state,
        Func<Dictionary<string, string>> ensureMeta)
    {
        MergeByProjectFlag(
            node, rawId, state.AssemblyAttrProjectsByTarget,
            MetadataKeys.ReferencedByAssemblyAttribute, "referencedByAssemblyAttributeBy", ensureMeta);
        MergeByProjectFlag(
            node, rawId, state.MinimalApiProjectsByTarget,
            MetadataKeys.IsMinimalApiHandler, "isMinimalApiHandlerBy", ensureMeta);
        MergeByProjectFlag(
            node, rawId, state.GeneratedCalledTypeProjects,
            MetadataKeys.CalledByGeneratedCode, "calledByGeneratedCodeBy", ensureMeta);
        MergeByProjectFlag(
            node, rawId, state.RazorReferencedByGeneratorProjects,
            MetadataKeys.ReferencedByRazorView, "referencedByRazorViewBy", ensureMeta);
    }

    private static void MergeMethodProvenance(
        CodeNode node,
        string rawId,
        RoslynGraphExtractionState state,
        Func<Dictionary<string, string>> ensureMeta)
    {
        MergeByProjectFlag(
            node, rawId, state.MinimalApiProjectsByTarget,
            MetadataKeys.IsMinimalApiHandler, "isMinimalApiHandlerBy", ensureMeta);
        MergeByProjectFlag(
            node, rawId, state.GeneratedCalledMethodProjects,
            MetadataKeys.CalledByGeneratedCode, "calledByGeneratedCodeBy", ensureMeta);
        MergeCalledFromMemberBodyProvenance(node, rawId, state, ensureMeta);
    }

    private static void MergeByProjectFlag(
        CodeNode node,
        string rawId,
        Dictionary<string, HashSet<string>> projectsByTarget,
        string flagKey,
        string byKey,
        Func<Dictionary<string, string>> ensureMeta)
    {
        if (projectsByTarget.TryGetValue(node.Id, out var projects) ||
            projectsByTarget.TryGetValue(rawId, out projects))
        {
            MergeProvenance(ensureMeta(), flagKey, byKey, projects);
        }
    }

    private static void MergeProvenance(
        Dictionary<string, string> meta,
        string flagKey,
        string byKey,
        IEnumerable<string> sources)
    {
        var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (meta.TryGetValue(byKey, out var existing) && !string.IsNullOrWhiteSpace(existing))
        {
            foreach (var part in existing.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                merged.Add(part);
            }
        }
        foreach (var s in sources) merged.Add(s);
        if (merged.Count > 0)
        {
            meta[flagKey] = "true";
            meta[byKey] = string.Join(";", merged.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        }
    }

    private static void MergeCalledFromMemberBodyProvenance(
        CodeNode node,
        string rawId,
        RoslynGraphExtractionState state,
        Func<Dictionary<string, string>> ensureMeta)
    {
        if (!state.CalledFromMemberBodyByTarget.TryGetValue(node.Id, out var bodyCallers) &&
            !state.CalledFromMemberBodyByTarget.TryGetValue(rawId, out bodyCallers))
        {
            return;
        }
        var meta = ensureMeta();
        var combined = new HashSet<string>(StringComparer.Ordinal);
        if (meta.TryGetValue(MetadataKeys.CalledFromMemberBodyBy, out var prev) && !string.IsNullOrWhiteSpace(prev))
        {
            foreach (var p in prev.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                combined.Add(p);
            }
        }
        combined.UnionWith(bodyCallers);
        meta[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", combined);
        if (node.ContainingTypeId is not null && combined.Contains(node.ContainingTypeId))
        {
            meta[MetadataKeys.CalledFromMemberBody] = "true";
        }
    }
}
