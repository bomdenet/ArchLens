using ArchLens.Model;

namespace ArchLens.Extraction.Metadata;

internal static class MetadataEdgeRecorder
{
    internal static readonly HashSet<string> CompilerSynthesizedAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.CompilerGeneratedAttribute",
        "System.Runtime.CompilerServices.EmbeddedAttribute",
        "System.Runtime.CompilerServices.ExtensionAttribute",
        "System.Runtime.CompilerServices.IsReadOnlyAttribute",
        "System.Runtime.CompilerServices.IsByRefLikeAttribute",
        "System.Runtime.CompilerServices.NullableAttribute",
        "System.Runtime.CompilerServices.NullableContextAttribute",
        "System.Runtime.CompilerServices.NullablePublicOnlyAttribute",
        "System.Runtime.CompilerServices.ParamCollectionAttribute",
        "System.Runtime.CompilerServices.RefSafetyRulesAttribute",
        "System.Runtime.CompilerServices.RequiresLocationAttribute",
        "System.Runtime.CompilerServices.ScopedRefAttribute",
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute"
    };

    internal static readonly HashSet<string> IgnoredExternalBclTypes = new(StringComparer.Ordinal)
    {
        "System.Object", "System.Void", "System.Boolean", "System.Char", "System.SByte", "System.Byte",
        "System.Int16", "System.UInt16", "System.Int32", "System.UInt32", "System.Int64", "System.UInt64",
        "System.Single", "System.Double", "System.Decimal", "System.String", "System.IntPtr", "System.UIntPtr",
        "System.Array", "System.ValueType", "System.Enum", "System.Delegate", "System.MulticastDelegate"
    };

    internal static readonly string[] IgnoredCompilerPlumbingPrefixes =
    [
        "System.Runtime.CompilerServices.AsyncTaskMethodBuilder",
        "System.Runtime.CompilerServices.AsyncVoidMethodBuilder",
        "System.Runtime.CompilerServices.TaskAwaiter",
        "System.Runtime.CompilerServices.ValueTaskAwaiter",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable",
        "System.Runtime.CompilerServices.YieldAwaitable",
        "System.Runtime.CompilerServices.IAsyncStateMachine",
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute"
    ];

    internal static readonly HashSet<string> IgnoredExternalDelegateNames = new(StringComparer.Ordinal)
    {
        "System.Threading.WaitCallback",
        "System.Threading.WaitOrTimerCallback",
        "System.Threading.TimerCallback",
        "System.Threading.ThreadStart",
        "System.Threading.ParameterizedThreadStart",
        "System.Threading.ContextCallback",
        "System.Threading.SendOrPostCallback",
        "System.Threading.IOCompletionCallback",
        "System.AsyncCallback",
        "System.ResolveEventHandler",
        "System.IO.FileSystemEventHandler",
        "System.IO.RenamedEventHandler",
        "System.IO.ErrorEventHandler"
    };

    internal static bool IsExternalDependencyCandidate(string sourceId, string targetName, DependencyKind kind)
    {
        if (IsInvalidDependencyEndpoint(sourceId, targetName))
        {
            return false;
        }

        if (IgnoredExternalBclTypes.Contains(targetName))
        {
            return false;
        }

        if (kind == DependencyKind.Attribute && CompilerSynthesizedAttributes.Contains(targetName))
        {
            return false;
        }

        return !IsIgnoredDelegateOrSystemType(targetName) && !HasIgnoredCompilerPlumbingPrefix(targetName);
    }

    private static bool IsInvalidDependencyEndpoint(string sourceId, string targetName) =>
        string.IsNullOrWhiteSpace(sourceId) ||
        sourceId.StartsWith("project:", StringComparison.Ordinal) ||
        string.IsNullOrWhiteSpace(targetName) ||
        targetName.StartsWith("project:", StringComparison.Ordinal) ||
        targetName.Contains("::", StringComparison.Ordinal) ||
        !targetName.Contains('.', StringComparison.Ordinal) ||
        targetName.StartsWith('<') ||
        targetName.StartsWith("__", StringComparison.Ordinal);

    private static bool IsIgnoredDelegateOrSystemType(string targetName) =>
        IgnoredExternalDelegateNames.Contains(targetName) ||
        targetName.StartsWith("System.Action", StringComparison.Ordinal) ||
        targetName.StartsWith("System.Func", StringComparison.Ordinal) ||
        targetName.StartsWith("System.Predicate", StringComparison.Ordinal) ||
        targetName.StartsWith("System.Comparison", StringComparison.Ordinal) ||
        targetName.StartsWith("System.EventHandler", StringComparison.Ordinal) ||
        targetName.StartsWith("System.Converter", StringComparison.Ordinal) ||
        (targetName.StartsWith("System.", StringComparison.Ordinal) &&
         targetName.EndsWith("EventHandler", StringComparison.Ordinal));

    private static bool HasIgnoredCompilerPlumbingPrefix(string targetName)
    {
        foreach (var prefix in IgnoredCompilerPlumbingPrefixes)
        {
            if (targetName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }


    internal static string ResolveKnownOrCollidingTypeId(string rawTargetId, ExtractionContext ctx)
    {
        var normalized = MetadataNameFormatter.ResolveToKnownTypeId(rawTargetId, ctx.KnownTypeIds, ctx.OpenGenericIndex);
        if (!ctx.KnownTypeIds.Contains(normalized) && ctx.CollidingTypeIds.Count > 0)
        {
            var sameProjCandidate = $"{ctx.CurrentProjectName}::{normalized}";
            if (ctx.KnownTypeIds.Contains(sameProjCandidate))
            {
                return sameProjCandidate;
            }
            var sameProjGeneric = MetadataNameFormatter.ResolveToKnownTypeId(
                $"{ctx.CurrentProjectName}::{rawTargetId}", ctx.KnownTypeIds, ctx.OpenGenericIndex);
            if (ctx.KnownTypeIds.Contains(sameProjGeneric))
            {
                return sameProjGeneric;
            }

            foreach (var refProj in ctx.CurrentInternalRefs)
            {
                var refCandidate = $"{refProj}::{normalized}";
                if (ctx.KnownTypeIds.Contains(refCandidate))
                {
                    return refCandidate;
                }
                var refGeneric = MetadataNameFormatter.ResolveToKnownTypeId(
                    $"{refProj}::{rawTargetId}", ctx.KnownTypeIds, ctx.OpenGenericIndex);
                if (ctx.KnownTypeIds.Contains(refGeneric))
                {
                    return refGeneric;
                }
            }
        }
        return normalized;
    }

    internal static void RecordFormattedTypeWithGenericArgs(
        string sourceTypeId,
        string formattedType,
        DependencyKind primaryKind,
        SourceLocation? location,
        ExtractionContext ctx)
    {
        MetadataNameFormatter.CollectReferencedTypes(formattedType, (refType, isGenArg) =>
        {
            RecordTypeEdge(sourceTypeId, refType, isGenArg ? DependencyKind.GenericArgument : primaryKind, location, ctx);
        });
    }

    internal static void RecordTypeEdge(
        string sourceTypeId,
        string rawTargetId,
        DependencyKind kind,
        SourceLocation? location,
        ExtractionContext ctx)
    {
        if (string.IsNullOrWhiteSpace(rawTargetId)) return;

        var demangled = MetadataTypeClassifier.DemangleFileLocalTypeId(rawTargetId, ctx.FileLocalRawToCanonical);
        var normalized = ResolveKnownOrCollidingTypeId(demangled, ctx);
        if (!string.Equals(sourceTypeId, normalized, StringComparison.Ordinal) && ctx.KnownTypeIds.Contains(normalized))
        {
            AddEdge(ctx.EdgeAggregator, sourceTypeId, normalized, kind, location);

            // Referencing a nested type (e.g. Outer<T>.Inner<U>) also depends on its enclosing outer type(s).
            var cursor = normalized;
            var guard = 0;
            while (guard++ < 16 && ctx.EnclosingTypeByTypeId.TryGetValue(cursor, out var enclosing))
            {
                if (string.Equals(sourceTypeId, enclosing, StringComparison.Ordinal))
                {
                    break;
                }
                if (ctx.KnownTypeIds.Contains(enclosing))
                {
                    AddEdge(ctx.EdgeAggregator, sourceTypeId, enclosing, DependencyKind.TypeReference, location);
                }
                cursor = enclosing;
            }
        }
        else if (!string.Equals(sourceTypeId, normalized, StringComparison.Ordinal) &&
                 IsExternalDependencyCandidate(sourceTypeId, normalized, kind))
        {
            var externalName = TypeNameNormalizer.NormalizeGenericPlaceholders(normalized);
            var key = (sourceTypeId, externalName, kind);
            if (!ctx.ExternalDependencies.TryGetValue(key, out var existingLocation) ||
                (existingLocation is null && location is not null))
            {
                ctx.ExternalDependencies[key] = existingLocation ?? location;
            }
        }
    }

    internal static void AddEdge(
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        string fromId,
        string toId,
        DependencyKind kind,
        SourceLocation? location)
    {
        var key = (fromId, toId, kind);
        if (aggregator.TryGetValue(key, out var existing))
        {
            aggregator[key] = (existing.Weight + 1, existing.Location ?? location);
        }
        else
        {
            aggregator[key] = (1, location);
        }
    }
}
