using ArchLens.Analysis;

namespace ArchLens.Application;

public static class PluginHostService
{
    public static string? DiscoverPluginsDirectory(string rootPath) =>
        PluginLoader.DiscoverPluginsDirectory(rootPath);

    public static LoadedPlugins LoadFromDirectory(string? pluginsDirectory) =>
        PluginLoader.LoadFromDirectory(pluginsDirectory);

    public static LoadedPlugins LoadRepoPlugins(
        PluginHostOptions pluginOptions,
        string rootPath,
        out string? disabledNotice)
    {
        disabledNotice = null;
        if (!string.IsNullOrWhiteSpace(pluginOptions.ExplicitPluginsDirectory))
        {
            return PluginLoader.LoadFromDirectory(pluginOptions.ExplicitPluginsDirectory);
        }

        var pluginsDir = PluginLoader.DiscoverPluginsDirectory(rootPath);
        if (pluginsDir is null)
        {
            return LoadedPlugins.Empty;
        }

        if (!pluginOptions.AllowRepoPlugins)
        {
            disabledNotice = $"Plugins detected in '{pluginsDir}' but not loaded (opt-in required). Start archlens-mcp with --allow-plugins or ARCHLENS_ALLOW_PLUGINS=1 to execute repository plugins.";
            return LoadedPlugins.Empty;
        }

        return PluginLoader.LoadFromDirectory(pluginsDir);
    }

    public static LoadedPlugins LoadPlugins(
        PluginHostOptions pluginOptions,
        string rootPath,
        bool commandUsesPlugins,
        out string? disabledNotice)
    {
        disabledNotice = null;
        if (!commandUsesPlugins)
        {
            return LoadedPlugins.Empty;
        }

        if (!string.IsNullOrWhiteSpace(pluginOptions.ExplicitPluginsDirectory))
        {
            return PluginLoader.LoadFromDirectory(pluginOptions.ExplicitPluginsDirectory);
        }

        var discovered = PluginLoader.DiscoverPluginsDirectory(rootPath);
        if (discovered is null)
        {
            return LoadedPlugins.Empty;
        }

        if (!pluginOptions.AllowRepoPlugins)
        {
            disabledNotice = $"[Plugin] Detected plugins in '{discovered}' but skipped for safety. Pass --allow-plugins (or set ARCHLENS_ALLOW_PLUGINS=1) to load repository plugins.";
            return LoadedPlugins.Empty;
        }

        return PluginLoader.LoadFromDirectory(discovered);
    }

    public static (string ErrorCode, string Message)? ValidatePluginsDirectory(
        bool pluginsOptionProvided,
        string? explicitPluginsDirectory)
    {
        if (pluginsOptionProvided && string.IsNullOrWhiteSpace(explicitPluginsDirectory))
        {
            return ("invalid_argument", "Option '--plugins' requires a non-empty directory path.");
        }

        if (!string.IsNullOrWhiteSpace(explicitPluginsDirectory) && !Directory.Exists(explicitPluginsDirectory))
        {
            return ("path_not_found", $"Plugins directory not found: '{Path.GetFullPath(explicitPluginsDirectory)}'.");
        }

        return null;
    }

    public static (PluginHostOptions PluginOptions, string[] HostArgs) ParseMcpHostArgs(string[] args)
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
}
