using ArchLens.Extraction.Roslyn;
using ArchLens.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

MsBuildBootstrapper.EnsureRegistered();

var (pluginOptions, hostArgs) = McpHostConfigurator.ParseArgs(args);
var builder = Host.CreateApplicationBuilder(hostArgs);
McpHostConfigurator.ConfigureLogging(builder.Logging);
McpHostConfigurator.RegisterServices(builder.Services, pluginOptions);

var serverBuilder = builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new()
        {
            Name = "ArchLens",
            Version = McpHostConfigurator.GetServerVersion()
        };
        options.ServerInstructions = ArchLensGuidance.ServerInstructions;
    });

McpHostConfigurator.ConfigureRequestFilters(serverBuilder);

serverBuilder
    .WithStdioServerTransport()
    .WithToolsFromAssembly()
    .WithPromptsFromAssembly()
    .WithResourcesFromAssembly();

await builder.Build().RunAsync();
