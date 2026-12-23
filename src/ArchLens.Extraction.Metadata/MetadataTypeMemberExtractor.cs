using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using ArchLens.Model;
using ModelTypeKind = ArchLens.Model.TypeKind;

namespace ArchLens.Extraction.Metadata;

internal static class MetadataTypeMemberExtractor
{
    internal static void ProcessMethod(
        LoadedAssembly asm,
        TypeDefinitionHandle th,
        MethodDefinition md,
        MethodDefinitionHandle mh,
        string typeId,
        string simpleName,
        string projectName,
        string ns,
        string outputKind,
        ModelTypeKind typeKind,
        bool isStaticType,
        string structuralKey,
        string? baseTypeStructuralKey,
        string? baseTypeFormattedId,
        List<string> implementedInterfaceIds,
        string? explicitImplInterface,
        EntityHandle explicitImplDeclHandle,
        string? ownStateMachineType,
        Dictionary<string, FoldedMethodContribution> foldedByStateMachineType,
        ExtractionContext ctx,
        TypeStatsAccumulator stats,
        HashSet<string> sourceDocuments,
        Dictionary<string, FoldedMethodContribution> foldedHelpers,
        List<(string Name, HashSet<string> Fields, HashSet<string> Calls)> instanceMethodRefs,
        List<(string PropKey, HashSet<string> Fields, HashSet<string> Calls)> propertyAccessorLinks,
        HashSet<string> methodAttrNames)
    {
        var reader = asm.Reader;
        var mName = reader.GetString(md.Name);
        var isCtor = mName == ".ctor";
        var isCctor = mName == ".cctor";
        var isRecordBoilerplate = typeKind == ModelTypeKind.Record && MetadataTokenResolver.RecordBoilerplateMethods.Contains(mName);
        var isCompilerGeneratedMethod = MetadataTypeClassifier.HasCompilerGeneratedAttribute(reader, md.GetCustomAttributes());

        var rawMethodDoc = MetadataTypeClassifier.TryGetMethodRawPdbDocumentPath(asm.PdbReader, mh);
        var isGeneratedPdbMethod = !ctx.Options.IncludeGeneratedCode &&
            MetadataTypeClassifier.IsGeneratedPdbDocumentPath(rawMethodDoc, ctx.RootDir, ctx.GeneratedPathCache);

        var isDelegate = typeKind == ModelTypeKind.Delegate;
        if (!isDelegate && !isGeneratedPdbMethod &&
            !mName.StartsWith("get_", StringComparison.Ordinal) &&
            !mName.StartsWith("set_", StringComparison.Ordinal))
        {
            stats.MemberCount++;
        }

        if (mName is "Main" or "<Main>$" && md.Attributes.HasFlag(MethodAttributes.Static))
        {
            stats.HasEntryPoint = true;
        }

        // Resolve PDB source location BEFORE recording signature/IL edges so locations are accurate!
        var (methodLoc, methodLines) = MetadataTypeClassifier.TryGetMethodSourceLocation(asm.PdbReader, mh, ctx.RootDir);
        FoldedMethodContribution? stateMachineFolded = null;
        if (ownStateMachineType is not null)
        {
            foldedByStateMachineType.TryGetValue(ownStateMachineType, out stateMachineFolded);
        }
        foldedHelpers.TryGetValue(mName, out var nameFolded);

        if (methodLoc is null && stateMachineFolded is not null)
        {
            var firstFolded = stateMachineFolded.Locations.FirstOrDefault(x => x.Loc is not null);
            methodLoc = firstFolded.Loc;
            methodLines = firstFolded.Lines;
        }
        if (methodLoc is null && nameFolded is not null)
        {
            var firstFolded = nameFolded.Locations.FirstOrDefault(x => x.Loc is not null);
            methodLoc = firstFolded.Loc;
            methodLines = firstFolded.Lines;
        }

        if (methodLoc is not null && !isGeneratedPdbMethod)
        {
            sourceDocuments.Add(methodLoc.FilePath);
            stats.RecordLocation(methodLoc, methodLines);
        }

        var edgeLoc = methodLoc ?? stats.PrimaryLocation;
        var skipSyntheticExternalDependencies = !ctx.Options.IncludeGeneratedCode &&
            (isRecordBoilerplate || isCompilerGeneratedMethod);
        var mAttrs = skipSyntheticExternalDependencies
            ? []
            : MetadataAttributeReader.CollectCustomAttributes(reader, md.GetCustomAttributes(), typeId, ctx);
        foreach (var a in mAttrs) methodAttrNames.Add(a);

        if (!skipSyntheticExternalDependencies)
        {
            // Also scan custom attributes on return value (SequenceNumber == 0) and method parameters
            foreach (var ph in md.GetParameters())
            {
                var param = reader.GetParameter(ph);
                MetadataAttributeReader.CollectCustomAttributes(reader, param.GetCustomAttributes(), typeId, ctx);
            }

            foreach (var gph in md.GetGenericParameters())
            {
                var genericParameter = reader.GetGenericParameter(gph);
                MetadataAttributeReader.CollectCustomAttributes(reader, genericParameter.GetCustomAttributes(), typeId, ctx);
                foreach (var constraintHandle in genericParameter.GetConstraints())
                {
                    var constraint = reader.GetGenericParameterConstraint(constraintHandle);
                    var constraintId = MetadataTypeClassifier.DemangleFileLocalTypeId(
                        MetadataNameFormatter.FormatEntityHandleType(reader, constraint.Type),
                        ctx.FileLocalRawToCanonical);
                    if (!string.IsNullOrEmpty(constraintId) &&
                        constraintId is not ("System.Object" or "System.ValueType" or "System.Enum"))
                    {
                        MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(typeId, constraintId, DependencyKind.TypeReference, edgeLoc, ctx);
                    }
                }
            }
        }

        // Decode method signature WITHOUT emitting bogus Parameter edges for the return type!
        MethodSignature<string>? decodedSig = null;
        try
        {
            decodedSig = md.DecodeSignature(new SignatureTypeProvider(), null);
            if (!isGeneratedPdbMethod && !skipSyntheticExternalDependencies)
            {
                if (!string.IsNullOrEmpty(decodedSig.Value.ReturnType) && decodedSig.Value.ReturnType != "void")
                {
                    MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(typeId, decodedSig.Value.ReturnType, DependencyKind.ReturnType, edgeLoc, ctx);
                }

                foreach (var pType in decodedSig.Value.ParameterTypes)
                {
                    MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(typeId, pType, DependencyKind.Parameter, edgeLoc, ctx);
                }
            }

            if (isCtor && !isDelegate && !isGeneratedPdbMethod)
            {
                var pCount = decodedSig.Value.ParameterTypes.Length;
                if (pCount > stats.MaxCtorParams) stats.MaxCtorParams = pCount;
                var isPub = (md.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public;
                if (isPub && pCount > stats.BestCtorParamCount)
                {
                    stats.BestCtorParamCount = pCount;
                    stats.BestCtorParams = string.Join(";", decodedSig.Value.ParameterTypes);
                }
            }
        }
        catch
        {
            // Ignore malformed generic signature edge cases
        }

        // IL body decoding + folded state machine / closure contribution
        var methodCc = md.RelativeVirtualAddress != 0 ? 1 : 0;
        IlMethodAnalysisResult? ilResult = null;
        var ilByteLength = 0;
        if (md.RelativeVirtualAddress != 0)
        {
            try
            {
                var body = asm.PeReader.GetMethodBody(md.RelativeVirtualAddress);
                ilByteLength = body.GetILReader().Length;
                ilResult = IlBodyAnalyzer.Analyze(body, reader, th, structuralKey, isStateMachine: false, baseTypeStructuralKey: baseTypeStructuralKey);
                methodCc = ilResult.CyclomaticComplexity;

                if (!isGeneratedPdbMethod)
                {
                    if (!skipSyntheticExternalDependencies)
                    {
                        foreach (var (token, depKind) in ilResult.References)
                        {
                            MetadataTokenResolver.ResolveAndRecordIlToken(reader, typeId, token, depKind, edgeLoc, ctx);
                        }
                    }
                }
                else
                {
                    void RecordGenRef(string? rawFormatted)
                    {
                        if (string.IsNullOrWhiteSpace(rawFormatted)) return;
                        foreach (var part in MetadataTokenResolver.EnumerateFormattedTypeAndGenericArgs(MetadataTypeClassifier.DemangleFileLocalTypeId(rawFormatted, ctx.FileLocalRawToCanonical)))
                        {
                            var resolved = MetadataEdgeRecorder.ResolveKnownOrCollidingTypeId(part, ctx);
                            if (ctx.KnownTypeIds.Contains(resolved) && !string.Equals(resolved, typeId, StringComparison.Ordinal))
                            {
                                ctx.GeneratedCodeReferencedTypes.Add(resolved);
                            }
                        }
                    }

                    if (decodedSig.HasValue)
                    {
                        RecordGenRef(decodedSig.Value.ReturnType);
                        foreach (var pt in decodedSig.Value.ParameterTypes) RecordGenRef(pt);
                    }
                    foreach (var (token, _) in ilResult.References)
                    {
                        MetadataTokenResolver.RecordIlTokenTypeReference(reader, token, RecordGenRef);
                    }
                }
            }
            catch
            {
                // Skip unreadable IL body
            }
        }

        var localFields = new HashSet<string>(ilResult?.AccessedLocalFields ?? [], StringComparer.Ordinal);
        var localCalls = new HashSet<string>(ilResult?.CalledLocalMethods ?? [], StringComparer.Ordinal);
        if (stateMachineFolded is not null)
        {
            methodCc += stateMachineFolded.ExtraComplexity;
            localFields.UnionWith(stateMachineFolded.LocalFields);
            localCalls.UnionWith(stateMachineFolded.LocalMethods);
        }
        if (nameFolded is not null)
        {
            methodCc += nameFolded.ExtraComplexity;
            localFields.UnionWith(nameFolded.LocalFields);
            localCalls.UnionWith(nameFolded.LocalMethods);
        }

        var ctorParamCount = isCtor ? (decodedSig?.ParameterTypes.Length ?? 0) : 0;
        var isCompilerSynthesizedCtor = isCtor && ctorParamCount == 0 && methodLoc is null &&
            ilByteLength is > 0 and <= 8 && localFields.Count == 0 && localCalls.Count == 0;
        var skipSynthesizedMetricsAndNode = !ctx.Options.IncludeGeneratedCode &&
            (isGeneratedPdbMethod || isRecordBoilerplate || isCompilerGeneratedMethod || isCompilerSynthesizedCtor);

        if (!isDelegate && !skipSynthesizedMetricsAndNode)
        {
            stats.TotalCc += methodCc;
            if (methodCc > stats.MaxMethodCc) stats.MaxMethodCc = methodCc;
        }

        if (!skipSynthesizedMetricsAndNode && !isStaticType && !isCtor && !isCctor && !isRecordBoilerplate &&
            typeKind is not (ModelTypeKind.Interface or ModelTypeKind.Enum or ModelTypeKind.Delegate) &&
            !md.Attributes.HasFlag(MethodAttributes.Static) &&
            !md.Attributes.HasFlag(MethodAttributes.Abstract))
        {
            if (!md.Attributes.HasFlag(MethodAttributes.SpecialName))
            {
                var lcomMethodKey = decodedSig.HasValue
                    ? $"{mName}({string.Join(",", decodedSig.Value.ParameterTypes)})"
                    : mName;
                instanceMethodRefs.Add((lcomMethodKey, localFields, localCalls));
            }
            else if ((mName.StartsWith("get_", StringComparison.Ordinal) || mName.StartsWith("set_", StringComparison.Ordinal)) &&
                     (localFields.Count > 0 || localCalls.Count > 0))
            {
                propertyAccessorLinks.Add(($"prop:{mName[4..]}", localFields, localCalls));
            }
        }

        var allMethodRefs = new List<(EntityHandle Token, DependencyKind Kind)>();
        if (ctx.Options.IncludeMethods && !skipSynthesizedMetricsAndNode)
        {
            if (ilResult is not null) allMethodRefs.AddRange(ilResult.References);
            if (stateMachineFolded is not null) allMethodRefs.AddRange(stateMachineFolded.IlReferences);
            if (nameFolded is not null) allMethodRefs.AddRange(nameFolded.IlReferences);
        }

        // Emit Method node & method-level call graph edges when IncludeMethods is enabled
        if (ctx.Options.IncludeMethods && MetadataTypeClassifier.IsTrackableMethod(reader, md, isDelegate) && !skipSynthesizedMetricsAndNode)
        {
            var methodId = MetadataTokenResolver.FormatMethodDefinitionId(reader, typeId, md, out _, out _, out _, reader.GetTypeDefinition(th));
            var isDelegateInvoke = isDelegate && mName == "Invoke";
            var hasBaseMethodImpl = !explicitImplDeclHandle.IsNil && !string.IsNullOrEmpty(explicitImplInterface) &&
                                    baseTypeFormattedId is not null &&
                                    string.Equals(MetadataNameFormatter.ComputeGenericStructuralKey(explicitImplInterface), baseTypeStructuralKey, StringComparison.Ordinal);
            var isOverride = !isCtor && !isCctor && !isDelegateInvoke &&
                             typeKind != ModelTypeKind.Interface &&
                             ((md.Attributes.HasFlag(MethodAttributes.Virtual) && !md.Attributes.HasFlag(MethodAttributes.NewSlot)) ||
                              hasBaseMethodImpl);
            var isExplicitInterfaceImpl = (!hasBaseMethodImpl && explicitImplInterface is not null) || mName.Contains('.');
            var methodGenCount = md.GetGenericParameters().Count;
            var methodParamCount = decodedSig?.ParameterTypes.Length ?? 0;

            bool IsKnownSolutionType(string rawOrFormattedId)
            {
                var resolved = MetadataEdgeRecorder.ResolveKnownOrCollidingTypeId(rawOrFormattedId, ctx);
                return ctx.KnownTypeIds.Contains(resolved) ||
                       ctx.OpenGenericIndex.ContainsKey(MetadataNameFormatter.ComputeGenericStructuralKey(resolved));
            }

            string ResolveTypeForMethodLookup(string rawOrFormattedId)
            {
                var resolved = MetadataEdgeRecorder.ResolveKnownOrCollidingTypeId(rawOrFormattedId, ctx);
                if (ctx.KnownTypeIds.Contains(resolved)) return resolved;
                var key = MetadataNameFormatter.ComputeGenericStructuralKey(resolved);
                return ctx.OpenGenericIndex.TryGetValue(key, out var openId) ? openId : resolved;
            }

            var hasExternalInterfaces = implementedInterfaceIds.Any(iid => !IsKnownSolutionType(iid));
            var matchesInSolutionInterface = !isExplicitInterfaceImpl && !isCtor && !isCctor && !isDelegateInvoke &&
                                             typeKind != ModelTypeKind.Interface &&
                                             implementedInterfaceIds.Count > 0 &&
                                             md.Attributes.HasFlag(MethodAttributes.Virtual) &&
                                             (md.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public &&
                                             implementedInterfaceIds.Any(iid =>
                                                 IsKnownSolutionType(iid) &&
                                                 ctx.MethodIdsBySimpleKey.ContainsKey((ResolveTypeForMethodLookup(iid), mName, methodGenCount, methodParamCount)));

            var isImplicitInterfaceImpl = !isExplicitInterfaceImpl && !isCtor && !isCctor && !isDelegateInvoke &&
                                          typeKind != ModelTypeKind.Interface &&
                                          implementedInterfaceIds.Count > 0 &&
                                          md.Attributes.HasFlag(MethodAttributes.Virtual) &&
                                          md.Attributes.HasFlag(MethodAttributes.NewSlot) &&
                                          (md.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public &&
                                          (matchesInSolutionInterface ||
                                           (hasExternalInterfaces && (md.Attributes.HasFlag(MethodAttributes.Final) ||
                                            mName is "Dispose" or "DisposeAsync" or "GetEnumerator" or "MoveNext" or "Reset" or "CompareTo" or "Equals" or "Clone")));

            var mMeta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [MetadataKeys.ContainingType] = typeId,
                [MetadataKeys.MethodKind] = isCctor ? "StaticConstructor" : isCtor ? "Constructor" : "Ordinary",
                [MetadataKeys.OutputKind] = outputKind
            };
            if (isDelegateInvoke) mMeta["isDelegateInvoke"] = "true";
            if (mAttrs.Count > 0) mMeta[MetadataKeys.Attributes] = string.Join(",", mAttrs);
            if (mName is "Main" or "<Main>$" && md.Attributes.HasFlag(MethodAttributes.Static)) mMeta[MetadataKeys.IsEntryPointMain] = "true";
            if (isCtor && ctorParamCount == 0 && ilByteLength is > 0 and <= 8 && localFields.Count == 0 && localCalls.Count == 0)
            {
                mMeta["isEmptyConstructor"] = "true";
            }

            string? resolvedBaseOverrideMethodId = null;
            if (isOverride)
            {
                mMeta[MetadataKeys.IsOverride] = "true";
                var isObjectVirtual = (mName == "ToString" && methodParamCount == 0) ||
                                      (mName == "GetHashCode" && methodParamCount == 0) ||
                                      (mName == "Equals" && methodParamCount == 1) ||
                                      (mName == "Finalize" && methodParamCount == 0);
                var isBaseInSolution = baseTypeFormattedId is not null && IsKnownSolutionType(baseTypeFormattedId);
                if (isBaseInSolution && baseTypeFormattedId is not null)
                {
                    var baseLookupId = ResolveTypeForMethodLookup(baseTypeFormattedId);
                    ctx.MethodIdsBySimpleKey.TryGetValue((baseLookupId, mName, methodGenCount, methodParamCount), out resolvedBaseOverrideMethodId);
                }
                mMeta[MetadataKeys.ImplementsExternalContract] = (isObjectVirtual || !isBaseInSolution) ? "true" : "false";
            }

            if (isExplicitInterfaceImpl || isImplicitInterfaceImpl)
            {
                mMeta[MetadataKeys.ImplementsInterface] = "true";
                bool isExternalContract;
                if (isExplicitInterfaceImpl && !string.IsNullOrEmpty(explicitImplInterface))
                {
                    isExternalContract = !IsKnownSolutionType(explicitImplInterface);
                }
                else
                {
                    isExternalContract = !matchesInSolutionInterface && hasExternalInterfaces;
                }
                if (isExternalContract || !mMeta.ContainsKey(MetadataKeys.ImplementsExternalContract))
                {
                    mMeta[MetadataKeys.ImplementsExternalContract] = isExternalContract ? "true" : "false";
                }
            }

            ctx.Nodes.Add(new CodeNode(
                Id: methodId,
                Name: isCctor ? ".cctor" : isCtor ? simpleName : mName,
                FullName: methodId,
                Kind: NodeKind.Method,
                ProjectName: projectName,
                Namespace: ns,
                Accessibility: MetadataTypeClassifier.MapMethodAccessibility(md.Attributes),
                IsAbstract: md.Attributes.HasFlag(MethodAttributes.Abstract),
                IsStatic: md.Attributes.HasFlag(MethodAttributes.Static),
                Location: edgeLoc,
                LineCount: Math.Max(1, methodLines),
                CyclomaticComplexity: methodCc,
                ConstructorParameterCount: isCtor ? (decodedSig?.ParameterTypes.Length ?? 0) : 0,
                Metadata: mMeta,
                ContainingTypeId: typeId));

            // Emit explicit Inherits edge for MethodImpl covariant return overrides or normal in-solution overrides
            if (!explicitImplDeclHandle.IsNil && hasBaseMethodImpl)
            {
                var baseMethodId = MetadataTokenResolver.TryResolveTokenToKnownMethodId(reader, explicitImplDeclHandle, ctx);
                if (baseMethodId is not null && !string.Equals(methodId, baseMethodId, StringComparison.Ordinal))
                {
                    MetadataEdgeRecorder.AddEdge(ctx.EdgeAggregator, methodId, baseMethodId, DependencyKind.Inherits, edgeLoc);
                }
            }
            else if (resolvedBaseOverrideMethodId is not null && !string.Equals(methodId, resolvedBaseOverrideMethodId, StringComparison.Ordinal))
            {
                MetadataEdgeRecorder.AddEdge(ctx.EdgeAggregator, methodId, resolvedBaseOverrideMethodId, DependencyKind.Inherits, edgeLoc);
            }

            foreach (var (token, depKind) in allMethodRefs)
            {
                if (depKind is DependencyKind.MethodCall or DependencyKind.ObjectCreation)
                {
                    var targetMethodId = MetadataTokenResolver.TryResolveTokenToKnownMethodId(reader, token, ctx);
                    if (targetMethodId is not null && !string.Equals(methodId, targetMethodId, StringComparison.Ordinal))
                    {
                        MetadataEdgeRecorder.AddEdge(ctx.EdgeAggregator, methodId, targetMethodId, depKind, edgeLoc);
                    }
                }
            }
        }
        else if (ctx.Options.IncludeMethods && !skipSynthesizedMetricsAndNode && allMethodRefs.Count > 0)
        {
            // Non-trackable property/indexer/event accessors (get_*, set_*, add_*, remove_*) are not emitted as Method nodes,
            // so record their outgoing method/ctor calls in CalledFromMemberBodyByTarget to match Roslyn dead-code reachability.
            foreach (var (token, depKind) in allMethodRefs)
            {
                if (depKind is DependencyKind.MethodCall or DependencyKind.ObjectCreation)
                {
                    var targetMethodId = MetadataTokenResolver.TryResolveTokenToKnownMethodId(reader, token, ctx);
                    if (targetMethodId is not null)
                    {
                        if (!ctx.CalledFromMemberBodyByTarget.TryGetValue(targetMethodId, out var callers))
                        {
                            callers = new HashSet<string>(StringComparer.Ordinal);
                            ctx.CalledFromMemberBodyByTarget[targetMethodId] = callers;
                        }
                        callers.Add(typeId);
                    }
                }
            }
        }
    }

    internal static List<string> ExtractTypeHierarchyAndAttributes(
        MetadataReader reader,
        TypeDefinition td,
        string typeId,
        ExtractionContext ctx,
        out List<string> typeAttrNames)
    {
        var baseTypesList = new List<string>();
        string? baseStructuralKey = null;
        if (!td.BaseType.IsNil)
        {
            var baseId = MetadataTypeClassifier.DemangleFileLocalTypeId(MetadataNameFormatter.FormatEntityHandleType(reader, td.BaseType), ctx.FileLocalRawToCanonical);
            if (!string.IsNullOrEmpty(baseId) && baseId is not ("System.Object" or "System.ValueType" or "System.Enum"))
            {
                baseTypesList.Add(baseId);
                baseStructuralKey = MetadataNameFormatter.ComputeGenericStructuralKey(baseId);
                MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(typeId, baseId, DependencyKind.Inherits, null, ctx);
            }
        }

        var rawInterfaces = new List<(string Id, string StructuralKey)>();
        foreach (var ih in td.GetInterfaceImplementations())
        {
            var ifaceHandle = reader.GetInterfaceImplementation(ih).Interface;
            var ifaceId = MetadataTypeClassifier.DemangleFileLocalTypeId(MetadataNameFormatter.FormatEntityHandleType(reader, ifaceHandle), ctx.FileLocalRawToCanonical);
            if (!string.IsNullOrEmpty(ifaceId))
            {
                baseTypesList.Add(ifaceId);
                rawInterfaces.Add((ifaceId, MetadataNameFormatter.ComputeGenericStructuralKey(ifaceId)));
            }
        }

        // CLR InterfaceImpl flattens all transitive interfaces; subtract interfaces inherited from BaseType
        // or transitively implied by another implemented interface to match C#/Roslyn direct Implements edges.
        var inheritedOrTransitive = new HashSet<string>(StringComparer.Ordinal);
        if (baseStructuralKey is not null && ctx.InterfacesByTypeKey.TryGetValue(baseStructuralKey, out var baseIfaces))
        {
            inheritedOrTransitive.UnionWith(baseIfaces);
        }
        foreach (var (_, ifaceKey) in rawInterfaces)
        {
            if (ctx.InterfacesByTypeKey.TryGetValue(ifaceKey, out var superIfaces))
            {
                foreach (var sup in superIfaces)
                {
                    if (!string.Equals(sup, ifaceKey, StringComparison.Ordinal))
                    {
                        inheritedOrTransitive.Add(sup);
                    }
                }
            }
        }

        foreach (var (ifaceId, ifaceKey) in rawInterfaces)
        {
            if (!inheritedOrTransitive.Contains(ifaceKey))
            {
                MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(typeId, ifaceId, DependencyKind.Implements, null, ctx);
            }
        }

        // Generic type parameter constraints (e.g. `where T : class, IAggregateRoot`)
        foreach (var gph in td.GetGenericParameters())
        {
            var gp = reader.GetGenericParameter(gph);
            foreach (var ch in gp.GetConstraints())
            {
                var constraint = reader.GetGenericParameterConstraint(ch);
                var constraintId = MetadataTypeClassifier.DemangleFileLocalTypeId(
                    MetadataNameFormatter.FormatEntityHandleType(reader, constraint.Type),
                    ctx.FileLocalRawToCanonical);
                if (!string.IsNullOrEmpty(constraintId) &&
                    constraintId is not ("System.Object" or "System.ValueType" or "System.Enum"))
                {
                    MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(typeId, constraintId, DependencyKind.TypeReference, null, ctx);
                }
            }
        }

        typeAttrNames = MetadataAttributeReader.CollectCustomAttributes(reader, td.GetCustomAttributes(), typeId, ctx);
        return baseTypesList;
    }

    internal static void ExtractFieldPropertyEventSignatures(
        MetadataReader reader,
        TypeDefinition td,
        string typeId,
        ExtractionContext ctx)
    {
        foreach (var fh in td.GetFields())
        {
            var field = reader.GetFieldDefinition(fh);
            if (reader.GetString(field.Name).StartsWith('<')) continue;
            MetadataAttributeReader.CollectCustomAttributes(reader, field.GetCustomAttributes(), typeId, ctx);
            try
            {
                var fieldType = field.DecodeSignature(new SignatureTypeProvider(), null);
                MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(typeId, fieldType, DependencyKind.FieldOrProperty, null, ctx);
            }
            catch { }
        }

        foreach (var ph in td.GetProperties())
        {
            var prop = reader.GetPropertyDefinition(ph);
            MetadataAttributeReader.CollectCustomAttributes(reader, prop.GetCustomAttributes(), typeId, ctx);
            try
            {
                var propType = prop.DecodeSignature(new SignatureTypeProvider(), null).ReturnType;
                MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(typeId, propType, DependencyKind.FieldOrProperty, null, ctx);
            }
            catch { }
        }

        foreach (var eh in td.GetEvents())
        {
            var ev = reader.GetEventDefinition(eh);
            MetadataAttributeReader.CollectCustomAttributes(reader, ev.GetCustomAttributes(), typeId, ctx);
            if (!ev.Type.IsNil)
            {
                var evType = MetadataNameFormatter.FormatEntityHandleType(reader, ev.Type);
                MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(typeId, evType, DependencyKind.FieldOrProperty, null, ctx);
            }
        }
    }

    internal static Dictionary<string, string> BuildTypeMetadata(
        string outputKind,
        ModelTypeKind typeKind,
        bool isAbstract,
        bool isStatic,
        TypeStatsAccumulator stats,
        List<string> typeAttrNames,
        List<string> baseTypesList,
        HashSet<string> methodAttrNames,
        bool isSyntheticTopLevel = false,
        bool isDataType = false)
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.MaxMethodComplexity] = stats.MaxMethodCc.ToString(),
            [MetadataKeys.OutputKind] = outputKind,
            ["extractor"] = "IL"
        };
        if (typeAttrNames.Count > 0) meta[MetadataKeys.Attributes] = string.Join(",", typeAttrNames);
        if (baseTypesList.Count > 0) meta[MetadataKeys.BaseTypes] = string.Join(";", baseTypesList.Distinct(StringComparer.Ordinal));
        if (!isAbstract && !isStatic && typeKind is ModelTypeKind.Class or ModelTypeKind.Struct or ModelTypeKind.Record)
        {
            meta[MetadataKeys.CtorParamTypes] = stats.BestCtorParams ?? string.Empty;
        }
        if (stats.HasEntryPoint) meta[MetadataKeys.IsEntryPointMain] = "true";
        if (methodAttrNames.Any(MetadataTypeClassifier.IsTestAttributeName)) meta[MetadataKeys.HasTestMethods] = "true";
        if (methodAttrNames.Any(MetadataTypeClassifier.IsBenchmarkAttributeName)) meta[MetadataKeys.HasBenchmarkMethods] = "true";
        if (methodAttrNames.Any(MetadataTypeClassifier.IsEndpointAttributeName)) meta[MetadataKeys.HasEndpointMethods] = "true";
        if (isSyntheticTopLevel)
        {
            meta[MetadataKeys.IsSynthetic] = "true";
            meta[MetadataKeys.SyntheticKind] = "compilationUnit";
        }
        if (isDataType) meta[MetadataKeys.IsDataType] = "true";
        return meta;
    }

    internal static int ComputeIlLcom4(
        List<(string Name, HashSet<string> Fields, HashSet<string> Calls)> methods,
        List<(string PropKey, HashSet<string> Fields, HashSet<string> Calls)> propertyAccessorLinks,
        bool hasInstanceState)
    {
        if (methods.Count <= 1) return methods.Count;
        if (!hasInstanceState) return 1;

        var parent = Enumerable.Range(0, methods.Count).ToArray();
        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }
        void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb) parent[ra] = rb;
        }

        var byName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var byField = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        for (var i = 0; i < methods.Count; i++)
        {
            MetadataTokenResolver.AddIndex(byName, methods[i].Name, i);
            foreach (var f in methods[i].Fields) MetadataTokenResolver.AddIndex(byField, f, i);
        }

        // Fold computed property accessors into the state/method cohesion graph to fixed point so
        // multi-hop property chains (PropA -> PropB -> _field) converge regardless of declaration order.
        var changed = true;
        var maxPasses = Math.Max(1, propertyAccessorLinks.Count);
        for (var pass = 0; changed && pass < maxPasses; pass++)
        {
            changed = false;
            foreach (var (propKey, propFields, propCalls) in propertyAccessorLinks)
            {
                var relatedIndices = new HashSet<int>();
                if (byField.TryGetValue(propKey, out var propCallers))
                {
                    foreach (var callerIdx in propCallers) relatedIndices.Add(callerIdx);
                }
                foreach (var called in propCalls)
                {
                    if (byName.TryGetValue(called, out var targets))
                    {
                        foreach (var t in targets) relatedIndices.Add(t);
                    }
                }

                foreach (var idx in relatedIndices)
                {
                    if (!byField.TryGetValue(propKey, out var pkList) || !pkList.Contains(idx))
                    {
                        MetadataTokenResolver.AddIndex(byField, propKey, idx);
                        changed = true;
                    }
                    foreach (var f in propFields)
                    {
                        if (!byField.TryGetValue(f, out var fList) || !fList.Contains(idx))
                        {
                            MetadataTokenResolver.AddIndex(byField, f, idx);
                            changed = true;
                        }
                    }
                }
            }
        }

        foreach (var group in byField.Values)
        {
            for (var i = 1; i < group.Count; i++) Union(group[0], group[i]);
        }

        for (var i = 0; i < methods.Count; i++)
        {
            foreach (var called in methods[i].Calls)
            {
                if (byName.TryGetValue(called, out var targets))
                {
                    foreach (var t in targets) Union(i, t);
                }
            }
        }

        var roots = new HashSet<int>();
        for (var i = 0; i < methods.Count; i++) roots.Add(Find(i));
        return roots.Count;
    }

}
