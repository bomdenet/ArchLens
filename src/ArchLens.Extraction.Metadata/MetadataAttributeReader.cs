using System.Reflection;
using System.Reflection.Metadata;
using ArchLens.Model;

namespace ArchLens.Extraction.Metadata;

internal static class MetadataAttributeReader
{
    internal static List<string> CollectCustomAttributes(
        MetadataReader reader,
        CustomAttributeHandleCollection attrs,
        string sourceTypeId,
        ExtractionContext ctx)
    {
        var names = new List<string>();
        foreach (var ah in attrs)
        {
            var attr = reader.GetCustomAttribute(ah);
            string? attrTypeId = null;
            if (attr.Constructor.Kind == HandleKind.MemberReference)
            {
                var mr = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                attrTypeId = MetadataNameFormatter.FormatEntityHandleType(reader, mr.Parent);
            }
            else if (attr.Constructor.Kind == HandleKind.MethodDefinition)
            {
                var md = reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor);
                attrTypeId = MetadataNameFormatter.FormatTypeDefinition(reader, md.GetDeclaringType());
            }

            if (!string.IsNullOrEmpty(attrTypeId))
            {
                MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(sourceTypeId, attrTypeId, DependencyKind.Attribute, null, ctx);
                var simple = MetadataTypeClassifier.ExtractSimpleNameFromTypeId(attrTypeId);
                if (!names.Contains(simple, StringComparer.Ordinal))
                {
                    names.Add(simple);
                }
            }

            ExtractCustomAttributeTypeArguments(reader, attr, targetTypeId =>
                MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(sourceTypeId, targetTypeId, DependencyKind.TypeReference, null, ctx));
        }
        return names;
    }

    internal static void CollectAssemblyCustomAttributes(MetadataReader reader, string projectNodeId, ExtractionContext ctx)
    {
        void ScanHandleCollection(CustomAttributeHandleCollection handles)
        {
            foreach (var ah in handles)
            {
                var attr = reader.GetCustomAttribute(ah);
                string? attrTypeId = null;
                if (attr.Constructor.Kind == HandleKind.MemberReference)
                {
                    var mr = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                    attrTypeId = MetadataNameFormatter.FormatEntityHandleType(reader, mr.Parent);
                }
                else if (attr.Constructor.Kind == HandleKind.MethodDefinition)
                {
                    var md = reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor);
                    attrTypeId = MetadataNameFormatter.FormatTypeDefinition(reader, md.GetDeclaringType());
                }

                if (!string.IsNullOrEmpty(attrTypeId))
                {
                    MetadataNameFormatter.CollectReferencedTypes(attrTypeId, (refType, _) =>
                    {
                        var demangled = MetadataTypeClassifier.DemangleFileLocalTypeId(refType, ctx.FileLocalRawToCanonical);
                        ctx.AssemblyAttrReferencedTypes.Add(MetadataEdgeRecorder.ResolveKnownOrCollidingTypeId(demangled, ctx));
                    });
                    MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(projectNodeId, attrTypeId, DependencyKind.Attribute, null, ctx);
                }

                ExtractCustomAttributeTypeArguments(reader, attr, targetTypeId =>
                {
                    MetadataNameFormatter.CollectReferencedTypes(targetTypeId, (refType, _) =>
                    {
                        var demangled = MetadataTypeClassifier.DemangleFileLocalTypeId(refType, ctx.FileLocalRawToCanonical);
                        ctx.AssemblyAttrReferencedTypes.Add(MetadataEdgeRecorder.ResolveKnownOrCollidingTypeId(demangled, ctx));
                    });
                    MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(projectNodeId, targetTypeId, DependencyKind.Attribute, null, ctx);
                });
            }
        }

        try { ScanHandleCollection(reader.GetAssemblyDefinition().GetCustomAttributes()); } catch { }
        try { ScanHandleCollection(reader.GetModuleDefinition().GetCustomAttributes()); } catch { }
    }

    internal static void ExtractCustomAttributeTypeArguments(
        MetadataReader reader,
        CustomAttribute attr,
        Action<string> onReferencedType)
    {
        try
        {
            var decoded = attr.DecodeValue(CustomAttributeTypeNameProvider.Instance);
            foreach (var fixedArg in decoded.FixedArguments)
            {
                VisitCustomAttributeValue(fixedArg.Type, fixedArg.Value, onReferencedType);
            }
            foreach (var namedArg in decoded.NamedArguments)
            {
                VisitCustomAttributeValue(namedArg.Type, namedArg.Value, onReferencedType);
            }
        }
        catch
        {
            // Ignore custom attributes whose signatures reference unresolvable external enums/types
        }
    }

    internal static void VisitCustomAttributeValue(string argType, object? value, Action<string> onReferencedType)
    {
        if (value is null) return;
        if (string.Equals(argType, "System.Type", StringComparison.Ordinal) && value is string typeStr && !string.IsNullOrWhiteSpace(typeStr))
        {
            var normalized = NormalizeSerializedTypeName(typeStr);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                onReferencedType(normalized);
            }
            return;
        }
        if (value is System.Collections.Immutable.ImmutableArray<CustomAttributeTypedArgument<string>> arr)
        {
            foreach (var elem in arr)
            {
                VisitCustomAttributeValue(elem.Type, elem.Value, onReferencedType);
            }
        }
    }

    internal static string? NormalizeSerializedTypeName(string assemblyQualifiedName)
    {
        var trimmed = assemblyQualifiedName.Trim();
        if (trimmed.Length == 0) return null;

        // Strip assembly qualification outside generic brackets (e.g. "Foo.Bar`1[[Baz.Qux, Asm]], MyAsm")
        var bracketDepth = 0;
        var commaIdx = -1;
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] == '[') bracketDepth++;
            else if (trimmed[i] == ']') bracketDepth--;
            else if (trimmed[i] == ',' && bracketDepth == 0)
            {
                commaIdx = i;
                break;
            }
        }

        var typePart = (commaIdx >= 0 ? trimmed[..commaIdx] : trimmed).Trim();
        if (typePart.Length == 0) return null;

        // Strip trailing pointer / byref / array suffixes so inner type resolves cleanly
        while (typePart.EndsWith('*') || typePart.EndsWith('&'))
        {
            typePart = typePart[..^1].TrimEnd();
        }
        while (typePart.EndsWith("[]", StringComparison.Ordinal))
        {
            typePart = typePart[..^2].TrimEnd();
        }

        // Parse closed generic argument list (`[[Arg1, Asm1],[Arg2, Asm2]]` or `[Arg1,Arg2]`) if present
        var genericArgListStart = FindTopLevelGenericArgListStart(typePart);
        List<string>? genericArgs = null;
        if (genericArgListStart >= 0 && typePart.EndsWith(']'))
        {
            var inner = typePart[(genericArgListStart + 1)..^1];
            genericArgs = ParseSerializedGenericArgs(inner);
            typePart = typePart[..genericArgListStart].Trim();
        }

        // Convert each '+'-separated nested segment, stripping arity backticks and distributing generic args
        var segments = typePart.Split('+');
        var sb = new System.Text.StringBuilder(typePart.Length + 16);
        var argCursor = 0;
        for (var s = 0; s < segments.Length; s++)
        {
            if (s > 0) sb.Append('.');
            var seg = segments[s];
            var tickIdx = seg.IndexOf('`');
            if (tickIdx > 0 && int.TryParse(seg[(tickIdx + 1)..], out var arity) && arity > 0)
            {
                sb.Append(seg, 0, tickIdx);
                if (genericArgs is not null && argCursor + arity <= genericArgs.Count)
                {
                    sb.Append('<');
                    for (var a = 0; a < arity; a++)
                    {
                        if (a > 0) sb.Append(", ");
                        sb.Append(genericArgs[argCursor + a]);
                    }
                    sb.Append('>');
                    argCursor += arity;
                }
                else
                {
                    // Open generic definition in typeof(Foo<>) -> emit placeholders matching arity
                    sb.Append('<');
                    for (var a = 0; a < arity; a++)
                    {
                        if (a > 0) sb.Append(", ");
                        sb.Append('T').Append(a);
                    }
                    sb.Append('>');
                }
            }
            else
            {
                sb.Append(seg);
            }
        }

        return sb.ToString();
    }

    internal static int FindTopLevelGenericArgListStart(string typePart)
    {
        for (var i = 0; i + 1 < typePart.Length; i++)
        {
            if (typePart[i] == '[' && typePart[i + 1] is not (']' or ',' or '*'))
            {
                return i;
            }
        }
        return -1;
    }

    internal static List<string> ParseSerializedGenericArgs(string inner)
    {
        var results = new List<string>();
        var i = 0;
        while (i < inner.Length)
        {
            while (i < inner.Length && (inner[i] == ',' || char.IsWhiteSpace(inner[i]))) i++;
            if (i >= inner.Length) break;

            if (inner[i] == '[')
            {
                var depth = 0;
                var start = i + 1;
                while (i < inner.Length)
                {
                    if (inner[i] == '[') depth++;
                    else if (inner[i] == ']')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            var rawArg = inner[start..i];
                            var norm = NormalizeSerializedTypeName(rawArg);
                            if (!string.IsNullOrWhiteSpace(norm)) results.Add(norm);
                            i++;
                            break;
                        }
                    }
                    i++;
                }
            }
            else
            {
                var start = i;
                var depth = 0;
                while (i < inner.Length && (inner[i] != ',' || depth > 0))
                {
                    if (inner[i] == '[') depth++;
                    else if (inner[i] == ']' && depth > 0) depth--;
                    i++;
                }
                var norm = NormalizeSerializedTypeName(inner[start..i]);
                if (!string.IsNullOrWhiteSpace(norm)) results.Add(norm);
            }
        }
        return results;
    }

    private sealed class CustomAttributeTypeNameProvider : ICustomAttributeTypeProvider<string>
    {
        public static readonly CustomAttributeTypeNameProvider Instance = new();
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSystemType() => "System.Type";
        public string GetSZArrayType(string elementType) => $"{elementType}[]";
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            MetadataNameFormatter.FormatTypeDefinition(reader, handle);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            MetadataNameFormatter.FormatTypeReference(reader, handle);
        public string GetTypeFromSerializedName(string name) => name;
        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;
        public bool IsSystemType(string type) => string.Equals(type, "System.Type", StringComparison.Ordinal);
    }
}
