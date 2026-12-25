using System.Text;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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

        var collector = new ReferenceCollector(knownTypeIds, knownMethodIds, projectNameByAssemblyName);
        foreach (var testProj in excludedTestProjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ScanTestProjectAsync(testProj, collector, cancellationToken);
        }

        if (!collector.HasReferences)
        {
            return;
        }

        ApplyTestReferenceTags(nodes, collector);
    }

    private static async Task ScanTestProjectAsync(
        SelectedProject testProj,
        ReferenceCollector collector,
        CancellationToken cancellationToken)
    {
        Compilation? testComp;
        try
        {
            testComp = await testProj.Project.GetCompilationAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("test-refs", $"Failed to compile test project '{testProj.NormalizedName}'.", ex);
            return;
        }

        if (testComp is null)
        {
            return;
        }

        foreach (var tree in testComp.SyntaxTrees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ScanSyntaxTreeAsync(testComp, tree, collector, cancellationToken);
        }
    }

    private static async Task ScanSyntaxTreeAsync(
        Compilation testComp,
        SyntaxTree tree,
        ReferenceCollector collector,
        CancellationToken cancellationToken)
    {
        if (GeneratedCodeClassifier.IsGeneratedSyntaxTree(tree))
        {
            return;
        }

        var sm = testComp.GetSemanticModel(tree);
        var root = await tree.GetRootAsync(cancellationToken);
        foreach (var node in root.DescendantNodes())
        {
            RecordNodeSymbols(sm, node, collector, cancellationToken);
            RecordUserDefinedConversion(sm, node, collector);
        }
    }

    private static void RecordNodeSymbols(
        SemanticModel sm,
        SyntaxNode node,
        ReferenceCollector collector,
        CancellationToken cancellationToken)
    {
        switch (node)
        {
            case InvocationExpressionSyntax inv:
                RecordInvocationSymbol(sm, inv, collector, cancellationToken);
                break;
            case ObjectCreationExpressionSyntax create:
                RecordObjectCreationSymbols(sm, create, collector, cancellationToken);
                break;
            case ImplicitObjectCreationExpressionSyntax implCreate:
                RecordObjectCreationSymbols(sm, implCreate, collector, cancellationToken);
                break;
            case CommonForEachStatementSyntax fe:
                RecordForEachSymbols(sm, fe, collector);
                break;
            case BinaryExpressionSyntax bin:
                RecordUserDefinedOperatorSymbol(sm, bin, collector, cancellationToken);
                break;
            case PrefixUnaryExpressionSyntax pre:
                RecordUserDefinedOperatorSymbol(sm, pre, collector, cancellationToken);
                break;
            case PostfixUnaryExpressionSyntax post:
                RecordUserDefinedOperatorSymbol(sm, post, collector, cancellationToken);
                break;
            case CastExpressionSyntax cast:
                RecordCastConversionSymbol(sm, cast, collector, cancellationToken);
                break;
            case MemberAccessExpressionSyntax ma:
                RecordMemberAccessSymbol(sm, ma, collector, cancellationToken);
                break;
            case IdentifierNameSyntax id:
                RecordIdentifierNameSymbol(sm, id, collector, cancellationToken);
                break;
            case GenericNameSyntax gn:
                RecordGenericNameSymbol(sm, gn, collector, cancellationToken);
                break;
            case AttributeSyntax attr:
                RecordAttributeSymbol(sm, attr, collector, cancellationToken);
                break;
            case TypeDeclarationSyntax td:
                RecordTypeDeclarationSymbol(sm, td, collector, cancellationToken);
                break;
        }
    }

    private static void RecordInvocationSymbol(
        SemanticModel sm,
        InvocationExpressionSyntax inv,
        ReferenceCollector collector,
        CancellationToken cancellationToken)
    {
        var info = sm.GetSymbolInfo(inv, cancellationToken);
        var m = info.Symbol as IMethodSymbol
            ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        collector.RecordMethod(m);
    }

    private static void RecordObjectCreationSymbols(
        SemanticModel sm,
        ExpressionSyntax creation,
        ReferenceCollector collector,
        CancellationToken cancellationToken)
    {
        collector.RecordMethod(sm.GetSymbolInfo(creation, cancellationToken).Symbol as IMethodSymbol);
        collector.RecordType(sm.GetTypeInfo(creation, cancellationToken).Type);
    }

    private static void RecordForEachSymbols(
        SemanticModel sm,
        CommonForEachStatementSyntax fe,
        ReferenceCollector collector)
    {
        var feInfo = sm.GetForEachStatementInfo(fe);
        collector.RecordMethod(feInfo.GetEnumeratorMethod);
        collector.RecordMethod(feInfo.MoveNextMethod);
        collector.RecordMethod(feInfo.CurrentProperty?.GetMethod);
        collector.RecordMethod(feInfo.DisposeMethod);
    }

    private static void RecordUserDefinedOperatorSymbol(
        SemanticModel sm,
        SyntaxNode node,
        ReferenceCollector collector,
        CancellationToken cancellationToken)
    {
        if (sm.GetSymbolInfo(node, cancellationToken).Symbol is IMethodSymbol op &&
            op.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
        {
            collector.RecordMethod(op);
        }
    }

    private static void RecordCastConversionSymbol(
        SemanticModel sm,
        CastExpressionSyntax cast,
        ReferenceCollector collector,
        CancellationToken cancellationToken)
    {
        if (sm.GetSymbolInfo(cast, cancellationToken).Symbol is IMethodSymbol conv &&
            conv.MethodKind == MethodKind.Conversion)
        {
            collector.RecordMethod(conv);
        }
    }

    private static void RecordMemberAccessSymbol(
        SemanticModel sm,
        MemberAccessExpressionSyntax ma,
        ReferenceCollector collector,
        CancellationToken cancellationToken)
    {
        var sym = sm.GetSymbolInfo(ma, cancellationToken).Symbol;
        if (sym is IMethodSymbol m)
        {
            collector.RecordMethod(m);
        }
        else if (sym is IPropertySymbol or IFieldSymbol or IEventSymbol)
        {
            collector.RecordType(sym.ContainingType);
        }

        if (sm.GetSymbolInfo(ma.Expression, cancellationToken).Symbol is ITypeSymbol exprType)
        {
            collector.RecordType(exprType);
        }
    }

    private static void RecordIdentifierNameSymbol(
        SemanticModel sm,
        IdentifierNameSyntax id,
        ReferenceCollector collector,
        CancellationToken cancellationToken)
    {
        var sym = sm.GetSymbolInfo(id, cancellationToken).Symbol;
        if (sym is ITypeSymbol t)
        {
            collector.RecordType(t);
        }
        else if (sym is IMethodSymbol m)
        {
            collector.RecordMethod(m);
        }
        else if (sym is IPropertySymbol or IFieldSymbol or IEventSymbol)
        {
            collector.RecordType(sym.ContainingType);
        }
    }

    private static void RecordGenericNameSymbol(
        SemanticModel sm,
        GenericNameSyntax gn,
        ReferenceCollector collector,
        CancellationToken cancellationToken)
    {
        var sym = sm.GetSymbolInfo(gn, cancellationToken).Symbol;
        if (sym is ITypeSymbol t)
        {
            collector.RecordType(t);
        }
        else if (sym is IMethodSymbol m)
        {
            collector.RecordMethod(m);
        }
    }

    private static void RecordAttributeSymbol(
        SemanticModel sm,
        AttributeSyntax attr,
        ReferenceCollector collector,
        CancellationToken cancellationToken)
    {
        var attrType = sm.GetTypeInfo(attr, cancellationToken).Type
            ?? sm.GetSymbolInfo(attr, cancellationToken).Symbol?.ContainingType;
        collector.RecordType(attrType);
    }

    private static void RecordTypeDeclarationSymbol(
        SemanticModel sm,
        TypeDeclarationSyntax td,
        ReferenceCollector collector,
        CancellationToken cancellationToken)
    {
        if (sm.GetDeclaredSymbol(td, cancellationToken) is not INamedTypeSymbol testType)
        {
            return;
        }

        collector.RecordType(testType.BaseType);
        foreach (var iface in testType.AllInterfaces)
        {
            collector.RecordType(iface);
        }

        if (!collector.TrackMethods)
        {
            return;
        }

        foreach (var m in testType.GetMembers().OfType<IMethodSymbol>())
        {
            if (m.OverriddenMethod is not null)
            {
                collector.RecordMethod(m.OverriddenMethod);
            }
        }
    }

    private static void RecordUserDefinedConversion(
        SemanticModel sm,
        SyntaxNode node,
        ReferenceCollector collector)
    {
        if (node is not ExpressionSyntax expr || node is LiteralExpressionSyntax)
        {
            return;
        }

        var conv = sm.GetConversion(expr);
        if (conv.IsUserDefined && conv.MethodSymbol is { } userConv)
        {
            collector.RecordMethod(userConv);
        }
    }

    private static void ApplyTestReferenceTags(List<CodeNode> nodes, ReferenceCollector collector)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (!collector.IsReferenced(n))
            {
                continue;
            }

            var updatedMeta = n.Metadata is not null
                ? new Dictionary<string, string>(n.Metadata, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            updatedMeta[MetadataKeys.ReferencedByTests] = "true";
            nodes[i] = n with { Metadata = updatedMeta };
        }
    }

    private sealed class ReferenceCollector
    {
        private readonly HashSet<string> _knownTypeIds;
        private readonly HashSet<string> _knownMethodIds;
        private readonly IReadOnlyDictionary<string, string> _projectNameByAssemblyName;
        private readonly HashSet<string> _referencedTypes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _referencedMethods = new(StringComparer.Ordinal);

        public ReferenceCollector(
            HashSet<string> knownTypeIds,
            HashSet<string> knownMethodIds,
            IReadOnlyDictionary<string, string> projectNameByAssemblyName)
        {
            _knownTypeIds = knownTypeIds;
            _knownMethodIds = knownMethodIds;
            _projectNameByAssemblyName = projectNameByAssemblyName;
            TrackMethods = knownMethodIds.Count > 0;
        }

        public bool TrackMethods { get; }

        public bool HasReferences => _referencedTypes.Count > 0 || _referencedMethods.Count > 0;

        public bool IsReferenced(CodeNode node) =>
            (node.Kind == NodeKind.Type && _referencedTypes.Contains(node.Id)) ||
            (node.Kind == NodeKind.Method && _referencedMethods.Contains(node.Id));

        public void RecordType(ITypeSymbol? typeSym)
        {
            if (typeSym is null) return;
            if (typeSym is IArrayTypeSymbol arr) { RecordType(arr.ElementType); return; }
            if (typeSym is IPointerTypeSymbol ptr) { RecordType(ptr.PointedAtType); return; }
            if (typeSym is not INamedTypeSymbol named) return;

            RecordNamedType(named);
        }

        public void RecordMethod(IMethodSymbol? methodSym)
        {
            if (methodSym is null) return;
            RecordType(methodSym.ContainingType);
            foreach (var ta in methodSym.TypeArguments)
            {
                RecordType(ta);
            }
            if (!TrackMethods) return;

            RecordResolvedMethodId(methodSym);
            if (methodSym.ReducedFrom is { } reduced)
            {
                RecordResolvedMethodId(reduced);
            }
            if (methodSym.OverriddenMethod is { } overridden)
            {
                RecordResolvedMethodId(overridden);
            }
        }

        private void RecordNamedType(INamedTypeSymbol named)
        {
            var effective = named.IsExtension && named.ContainingType is { } extOwner ? extOwner : named;
            var orig = effective.OriginalDefinition;
            var rawId = SymbolDependencyExtractor.GetTypeId(orig);
            TryAddKnownType(rawId, orig);

            foreach (var ta in named.TypeArguments)
            {
                RecordType(ta);
            }
            if (named.ContainingType is { } outer && !outer.IsExtension)
            {
                RecordType(outer);
            }
        }

        private void TryAddKnownType(string rawId, INamedTypeSymbol orig)
        {
            if (_knownTypeIds.Contains(rawId))
            {
                _referencedTypes.Add(rawId);
                return;
            }

            if (orig.ContainingAssembly?.Name is { } asmName &&
                _projectNameByAssemblyName.TryGetValue(asmName, out var projName))
            {
                var qualified = $"{projName}::{rawId}";
                if (_knownTypeIds.Contains(qualified))
                {
                    _referencedTypes.Add(qualified);
                }
            }
        }

        private void RecordResolvedMethodId(IMethodSymbol methodSym)
        {
            var resolved = SymbolDependencyExtractor.ResolveKnownMethodId(methodSym, _knownMethodIds, _projectNameByAssemblyName);
            if (resolved is not null)
            {
                _referencedMethods.Add(resolved);
            }
        }
    }
}
