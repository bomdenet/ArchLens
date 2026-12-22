using System.Reflection;
using ArchLens.Analysis;
using ArchLens.Extraction.Metadata;
using ArchLens.Extraction.Roslyn;
using ArchLens.Mcp;
using ArchLens.Model;
using ArchLens.Query;
using ArchLens.Rules.Yaml;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

MsBuildBootstrapper.EnsureRegistered();

var allowPlugins = args.Any(a => a.Equals("--allow-plugins", StringComparison.OrdinalIgnoreCase)) ||
                   string.Equals(Environment.GetEnvironmentVariable("ARCHLENS_ALLOW_PLUGINS"), "1", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(Environment.GetEnvironmentVariable("ARCHLENS_ALLOW_PLUGINS"), "true", StringComparison.OrdinalIgnoreCase);

string? explicitPluginsDir = Environment.GetEnvironmentVariable("ARCHLENS_PLUGINS_DIR");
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

var builder = Host.CreateApplicationBuilder(hostArgs.ToArray());

// CRITICAL for MCP over stdio: all logs must go to stderr so stdout carries only JSON-RPC frames.
// Suppresses noisy multi-frame stack traces for expected client McpProtocolException errors.
builder.Logging.ClearProviders();
builder.Logging.AddProvider(new CleanStderrLoggerProvider(LogLevel.Warning));
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSingleton(new PluginHostOptions(allowPlugins, explicitPluginsDir));
builder.Services.AddSingleton<ICodeGraphExtractor, RoslynCodeGraphExtractor>();
builder.Services.AddSingleton<ICodeGraphExtractor, MetadataCodeGraphExtractor>();
builder.Services.AddSingleton<IPersistentGraphCache>(_ => new SqliteGraphCache());
builder.Services.AddSingleton<WorkspaceSessionManager>();
builder.Services.AddSingleton<MetricsEngine>();
builder.Services.AddSingleton<ArchitectureAnalyzerService>();
builder.Services.AddSingleton<GraphSqlQueryEngine>();
builder.Services.AddSingleton<IRuleSetProvider, YamlRuleSetProvider>();

var serverVersion = typeof(ArchLensTools).Assembly
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
    ?? typeof(ArchLensTools).Assembly.GetName().Version?.ToString(3)
    ?? "0.0.0";

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new()
        {
            Name = "ArchLens",
            Version = serverVersion
        };
        options.ServerInstructions = ArchLensGuidance.ServerInstructions;
    })
    .WithRequestFilters(filters =>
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
                throw new ModelContextProtocol.McpProtocolException(
                    $"Invalid arguments for prompt '{promptName}': {McpResponseFormatter.CleanExceptionMessage(ex)}",
                    ModelContextProtocol.McpErrorCode.InvalidParams);
            }
        });
        filters.AddReadResourceFilter(next => async (context, cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(context.Params?.Uri))
            {
                throw new ModelContextProtocol.McpProtocolException(
                    "Missing required parameter 'uri' for resources/read.",
                    ModelContextProtocol.McpErrorCode.InvalidParams);
            }
            return await next(context, cancellationToken);
        });
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly()
    .WithPromptsFromAssembly()
    .WithResourcesFromAssembly();

await builder.Build().RunAsync();
