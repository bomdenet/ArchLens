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
        var agent = opts.ContainsKey("agent");
        var force = opts.ContainsKey("force");
        var presetName = opts.GetValueOrDefault("preset", "clean-architecture");
        var rootNs = opts.GetValueOrDefault("root-namespace");
        var targetDir = ResolveInitTargetDirectory(req.TargetPath);
        var agentsPath = agent ? AgentInstructionsFile.ResolvePath(targetDir) : null;
        var outPath = ResolveInitOutputPath(req.TargetPath, req.OutputFile);
        // A plain preview must work even when a config already exists; only the writing path is
        // blocked by the overwrite gate. --agent previews still resolve the existing config so
        // they can report the agent-only outcome instead of a YAML file that would not be written.
        var existingConfig = previewOnly && !agent ? null : FindExistingConfigPath(outPath, req.OutputFile);

        if (existingConfig is not null && !force && !agent)
        {
            return ctx.EmitError(
                "file_exists",
                $"Config file already exists: '{existingConfig}'. Pass --force to overwrite, or pass --agent to update AGENTS.md without rewriting the config.",
                writeSarif: false);
        }

        if (previewOnly && agent)
        {
            try
            {
                AgentInstructionsFile.Validate(targetDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return ctx.EmitError("agent_instructions_failed", ex.Message, writeSarif: false);
            }
        }

        // --agent alone is a safe bootstrap for an existing repository: keep the existing
        // config untouched and only add or refresh the managed AGENTS.md section.
        if (existingConfig is not null && !force && agent)
        {
            if (previewOnly)
            {
                WriteInitAgentPreview(ctx, existingConfig, targetDir, agentsPath);
                return 0;
            }

            return WriteInitAgentOnly(ctx, existingConfig, targetDir);
        }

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
            WriteInitPreview(ctx, yamlText, mode, effectivePreset, effectiveRootNs, suggested, agent, agentsPath, targetDir);
            return 0;
        }

        if (agent)
        {
            try
            {
                AgentInstructionsFile.Validate(targetDir);
                AgentInstructionsFile.EnsureWritable(targetDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return ctx.EmitError("agent_instructions_failed", ex.Message, writeSarif: false);
            }
        }

        var parentDir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        // Race guard: EnsureWritable catches normal permission failures, but keep the previous
        // config so a failure between the preflight and the AGENTS.md write can still be undone.
        var configBackup = agent && File.Exists(outPath) ? File.ReadAllText(outPath) : null;
        File.WriteAllText(outPath, yamlText);

        if (agent)
        {
            try
            {
                agentsPath = AgentInstructionsFile.WriteToDirectory(targetDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                TryRestoreConfig(outPath, configBackup);
                return ctx.EmitError("agent_instructions_failed", ex.Message, writeSarif: false);
            }
        }

        WriteInitGenerated(ctx, outPath, mode, effectivePreset, effectiveRootNs, suggested, agentsPath);
        return 0;
    }

    private static void TryRestoreConfig(string outPath, string? configBackup)
    {
        try
        {
            if (configBackup is null)
            {
                if (File.Exists(outPath))
                {
                    File.Delete(outPath);
                }
            }
            else
            {
                File.WriteAllText(outPath, configBackup);
            }
        }
        catch
        {
            // Best-effort rollback: the primary error already explains the failed agent update.
        }
    }

    private static int WriteInitAgentOnly(CliContext ctx, string existingConfigPath, string targetDir)
    {
        string agentsPath;
        try
        {
            agentsPath = AgentInstructionsFile.WriteToDirectory(targetDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return ctx.EmitError("agent_instructions_failed", ex.Message, writeSarif: false);
        }

        if (ctx.Request.JsonOutput)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "generated",
                mode = "agent-only",
                path = existingConfigPath,
                configWritten = false,
                agentInstructionsPath = agentsPath
            }, ctx.JsonOpts));
            return 0;
        }

        Console.WriteLine($"Updated '{agentsPath}' with ArchLens agent instructions. Existing config '{existingConfigPath}' was left unchanged.");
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

    private static string ResolveInitTargetDirectory(string targetPath)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        return File.Exists(fullTarget)
            ? Path.GetDirectoryName(fullTarget)!
            : fullTarget;
    }

    private static string ResolveInitOutputPath(string targetPath, string? outputFile)
    {
        if (!string.IsNullOrWhiteSpace(outputFile))
        {
            return CliContext.ResolveOutputFilePath(outputFile, ".archlens.yaml", treatExtensionlessAsDirectory: true);
        }

        return Path.Combine(ResolveInitTargetDirectory(targetPath), ".archlens.yaml");
    }

    private static string? FindExistingConfigPath(string outPath, string? outputFile)
    {
        if (File.Exists(outPath))
        {
            return outPath;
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
                return altPath;
            }
        }

        return null;
    }

    private static void WriteInitAgentPreview(
        CliContext ctx,
        string existingConfigPath,
        string targetDir,
        string? agentsPath)
    {
        var section = AgentInstructionsFile.RenderSection(targetDir);
        if (ctx.Request.JsonOutput)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "preview",
                mode = "agent-only",
                path = existingConfigPath,
                configWritten = false,
                agentInstructionsPath = agentsPath,
                agentInstructions = section
            }, ctx.JsonOpts));
            return;
        }

        Console.WriteLine($"Existing config '{existingConfigPath}' would be left unchanged; only AGENTS.md would be updated.");
        Console.WriteLine();
        Console.WriteLine(section);
    }

    private static void WriteInitPreview(
        CliContext ctx,
        string yamlText,
        string mode,
        string preset,
        string? rootNs,
        SuggestedConfigResult? suggested,
        bool agent,
        string? agentsPath,
        string targetDir)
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
                yaml = yamlText,
                agentInstructionsPath = agent ? agentsPath : null,
                agentInstructions = agent ? AgentInstructionsFile.RenderSection(targetDir) : null
            }, ctx.JsonOpts));
            return;
        }

        Console.WriteLine(yamlText.TrimEnd());
        if (agent)
        {
            Console.Error.WriteLine("Preview only: AGENTS.md was not updated. Run the same command without --stdout/--dry-run to write the agent instructions.");
        }
    }

    private static void WriteInitGenerated(
        CliContext ctx,
        string outPath,
        string mode,
        string preset,
        string? rootNs,
        SuggestedConfigResult? suggested,
        string? agentsPath)
    {
        if (ctx.Request.JsonOutput)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "generated",
                mode,
                path = outPath,
                configWritten = true,
                preset,
                rootNamespace = rootNs,
                layers = suggested?.Layers,
                excludePatterns = suggested?.ExcludePatterns,
                rationale = suggested?.Rationale,
                notes = suggested?.Notes,
                agentInstructionsPath = agentsPath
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

        if (agentsPath is not null)
        {
            Console.WriteLine($"Updated '{agentsPath}' with ArchLens agent instructions.");
        }
    }
}
