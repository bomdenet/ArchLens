using ArchLens.Analysis;
using ArchLens.Model;
using Xunit;

namespace ArchLens.Tests;

public sealed class PolyfillAndLibraryTopologyTests
{
    [Fact]
    public void DeadCode_CompilerPolyfills_NotFlaggedInTypeOrMethodScope()
    {
        var nodes = new List<CodeNode>
        {
            new CodeNode(
                "proj:MyGen",
                "MyGen",
                "MyGen",
                NodeKind.Project,
                "MyGen")
            {
                Metadata = new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary" }
            },
            new CodeNode(
                "System.Runtime.CompilerServices.IsExternalInit",
                "IsExternalInit",
                "System.Runtime.CompilerServices.IsExternalInit",
                NodeKind.Type,
                "MyGen")
            {
                Namespace = "System.Runtime.CompilerServices",
                TypeKind = TypeKind.Class
            },
            new CodeNode(
                "System.Runtime.CompilerServices.RequiredMemberAttribute",
                "RequiredMemberAttribute",
                "System.Runtime.CompilerServices.RequiredMemberAttribute",
                NodeKind.Type,
                "MyGen")
            {
                Namespace = "System.Runtime.CompilerServices",
                TypeKind = TypeKind.Class
            },
            new CodeNode(
                "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute",
                "SetsRequiredMembersAttribute",
                "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute",
                NodeKind.Type,
                "MyGen")
            {
                Namespace = "System.Diagnostics.CodeAnalysis",
                TypeKind = TypeKind.Class
            },
            new CodeNode(
                "System.Index",
                "Index",
                "System.Index",
                NodeKind.Type,
                "MyGen")
            {
                Namespace = "System",
                TypeKind = TypeKind.Struct
            },
            new CodeNode(
                "System.Index.GetOffset(int)",
                "GetOffset",
                "System.Index.GetOffset(int)",
                NodeKind.Method,
                "MyGen")
            {
                Namespace = "System",
                Accessibility = AccessibilityKind.Public,
                Metadata = new Dictionary<string, string> { ["methodKind"] = "Ordinary" },
                ContainingTypeId = "System.Index"
            },
            new CodeNode(
                "MyGen.DeadInternalHelper",
                "DeadInternalHelper",
                "MyGen.DeadInternalHelper",
                NodeKind.Type,
                "MyGen")
            {
                Namespace = "MyGen",
                TypeKind = TypeKind.Class
            },
            new CodeNode(
                "MyGen.DeadInternalHelper.Unused()",
                "Unused",
                "MyGen.DeadInternalHelper.Unused()",
                NodeKind.Method,
                "MyGen")
            {
                Namespace = "MyGen",
                Metadata = new Dictionary<string, string> { ["methodKind"] = "Ordinary" },
                ContainingTypeId = "MyGen.DeadInternalHelper"
            }
        };

        var graph = new CodeGraph(
            "C:/repo",
            nodes,
            [],
            new CodeGraphOptions
            {
                Projects = [new ProjectInfo("MyGen", "src/MyGen/MyGen.csproj", "netstandard2.0", [], [], 5, 2)]
            }
        );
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
            new CodeNode(
                "proj:CsvLib",
                "CsvLib",
                "CsvLib",
                NodeKind.Project,
                "CsvLib")
            {
                Metadata = new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary", ["isReusableLibrary"] = "true" }
            },
            new CodeNode(
                "proj:CsvLib.Generators",
                "CsvLib.Generators",
                "CsvLib.Generators",
                NodeKind.Project,
                "CsvLib.Generators")
            {
                Metadata = new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary", ["isReusableLibrary"] = "true" }
            },
            new CodeNode(
                "proj:CsvLib.Docs",
                "CsvLib.Docs",
                "CsvLib.Docs",
                NodeKind.Project,
                "CsvLib.Docs")
            {
                Metadata = new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication" }
            },
            new CodeNode(
                "CsvLib.CsvReader",
                "CsvReader",
                "CsvLib.CsvReader",
                NodeKind.Type,
                "CsvLib")
            {
                Namespace = "CsvLib",
                TypeKind = TypeKind.Class,
                Accessibility = AccessibilityKind.Public,
                Metadata = new Dictionary<string, string> { ["isReusableLibrary"] = "true" }
            },
            new CodeNode(
                "CsvLib.Generators.Gen",
                "Gen",
                "CsvLib.Generators.Gen",
                NodeKind.Type,
                "CsvLib.Generators")
            {
                Namespace = "CsvLib.Generators",
                TypeKind = TypeKind.Class,
                Accessibility = AccessibilityKind.Public,
                Metadata = new Dictionary<string, string> { ["isReusableLibrary"] = "true" }
            },
            new CodeNode(
                "CsvLib.Docs.Program",
                "Program",
                "CsvLib.Docs.Program",
                NodeKind.Type,
                "CsvLib.Docs")
            {
                Namespace = "CsvLib.Docs",
                TypeKind = TypeKind.Class,
                Metadata = new Dictionary<string, string> { ["isEntryPointMain"] = "true" }
            }
        };

        var projects = new List<ProjectInfo>
        {
            new("CsvLib", "src/CsvLib/CsvLib.csproj", "net10.0", [], [], 1, 1),
            new("CsvLib.Generators", "src/CsvLib.Generators/CsvLib.Generators.csproj", "netstandard2.0", [], [], 1, 1),
            new("CsvLib.Docs", "tools/CsvLib.Docs/CsvLib.Docs.csproj", "net10.0", ["CsvLib"], [], 1, 1)
        };

        var graph = new CodeGraph(
            "C:/repo",
            nodes,
            [],
            new CodeGraphOptions
            {
                Projects = projects
            }
        );
        var suggested = new ArchitectureAnalyzerService().SuggestConfig(graph);
        Assert.Equal("library", suggested.RecommendedPreset);
    }
}
