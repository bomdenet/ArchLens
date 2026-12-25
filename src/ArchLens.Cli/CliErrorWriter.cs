using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class CliErrorWriter
{
    public static int EmitError(
        CliCommandRequest request,
        JsonSerializerOptions jsonOpts,
        Action<string, string?> writeOutput,
        string errorCode,
        string message,
        string? details = null,
        GraphLoadStatus? loadStatus = null,
        bool writeSarif = true,
        int exitCode = 2)
    {
        if (writeSarif && request.SarifOutput && request.Command is "check" or "diff" or "analyzers")
        {
            var sarifErrs = string.IsNullOrWhiteSpace(details) ? new[] { message } : new[] { message, details };
            TryWriteFailureSarif(request, writeOutput, sarifErrs);
        }

        if (request.JsonOutput && !request.SarifOutput)
        {
            var payload = JsonSerializer.Serialize(new
            {
                error = errorCode,
                message,
                details = string.IsNullOrWhiteSpace(details) ? null : details,
                loadStatus
            }, jsonOpts);
            WriteMachineErrorJson(request, writeOutput, payload);
        }

        Console.Error.WriteLine(message.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ? message : $"Error: {message}");
        if (!string.IsNullOrWhiteSpace(details))
        {
            Console.Error.WriteLine($"Details: {details}");
        }
        return exitCode;
    }

    public static int HandleUnhandledException(
        CliCommandRequest request,
        JsonSerializerOptions jsonOpts,
        Action<string, string?> writeOutput,
        Exception ex)
    {
        var friendlyMsg = CliFormatting.FormatFriendlyErrorMessage(ex);
        CliFormatting.WriteFriendlyError(ex);
        if (request.SarifOutput && request.Command is "check" or "diff" or "analyzers")
        {
            TryWriteFailureSarif(request, writeOutput, [friendlyMsg]);
        }

        if (request.JsonOutput && !request.SarifOutput)
        {
            var errorCode = CliFormatting.ClassifyErrorCode(ex);
            var payload = JsonSerializer.Serialize(new { error = errorCode, message = friendlyMsg }, jsonOpts);
            WriteMachineErrorJson(request, writeOutput, payload);
        }
        return 2;
    }

    private static void WriteMachineErrorJson(CliCommandRequest request, Action<string, string?> writeOutput, string payload)
    {
        // For baseline/init, --output designates the generated artifact (.archlens-baseline.json / .archlens.yaml), not the JSON error envelope.
        var writeToFile = !string.IsNullOrWhiteSpace(request.OutputFile) &&
                          request.Command is not ("baseline" or "init");
        if (!writeToFile)
        {
            Console.Out.WriteLine(payload);
            return;
        }

        try
        {
            writeOutput(payload, request.OutputFile);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("cli", $"Failed to write error JSON to '{request.OutputFile}'; falling back to stdout.", ex);
            Console.Error.WriteLine($"Warning: Could not write error JSON to '{request.OutputFile}': {ex.Message}");
            Console.Out.WriteLine(payload);
        }
    }

    private static void TryWriteFailureSarif(CliCommandRequest request, Action<string, string?> writeOutput, IReadOnlyList<string> errors)
    {
        try
        {
            writeOutput(SarifExporter.Export(toolErrors: errors, executionSuccessful: false), request.OutputFile);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("cli", $"Failed to write failure SARIF to '{request.OutputFile}'.", ex);
            Console.Error.WriteLine($"Warning: Could not write failure SARIF to '{request.OutputFile}': {ex.Message}");
        }
    }
}
