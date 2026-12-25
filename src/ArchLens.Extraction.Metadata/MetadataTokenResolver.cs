using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using ArchLens.Model;

namespace ArchLens.Extraction.Metadata;

internal static class MetadataTokenResolver
{
    internal static readonly HashSet<string> RecordBoilerplateMethods = new(StringComparer.Ordinal)
    {
        "<Clone>$", "PrintMembers", "Equals", "GetHashCode", "ToString", "Deconstruct"
    };

    internal static void AddIndex(Dictionary<string, List<int>> map, string key, int idx)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        list.Add(idx);
    }

    internal static void ResolveAndRecordIlToken(
        MetadataReader reader,
        string sourceTypeId,
        EntityHandle token,
        DependencyKind kind,
        SourceLocation? location,
        ExtractionContext ctx)
    {
        try
        {
            switch (token.Kind)
            {
                case HandleKind.TypeDefinition:
                case HandleKind.TypeReference:
                case HandleKind.TypeSpecification:
                    var tId = MetadataNameFormatter.FormatEntityHandleType(reader, token);
                    MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(sourceTypeId, tId, kind, location, ctx);
                    break;

                case HandleKind.MethodDefinition:
                {
                    var md = reader.GetMethodDefinition((MethodDefinitionHandle)token);
                    var declId = MetadataNameFormatter.FormatTypeDefinition(reader, md.GetDeclaringType());
                    MetadataEdgeRecorder.RecordTypeEdge(sourceTypeId, declId, kind, location, ctx);
                    break;
                }

                case HandleKind.FieldDefinition:
                {
                    var fd = reader.GetFieldDefinition((FieldDefinitionHandle)token);
                    var declId = MetadataNameFormatter.FormatTypeDefinition(reader, fd.GetDeclaringType());
                    MetadataEdgeRecorder.RecordTypeEdge(sourceTypeId, declId, kind, location, ctx);
                    try
                    {
                        var fType = fd.DecodeSignature(new SignatureTypeProvider(), null);
                        MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(sourceTypeId, fType, DependencyKind.TypeReference, location, ctx);
                    }
                    catch (Exception ex)
                    {
                        ArchLensDiagnostics.Report("il-metadata", $"Failed to decode field signature for token in source type '{sourceTypeId}'.", ex);
                    }
                    break;
                }

                case HandleKind.MemberReference:
                {
                    var mr = reader.GetMemberReference((MemberReferenceHandle)token);
                    var parentId = MetadataNameFormatter.FormatEntityHandleType(reader, mr.Parent);
                    MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(sourceTypeId, parentId, kind, location, ctx);
                    break;
                }

                case HandleKind.MethodSpecification:
                {
                    var ms = reader.GetMethodSpecification((MethodSpecificationHandle)token);
                    ResolveAndRecordIlToken(reader, sourceTypeId, ms.Method, kind, location, ctx);
                    var genArgs = ms.DecodeSignature(new SignatureTypeProvider(), null);
                    foreach (var arg in genArgs)
                    {
                        MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(sourceTypeId, arg, DependencyKind.GenericArgument, location, ctx);
                    }
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            // Ignore unresolvable token edge cases
            ArchLensDiagnostics.Report("il-metadata", $"Failed to resolve IL token edge case from source type '{sourceTypeId}'.", ex);
        }
    }

    internal static string? TryResolveTokenToKnownMethodId(MetadataReader reader, EntityHandle token, ExtractionContext ctx)
    {
        try
        {
            switch (token.Kind)
            {
                case HandleKind.MethodDefinition:
                {
                    var md = reader.GetMethodDefinition((MethodDefinitionHandle)token);
                    var declaringTd = reader.GetTypeDefinition(md.GetDeclaringType());
                    var rawOwnerId = MetadataTypeClassifier.DemangleFileLocalTypeId(
                        MetadataNameFormatter.FormatTypeDefinition(reader, md.GetDeclaringType()),
                        ctx.FileLocalRawToCanonical);
                    var ownerId = MetadataEdgeRecorder.ResolveKnownOrCollidingTypeId(rawOwnerId, ctx);
                    var exact = FormatMethodDefinitionId(reader, ownerId, md, out var mName, out var gCount, out var pCount, ownerTd: declaringTd);
                    if (ctx.KnownMethodIds.Contains(exact)) return exact;
                    return ctx.MethodIdsBySimpleKey.GetValueOrDefault((ownerId, mName, gCount, pCount));
                }

                case HandleKind.MemberReference:
                {
                    var mr = reader.GetMemberReference((MemberReferenceHandle)token);
                    var rawOwnerId = MetadataTypeClassifier.DemangleFileLocalTypeId(
                        MetadataNameFormatter.FormatEntityHandleType(reader, mr.Parent),
                        ctx.FileLocalRawToCanonical);
                    var ownerId = MetadataEdgeRecorder.ResolveKnownOrCollidingTypeId(rawOwnerId, ctx);
                    var rawName = reader.GetString(mr.Name);
                    var sig = mr.DecodeMethodSignature(new SignatureTypeProvider(), null);
                    var displayName = rawName == ".cctor" ? ".cctor" : rawName == ".ctor" ? MetadataTypeClassifier.ExtractSimpleNameFromTypeId(ownerId) : rawName;
                    var genSuffix = sig.GenericParameterCount > 0
                        ? $"<{string.Join(", ", Enumerable.Range(0, sig.GenericParameterCount).Select(i => $"M{i}"))}>"
                        : string.Empty;
                    var exact = $"{ownerId}.{displayName}{genSuffix}({string.Join(", ", sig.ParameterTypes)})";
                    if (ctx.KnownMethodIds.Contains(exact)) return exact;
                    return ctx.MethodIdsBySimpleKey.GetValueOrDefault((ownerId, displayName, sig.GenericParameterCount, sig.ParameterTypes.Length));
                }

                case HandleKind.MethodSpecification:
                {
                    var ms = reader.GetMethodSpecification((MethodSpecificationHandle)token);
                    return TryResolveTokenToKnownMethodId(reader, ms.Method, ctx);
                }

                default:
                    return null;
            }
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-metadata", $"Failed to resolve IL token to known method id for handle kind '{token.Kind}'.", ex);
            return null;
        }
    }

    internal static string FormatMethodDefinitionId(
        MetadataReader reader,
        string ownerTypeId,
        MethodDefinition md,
        out string displayName,
        out int genericParamCount,
        out int paramCount,
        TypeDefinition? ownerTd = null)
    {
        var rawName = reader.GetString(md.Name);
        if (rawName == ".cctor")
        {
            displayName = ".cctor";
            genericParamCount = 0;
            paramCount = 0;
            return $"{ownerTypeId}.cctor()";
        }

        displayName = rawName == ".ctor" ? MetadataTypeClassifier.ExtractSimpleNameFromTypeId(ownerTypeId) : rawName;
        var genParams = md.GetGenericParameters();
        genericParamCount = genParams.Count;
        var methodParamNames = genParams.Count > 0
            ? genParams.Select(h => reader.GetString(reader.GetGenericParameter(h).Name)).ToList()
            : null;
        var genSuffix = methodParamNames is { Count: > 0 }
            ? $"<{string.Join(", ", methodParamNames)}>"
            : string.Empty;

        IReadOnlyList<string>? ownerParamNames = null;
        if (ownerTd.HasValue)
        {
            var typeGenParams = ownerTd.Value.GetGenericParameters();
            if (typeGenParams.Count > 0)
            {
                ownerParamNames = typeGenParams
                    .Select(h => reader.GetString(reader.GetGenericParameter(h).Name))
                    .ToList();
            }
        }

        var genericContext = (ownerParamNames is { Count: > 0 } || methodParamNames is { Count: > 0 })
            ? new GenericSignatureContext(ownerParamNames, methodParamNames)
            : null;

        try
        {
            var sig = md.DecodeSignature(new SignatureTypeProvider(), genericContext);
            paramCount = sig.ParameterTypes.Length;
            return $"{ownerTypeId}.{displayName}{genSuffix}({string.Join(", ", sig.ParameterTypes)})";
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-metadata", $"Failed to decode method signature while formatting method id for '{ownerTypeId}.{displayName}'.", ex);
            paramCount = 0;
            return $"{ownerTypeId}.{displayName}{genSuffix}()";
        }
    }

    internal static void RecordIlTokenTypeReference(MetadataReader reader, EntityHandle token, Action<string?> recordTypeRef)
    {
        string? targetType = token.Kind switch
        {
            HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification =>
                MetadataNameFormatter.FormatEntityHandleType(reader, token),
            HandleKind.MemberReference =>
                MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetMemberReference((MemberReferenceHandle)token).Parent),
            HandleKind.MethodDefinition =>
                MetadataNameFormatter.FormatTypeDefinition(reader, reader.GetMethodDefinition((MethodDefinitionHandle)token).GetDeclaringType()),
            HandleKind.MethodSpecification =>
                TryGetMethodSpecOwnerType(reader, (MethodSpecificationHandle)token),
            HandleKind.FieldDefinition =>
                MetadataNameFormatter.FormatTypeDefinition(reader, reader.GetFieldDefinition((FieldDefinitionHandle)token).GetDeclaringType()),
            _ => null
        };
        recordTypeRef(targetType);
    }

    internal static string? TryGetMethodSpecOwnerType(MetadataReader reader, MethodSpecificationHandle msh)
    {
        var ms = reader.GetMethodSpecification(msh);
        return ms.Method.Kind switch
        {
            HandleKind.MemberReference => MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetMemberReference((MemberReferenceHandle)ms.Method).Parent),
            HandleKind.MethodDefinition => MetadataNameFormatter.FormatTypeDefinition(reader, reader.GetMethodDefinition((MethodDefinitionHandle)ms.Method).GetDeclaringType()),
            _ => null
        };
    }

    internal static IEnumerable<string> EnumerateFormattedTypeAndGenericArgs(string formatted)
    {
        if (string.IsNullOrWhiteSpace(formatted)) yield break;
        yield return formatted;
        var lt = formatted.IndexOf('<');
        var gt = formatted.LastIndexOf('>');
        if (lt > 0 && gt > lt + 1)
        {
            var inner = formatted[(lt + 1)..gt];
            var start = 0;
            var depth = 0;
            for (var i = 0; i <= inner.Length; i++)
            {
                if (i < inner.Length)
                {
                    if (inner[i] == '<') depth++;
                    else if (inner[i] == '>') depth = Math.Max(0, depth - 1);
                }
                if (i == inner.Length || (inner[i] == ',' && depth == 0))
                {
                    var arg = inner[start..i].Trim();
                    if (arg.Length > 0)
                    {
                        foreach (var sub in EnumerateFormattedTypeAndGenericArgs(arg))
                        {
                            yield return sub;
                        }
                    }
                    start = i + 1;
                }
            }
        }
    }

}
