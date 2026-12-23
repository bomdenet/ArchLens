using System.Text;
using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class SymbolResolver
{
    public static (CodeNode? Match, IReadOnlyList<CodeNode> AmbiguousCandidates) ResolveNodeWithAmbiguity(CodeGraph graph, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return (null, []);
        }

        var (typeMatch, ambiguousTypes) = ResolveTypeNodeWithAmbiguity(graph, query);
        if (typeMatch is not null || ambiguousTypes.Count > 1)
        {
            return (typeMatch, ambiguousTypes);
        }

        var exact = graph.FindNode(query);
        if (exact is { Kind: NodeKind.Method })
        {
            return (exact, []);
        }

        var methods = graph.GetNodes(NodeKind.Method).ToList();
        var byFull = methods.Where(m => m.FullName.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byFull.Count == 1) return (byFull[0], []);
        if (byFull.Count > 1) return (null, byFull.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList());

        var byFullNoParams = methods.Where(m => m.FullName.StartsWith(query + "(", StringComparison.OrdinalIgnoreCase)).ToList();
        if (byFullNoParams.Count == 1) return (byFullNoParams[0], []);
        if (byFullNoParams.Count > 1) return (null, byFullNoParams.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList());

        var byName = methods.Where(m => m.Name.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count == 1) return (byName[0], []);
        if (byName.Count > 1) return (null, byName.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList());

        var bySuffix = methods.Where(m => m.FullName.EndsWith("." + query, StringComparison.OrdinalIgnoreCase) ||
                                          MethodHeader(m.FullName).EndsWith("." + query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (bySuffix.Count == 1) return (bySuffix[0], []);
        if (bySuffix.Count > 1) return (null, bySuffix.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList());

        var byStrippedHeader = methods.Where(m =>
            StripGenericParameters(MethodHeader(m.FullName)).Equals(query, StringComparison.OrdinalIgnoreCase) ||
            StripGenericParameters(MethodHeader(m.FullName)).EndsWith("." + query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byStrippedHeader.Count == 1) return (byStrippedHeader[0], []);
        if (byStrippedHeader.Count > 1) return (null, byStrippedHeader.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList());

        var byContains = methods.Where(m => MethodHeader(m.FullName).Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byContains.Count == 1) return (byContains[0], []);
        if (byContains.Count > 1) return (null, byContains.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList());

        return (null, []);
    }

    public static (CodeNode? Match, IReadOnlyList<CodeNode> AmbiguousCandidates) ResolveTypeNodeWithAmbiguity(CodeGraph graph, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return (null, []);
        }

        var exact = graph.FindNode(query);
        if (exact is { Kind: NodeKind.Type })
        {
            return (exact, []);
        }

        var types = graph.GetNodes(NodeKind.Type).ToList();
        var byFull = types.Where(t => t.FullName.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byFull.Count == 1) return (byFull[0], []);
        if (byFull.Count > 1) return (null, byFull.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList());

        var byShort = types.Where(t => t.Name.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byShort.Count == 1) return (byShort[0], []);
        if (byShort.Count > 1) return (null, byShort.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList());

        var bySuffix = types.Where(t => t.FullName.EndsWith("." + query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (bySuffix.Count == 1) return (bySuffix[0], []);
        if (bySuffix.Count > 1) return (null, bySuffix.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList());

        var byStrippedFull = types.Where(t => StripGenericParameters(t.FullName).Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byStrippedFull.Count == 1) return (byStrippedFull[0], []);
        if (byStrippedFull.Count > 1) return (null, byStrippedFull.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList());

        var byStrippedShort = types.Where(t => StripGenericParameters(t.Name).Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byStrippedShort.Count == 1) return (byStrippedShort[0], []);
        if (byStrippedShort.Count > 1) return (null, byStrippedShort.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList());

        var byStrippedSuffix = types.Where(t => StripGenericParameters(t.FullName).EndsWith("." + query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byStrippedSuffix.Count == 1) return (byStrippedSuffix[0], []);
        if (byStrippedSuffix.Count > 1) return (null, byStrippedSuffix.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList());

        return (null, []);
    }

    public static CodeNode? ResolveNode(CodeGraph graph, string query)
    {
        var typeMatch = ResolveTypeNode(graph, query);
        if (typeMatch is not null)
        {
            return typeMatch;
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var exact = graph.FindNode(query);
        if (exact is { Kind: NodeKind.Method })
        {
            return exact;
        }

        var methods = graph.GetNodes(NodeKind.Method).ToList();
        return methods.FirstOrDefault(m => m.FullName.Equals(query, StringComparison.OrdinalIgnoreCase))
            ?? methods.FirstOrDefault(m => m.FullName.StartsWith(query + "(", StringComparison.OrdinalIgnoreCase))
            ?? methods.FirstOrDefault(m => m.Name.Equals(query, StringComparison.OrdinalIgnoreCase))
            ?? methods.FirstOrDefault(m => m.FullName.EndsWith("." + query, StringComparison.OrdinalIgnoreCase) ||
                                           MethodHeader(m.FullName).EndsWith("." + query, StringComparison.OrdinalIgnoreCase))
            ?? methods.FirstOrDefault(m => StripGenericParameters(MethodHeader(m.FullName)).Equals(query, StringComparison.OrdinalIgnoreCase) ||
                                           StripGenericParameters(MethodHeader(m.FullName)).EndsWith("." + query, StringComparison.OrdinalIgnoreCase))
            ?? methods.FirstOrDefault(m => MethodHeader(m.FullName).Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    public static CodeNode? ResolveTypeNode(CodeGraph graph, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var exact = graph.FindNode(query);
        if (exact is { Kind: NodeKind.Type })
        {
            return exact;
        }

        var types = graph.GetNodes(NodeKind.Type).ToList();

        var byFullName = types.FirstOrDefault(t => t.FullName.Equals(query, StringComparison.OrdinalIgnoreCase));
        if (byFullName is not null)
        {
            return byFullName;
        }

        var byShortName = types.FirstOrDefault(t => t.Name.Equals(query, StringComparison.OrdinalIgnoreCase));
        if (byShortName is not null)
        {
            return byShortName;
        }

        var bySuffix = types.FirstOrDefault(t =>
            t.FullName.EndsWith("." + query, StringComparison.OrdinalIgnoreCase));
        if (bySuffix is not null)
        {
            return bySuffix;
        }

        return types.FirstOrDefault(t => StripGenericParameters(t.FullName).Equals(query, StringComparison.OrdinalIgnoreCase))
            ?? types.FirstOrDefault(t => StripGenericParameters(t.Name).Equals(query, StringComparison.OrdinalIgnoreCase))
            ?? types.FirstOrDefault(t => StripGenericParameters(t.FullName).EndsWith("." + query, StringComparison.OrdinalIgnoreCase));
    }

    private static string MethodHeader(string fullMethodName)
    {
        var openParen = fullMethodName.IndexOf('(');
        return openParen > 0 ? fullMethodName[..openParen] : fullMethodName;
    }

    private static string StripGenericParameters(string name)
    {
        if (!name.Contains('<'))
        {
            return name;
        }

        var sb = new StringBuilder(name.Length);
        var depth = 0;
        foreach (var ch in name)
        {
            if (ch == '<') { depth++; continue; }
            if (ch == '>') { if (depth > 0) depth--; continue; }
            if (depth == 0) sb.Append(ch);
        }
        return sb.ToString();
    }
}
