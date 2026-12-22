using System.Text;

namespace ArchLens.Model;

/// <summary>
/// Normalizes type display names so external dependency matching is backend-independent.
/// </summary>
public static class TypeNameNormalizer
{
    /// <summary>
    /// Replaces generic argument lists with positional placeholders (<c>T</c>, <c>T1</c>, ...),
    /// e.g. <c>System.Collections.Generic.Dictionary&lt;string, int&gt;</c> becomes
    /// <c>System.Collections.Generic.Dictionary&lt;T1, T2&gt;</c>.
    /// </summary>
    public static string NormalizeGenericPlaceholders(string typeName)
    {
        if (string.IsNullOrEmpty(typeName) || !typeName.Contains('<'))
        {
            return typeName;
        }

        var sb = new StringBuilder(typeName.Length);
        var i = 0;
        while (i < typeName.Length)
        {
            var ch = typeName[i];
            if (ch != '<')
            {
                sb.Append(ch);
                i++;
                continue;
            }

            var depth = 0;
            var end = -1;
            for (var j = i; j < typeName.Length; j++)
            {
                if (typeName[j] == '<')
                {
                    depth++;
                }
                else if (typeName[j] == '>')
                {
                    depth--;
                    if (depth == 0)
                    {
                        end = j;
                        break;
                    }
                }
            }

            if (end < 0)
            {
                sb.Append(typeName[i..]);
                break;
            }

            var inner = typeName[(i + 1)..end];
            var arity = CountTopLevelArguments(inner);
            if (arity <= 0)
            {
                arity = 1;
            }

            sb.Append('<');
            if (arity == 1)
            {
                sb.Append('T');
            }
            else
            {
                for (var arg = 1; arg <= arity; arg++)
                {
                    if (arg > 1)
                    {
                        sb.Append(", ");
                    }
                    sb.Append('T').Append(arg);
                }
            }
            sb.Append('>');
            i = end + 1;
        }

        return sb.ToString();
    }

    private static int CountTopLevelArguments(string inner)
    {
        if (string.IsNullOrWhiteSpace(inner))
        {
            return 0;
        }

        var count = 1;
        var depth = 0;
        foreach (var ch in inner)
        {
            if (ch == '<')
            {
                depth++;
            }
            else if (ch == '>')
            {
                depth--;
            }
            else if (ch == ',' && depth == 0)
            {
                count++;
            }
        }
        return count;
    }
}
