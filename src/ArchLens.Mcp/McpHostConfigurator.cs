using System.Reflection;
using ArchLens.Analysis;
using ArchLens.Extraction.Metadata;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Query;
using ArchLens.Rules.Yaml;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ArchLens.Mcp;

internal static class McpHostConfigurator
{
    public static (PluginHostOptions PluginOptions, string[] HostArgs) ParseArgs(string[] args)
    {
        var allowPlugins = args.Any(a => a.Equals("--allow-plugins", StringComparison.OrdinalIgnoreCase)) ||
                           string.Equals(Environment.GetEnvironmentVariable("ARCHLENS_ALLOW_PLUGINS"), "1", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(Environment.GetEnvironmentVariable("ARCHLENS_ALLOW_PLUGINS"), "true", StringComparison.OrdinalIgnoreCase);

        var explicitPluginsDir = Environment.GetEnvironmentVariable("ARCHLENS_PLUGINS_DIR");
        var hostArgs = new List<string>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--allow-plugins", StringComparison.OrdinalIgnoreCase))
            {
                allowPlugins = true;
                continue;
            }

            if (args[i].Equals("--plugins", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                explicitPluginsDir = args[++i];
                allowPlugins = true;
                continue;
            }

            hostArgs.Add(args[i]);
        }

        return (new PluginHostOptions(allowPlugins, explicitPluginsDir), hostArgs.ToArray());
    }

    public static void ConfigureLogging(ILoggingBuilder logging)
    {
        // All logs must go to stderr so stdout carries only JSON-RPC frames.
        logging.ClearProviders();
        logging.AddProvider(new CleanStderrLoggerProvider(LogLevel.Warning));
        logging.SetMinimumLevel(LogLevel.Warning);
    }

    public static void RegisterServices(IServiceCollection services, PluginHostOptions pluginOptions)
    {
        services.AddSingleton(pluginOptions);
        services.AddSingleton<ICodeGraphExtractor, RoslynCodeGraphExtractor>();
        services.AddSingleton<ICodeGraphExtractor, MetadataCodeGraphExtractor>();
        services.AddSingleton<IPersistentGraphCache>(_ => new SqliteGraphCache());
        services.AddSingleton<WorkspaceSessionManager>();
        services.AddSingleton<MetricsEngine>();
        services.AddSingleton<ArchitectureAnalyzerService>();
        services.AddSingleton<GraphSqlQueryEngine>();
        services.AddSingleton<IRuleSetProvider, YamlRuleSetProvider>();
    }

    public static string GetServerVersion() =>
        typeof(ArchLensTools).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
            ?? typeof(ArchLensTools).Assembly.GetName().Version?.ToString(3)
            ?? "0.0.0";

    public static void ConfigureRequestFilters(IMcpServerBuilder serverBuilder) =>
        serverBuilder.WithRequestFilters(filters =>
        {
            var toolAllowedParams = ToolArgumentValidator.BuildAllowedToolParameterMap(typeof(ArchLensTools));
            filters.AddListToolsFilter(next => async (context, cancellationToken) =>
            {
                var result = await next(context, cancellationToken);
                McpSchemaEnhancer.ApplyListToolsFilter(result);
                return result;
            });
            filters.AddCallToolFilter(next => async (context, cancellationToken) =>
            {
                var toolName = context.Params?.Name ?? "tool";
                if (context.Params?.Arguments is { Count: > 0 } providedArgs &&
                    toolAllowedParams.TryGetValue(toolName, out var allowedParams))
                {
                    var validationError = ToolArgumentValidator.Validate(
                        toolName, providedArgs, allowedParams, out var normalizedIntegralArgs);
                    if (validationError is not null)
                    {
                        return McpResponseFormatter.Error(
                            "invalid_argument",
                            validationError.Message,
                            hint: validationError.Hint);
                    }

                    if (normalizedIntegralArgs is not null && context.Params is not null)
                    {
                        context.Params.Arguments = normalizedIntegralArgs;
                    }
                }

                try
                {
                    return await next(context, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException or FormatException)
                {
                    return McpResponseFormatter.Error(
                        "invalid_argument",
                        $"Invalid arguments for '{toolName}': {McpResponseFormatter.CleanExceptionMessage(ex)}",
                        hint: "Check the required parameter names and JSON value types in tools/list and try again.");
                }
            });
            filters.AddGetPromptFilter(next => async (context, cancellationToken) =>
            {
                try
                {
                    return await next(context, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException or FormatException)
                {
                    var promptName = context.Params?.Name ?? "prompt";
                    throw new McpProtocolException(
                        $"Invalid arguments for prompt '{promptName}': {McpResponseFormatter.CleanExceptionMessage(ex)}",
                        McpErrorCode.InvalidParams);
                }
            });
            filters.AddReadResourceFilter(next => async (context, cancellationToken) =>
            {
                if (string.IsNullOrWhiteSpace(context.Params?.Uri))
                {
                    throw new McpProtocolException(
                        "Missing required parameter 'uri' for resources/read.",
                        McpErrorCode.InvalidParams);
                }
                return await next(context, cancellationToken);
            });
        });
}
