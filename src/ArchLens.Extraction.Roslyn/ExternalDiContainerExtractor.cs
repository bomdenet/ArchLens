using ArchLens.Model;
using Microsoft.CodeAnalysis;

namespace ArchLens.Extraction.Roslyn;

internal static class ExternalDiContainerExtractor
{
    public static void AppendAll(
        Compilation compilation,
        string projectName,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated,
        List<DiRegistration> target)
    {
        var seen = new HashSet<(string Service, string Impl, ServiceLifetimeKind Lifetime, string? ServiceKey, string? ContainerScope, string? BranchScope, bool IsTryAdd, string? FilePath, int Line, int Column)>();
        foreach (var existing in target)
        {
            seen.Add(BuildKey(existing));
        }

        AppendUnique(ScrutorDiExtractor.Extract(compilation, projectName, rootDir, getSemanticModel, includeGenerated), target, seen);
        AppendUnique(AutofacDiExtractor.Extract(compilation, projectName, rootDir, getSemanticModel, includeGenerated), target, seen);
        AppendUnique(LamarDiExtractor.Extract(compilation, projectName, rootDir, getSemanticModel, includeGenerated), target, seen);
        AppendUnique(PureDiExtractor.Extract(compilation, projectName, rootDir, getSemanticModel, includeGenerated), target, seen);
        AppendUnique(JabDiExtractor.Extract(compilation, projectName, rootDir, getSemanticModel, includeGenerated), target, seen);
    }

    private static void AppendUnique(
        List<DiRegistration> extracted,
        List<DiRegistration> target,
        HashSet<(string Service, string Impl, ServiceLifetimeKind Lifetime, string? ServiceKey, string? ContainerScope, string? BranchScope, bool IsTryAdd, string? FilePath, int Line, int Column)> seen)
    {
        foreach (var reg in extracted)
        {
            if (seen.Add(BuildKey(reg)))
            {
                target.Add(reg);
            }
        }
    }

    private static (string Service, string Impl, ServiceLifetimeKind Lifetime, string? ServiceKey, string? ContainerScope, string? BranchScope, bool IsTryAdd, string? FilePath, int Line, int Column) BuildKey(DiRegistration reg) =>
        (reg.ServiceTypeId, reg.ImplementationTypeId, reg.Lifetime, reg.ServiceKey, reg.ContainerScope, reg.BranchScope, reg.IsTryAdd, reg.Location?.FilePath, reg.Location?.Line ?? 0, reg.Location?.Column ?? 0);
}
