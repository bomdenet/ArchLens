namespace ArchLens.Mcp;

/// <summary>
/// Agent-facing guidance sent during the MCP initialize handshake. Keep this short and
/// workflow-oriented: tool descriptions explain individual capabilities, while these
/// instructions explain when the server is worth using and how to react to partial results.
/// </summary>
internal static class ArchLensGuidance
{
    internal const string ServerInstructions = """
        ArchLens is a C#/.NET architecture analysis server. Most analysis tools are read-only; diff can save baseline state. Use it when working in a .NET solution, especially before refactors and after code changes.
        Start with overview to map projects, dependencies, cycles, and workspace health. If .archlens.yaml is missing, call suggest_config or check_rules with a preset.
        Before changing a widely referenced type, interface, or namespace, call impact and inspect_symbol. After changes, call check_rules and diff with gitRef "HEAD" to verify cycles, violations, complexity, and dead code.
        If a result reports degraded or partial, fix restore/build errors first and do not treat skipped projects as clean.
        """;
}
