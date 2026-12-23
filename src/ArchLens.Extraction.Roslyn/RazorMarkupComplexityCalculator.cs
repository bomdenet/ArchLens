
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

        int i = 0;
        var len = markup.Length;

        bool MatchKeywordAt(int pos, string kw)
        {
            if (pos < 0 || pos + kw.Length > len) return false;
            if (!markup.AsSpan(pos, kw.Length).Equals(kw, StringComparison.Ordinal)) return false;
            if (pos + kw.Length < len && (char.IsLetterOrDigit(markup[pos + kw.Length]) || markup[pos + kw.Length] == '_'))
            {
                return false;
            }
            return true;
        }

        void CountConditionOperators(int openParenIdx, out int closeParenIdx)
        {
            var pDepth = 0;
            var inStr = false;
            var inChar = false;
            string? lastLogical = null;
            closeParenIdx = openParenIdx;

            for (var j = openParenIdx; j < len; j++)
            {
                var ch = markup[j];
                if (inStr)
                {
                    if (ch == '\\') { j++; continue; }
                    if (ch == '"') inStr = false;
                    continue;
                }
                if (inChar)
                {
                    if (ch == '\\') { j++; continue; }
                    if (ch == '\'') inChar = false;
                    continue;
                }
                if (ch == '"') { inStr = true; continue; }
                if (ch == '\'') { inChar = true; continue; }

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
                        continue;
                    }
                    if (two.Equals("??", StringComparison.Ordinal))
                    {
                        decisions++;
                        j++;
                        continue;
                    }
                }
                if (ch == '?' && j + 1 < len && markup[j + 1] != '?' && markup[j + 1] != '.' && markup[j + 1] != '[')
                {
                    decisions++;
                    cognitive += 1 + nestingDepth;
                }
            }
        }

        while (i < len)
        {
            var c = markup[i];

            if (c == '"')
            {
                i++;
                while (i < len)
                {
                    if (markup[i] == '\\') { i += 2; continue; }
                    if (markup[i] == '"') { i++; break; }
                    i++;
                }
                continue;
            }

            if (c == '{')
            {
                braceStack.Push(pendingControlBrace ? (byte)1 : (byte)0);
                if (pendingControlBrace)
                {
                    nestingDepth++;
                    pendingControlBrace = false;
                }
                i++;
                continue;
            }

            if (c == '}')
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
                var k = i;
                while (k < len && char.IsWhiteSpace(markup[k])) k++;
                if (MatchKeywordAt(k, "else"))
                {
                    var afterElse = k + 4;
                    while (afterElse < len && char.IsWhiteSpace(markup[afterElse])) afterElse++;
                    if (MatchKeywordAt(afterElse, "if"))
                    {
                        decisions++;
                        cognitive++;
                        var p = afterElse + 2;
                        while (p < len && char.IsWhiteSpace(markup[p])) p++;
                        if (p < len && markup[p] == '(')
                        {
                            CountConditionOperators(p, out var closeP);
                            i = closeP + 1;
                        }
                        else
                        {
                            i = afterElse + 2;
                        }
                        pendingControlBrace = true;
                        continue;
                    }
                    else if (afterElse < len && markup[afterElse] == '{')
                    {
                        cognitive++;
                        i = afterElse;
                        pendingControlBrace = true;
                        continue;
                    }
                }
                else if (MatchKeywordAt(k, "catch"))
                {
                    decisions++;
                    cognitive += 1 + nestingDepth;
                    var p = k + 5;
                    while (p < len && char.IsWhiteSpace(markup[p])) p++;
                    if (p < len && markup[p] == '(')
                    {
                        CountConditionOperators(p, out var closeP);
                        i = closeP + 1;
                    }
                    else
                    {
                        i = k + 5;
                    }
                    pendingControlBrace = true;
                    continue;
                }
                continue;
            }

            if (c == '@')
            {
                if (i + 1 < len && markup[i + 1] == '@')
                {
                    i += 2;
                    continue;
                }

                var kwStart = i + 1;
                string? matchedKw = null;
                if (MatchKeywordAt(kwStart, "foreach")) matchedKw = "foreach";
                else if (MatchKeywordAt(kwStart, "switch")) matchedKw = "switch";
                else if (MatchKeywordAt(kwStart, "while")) matchedKw = "while";
                else if (MatchKeywordAt(kwStart, "for")) matchedKw = "for";
                else if (MatchKeywordAt(kwStart, "if")) matchedKw = "if";
                else if (MatchKeywordAt(kwStart, "do")) matchedKw = "do";
                else if (MatchKeywordAt(kwStart, "try")) matchedKw = "try";

                if (matchedKw is not null)
                {
                    if (matchedKw != "try")
                    {
                        if (matchedKw != "switch") decisions++;
                        cognitive += 1 + nestingDepth;
                    }
                    var p = kwStart + matchedKw.Length;
                    while (p < len && char.IsWhiteSpace(markup[p])) p++;
                    if (p < len && markup[p] == '(')
                    {
                        CountConditionOperators(p, out var closeP);
                        i = closeP + 1;
                    }
                    else
                    {
                        i = kwStart + matchedKw.Length;
                    }
                    pendingControlBrace = matchedKw != "try";
                    continue;
                }

                // Explicit Razor expression `@(a && b ? x : y)`
                if (i + 1 < len && markup[i + 1] == '(')
                {
                    CountConditionOperators(i + 1, out var closeP);
                    i = closeP + 1;
                    continue;
                }

                // Razor inline code block `@{ ... }`
                if (i + 1 < len && markup[i + 1] == '{')
                {
                    braceStack.Push(2);
                    inlineCodeBlockDepth++;
                    i += 2;
                    continue;
                }
            }

            if ((nestingDepth > 0 || inlineCodeBlockDepth > 0) && (i == 0 || !char.IsLetterOrDigit(markup[i - 1]) && markup[i - 1] != '_' && markup[i - 1] != '@'))
            {
                if (MatchKeywordAt(i, "case"))
                {
                    var afterCase = i + 4;
                    if (afterCase < len && char.IsWhiteSpace(markup[afterCase]))
                    {
                        decisions++;
                        i = afterCase;
                        continue;
                    }
                }

                // Bare (non-@-prefixed) C# control-flow statements inside @if/@foreach/@{...} code blocks
                string? bareKw = null;
                if (MatchKeywordAt(i, "foreach")) bareKw = "foreach";
                else if (MatchKeywordAt(i, "switch")) bareKw = "switch";
                else if (MatchKeywordAt(i, "while")) bareKw = "while";
                else if (MatchKeywordAt(i, "for")) bareKw = "for";
                else if (MatchKeywordAt(i, "if")) bareKw = "if";
                else if (MatchKeywordAt(i, "do")) bareKw = "do";
                else if (MatchKeywordAt(i, "try")) bareKw = "try";

                if (bareKw is not null)
                {
                    var afterKw = i + bareKw.Length;
                    var p = afterKw;
                    while (p < len && char.IsWhiteSpace(markup[p])) p++;
                    var looksLikeControlStmt = bareKw is "do" or "try"
                        ? (p < len && markup[p] == '{')
                        : (p < len && markup[p] == '(');
                    if (looksLikeControlStmt)
                    {
                        if (bareKw != "try")
                        {
                            if (bareKw != "switch") decisions++;
                            cognitive += 1 + nestingDepth;
                        }
                        if (p < len && markup[p] == '(')
                        {
                            CountConditionOperators(p, out var closeP);
                            i = closeP + 1;
                        }
                        else
                        {
                            i = afterKw;
                        }
                        pendingControlBrace = bareKw != "try";
                        continue;
                    }
                }
            }

            i++;
        }

        return decisions == 0 && cognitive == 0 ? (0, 0) : (1 + decisions, cognitive);
    }

}
