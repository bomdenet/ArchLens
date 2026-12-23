using System.Text;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

namespace ArchLens.Extraction.Roslyn;

internal enum RestoreAssetsState { Unknown, Healthy, HealthyWithWarningsOnly, Missing, Failed }

internal sealed class WarmWorkspaceSession(
    List<MSBuildWorkspace> workspaces,
    List<Solution> solutions,
    Dictionary<string, CsprojMetadata> projectMetaByPath)
{
    private int _refCount = 1; // Initial reference owned by _warmSessions dictionary

    public object SyncLock { get; } = new();
    public List<Solution> Solutions { get; } = solutions;
    public Dictionary<string, CsprojMetadata> ProjectMetaByPath { get; } = projectMetaByPath;
    public long LastAccessSequence { get; set; }
    public long LastAccessUtcTicks { get; set; }

    public bool TryAcquire()
    {
        while (true)
        {
            var current = Volatile.Read(ref _refCount);
            if (current <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            lock (SyncLock)
            {
                foreach (var ws in workspaces)
                {
                    try { ws.Dispose(); } catch { }
                }
                workspaces.Clear();
                Solutions.Clear();
            }
        }
    }
}

internal sealed record SelectedProject(Project Project, string NormalizedName, string? TargetFramework);
internal sealed record CompiledProject(SelectedProject Selected, Compilation Compilation, List<INamedTypeSymbol> Types, IMethodSymbol? EntryPointMethod);
