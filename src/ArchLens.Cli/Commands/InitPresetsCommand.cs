using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class InitPresetsCommand
{
    public static int RunPresets(CliContext ctx)
    {
        var req = ctx.Request;
        if (req.JsonOutput)
        {
            ctx.WriteOutput(JsonSerializer.Serialize(ArchitecturePresets.All, ctx.JsonOpts), req.OutputFile);
        }
        else
        {
            ctx.WriteTextOutput(w =>
            {
                w.WriteLine("Available Architecture Presets:");
                foreach (var p in ArchitecturePresets.All)
                {
                    w.WriteLine($"  - {p.Id} ({p.Name}) [aliases: {string.Join(", ", p.Aliases)}]");
                    w.WriteLine($"      {p.Description}");
                }
            }, req.OutputFile);
        }
        return 0;
    }

    public static async Task<int> RunSuggestConfigAsync(CliContext ctx)
    {
        var req = ctx.Request;
        var extractionOptions = ctx.BuildExtractionOptions(includeMethodsOverride: false, includeAnalyzersOverride: false);
        var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);

        var gateExit = ctx.CheckEmptyWorkspaceGates(snapshot, requireAnalyzableProjects: true);
        if (gateExit.HasValue) return gateExit.Value;

        var suggested = ctx.Analyzer.SuggestConfig(snapshot.Graph);
        if (req.JsonOutput)
        {
            ctx.WriteOutput(JsonSerializer.Serialize(suggested, ctx.JsonOpts), req.OutputFile);
        }
        else
        {
            ctx.WriteOutput(suggested.Yaml.TrimEnd(), req.OutputFile);
        }
        return 0;
    }

    public static async Task<int> RunInitAsync(CliContext ctx)
    {
        var req = ctx.Request;
        var opts = req.Options;
        var templateOnly = opts.ContainsKey("template-only");
        var explicitPreset = opts.ContainsKey("preset");
        var previewOnly = opts.ContainsKey("stdout") || opts.ContainsKey("dry-run");
        var presetName = opts.GetValueOrDefault("preset", "clean-architecture");
        var rootNs = opts.GetValueOrDefault("root-namespace");

        SuggestedConfigResult? suggested = null;
        if (!templateOnly && !explicitPreset && CanInspectTargetForInit(ctx, req.TargetPath))
        {
            suggested = await TryInferConfigAsync(ctx, req);
        }

        var yamlText = suggested is not null
            ? suggested.Yaml
            : ArchitecturePresets.GenerateYamlTemplate(presetName, rootNs);

        var effectivePreset = suggested is not null
            ? suggested.RecommendedPreset
            : (ArchitecturePresets.TryResolvePresetId(presetName, out var resolvedInitPreset) ? resolvedInitPreset : presetName);
        var effectiveRootNs = suggested is not null
            ? (string.IsNullOrWhiteSpace(suggested.RootNamespace) ? null : suggested.RootNamespace)
            : (string.IsNullOrWhiteSpace(rootNs) ? null : rootNs);
        var mode = suggested is not null ? "inferred" : "template";

        if (previewOnly)
        {
            WriteInitPreview(ctx, yamlText, mode, effectivePreset, effectiveRootNs, suggested);
            return 0;
        }

        var outPath = ResolveInitOutputPath(req.TargetPath, req.OutputFile);
        var existingErr = CheckExistingConfigFiles(outPath, req.OutputFile, opts.ContainsKey("force"));
        if (existingErr is not null)
        {
            return ctx.EmitError("file_exists", existingErr, writeSarif: false);
        }

        var parentDir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        File.WriteAllText(outPath, yamlText);
        WriteInitGenerated(ctx, outPath, mode, effectivePreset, effectiveRootNs, suggested);
        return 0;
    }

    private static bool CanInspectTargetForInit(CliContext ctx, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return false;
        var full = Path.GetFullPath(targetPath);
        if (!File.Exists(full) && !Directory.Exists(full)) return false;

        try
        {
            var extractor = ctx.ResolveExtractor(targetPath, ctx.Request.Backend);
            return extractor.CanHandle(targetPath);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<SuggestedConfigResult?> TryInferConfigAsync(CliContext ctx, CliCommandRequest req)
    {
        try
        {
            var extractionOptions = ctx.BuildExtractionOptions(includeMethodsOverride: false, includeAnalyzersOverride: false);
            var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);
            if (!snapshot.Graph.GetNodes(NodeKind.Type).Any())
            {
                return null;
            }
            return ctx.Analyzer.SuggestConfig(snapshot.Graph);
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveInitOutputPath(string targetPath, string? outputFile)
    {
        if (!string.IsNullOrWhiteSpace(outputFile))
        {
            return CliContext.ResolveOutputFilePath(outputFile, ".archlens.yaml", treatExtensionlessAsDirectory: true);
        }

        var fullTarget = Path.GetFullPath(targetPath);
        var targetDir = File.Exists(fullTarget)
            ? Path.GetDirectoryName(fullTarget)!
            : fullTarget;
        return Path.Combine(targetDir, ".archlens.yaml");
    }

    private static string? CheckExistingConfigFiles(string outPath, string? outputFile, bool force)
    {
        if (force) return null;

        if (File.Exists(outPath))
        {
            return $"File already exists: '{outPath}'. Pass --force to overwrite.";
        }

        if (!string.IsNullOrWhiteSpace(outputFile))
        {
            return null;
        }

        var outDir = Path.GetDirectoryName(outPath)!;
        foreach (var altName in new[] { ".archlens.yml", "archlens.yaml", "archlens.yml" })
        {
            var altPath = Path.Combine(outDir, altName);
            if (File.Exists(altPath))
            {
                return $"Config file already exists: '{altPath}'. Pass --force to create '{outPath}' anyway or --output to choose a different path.";
            }
        }

        return null;
    }

    private static void WriteInitPreview(
        CliContext ctx,
        string yamlText,
        string mode,
        string preset,
        string? rootNs,
        SuggestedConfigResult? suggested)
    {
        if (ctx.Request.JsonOutput)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "preview",
                mode,
                preset,
                rootNamespace = rootNs,
                layers = suggested?.Layers,
                excludePatterns = suggested?.ExcludePatterns,
                suggestedCognitiveThreshold = suggested?.SuggestedCognitiveThreshold,
                suggestedLcom4Threshold = suggested?.SuggestedLcom4Threshold,
                suggestedConstructorParamsThreshold = suggested?.SuggestedConstructorParamsThreshold,
                rationale = suggested?.Rationale,
                notes = suggested?.Notes,
                yaml = yamlText
            }, ctx.JsonOpts));
            return;
        }

        Console.WriteLine(yamlText.TrimEnd());
    }

    private static void WriteInitGenerated(
        CliContext ctx,
        string outPath,
        string mode,
        string preset,
        string? rootNs,
        SuggestedConfigResult? suggested)
    {
        if (ctx.Request.JsonOutput)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "generated",
                mode,
                path = outPath,
                preset,
                rootNamespace = rootNs,
                layers = suggested?.Layers,
                excludePatterns = suggested?.ExcludePatterns,
                rationale = suggested?.Rationale,
                notes = suggested?.Notes
            }, ctx.JsonOpts));
            return;
        }

        if (suggested is not null)
        {
            var nsPart = string.IsNullOrWhiteSpace(rootNs) ? string.Empty : $", root_namespace '{rootNs}'";
            Console.WriteLine($"Generated '{outPath}' (inferred preset '{preset}'{nsPart}).");
            if (!string.IsNullOrWhiteSpace(suggested.Rationale))
            {
                Console.WriteLine($"Rationale: {suggested.Rationale}");
            }
        }
        else
        {
            Console.WriteLine($"Generated '{outPath}' from preset '{preset}'.");
        }
    }
}
