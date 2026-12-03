using ArchLens.Analysis;
using ArchLens.Model;
using Xunit;

namespace ArchLens.Tests;

public sealed class V0164PolishTests
{
    [Fact]
    public void DeadCode_CompilerPolyfills_NotFlaggedInTypeOrMethodScope()
    {
        var nodes = new List<CodeNode>
        {
            new("proj:MyGen", "MyGen", "MyGen", NodeKind.Project, "MyGen",
                Metadata: new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary" }),
            new("System.Runtime.CompilerServices.IsExternalInit", "IsExternalInit",
                "System.Runtime.CompilerServices.IsExternalInit", NodeKind.Type, "MyGen",
                "System.Runtime.CompilerServices", TypeKind.Class, AccessibilityKind.Internal),
            new("System.Runtime.CompilerServices.RequiredMemberAttribute", "RequiredMemberAttribute",
                "System.Runtime.CompilerServices.RequiredMemberAttribute", NodeKind.Type, "MyGen",
                "System.Runtime.CompilerServices", TypeKind.Class, AccessibilityKind.Internal),
            new("System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute", "SetsRequiredMembersAttribute",
                "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute", NodeKind.Type, "MyGen",
                "System.Diagnostics.CodeAnalysis", TypeKind.Class, AccessibilityKind.Internal),
            new("System.Index", "Index", "System.Index", NodeKind.Type, "MyGen",
                "System", TypeKind.Struct, AccessibilityKind.Internal),
            new("System.Index.GetOffset(int)", "GetOffset", "System.Index.GetOffset(int)", NodeKind.Method, "MyGen",
                "System", Accessibility: AccessibilityKind.Public, ContainingTypeId: "System.Index",
                Metadata: new Dictionary<string, string> { ["methodKind"] = "Ordinary" }),
            new("MyGen.DeadInternalHelper", "DeadInternalHelper", "MyGen.DeadInternalHelper", NodeKind.Type, "MyGen",
                "MyGen", TypeKind.Class, AccessibilityKind.Internal),
            new("MyGen.DeadInternalHelper.Unused()", "Unused", "MyGen.DeadInternalHelper.Unused()", NodeKind.Method, "MyGen",
                "MyGen", Accessibility: AccessibilityKind.Internal, ContainingTypeId: "MyGen.DeadInternalHelper",
                Metadata: new Dictionary<string, string> { ["methodKind"] = "Ordinary" })
        };

        var graph = new CodeGraph("C:/repo", nodes, [], [new ProjectInfo("MyGen", "src/MyGen/MyGen.csproj", "netstandard2.0", [], [], 5, 2)]);
        var analyzer = new ArchitectureAnalyzerService();

        var typeReport = analyzer.AnalyzeDeadCode(graph, NodeKind.Type, profile: "strict");
        Assert.DoesNotContain(typeReport.Candidates, c => c.FullName == "System.Runtime.CompilerServices.IsExternalInit");
        Assert.DoesNotContain(typeReport.Candidates, c => c.FullName == "System.Runtime.CompilerServices.RequiredMemberAttribute");
        Assert.DoesNotContain(typeReport.Candidates, c => c.FullName == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute");
        Assert.DoesNotContain(typeReport.Candidates, c => c.FullName == "System.Index");
        Assert.Contains(typeReport.Candidates, c => c.FullName == "MyGen.DeadInternalHelper");

        var methodReport = analyzer.AnalyzeDeadCode(graph, NodeKind.Method, profile: "strict");
        Assert.DoesNotContain(methodReport.Candidates, c => c.FullName == "System.Index.GetOffset(int)");
        Assert.Contains(methodReport.Candidates, c => c.FullName == "MyGen.DeadInternalHelper.Unused()");
    }

    [Fact]
    public void TopologyInferrer_ReusableLibrariesWithToolsDocsExe_RecommendsLibraryPreset()
    {
        var nodes = new List<CodeNode>
        {
            new("proj:CsvLib", "CsvLib", "CsvLib", NodeKind.Project, "CsvLib",
                Metadata: new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary", ["isReusableLibrary"] = "true" }),
            new("proj:CsvLib.Generators", "CsvLib.Generators", "CsvLib.Generators", NodeKind.Project, "CsvLib.Generators",
                Metadata: new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary", ["isReusableLibrary"] = "true" }),
            new("proj:CsvLib.Docs", "CsvLib.Docs", "CsvLib.Docs", NodeKind.Project, "CsvLib.Docs",
                Metadata: new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication" }),
            new("CsvLib.CsvReader", "CsvReader", "CsvLib.CsvReader", NodeKind.Type, "CsvLib", "CsvLib", TypeKind.Class, AccessibilityKind.Public,
                Metadata: new Dictionary<string, string> { ["isReusableLibrary"] = "true" }),
            new("CsvLib.Generators.Gen", "Gen", "CsvLib.Generators.Gen", NodeKind.Type, "CsvLib.Generators", "CsvLib.Generators", TypeKind.Class, AccessibilityKind.Public,
                Metadata: new Dictionary<string, string> { ["isReusableLibrary"] = "true" }),
            new("CsvLib.Docs.Program", "Program", "CsvLib.Docs.Program", NodeKind.Type, "CsvLib.Docs", "CsvLib.Docs", TypeKind.Class, AccessibilityKind.Internal,
                Metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" })
        };

        var projects = new List<ProjectInfo>
        {
            new("CsvLib", "src/CsvLib/CsvLib.csproj", "net10.0", [], [], 1, 1),
            new("CsvLib.Generators", "src/CsvLib.Generators/CsvLib.Generators.csproj", "netstandard2.0", [], [], 1, 1),
            new("CsvLib.Docs", "tools/CsvLib.Docs/CsvLib.Docs.csproj", "net10.0", ["CsvLib"], [], 1, 1)
        };

        var graph = new CodeGraph("C:/repo", nodes, [], projects);
        var suggested = new ArchitectureAnalyzerService().SuggestConfig(graph);
        Assert.Equal("library", suggested.RecommendedPreset);
    }
}
