using System.Globalization;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;


namespace ArchLens.Extraction.Roslyn;

internal static class DiBranchScopeAnalyzer
{
    internal static bool IsInUnreachableConstantBranch(SyntaxNode node, SemanticModel semanticModel)
    {
        for (SyntaxNode? cur = node.Parent; cur is not null; cur = cur.Parent)
        {
            if (IsUnreachableBranchAtAncestor(cur, node, semanticModel))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsUnreachableBranchAtAncestor(SyntaxNode cur, SyntaxNode node, SemanticModel semanticModel) =>
        cur switch
        {
            ElseClauseSyntax elseClause when elseClause.Parent is IfStatementSyntax parentIf
                => HasConstantBoolValue(parentIf.Condition, semanticModel, expected: true),
            IfStatementSyntax ifStmt when IsNodeInSpan(node, ifStmt.Statement)
                => HasConstantBoolValue(ifStmt.Condition, semanticModel, expected: false),
            ConditionalExpressionSyntax cond => IsInUnreachableConditionalBranch(cond, node, semanticModel),
            _ => false
        };

    private static bool HasConstantBoolValue(ExpressionSyntax condition, SemanticModel semanticModel, bool expected)
    {
        var c = semanticModel.GetConstantValue(condition);
        return c.HasValue && c.Value is bool b && b == expected;
    }

    private static bool IsNodeInSpan(SyntaxNode node, SyntaxNode span)
    {
        var start = node.SpanStart;
        return start >= span.SpanStart && start <= span.Span.End;
    }

    private static bool IsInUnreachableConditionalBranch(
        ConditionalExpressionSyntax cond,
        SyntaxNode node,
        SemanticModel semanticModel)
    {
        var c = semanticModel.GetConstantValue(cond.Condition);
        if (!c.HasValue || c.Value is not bool b)
        {
            return false;
        }
        var inTrue = IsNodeInSpan(node, cond.WhenTrue);
        return inTrue ? !b : b;
    }

    internal static string GetBranchScopeKey(string filePath, string rootDir, SyntaxNode node)
    {
        var relativePath = NormalizeRelativePath(filePath, rootDir);
        var segments = new List<string>();
        for (SyntaxNode? cur = node; cur is not null; cur = cur.Parent)
        {
            var segment = GetBranchSegment(cur, node);
            if (segment is not null)
            {
                segments.Add(segment);
            }
        }

        segments.Reverse();
        return segments.Count == 0 ? relativePath : $"{relativePath}|{string.Join("/", segments)}";
    }

    private static string NormalizeRelativePath(string filePath, string rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(filePath))
        {
            return filePath;
        }

        try
        {
            return Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("di", $"Failed to compute relative path for '{filePath}' from '{rootDir}'.", ex);
            return filePath.Replace('\\', '/');
        }
    }

    private static string? GetBranchSegment(SyntaxNode cur, SyntaxNode node) => cur switch
    {
        ElseClauseSyntax elseClause => $"if:{elseClause.Parent?.SpanStart ?? elseClause.SpanStart}:E",
        IfStatementSyntax ifStmt when IsNodeInSpan(node, ifStmt.Statement) => $"if:{ifStmt.SpanStart}:T",
        SwitchSectionSyntax swSec => $"sw:{swSec.SpanStart}",
        SwitchExpressionArmSyntax swArm => $"swa:{swArm.SpanStart}",
        ConditionalExpressionSyntax cond => $"cond:{cond.SpanStart}:{(IsNodeInSpan(node, cond.WhenTrue) ? "T" : "F")}",
        _ => null
    };

    internal static bool IsSameOrEnclosingBranch(string priorScope, string currentScope)
    {
        if (string.Equals(priorScope, currentScope, StringComparison.Ordinal))
        {
            return true;
        }

        // Unconditional prior registration in the same file (no branch suffix) or an outer branch shadows inner branches.
        var priorBar = priorScope.IndexOf('|');
        var currBar = currentScope.IndexOf('|');
        var priorFile = priorBar >= 0 ? priorScope[..priorBar] : priorScope;
        var currFile = currBar >= 0 ? currentScope[..currBar] : currentScope;
        if (!string.Equals(priorFile, currFile, StringComparison.Ordinal))
        {
            // Different files: unconditional registration only shadows unconditional TryAdd when not inside a conditional branch
            return priorBar < 0 && currBar < 0;
        }

        if (priorBar < 0)
        {
            return true;
        }

        if (currBar < 0)
        {
            return false;
        }

        return currentScope.StartsWith(priorScope + "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// Detects when prior conditional registrations cover both branches of an enclosing if/else
    /// (e.g. `if (cond) AddScoped(); else AddScoped(); TryAddSingleton();`), making a subsequent TryAdd a guaranteed no-op.
    /// </summary>
    internal static bool HasExhaustiveIfElseCoverage(List<string> priorScopes, string currentScope)
    {
        var currBar = currentScope.IndexOf('|');
        var currFile = currBar >= 0 ? currentScope[..currBar] : currentScope;
        var requiredPrefix = currBar >= 0 ? currentScope + "/" : currFile + "|";

        var seenTrue = new HashSet<string>(StringComparer.Ordinal);
        var seenElse = new HashSet<string>(StringComparer.Ordinal);

        foreach (var prior in priorScopes)
        {
            if (!prior.StartsWith(requiredPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var remainder = prior[requiredPrefix.Length..];
            // Only direct child if/else segments (not deeper nested conditions inside one arm) guarantee full arm coverage
            if (remainder.Contains('/', StringComparison.Ordinal) || !remainder.StartsWith("if:", StringComparison.Ordinal))
            {
                continue;
            }

            if (remainder.EndsWith(":T", StringComparison.Ordinal))
            {
                var ifId = remainder[..^2];
                if (seenElse.Contains(ifId))
                {
                    return true;
                }
                seenTrue.Add(ifId);
            }
            else if (remainder.EndsWith(":E", StringComparison.Ordinal))
            {
                var ifId = remainder[..^2];
                if (seenTrue.Contains(ifId))
                {
                    return true;
                }
                seenElse.Add(ifId);
            }
        }

        return false;
    }

}
