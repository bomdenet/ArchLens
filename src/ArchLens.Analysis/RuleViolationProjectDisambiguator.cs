using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class RuleViolationProjectDisambiguator
{
    public static void DisambiguateDuplicateProjectViolations(
        CodeGraph graph,
        List<RuleViolation> violations,
        List<AcknowledgedRuleViolation> acknowledgedViolations)
    {
        if (violations.Count == 0 && acknowledgedViolations.Count == 0)
        {
            return;
        }

        var duplicateTypeFullNames = FindDuplicateFullNamesAcrossProjects(graph, NodeKind.Type);
        var duplicateMethodFullNames = FindDuplicateFullNamesAcrossProjects(graph, NodeKind.Method);
        if (duplicateTypeFullNames.Count == 0 && duplicateMethodFullNames.Count == 0)
        {
            return;
        }

        for (var i = 0; i < violations.Count; i++)
        {
            violations[i] = DisambiguateOne(graph, violations[i], duplicateTypeFullNames, duplicateMethodFullNames);
        }

        for (var i = 0; i < acknowledgedViolations.Count; i++)
        {
            acknowledgedViolations[i] = DisambiguateAcknowledged(
                graph,
                acknowledgedViolations[i],
                duplicateTypeFullNames,
                duplicateMethodFullNames);
        }
    }

    private static AcknowledgedRuleViolation DisambiguateAcknowledged(
        CodeGraph graph,
        AcknowledgedRuleViolation acknowledgement,
        HashSet<string> duplicateTypeFullNames,
        HashSet<string> duplicateMethodFullNames)
    {
        var updatedViolation = DisambiguateOne(
            graph,
            acknowledgement.Violation,
            duplicateTypeFullNames,
            duplicateMethodFullNames);
        var fromNode = !string.IsNullOrWhiteSpace(acknowledgement.Violation.NodeId)
            ? graph.FindNode(acknowledgement.Violation.NodeId)
            : null;
        var updatedSymbol = IsDuplicateNode(fromNode, duplicateTypeFullNames, duplicateMethodFullNames)
            ? Qualify(fromNode!)
            : acknowledgement.Symbol;
        if (!ReferenceEquals(updatedViolation, acknowledgement.Violation) ||
            !string.Equals(updatedSymbol, acknowledgement.Symbol, StringComparison.Ordinal))
        {
            return acknowledgement with { Violation = updatedViolation, Symbol = updatedSymbol };
        }
        return acknowledgement;
    }

    private static RuleViolation DisambiguateOne(
        CodeGraph graph,
        RuleViolation violation,
        HashSet<string> duplicateTypeFullNames,
        HashSet<string> duplicateMethodFullNames)
    {
        if (IsAnalyzerViolation(violation))
        {
            return violation;
        }

        var fromNode = !string.IsNullOrWhiteSpace(violation.NodeId) ? graph.FindNode(violation.NodeId) : null;
        var toNode = !string.IsNullOrWhiteSpace(violation.TargetNodeId) ? graph.FindNode(violation.TargetNodeId) : null;
        var dupFrom = IsDuplicateNode(fromNode, duplicateTypeFullNames, duplicateMethodFullNames);
        var dupTo = IsDuplicateNode(toNode, duplicateTypeFullNames, duplicateMethodFullNames);
        if (!dupFrom && !dupTo)
        {
            return violation;
        }

        var newNodeId = violation.NodeId;
        var newTargetNodeId = violation.TargetNodeId;
        var newMessage = violation.Message;
        var searchFrom = 0;

        if (dupFrom)
        {
            var qualifiedFrom = Qualify(fromNode!);
            newNodeId = ReplaceNodeIdIfMatches(newNodeId!, fromNode!.FullName, qualifiedFrom);
            newMessage = ReplaceFromMessage(newMessage, fromNode.FullName, qualifiedFrom, ref searchFrom);
        }

        if (dupTo)
        {
            var qualifiedTo = Qualify(toNode!);
            newTargetNodeId = ReplaceNodeIdIfMatches(newTargetNodeId!, toNode!.FullName, qualifiedTo);
            newMessage = ReplaceToMessage(newMessage, toNode, qualifiedTo, dupFrom, fromNode, ref searchFrom);
        }

        var newDetails = AddProjectDetailIfNeeded(violation.Details, dupFrom, fromNode);
        return violation with
        {
            NodeId = newNodeId,
            TargetNodeId = newTargetNodeId,
            Message = newMessage,
            Details = newDetails
        };
    }

    private static bool IsAnalyzerViolation(RuleViolation violation) =>
        violation.Details is not null &&
        violation.Details.TryGetValue("source", out var source) &&
        source == "analyzer";

    private static bool IsDuplicateNode(
        CodeNode? node,
        HashSet<string> duplicateTypeFullNames,
        HashSet<string> duplicateMethodFullNames) =>
        node is not null &&
        !string.IsNullOrWhiteSpace(node.ProjectName) &&
        ((node.Kind == NodeKind.Type && duplicateTypeFullNames.Contains(node.FullName)) ||
         (node.Kind == NodeKind.Method && duplicateMethodFullNames.Contains(node.FullName)));

    private static string Qualify(CodeNode node) =>
        node.FullName.StartsWith(node.ProjectName + "::", StringComparison.Ordinal)
            ? node.FullName
            : $"{node.ProjectName}::{node.FullName}";

    private static string ReplaceNodeIdIfMatches(string nodeId, string rawName, string qualifiedName) =>
        string.Equals(nodeId, rawName, StringComparison.Ordinal) ? qualifiedName : nodeId;

    private static string ReplaceFromMessage(
        string message,
        string rawName,
        string qualifiedName,
        ref int searchFrom)
    {
        if (!message.Contains($"'{qualifiedName}'", StringComparison.Ordinal))
        {
            return ReplaceFirstQuoted(message, rawName, qualifiedName, searchFrom, out searchFrom);
        }
        return message;
    }

    private static string ReplaceToMessage(
        string message,
        CodeNode toNode,
        string qualifiedTo,
        bool dupFrom,
        CodeNode? fromNode,
        ref int searchFrom)
    {
        if (!message.Contains($"'{qualifiedTo}'", StringComparison.Ordinal) ||
            (dupFrom && string.Equals(fromNode!.FullName, toNode.FullName, StringComparison.Ordinal)))
        {
            return ReplaceFirstQuoted(message, toNode.FullName, qualifiedTo, searchFrom, out _);
        }
        return message;
    }

    private static IReadOnlyDictionary<string, string>? AddProjectDetailIfNeeded(
        IReadOnlyDictionary<string, string>? details,
        bool dupFrom,
        CodeNode? fromNode)
    {
        if (!dupFrom || (details is not null && details.ContainsKey("project")))
        {
            return details;
        }

        var copy = details is not null
            ? new Dictionary<string, string>(details, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        copy["project"] = fromNode!.ProjectName;
        return copy;
    }

    private static string ReplaceFirstQuoted(string message, string rawName, string qualifiedName, int startIndex, out int afterIndex)
    {
        var token = $"'{rawName}'";
        var idx = message.IndexOf(token, startIndex, StringComparison.Ordinal);
        if (idx < 0)
        {
            afterIndex = startIndex;
            return message;
        }
        var replacement = $"'{qualifiedName}'";
        afterIndex = idx + replacement.Length;
        return string.Concat(message.AsSpan(0, idx), replacement, message.AsSpan(idx + token.Length));
    }

    private static HashSet<string> FindDuplicateFullNamesAcrossProjects(CodeGraph graph, NodeKind kind)
    {
        var firstProjectByFullName = new Dictionary<string, string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in graph.GetNodes(kind))
        {
            if (string.IsNullOrWhiteSpace(node.ProjectName))
            {
                continue;
            }
            if (!firstProjectByFullName.TryGetValue(node.FullName, out var firstProject))
            {
                firstProjectByFullName[node.FullName] = node.ProjectName;
            }
            else if (!string.Equals(firstProject, node.ProjectName, StringComparison.Ordinal))
            {
                duplicates.Add(node.FullName);
            }
        }
        return duplicates;
    }
}
