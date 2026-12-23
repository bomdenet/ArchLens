
namespace ArchLens.Extraction.Roslyn;

internal static class RazorMarkupComplexityCalculator
{
    internal static (int Cyclomatic, int Cognitive) ComputeMarkupComplexity(string markup)
    {
        if (string.IsNullOrWhiteSpace(markup))
        {
            return (0, 0);
        }

        var decisions = 0;
        var cognitive = 0;
        var braceStack = new Stack<byte>(); // 0 = plain block, 1 = control-flow nesting block, 2 = @{ ... } inline code block
        var nestingDepth = 0;
        var inlineCodeBlockDepth = 0;
        var pendingControlBrace = false;
        var i = 0;

        ScanMarkup(
            markup,
            ref i,
            ref decisions,
            ref cognitive,
            braceStack,
            ref nestingDepth,
            ref inlineCodeBlockDepth,
            ref pendingControlBrace);

        return decisions == 0 && cognitive == 0 ? (0, 0) : (1 + decisions, cognitive);
    }

    private static void ScanMarkup(
        string markup,
        ref int i,
        ref int decisions,
        ref int cognitive,
        Stack<byte> braceStack,
        ref int nestingDepth,
        ref int inlineCodeBlockDepth,
        ref bool pendingControlBrace)
    {
        var len = markup.Length;
        while (i < len)
        {
            var c = markup[i];
            if (c == '"')
            {
                SkipQuotedString(markup, ref i);
                continue;
            }
            if (c == '{')
            {
                HandleOpenBrace(braceStack, ref i, ref nestingDepth, ref pendingControlBrace);
                continue;
            }
            if (c == '}')
            {
                HandleCloseBrace(
                    markup,
                    braceStack,
                    ref i,
                    ref decisions,
                    ref cognitive,
                    ref nestingDepth,
                    ref inlineCodeBlockDepth,
                    ref pendingControlBrace);
                continue;
            }
            if (c == '@' && TryHandleAtDirective(
                    markup,
                    ref i,
                    ref decisions,
                    ref cognitive,
                    ref nestingDepth,
                    ref inlineCodeBlockDepth,
                    braceStack,
                    ref pendingControlBrace))
            {
                continue;
            }
            if (TryHandleBareKeyword(
                    markup,
                    ref i,
                    ref decisions,
                    ref cognitive,
                    ref nestingDepth,
                    ref inlineCodeBlockDepth,
                    ref pendingControlBrace))
            {
                continue;
            }
            i++;
        }
    }

    private static void SkipQuotedString(string markup, ref int i)
    {
        var len = markup.Length;
        i++;
        while (i < len)
        {
            if (markup[i] == '\\') { i += 2; continue; }
            if (markup[i] == '"') { i++; break; }
            i++;
        }
    }

    private static void HandleOpenBrace(
        Stack<byte> braceStack,
        ref int i,
        ref int nestingDepth,
        ref bool pendingControlBrace)
    {
        braceStack.Push(pendingControlBrace ? (byte)1 : (byte)0);
        if (pendingControlBrace)
        {
            nestingDepth++;
            pendingControlBrace = false;
        }
        i++;
    }

    private static void HandleCloseBrace(
        string markup,
        Stack<byte> braceStack,
        ref int i,
        ref int decisions,
        ref int cognitive,
        ref int nestingDepth,
        ref int inlineCodeBlockDepth,
        ref bool pendingControlBrace)
    {
        if (braceStack.Count > 0)
        {
            var popped = braceStack.Pop();
            if (popped == 1)
            {
                nestingDepth = Math.Max(0, nestingDepth - 1);
            }
            else if (popped == 2)
            {
                inlineCodeBlockDepth = Math.Max(0, inlineCodeBlockDepth - 1);
            }
        }
        i++;
        // Check for trailing `else if (...)` or `else {` or `catch (...)` right after `}`
        var k = SkipWhitespace(markup, i);
        if (MatchKeywordAt(markup, k, "else"))
        {
            HandleElseAfterCloseBrace(markup, k, ref i, ref decisions, ref cognitive, nestingDepth, ref pendingControlBrace);
        }
        else if (MatchKeywordAt(markup, k, "catch"))
        {
            HandleCatchAfterCloseBrace(markup, k, ref i, ref decisions, ref cognitive, nestingDepth, ref pendingControlBrace);
        }
    }

    private static int SkipWhitespace(string markup, int pos)
    {
        while (pos < markup.Length && char.IsWhiteSpace(markup[pos])) pos++;
        return pos;
    }

    private static void HandleElseAfterCloseBrace(
        string markup,
        int k,
        ref int i,
        ref int decisions,
        ref int cognitive,
        int nestingDepth,
        ref bool pendingControlBrace)
    {
        var afterElse = SkipWhitespace(markup, k + 4);
        if (MatchKeywordAt(markup, afterElse, "if"))
        {
            decisions++;
            cognitive++;
            var p = SkipWhitespace(markup, afterElse + 2);
            if (p < markup.Length && markup[p] == '(')
            {
                CountConditionOperators(markup, p, ref decisions, ref cognitive, nestingDepth, out var closeP);
                i = closeP + 1;
            }
            else
            {
                i = afterElse + 2;
            }
            pendingControlBrace = true;
        }
        else if (afterElse < markup.Length && markup[afterElse] == '{')
        {
            cognitive++;
            i = afterElse;
            pendingControlBrace = true;
        }
    }

    private static void HandleCatchAfterCloseBrace(
        string markup,
        int k,
        ref int i,
        ref int decisions,
        ref int cognitive,
        int nestingDepth,
        ref bool pendingControlBrace)
    {
        decisions++;
        cognitive += 1 + nestingDepth;
        var p = SkipWhitespace(markup, k + 5);
        if (p < markup.Length && markup[p] == '(')
        {
            CountConditionOperators(markup, p, ref decisions, ref cognitive, nestingDepth, out var closeP);
            i = closeP + 1;
        }
        else
        {
            i = k + 5;
        }
        pendingControlBrace = true;
    }

    private static bool TryHandleAtDirective(
        string markup,
        ref int i,
        ref int decisions,
        ref int cognitive,
        ref int nestingDepth,
        ref int inlineCodeBlockDepth,
        Stack<byte> braceStack,
        ref bool pendingControlBrace)
    {
        var len = markup.Length;
        if (i + 1 < len && markup[i + 1] == '@')
        {
            i += 2;
            return true;
        }

        var kwStart = i + 1;
        var matchedKw = MatchControlKeyword(markup, kwStart);
        if (matchedKw is not null)
        {
            HandleAtControlKeyword(
                markup,
                matchedKw,
                kwStart,
                ref i,
                ref decisions,
                ref cognitive,
                nestingDepth,
                ref pendingControlBrace);
            return true;
        }

        // Explicit Razor expression `@(a && b ? x : y)`
        if (i + 1 < len && markup[i + 1] == '(')
        {
            CountConditionOperators(markup, i + 1, ref decisions, ref cognitive, nestingDepth, out var closeP);
            i = closeP + 1;
            return true;
        }

        // Razor inline code block `@{ ... }`
        if (i + 1 < len && markup[i + 1] == '{')
        {
            braceStack.Push(2);
            inlineCodeBlockDepth++;
            i += 2;
            return true;
        }
        return false;
    }

    private static void HandleAtControlKeyword(
        string markup,
        string matchedKw,
        int kwStart,
        ref int i,
        ref int decisions,
        ref int cognitive,
        int nestingDepth,
        ref bool pendingControlBrace)
    {
        if (matchedKw != "try")
        {
            if (matchedKw != "switch") decisions++;
            cognitive += 1 + nestingDepth;
        }
        var p = SkipWhitespace(markup, kwStart + matchedKw.Length);
        if (p < markup.Length && markup[p] == '(')
        {
            CountConditionOperators(markup, p, ref decisions, ref cognitive, nestingDepth, out var closeP);
            i = closeP + 1;
        }
        else
        {
            i = kwStart + matchedKw.Length;
        }
        pendingControlBrace = matchedKw != "try";
    }

    private static bool TryHandleBareKeyword(
        string markup,
        ref int i,
        ref int decisions,
        ref int cognitive,
        ref int nestingDepth,
        ref int inlineCodeBlockDepth,
        ref bool pendingControlBrace)
    {
        if (!IsBareKeywordBoundary(markup, i, nestingDepth, inlineCodeBlockDepth))
        {
            return false;
        }
        if (TryHandleCaseLabel(markup, ref i, ref decisions))
        {
            return true;
        }

        var bareKw = MatchControlKeyword(markup, i);
        if (bareKw is null)
        {
            return false;
        }

        var afterKw = i + bareKw.Length;
        var p = SkipWhitespace(markup, afterKw);
        if (!LooksLikeControlStatementStart(markup, bareKw, p))
        {
            return false;
        }

        HandleBareControlKeyword(
            markup,
            bareKw,
            p,
            afterKw,
            ref i,
            ref decisions,
            ref cognitive,
            nestingDepth,
            ref pendingControlBrace);
        return true;
    }

    private static bool IsBareKeywordBoundary(string markup, int i, int nestingDepth, int inlineCodeBlockDepth) =>
        (nestingDepth > 0 || inlineCodeBlockDepth > 0) &&
        (i == 0 || (!char.IsLetterOrDigit(markup[i - 1]) && markup[i - 1] != '_' && markup[i - 1] != '@'));

    private static bool TryHandleCaseLabel(string markup, ref int i, ref int decisions)
    {
        if (!MatchKeywordAt(markup, i, "case"))
        {
            return false;
        }
        var afterCase = i + 4;
        if (afterCase < markup.Length && char.IsWhiteSpace(markup[afterCase]))
        {
            decisions++;
            i = afterCase;
            return true;
        }
        return false;
    }

    private static bool LooksLikeControlStatementStart(string markup, string kw, int p)
    {
        if (kw is "do" or "try")
        {
            return p < markup.Length && markup[p] == '{';
        }
        return p < markup.Length && markup[p] == '(';
    }

    private static void HandleBareControlKeyword(
        string markup,
        string bareKw,
        int p,
        int afterKw,
        ref int i,
        ref int decisions,
        ref int cognitive,
        int nestingDepth,
        ref bool pendingControlBrace)
    {
        if (bareKw != "try")
        {
            if (bareKw != "switch") decisions++;
            cognitive += 1 + nestingDepth;
        }
        if (p < markup.Length && markup[p] == '(')
        {
            CountConditionOperators(markup, p, ref decisions, ref cognitive, nestingDepth, out var closeP);
            i = closeP + 1;
        }
        else
        {
            i = afterKw;
        }
        pendingControlBrace = bareKw != "try";
    }

    private static string? MatchControlKeyword(string markup, int pos)
    {
        if (MatchKeywordAt(markup, pos, "foreach")) return "foreach";
        if (MatchKeywordAt(markup, pos, "switch")) return "switch";
        if (MatchKeywordAt(markup, pos, "while")) return "while";
        if (MatchKeywordAt(markup, pos, "for")) return "for";
        if (MatchKeywordAt(markup, pos, "if")) return "if";
        if (MatchKeywordAt(markup, pos, "do")) return "do";
        if (MatchKeywordAt(markup, pos, "try")) return "try";
        return null;
    }

    private static bool MatchKeywordAt(string markup, int pos, string kw)
    {
        var len = markup.Length;
        if (pos < 0 || pos + kw.Length > len) return false;
        if (!markup.AsSpan(pos, kw.Length).Equals(kw, StringComparison.Ordinal)) return false;
        if (pos + kw.Length < len && (char.IsLetterOrDigit(markup[pos + kw.Length]) || markup[pos + kw.Length] == '_'))
        {
            return false;
        }
        return true;
    }

    private static void CountConditionOperators(
        string markup,
        int openParenIdx,
        ref int decisions,
        ref int cognitive,
        int nestingDepth,
        out int closeParenIdx)
    {
        var pDepth = 0;
        var inStr = false;
        var inChar = false;
        string? lastLogical = null;
        closeParenIdx = openParenIdx;

        for (var j = openParenIdx; j < markup.Length; j++)
        {
            if (TryConsumeConditionLiteral(markup, ref j, ref inStr, ref inChar)) continue;

            var ch = markup[j];
            if (ch == '(') { pDepth++; continue; }
            if (ch == ')')
            {
                pDepth--;
                if (pDepth == 0)
                {
                    closeParenIdx = j;
                    return;
                }
                continue;
            }

            if (TryConsumeLogicalOperator(markup, ref j, ref decisions, ref cognitive, ref lastLogical)) continue;
            if (IsTernaryQuestionAt(markup, j))
            {
                decisions++;
                cognitive += 1 + nestingDepth;
            }
        }
    }

    private static bool TryConsumeConditionLiteral(string markup, ref int j, ref bool inStr, ref bool inChar)
    {
        var ch = markup[j];
        if (inStr)
        {
            if (ch == '\\') { j++; return true; }
            if (ch == '"') inStr = false;
            return true;
        }
        if (inChar)
        {
            if (ch == '\\') { j++; return true; }
            if (ch == '\'') inChar = false;
            return true;
        }
        if (ch == '"') { inStr = true; return true; }
        if (ch == '\'') { inChar = true; return true; }
        return false;
    }

    private static bool TryConsumeLogicalOperator(
        string markup,
        ref int j,
        ref int decisions,
        ref int cognitive,
        ref string? lastLogical)
    {
        var len = markup.Length;
        if (j + 1 < len)
        {
            var two = markup.AsSpan(j, 2);
            if (two.Equals("&&", StringComparison.Ordinal) || two.Equals("||", StringComparison.Ordinal))
            {
                decisions++;
                var op = two.ToString();
                if (!string.Equals(lastLogical, op, StringComparison.Ordinal))
                {
                    cognitive++;
                    lastLogical = op;
                }
                j++;
                return true;
            }
            if (two.Equals("??", StringComparison.Ordinal))
            {
                decisions++;
                j++;
                return true;
            }
        }
        return false;
    }

    private static bool IsTernaryQuestionAt(string markup, int j) =>
        markup[j] == '?' &&
        j + 1 < markup.Length &&
        markup[j + 1] != '?' &&
        markup[j + 1] != '.' &&
        markup[j + 1] != '[';
}
