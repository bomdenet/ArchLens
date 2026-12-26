using System.Text.RegularExpressions;
using ArchLens.Model;

namespace ArchLens.Analysis;

public static partial class PublicApiDiffAnalyzer
{
    public static IReadOnlyList<PublicApiBreakingChange> Diff(
        CodeGraph baseline,
        CodeGraph current,
        bool excludeDegradedProjects = true)
    {
        if (baseline.Nodes.Count == 0 && current.Nodes.Count > 0)
        {
            return [];
        }

        var excludedProjects = excludeDegradedProjects ? CollectDegradedProjects(baseline, current) : [];
        var baseTypes = IndexTypes(baseline, excludedProjects);
        var currTypes = IndexTypes(current, excludedProjects);
        var changes = new List<PublicApiBreakingChange>();

        CompareTypes(baseTypes, currTypes, changes);

        if (baseline.MethodsIncluded && current.MethodsIncluded)
        {
            CompareMembers(baseline, current, baseTypes, currTypes, excludedProjects, changes);
        }

        return changes
            .OrderBy(c => c.Scope)
            .ThenBy(c => c.Symbol, StringComparer.Ordinal)
            .ThenBy(c => c.Kind)
            .ToList();
    }

    private static HashSet<string> CollectDegradedProjects(CodeGraph baseline, CodeGraph current)
    {
        var degraded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (baseline.LoadStatus is { Degraded: true, DegradedProjects: { Count: > 0 } bDeg })
        {
            degraded.UnionWith(bDeg);
        }
        if (current.LoadStatus is { Degraded: true, DegradedProjects: { Count: > 0 } cDeg })
        {
            degraded.UnionWith(cDeg);
        }
        return degraded;
    }

    private static Dictionary<string, CodeNode> IndexTypes(CodeGraph graph, HashSet<string> excludedProjects)
    {
        var result = new Dictionary<string, CodeNode>(StringComparer.Ordinal);
        foreach (var node in graph.GetNodes(NodeKind.Type))
        {
            if (node.IsSynthetic || node.IsTestProject || excludedProjects.Contains(node.ProjectName))
            {
                continue;
            }
            result.TryAdd(node.Id, node);
        }
        return result;
    }

    private static bool IsExposedMemberAccessibility(AccessibilityKind accessibility) =>
        accessibility is AccessibilityKind.Public or AccessibilityKind.Protected or AccessibilityKind.ProtectedInternal;

    private static void CompareTypes(
        Dictionary<string, CodeNode> baseTypes,
        Dictionary<string, CodeNode> currTypes,
        List<PublicApiBreakingChange> changes)
    {
        foreach (var baseType in baseTypes.Values)
        {
            if (baseType.Accessibility != AccessibilityKind.Public)
            {
                continue;
            }

            if (!currTypes.TryGetValue(baseType.Id, out var currType))
            {
                changes.Add(new PublicApiBreakingChange(
                    ApiBreakingChangeKind.RemovedType,
                    NodeKind.Type,
                    baseType.FullName,
                    $"Public type '{baseType.FullName}' was removed.",
                    PreviousAccessibility: baseType.Accessibility,
                    ProjectName: baseType.ProjectName,
                    Location: baseType.Location));
                continue;
            }

            CompareTypeContract(baseType, currType, changes);
        }
    }

    private static void CompareTypeContract(
        CodeNode baseType,
        CodeNode currType,
        List<PublicApiBreakingChange> changes)
    {
        if (currType.Accessibility < baseType.Accessibility)
        {
            changes.Add(new PublicApiBreakingChange(
                ApiBreakingChangeKind.AccessibilityNarrowed,
                NodeKind.Type,
                baseType.FullName,
                $"Type '{baseType.FullName}' accessibility narrowed from {baseType.Accessibility} to {currType.Accessibility}.",
                PreviousAccessibility: baseType.Accessibility,
                CurrentAccessibility: currType.Accessibility,
                ProjectName: currType.ProjectName,
                Location: currType.Location));
        }

        if (baseType.TypeKind.HasValue && currType.TypeKind.HasValue && baseType.TypeKind != currType.TypeKind)
        {
            changes.Add(new PublicApiBreakingChange(
                ApiBreakingChangeKind.KindChanged,
                NodeKind.Type,
                baseType.FullName,
                $"Type '{baseType.FullName}' changed kind from {baseType.TypeKind} to {currType.TypeKind}.",
                PreviousSignature: baseType.TypeKind.ToString(),
                CurrentSignature: currType.TypeKind.ToString(),
                ProjectName: currType.ProjectName,
                Location: currType.Location));
        }

        CompareModifiers(NodeKind.Type, baseType, currType, changes);
    }

    private static void CompareMembers(
        CodeGraph baseline,
        CodeGraph current,
        Dictionary<string, CodeNode> baseTypes,
        Dictionary<string, CodeNode> currTypes,
        HashSet<string> excludedProjects,
        List<PublicApiBreakingChange> changes)
    {
        var baseExposedMembers = CollectExposedMembers(baseline, baseTypes, excludedProjects);
        var currAllMembers = CollectMembersOnTypes(current, currTypes, excludedProjects);
        var unmatchedBaseByKey = new Dictionary<(string TypeId, string Name), List<CodeNode>>();
        var baseMemberIds = new HashSet<string>(baseExposedMembers.Keys, StringComparer.Ordinal);

        foreach (var baseMember in baseExposedMembers.Values)
        {
            if (currAllMembers.TryGetValue(baseMember.Id, out var currMember))
            {
                CompareMemberContract(baseMember, currMember, changes);
                continue;
            }

            // Skip member removal if the entire owning type was already reported as removed.
            if (!currTypes.ContainsKey(baseMember.ContainingTypeId!))
            {
                continue;
            }

            var groupKey = (baseMember.ContainingTypeId!, baseMember.Name);
            if (!unmatchedBaseByKey.TryGetValue(groupKey, out var list))
            {
                list = [];
                unmatchedBaseByKey[groupKey] = list;
            }
            list.Add(baseMember);
        }

        var newExposedByKey = GroupNewExposedMembers(currAllMembers, currTypes, baseMemberIds);
        ClassifyRemovedOrChangedMembers(unmatchedBaseByKey, newExposedByKey, changes);
    }

    private static Dictionary<string, CodeNode> CollectExposedMembers(
        CodeGraph graph,
        Dictionary<string, CodeNode> types,
        HashSet<string> excludedProjects)
    {
        var result = new Dictionary<string, CodeNode>(StringComparer.Ordinal);
        foreach (var member in graph.GetNodes(NodeKind.Method))
        {
            if (ShouldIgnoreMember(member, types, excludedProjects) ||
                !IsExposedMemberAccessibility(member.Accessibility))
            {
                continue;
            }

            var owner = types[member.ContainingTypeId!];
            if (owner.Accessibility == AccessibilityKind.Public)
            {
                result.TryAdd(member.Id, member);
            }
        }
        return result;
    }

    private static Dictionary<string, CodeNode> CollectMembersOnTypes(
        CodeGraph graph,
        Dictionary<string, CodeNode> types,
        HashSet<string> excludedProjects)
    {
        var result = new Dictionary<string, CodeNode>(StringComparer.Ordinal);
        foreach (var member in graph.GetNodes(NodeKind.Method))
        {
            if (!ShouldIgnoreMember(member, types, excludedProjects))
            {
                result.TryAdd(member.Id, member);
            }
        }
        return result;
    }

    private static bool ShouldIgnoreMember(
        CodeNode member,
        Dictionary<string, CodeNode> types,
        HashSet<string> excludedProjects)
    {
        if (member.IsSynthetic ||
            member.IsCompilerSynthesizedCtor ||
            member.Name == ".cctor" ||
            string.IsNullOrEmpty(member.ContainingTypeId) ||
            excludedProjects.Contains(member.ProjectName))
        {
            return true;
        }
        return !types.ContainsKey(member.ContainingTypeId);
    }

    private static Dictionary<(string TypeId, string Name), List<CodeNode>> GroupNewExposedMembers(
        Dictionary<string, CodeNode> currAllMembers,
        Dictionary<string, CodeNode> currTypes,
        HashSet<string> baseMemberIds)
    {
        var grouped = new Dictionary<(string TypeId, string Name), List<CodeNode>>();
        foreach (var currMember in currAllMembers.Values)
        {
            if (baseMemberIds.Contains(currMember.Id) ||
                !IsExposedMemberAccessibility(currMember.Accessibility) ||
                currTypes[currMember.ContainingTypeId!].Accessibility != AccessibilityKind.Public)
            {
                continue;
            }

            var groupKey = (currMember.ContainingTypeId!, currMember.Name);
            if (!grouped.TryGetValue(groupKey, out var list))
            {
                list = [];
                grouped[groupKey] = list;
            }
            list.Add(currMember);
        }
        return grouped;
    }

    private static void ClassifyRemovedOrChangedMembers(
        Dictionary<(string TypeId, string Name), List<CodeNode>> unmatchedBaseByKey,
        Dictionary<(string TypeId, string Name), List<CodeNode>> newExposedByKey,
        List<PublicApiBreakingChange> changes)
    {
        foreach (var (key, removedMembers) in unmatchedBaseByKey)
        {
            newExposedByKey.TryGetValue(key, out var addedCandidates);
            var isSignatureChangePair = addedCandidates is { Count: 1 } && removedMembers.Count == 1;

            foreach (var removed in removedMembers)
            {
                if (isSignatureChangePair)
                {
                    var replacement = addedCandidates![0];
                    var prevSig = FormatMemberSignature(removed);
                    var currSig = FormatMemberSignature(replacement);
                    changes.Add(new PublicApiBreakingChange(
                        ApiBreakingChangeKind.SignatureChanged,
                        NodeKind.Method,
                        removed.FullName,
                        $"Public member '{removed.Name}' changed signature from '{prevSig}' to '{currSig}'.",
                        PreviousAccessibility: removed.Accessibility,
                        CurrentAccessibility: replacement.Accessibility,
                        PreviousSignature: prevSig,
                        CurrentSignature: currSig,
                        ProjectName: replacement.ProjectName,
                        Location: replacement.Location ?? removed.Location));
                }
                else
                {
                    changes.Add(new PublicApiBreakingChange(
                        ApiBreakingChangeKind.RemovedMember,
                        NodeKind.Method,
                        removed.FullName,
                        $"Public member '{removed.FullName}' was removed.",
                        PreviousAccessibility: removed.Accessibility,
                        PreviousSignature: FormatMemberSignature(removed),
                        ProjectName: removed.ProjectName,
                        Location: removed.Location));
                }
            }
        }
    }

    private static bool IsAccessibilityNarrowed(AccessibilityKind previous, AccessibilityKind current) => previous switch
    {
        AccessibilityKind.Public => current != AccessibilityKind.Public,
        AccessibilityKind.ProtectedInternal => current is not (AccessibilityKind.Public or AccessibilityKind.ProtectedInternal),
        AccessibilityKind.Protected => current is not (AccessibilityKind.Public or AccessibilityKind.ProtectedInternal or AccessibilityKind.Protected),
        _ => current < previous
    };

    private static void CompareMemberContract(
        CodeNode baseMember,
        CodeNode currMember,
        List<PublicApiBreakingChange> changes)
    {
        if (IsAccessibilityNarrowed(baseMember.Accessibility, currMember.Accessibility))
        {
            changes.Add(new PublicApiBreakingChange(
                ApiBreakingChangeKind.AccessibilityNarrowed,
                NodeKind.Method,
                baseMember.FullName,
                $"Member '{baseMember.FullName}' accessibility narrowed from {baseMember.Accessibility} to {currMember.Accessibility}.",
                PreviousAccessibility: baseMember.Accessibility,
                CurrentAccessibility: currMember.Accessibility,
                ProjectName: currMember.ProjectName,
                Location: currMember.Location));
        }

        var baseReturn = NormalizeReturnType(baseMember.GetMetadataValue(MetadataKeys.ReturnType));
        var currReturn = NormalizeReturnType(currMember.GetMetadataValue(MetadataKeys.ReturnType));
        if (baseReturn is not null && currReturn is not null && !string.Equals(baseReturn, currReturn, StringComparison.Ordinal))
        {
            var prevSig = FormatMemberSignature(baseMember);
            var currSig = FormatMemberSignature(currMember);
            changes.Add(new PublicApiBreakingChange(
                ApiBreakingChangeKind.SignatureChanged,
                NodeKind.Method,
                baseMember.FullName,
                $"Member '{baseMember.FullName}' changed return type from '{baseReturn}' to '{currReturn}'.",
                PreviousSignature: prevSig,
                CurrentSignature: currSig,
                ProjectName: currMember.ProjectName,
                Location: currMember.Location));
        }

        CompareModifiers(NodeKind.Method, baseMember, currMember, changes);
    }

    private static void CompareModifiers(
        NodeKind scope,
        CodeNode baseline,
        CodeNode current,
        List<PublicApiBreakingChange> changes)
    {
        if (!baseline.IsAbstract && current.IsAbstract)
        {
            changes.Add(new PublicApiBreakingChange(
                ApiBreakingChangeKind.BecameAbstract,
                scope,
                baseline.FullName,
                $"{scope} '{baseline.FullName}' became abstract.",
                ProjectName: current.ProjectName,
                Location: current.Location));
        }

        if (!baseline.IsStatic && current.IsStatic)
        {
            changes.Add(new PublicApiBreakingChange(
                ApiBreakingChangeKind.BecameStatic,
                scope,
                baseline.FullName,
                $"{scope} '{baseline.FullName}' became static.",
                ProjectName: current.ProjectName,
                Location: current.Location));
        }
        else if (baseline.IsStatic && !current.IsStatic)
        {
            changes.Add(new PublicApiBreakingChange(
                ApiBreakingChangeKind.RemovedStatic,
                scope,
                baseline.FullName,
                $"{scope} '{baseline.FullName}' is no longer static.",
                ProjectName: current.ProjectName,
                Location: current.Location));
        }
    }

    private static string FormatMemberSignature(CodeNode member)
    {
        var ret = member.GetMetadataValue(MetadataKeys.ReturnType);
        return string.IsNullOrWhiteSpace(ret) ? member.FullName : $"{ret} {member.FullName}";
    }

    private static readonly Dictionary<string, string> PrimitiveTypeAliases = new(StringComparer.Ordinal)
    {
        ["System.Void"] = "void",
        ["System.Object"] = "object",
        ["System.String"] = "string",
        ["System.Boolean"] = "bool",
        ["System.Byte"] = "byte",
        ["System.SByte"] = "sbyte",
        ["System.Char"] = "char",
        ["System.Int16"] = "short",
        ["System.UInt16"] = "ushort",
        ["System.Int32"] = "int",
        ["System.UInt32"] = "uint",
        ["System.Int64"] = "long",
        ["System.UInt64"] = "ulong",
        ["System.Single"] = "float",
        ["System.Double"] = "double",
        ["System.Decimal"] = "decimal",
        ["System.IntPtr"] = "nint",
        ["System.UIntPtr"] = "nuint"
    };

    [GeneratedRegex(@"\bSystem\.(?:Void|Object|String|Boolean|Byte|SByte|Char|Int16|UInt16|Int32|UInt32|Int64|UInt64|Single|Double|Decimal|IntPtr|UIntPtr)\b", RegexOptions.CultureInvariant)]
    private static partial Regex PrimitiveAliasRegex();

    private static string? NormalizeReturnType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        return PrimitiveAliasRegex().Replace(trimmed, static m => PrimitiveTypeAliases[m.Value]);
    }
}
