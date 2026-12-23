using ArchLens.Analysis;
using ArchLens.Application;
using ArchLens.Extraction.Metadata;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Query;
using ArchLens.Rules.Yaml;
using ArchLens.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace ArchLens.Mcp;

internal static class McpServiceRegistrar
{
    public static void Register(IServiceCollection services, PluginHostOptions pluginOptions)
    {
        services.AddSingleton(pluginOptions);
        services.AddSingleton<ICodeGraphExtractor, RoslynCodeGraphExtractor>();
        services.AddSingleton<ICodeGraphExtractor, MetadataCodeGraphExtractor>();
        services.AddSingleton<IPersistentGraphCache>(_ => new SqliteGraphCache());
        services.AddSingleton<IRuntimeWorkspaceHooks>(RoslynRuntimeWorkspaceHooks.Instance);
        services.AddSingleton<WorkspaceSessionManager>();
        services.AddSingleton<MetricsEngine>();
        services.AddSingleton<ArchitectureAnalyzerService>();
        services.AddSingleton<GraphSqlQueryEngine>();
        services.AddSingleton<YamlRuleSetProvider>();
        services.AddSingleton<IRuleSetProvider>(sp => sp.GetRequiredService<YamlRuleSetProvider>());
        services.AddSingleton<IConfigurableRuleSetProvider>(sp => sp.GetRequiredService<YamlRuleSetProvider>());
    }
}
