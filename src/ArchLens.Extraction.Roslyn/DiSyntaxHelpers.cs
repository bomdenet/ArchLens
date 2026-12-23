using System.Globalization;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;


namespace ArchLens.Extraction.Roslyn;

internal static class DiSyntaxHelpers
{
    internal static string? FormatServiceKeyConstant(object? value, ITypeSymbol? exprType = null)
    {
        if (value is null)
        {
            return null;
        }

        if (exprType is INamedTypeSymbol { TypeKind: Microsoft.CodeAnalysis.TypeKind.Enum } enumType)
        {
            return $"{SymbolDependencyExtractor.GetTypeId(enumType)}:{Convert.ToString(value, CultureInfo.InvariantCulture)}";
        }

        return value is string s
            ? s
            : $"{value.GetType().Name}:{Convert.ToString(value, CultureInfo.InvariantCulture)}";
    }

    internal static string? GetInvokedMethodName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,
        GenericNameSyntax gen => gen.Identifier.ValueText,
        MemberAccessExpressionSyntax { Name: SimpleNameSyntax sn } => sn.Identifier.ValueText,
        _ => null
    };

    internal static List<INamedTypeSymbol> GetGenericTypeArguments(
        InvocationExpressionSyntax invocation,
        IMethodSymbol? methodSymbol,
        SemanticModel semanticModel)
    {
        var result = new List<INamedTypeSymbol>();

        if (methodSymbol is { TypeArguments.Length: > 0 })
        {
            foreach (var ta in methodSymbol.TypeArguments)
            {
                if (ta is INamedTypeSymbol named && ta.TypeKind != Microsoft.CodeAnalysis.TypeKind.Error)
                {
                    result.Add(named);
                }
            }
            if (result.Count > 0)
            {
                return result;
            }
        }

        var genericName = invocation.Expression switch
        {
            GenericNameSyntax gn => gn,
            MemberAccessExpressionSyntax { Name: GenericNameSyntax mgn } => mgn,
            _ => null
        };

        if (genericName is not null)
        {
            foreach (var argSyntax in genericName.TypeArgumentList.Arguments)
            {
                if (semanticModel.GetTypeInfo(argSyntax).Type is INamedTypeSymbol named)
                {
                    result.Add(named);
                }
            }
        }

        return result;
    }

    internal static string? TryExtractServiceKey(
        InvocationExpressionSyntax invocation,
        string methodName,
        bool isGeneric,
        SemanticModel semanticModel)
    {
        if (!methodName.Contains("Keyed", StringComparison.Ordinal))
        {
            return null;
        }

        var args = invocation.ArgumentList.Arguments;
        // Generic AddKeyed*(serviceKey, ...) has key at index 0; non-generic AddKeyed*(typeof(ISvc), serviceKey, ...) has key at index 1 (or index 0 when no typeof).
        var keyIdx = isGeneric
            ? 0
            : (args.Count > 1 && args[0].Expression is TypeOfExpressionSyntax ? 1 : 0);

        if (keyIdx >= args.Count)
        {
            return "<keyed>";
        }

        var keyExpr = args[keyIdx].Expression;
        if (IsKeyedServiceAnyKey(keyExpr, semanticModel))
        {
            return "<any-key>";
        }

        var constVal = semanticModel.GetConstantValue(keyExpr);
        if (constVal.HasValue)
        {
            var keyType = semanticModel.GetTypeInfo(keyExpr).Type;
            return FormatServiceKeyConstant(constVal.Value, keyType);
        }

        var text = keyExpr.ToString().Trim();
        return string.IsNullOrEmpty(text) ? "<keyed>" : text;
    }

    internal static bool IsKeyedServiceAnyKey(ExpressionSyntax expr, SemanticModel semanticModel)
    {
        var sym = semanticModel.GetSymbolInfo(expr).Symbol;
        if (sym is { Name: "AnyKey", ContainingType.Name: "KeyedService" })
        {
            return true;
        }

        var text = expr.ToString().Trim();
        return text.Equals("KeyedService.AnyKey", StringComparison.Ordinal) ||
               text.EndsWith(".KeyedService.AnyKey", StringComparison.Ordinal);
    }

    internal static List<string> CollectActivatorSuppliedArgTypes(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        Func<ExpressionSyntax, bool> isRootProviderExpr)
    {
        var supplied = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var isGeneric = invocation.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax }
                        or GenericNameSyntax;
        var skippedTypeof = isGeneric;

        foreach (var arg in invocation.ArgumentList.Arguments)
        {
            if (isRootProviderExpr(arg.Expression))
            {
                continue;
            }
            if (!skippedTypeof && arg.Expression is TypeOfExpressionSyntax)
            {
                skippedTypeof = true;
                continue;
            }

            var typeInfo = semanticModel.GetTypeInfo(arg.Expression);
            var argType = typeInfo.Type ?? typeInfo.ConvertedType;
            if (argType is null || argType.TypeKind == Microsoft.CodeAnalysis.TypeKind.Error)
            {
                continue;
            }

            AddTypeAndRelatedTypes(argType, supplied, seen);
        }

        return supplied;
    }

    private static void AddTypeAndRelatedTypes(
        ITypeSymbol argType,
        List<string> supplied,
        HashSet<string> seen)
    {
        AddTypeSymbol(argType, supplied, seen);
        if (argType is INamedTypeSymbol named)
        {
            foreach (var iface in named.AllInterfaces)
            {
                AddTypeSymbol(iface, supplied, seen);
            }
            for (var bt = named.BaseType; bt is not null && bt.SpecialType != SpecialType.System_Object; bt = bt.BaseType)
            {
                AddTypeSymbol(bt, supplied, seen);
            }
        }
    }

    private static void AddTypeSymbol(ITypeSymbol t, List<string> supplied, HashSet<string> seen)
    {
        if (t is INamedTypeSymbol nt)
        {
            AddNamedTypeIds(nt, supplied, seen);
            return;
        }

        var display = t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            .Replace("global::", string.Empty, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(display) && seen.Add(display))
        {
            supplied.Add(display);
        }
    }

    private static void AddNamedTypeIds(INamedTypeSymbol nt, List<string> supplied, HashSet<string> seen)
    {
        var constructed = SymbolDependencyExtractor.GetConstructedTypeId(nt);
        if (!string.IsNullOrWhiteSpace(constructed) && seen.Add(constructed))
        {
            supplied.Add(constructed);
        }
        var raw = SymbolDependencyExtractor.GetTypeId(nt);
        if (!string.IsNullOrWhiteSpace(raw) && seen.Add(raw))
        {
            supplied.Add(raw);
        }
    }
}
