using ArchLens.Model;

namespace ArchLens.Runtime;

internal static class RuntimeWorkspaceHooksResolver
{
    public static IRuntimeWorkspaceHooks Resolve(IReadOnlyList<ICodeGraphExtractor> extractors) =>
        extractors.OfType<IRuntimeWorkspaceHooksProvider>().FirstOrDefault()?.WorkspaceHooks
        ?? NullRuntimeWorkspaceHooks.Instance;
}
