using System.Text;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynTestReferenceScanner
{
    internal static async Task TagTestReferencedProductionNodesAsync(
        List<SelectedProject> excludedTestProjects,
        List<CodeNode> nodes,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        IReadOnlyDictionary<string, string> projectNameByAssemblyName,
        CancellationToken cancellationToken)
    {
        if (excludedTestProjects.Count == 0 || (knownTypeIds.Count == 0 && knownMethodIds.Count == 0))
        {
            return;
        }

        var referencedTypes = new HashSet<string>(StringComparer.Ordinal);
        var referencedMethods = new HashSet<string>(StringComparer.Ordinal);
        var trackMethods = knownMethodIds.Count > 0;

        void RecordType(ITypeSymbol? typeSym)
        {
            if (typeSym is null) return;
            if (typeSym is IArrayTypeSymbol arr) { RecordType(arr.ElementType); return; }
            if (typeSym is IPointerTypeSymbol ptr) { RecordType(ptr.PointedAtType); return; }
            if (typeSym is not INamedTypeSymbol named) return;

            var effective = named.IsExtension && named.ContainingType is { } extOwner ? extOwner : named;
            var orig = effective.OriginalDefinition;
            var rawId = SymbolDependencyExtractor.GetTypeId(orig);
            if (knownTypeIds.Contains(rawId))
            {
                referencedTypes.Add(rawId);
            }
            else if (orig.ContainingAssembly?.Name is { } asmName &&
                     projectNameByAssemblyName.TryGetValue(asmName, out var projName))
            {
                var qualified = $"{projName}::{rawId}";
                if (knownTypeIds.Contains(qualified))
                {
                    referencedTypes.Add(qualified);
                }
            }

            foreach (var ta in named.TypeArguments)
            {
                RecordType(ta);
            }
            if (named.ContainingType is { } outer && !outer.IsExtension)
            {
                RecordType(outer);
            }
        }

        void RecordMethod(IMethodSymbol? methodSym)
        {
            if (methodSym is null) return;
            RecordType(methodSym.ContainingType);
            foreach (var ta in methodSym.TypeArguments)
            {
                RecordType(ta);
            }
            if (!trackMethods) return;

            var resolved = SymbolDependencyExtractor.ResolveKnownMethodId(methodSym, knownMethodIds, projectNameByAssemblyName);
            if (resolved is not null)
            {
                referencedMethods.Add(resolved);
            }
            if (methodSym.ReducedFrom is { } reduced)
            {
                var reducedId = SymbolDependencyExtractor.ResolveKnownMethodId(reduced, knownMethodIds, projectNameByAssemblyName);
                if (reducedId is not null) referencedMethods.Add(reducedId);
            }
            if (methodSym.OverriddenMethod is { } overridden)
            {
                var overriddenId = SymbolDependencyExtractor.ResolveKnownMethodId(overridden, knownMethodIds, projectNameByAssemblyName);
                if (overriddenId is not null) referencedMethods.Add(overriddenId);
            }
        }

        foreach (var testProj in excludedTestProjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Compilation? testComp;
            try
            {
                testComp = await testProj.Project.GetCompilationAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                continue;
            }
            if (testComp is null) continue;

            foreach (var tree in testComp.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (GeneratedCodeClassifier.IsGeneratedSyntaxTree(tree))
                {
                    continue;
                }

                var sm = testComp.GetSemanticModel(tree);
                var root = await tree.GetRootAsync(cancellationToken);

                foreach (var node in root.DescendantNodes())
                {
                    switch (node)
                    {
                        case Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax inv:
                        {
                            var info = sm.GetSymbolInfo(inv, cancellationToken);
                            var m = info.Symbol as IMethodSymbol
                                ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
                            RecordMethod(m);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax create:
                        {
                            RecordMethod(sm.GetSymbolInfo(create, cancellationToken).Symbol as IMethodSymbol);
                            RecordType(sm.GetTypeInfo(create, cancellationToken).Type);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.ImplicitObjectCreationExpressionSyntax implCreate:
                        {
                            RecordMethod(sm.GetSymbolInfo(implCreate, cancellationToken).Symbol as IMethodSymbol);
                            RecordType(sm.GetTypeInfo(implCreate, cancellationToken).Type);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.CommonForEachStatementSyntax fe:
                        {
                            var feInfo = sm.GetForEachStatementInfo(fe);
                            RecordMethod(feInfo.GetEnumeratorMethod);
                            RecordMethod(feInfo.MoveNextMethod);
                            RecordMethod(feInfo.CurrentProperty?.GetMethod);
                            RecordMethod(feInfo.DisposeMethod);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.BinaryExpressionSyntax bin:
                        {
                            if (sm.GetSymbolInfo(bin, cancellationToken).Symbol is IMethodSymbol op &&
                                op.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
                            {
                                RecordMethod(op);
                            }
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.PrefixUnaryExpressionSyntax pre:
                        {
                            if (sm.GetSymbolInfo(pre, cancellationToken).Symbol is IMethodSymbol op &&
                                op.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
                            {
                                RecordMethod(op);
                            }
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax post:
                        {
                            if (sm.GetSymbolInfo(post, cancellationToken).Symbol is IMethodSymbol op &&
                                op.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
                            {
                                RecordMethod(op);
                            }
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.CastExpressionSyntax cast:
                        {
                            if (sm.GetSymbolInfo(cast, cancellationToken).Symbol is IMethodSymbol conv &&
                                conv.MethodKind == MethodKind.Conversion)
                            {
                                RecordMethod(conv);
                            }
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax ma:
                        {
                            var sym = sm.GetSymbolInfo(ma, cancellationToken).Symbol;
                            if (sym is IMethodSymbol m) RecordMethod(m);
                            else if (sym is IPropertySymbol or IFieldSymbol or IEventSymbol) RecordType(sym.ContainingType);
                            if (sm.GetSymbolInfo(ma.Expression, cancellationToken).Symbol is ITypeSymbol exprType) RecordType(exprType);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax id:
                        {
                            var sym = sm.GetSymbolInfo(id, cancellationToken).Symbol;
                            if (sym is ITypeSymbol t) RecordType(t);
                            else if (sym is IMethodSymbol m) RecordMethod(m);
                            else if (sym is IPropertySymbol or IFieldSymbol or IEventSymbol) RecordType(sym.ContainingType);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.GenericNameSyntax gn:
                        {
                            var sym = sm.GetSymbolInfo(gn, cancellationToken).Symbol;
                            if (sym is ITypeSymbol t) RecordType(t);
                            else if (sym is IMethodSymbol m) RecordMethod(m);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.AttributeSyntax attr:
                        {
                            var attrType = sm.GetTypeInfo(attr, cancellationToken).Type
                                ?? sm.GetSymbolInfo(attr, cancellationToken).Symbol?.ContainingType;
                            RecordType(attrType);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax td:
                        {
                            if (sm.GetDeclaredSymbol(td, cancellationToken) is INamedTypeSymbol testType)
                            {
                                RecordType(testType.BaseType);
                                foreach (var iface in testType.AllInterfaces) RecordType(iface);
                                if (trackMethods)
                                {
                                    foreach (var m in testType.GetMembers().OfType<IMethodSymbol>())
                                    {
                                        if (m.OverriddenMethod is not null) RecordMethod(m.OverriddenMethod);
                                    }
                                }
                            }
                            break;
                        }
                    }

                    if (node is Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax expr &&
                        node is not Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax)
                    {
                        var conv = sm.GetConversion(expr);
                        if (conv.IsUserDefined && conv.MethodSymbol is { } userConv)
                        {
                            RecordMethod(userConv);
                        }
                    }
                }
            }
        }

        if (referencedTypes.Count == 0 && referencedMethods.Count == 0)
        {
            return;
        }

        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            var matched = (n.Kind == NodeKind.Type && referencedTypes.Contains(n.Id)) ||
                          (n.Kind == NodeKind.Method && referencedMethods.Contains(n.Id));
            if (!matched) continue;

            var updatedMeta = n.Metadata is not null
                ? new Dictionary<string, string>(n.Metadata, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            updatedMeta["referencedByTests"] = "true";
            nodes[i] = n with { Metadata = updatedMeta };
        }
    }

}
