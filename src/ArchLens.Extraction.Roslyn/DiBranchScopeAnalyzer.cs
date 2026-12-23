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
            switch (cur)
            {
                case ElseClauseSyntax elseClause when elseClause.Parent is IfStatementSyntax parentIf:
                {
                    var c = semanticModel.GetConstantValue(parentIf.Condition);
                    if (c.HasValue && c.Value is bool b && b)
                    {
                        return true;
                    }
                    break;
                }
                case IfStatementSyntax ifStmt when node.SpanStart >= ifStmt.Statement.SpanStart && node.SpanStart <= ifStmt.Statement.Span.End:
                {
                    var c = semanticModel.GetConstantValue(ifStmt.Condition);
                    if (c.HasValue && c.Value is bool b && !b)
                    {
                        return true;
                    }
                    break;
                }
                case ConditionalExpressionSyntax cond:
                {
                    var c = semanticModel.GetConstantValue(cond.Condition);
                    if (c.HasValue && c.Value is bool b)
                    {
                        var inTrue = node.SpanStart >= cond.WhenTrue.SpanStart && node.SpanStart <= cond.WhenTrue.Span.End;
                        if ((inTrue && !b) || (!inTrue && b))
                        {
                            return true;
                        }
                    }
                    break;
                }
            }
        }
        return false;
    }

    internal static string GetBranchScopeKey(string filePath, string rootDir, SyntaxNode node)
    {
        var relativePath = filePath;
        if (!string.IsNullOrWhiteSpace(rootDir) && !string.IsNullOrWhiteSpace(filePath))
        {
            try
            {
                relativePath = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');
            }
            catch
            {
                relativePath = filePath.Replace('\\', '/');
            }
        }

        var segments = new List<string>();
        for (SyntaxNode? cur = node; cur is not null; cur = cur.Parent)
        {
            switch (cur)
            {
                case ElseClauseSyntax elseClause:
                    segments.Add($"if:{elseClause.Parent?.SpanStart ?? elseClause.SpanStart}:E");
                    break;
                case IfStatementSyntax ifStmt when node.SpanStart >= ifStmt.Statement.SpanStart && node.SpanStart <= ifStmt.Statement.Span.End:
                    segments.Add($"if:{ifStmt.SpanStart}:T");
                    break;
                case SwitchSectionSyntax swSec:
                    segments.Add($"sw:{swSec.SpanStart}");
                    break;
                case SwitchExpressionArmSyntax swArm:
                    segments.Add($"swa:{swArm.SpanStart}");
                    break;
                case ConditionalExpressionSyntax cond:
                    var side = node.SpanStart >= cond.WhenTrue.SpanStart && node.SpanStart <= cond.WhenTrue.Span.End ? "T" : "F";
                    segments.Add($"cond:{cond.SpanStart}:{side}");
                    break;
            }
        }

        segments.Reverse();
        return segments.Count == 0 ? relativePath : $"{relativePath}|{string.Join("/", segments)}";
    }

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
