using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ArchLens.Extraction.Roslyn;

internal static class SymbolReflectionResolver
{
    internal static void TryRecordReflectedMethodTarget(
        InvocationExpressionSyntax invocation,
        IMethodSymbol invoked,
        SemanticModel semanticModel,
        Action<IMethodSymbol> onTarget)
    {
        foreach (var member in ResolveReflectedMethods(invocation, invoked, semanticModel))
        {
            onTarget(member);
        }
    }

    internal static IEnumerable<IMethodSymbol> ResolveReflectedMethods(
        InvocationExpressionSyntax invocation,
        IMethodSymbol invoked,
        SemanticModel semanticModel)
    {
        if (!IsSupportedReflectionInvocation(invocation, invoked) ||
            invocation.Expression is not MemberAccessExpressionSyntax ma)
        {
            yield break;
        }

        var reflectedType = ResolveReflectedTypeExpression(ma.Expression, semanticModel);
        if (reflectedType is null)
        {
            yield break;
        }

        var methodName = ResolveConstantMethodName(invocation.ArgumentList.Arguments[0].Expression, semanticModel);
        if (string.IsNullOrWhiteSpace(methodName))
        {
            yield break;
        }

        for (var cur = reflectedType.OriginalDefinition; cur is not null; cur = cur.BaseType?.OriginalDefinition)
        {
            var matched = false;
            foreach (var member in cur.GetMembers(methodName).OfType<IMethodSymbol>())
            {
                yield return member;
                matched = true;
            }
            if (!matched)
            {
                var explicitSuffix = "." + methodName;
                foreach (var member in cur.GetMembers().OfType<IMethodSymbol>())
                {
                    if (member.MethodKind == MethodKind.ExplicitInterfaceImplementation &&
                        member.Name.EndsWith(explicitSuffix, StringComparison.Ordinal))
                    {
                        yield return member;
                        matched = true;
                    }
                }
            }
            if (matched)
            {
                break;
            }
        }
    }

    private static bool IsSupportedReflectionInvocation(InvocationExpressionSyntax invocation, IMethodSymbol invoked) =>
        invoked.Name is ("GetMethod" or "GetRuntimeMethod" or "GetMember" or "GetDeclaredMethod" or "GetDeclaredMethods") &&
        invoked.ContainingType?.ToDisplayString() is ("System.Type" or "System.Reflection.TypeInfo" or "System.Reflection.RuntimeReflectionExtensions") &&
        invocation.ArgumentList.Arguments.Count > 0;

    internal static INamedTypeSymbol? ResolveReflectedTypeExpression(ExpressionSyntax expr, SemanticModel semanticModel)
    {
        while (expr is ParenthesizedExpressionSyntax paren)
        {
            expr = paren.Expression;
        }

        if (expr is TypeOfExpressionSyntax typeofExpr)
        {
            return semanticModel.GetTypeInfo(typeofExpr.Type).Type as INamedTypeSymbol;
        }

        if (expr is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "GetTypeInfo" } getTypeInfoMa })
        {
            return ResolveReflectedTypeExpression(getTypeInfoMa.Expression, semanticModel);
        }

        if (expr is IdentifierNameSyntax idExpr)
        {
            return ResolveIdentifierReflectedType(idExpr, semanticModel);
        }

        return null;
    }

    private static INamedTypeSymbol? ResolveIdentifierReflectedType(IdentifierNameSyntax idExpr, SemanticModel semanticModel)
    {
        var sym = semanticModel.GetSymbolInfo(idExpr).Symbol;
        if (sym is ILocalSymbol local &&
            local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax localDecl &&
            localDecl.Initializer?.Value is { } localInit)
        {
            return ResolveReflectedTypeExpression(localInit, semanticModel);
        }
        if (sym is IFieldSymbol field &&
            field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax fieldDecl &&
            fieldDecl.Initializer?.Value is { } fieldInit)
        {
            var fieldModel = fieldDecl.SyntaxTree == semanticModel.SyntaxTree
                ? semanticModel
                : semanticModel.Compilation.GetSemanticModel(fieldDecl.SyntaxTree);
            return ResolveReflectedTypeExpression(fieldInit, fieldModel);
        }

        return null;
    }

    internal static string? ResolveConstantMethodName(ExpressionSyntax nameArgExpr, SemanticModel semanticModel)
    {
        var constName = semanticModel.GetConstantValue(nameArgExpr);
        if (constName.HasValue && constName.Value is string s && !string.IsNullOrWhiteSpace(s))
        {
            return s;
        }

        if (nameArgExpr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression))
        {
            return lit.Token.ValueText;
        }

        if (IsNameofInvocation(nameArgExpr) &&
            nameArgExpr is InvocationExpressionSyntax { ArgumentList.Arguments.Count: 1 } nameofInv)
        {
            var arg = nameofInv.ArgumentList.Arguments[0].Expression;
            return arg switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                _ => null
            };
        }

        return null;
    }

    internal static bool IsNameofInvocation(SyntaxNode node) =>
        node is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } };
}
