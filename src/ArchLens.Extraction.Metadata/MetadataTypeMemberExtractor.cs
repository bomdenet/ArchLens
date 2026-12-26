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
        var (isRecordBoilerplate, isCompilerGeneratedMethod, isGeneratedPdbMethod, skipSyntheticExternalDependencies) =
            ResolveMethodOrigin(reader, asm, md, mh, mName, typeKind, ctx);

        var isDelegate = typeKind == ModelTypeKind.Delegate;
        RecordMethodMemberStats(md, mName, isDelegate, isGeneratedPdbMethod, stats);

        // Resolve PDB source location BEFORE recording signature/IL edges so locations are accurate!
        var (methodLoc, methodLines, stateMachineFolded, nameFolded) = ResolveMethodSourceLocation(
            asm, mh, mName, ownStateMachineType, foldedByStateMachineType, foldedHelpers, ctx);
        RecordMethodLocation(methodLoc, methodLines, isGeneratedPdbMethod, sourceDocuments, stats);

        var edgeLoc = ResolveEdgeLocation(methodLoc, stats);
        var mAttrs = CollectMethodAttributes(reader, md, typeId, ctx, skipSyntheticExternalDependencies, methodAttrNames);
        if (!skipSyntheticExternalDependencies)
        {
            RecordMethodSignatureAttributesAndConstraints(reader, md, typeId, edgeLoc, ctx);
        }

        var decodedSig = DecodeMethodSignatureAndRecordEdges(
            md, typeId, edgeLoc, isGeneratedPdbMethod, skipSyntheticExternalDependencies,
            isCtor, isDelegate, ctx, stats);

        var (ilResult, ilByteLength, methodCc) = AnalyzeIlBody(
            asm, reader, th, md, typeId, structuralKey, baseTypeStructuralKey,
            isGeneratedPdbMethod, skipSyntheticExternalDependencies, decodedSig, ctx, edgeLoc);

        var localFields = new HashSet<string>(ilResult?.AccessedLocalFields ?? [], StringComparer.Ordinal);
        var localCalls = new HashSet<string>(ilResult?.CalledLocalMethods ?? [], StringComparer.Ordinal);
        ApplyFoldedContribution(stateMachineFolded, ref methodCc, localFields, localCalls);
        ApplyFoldedContribution(nameFolded, ref methodCc, localFields, localCalls);

        var ctorParamCount = GetConstructorParameterCount(isCtor, decodedSig);
        var skipSynthesizedMetricsAndNode = ShouldSkipSynthesizedMetricsAndNode(
            ctx, isCtor, ctorParamCount, isGeneratedPdbMethod, isRecordBoilerplate,
            isCompilerGeneratedMethod, methodLoc, ilByteLength, localFields, localCalls);

        UpdateMethodComplexityMetrics(isDelegate, skipSynthesizedMetricsAndNode, methodCc, stats);
        RecordInstanceMethodOrAccessorLink(
            md, mName, typeKind, isStaticType, isCtor, isCctor, isRecordBoilerplate,
            skipSynthesizedMetricsAndNode, decodedSig, localFields, localCalls,
            instanceMethodRefs, propertyAccessorLinks);

        var allMethodRefs = CollectAllMethodReferences(
            ctx, skipSynthesizedMetricsAndNode, ilResult, stateMachineFolded, nameFolded);

        // Emit Method node & method-level call graph edges when IncludeMethods is enabled
        if (ctx.Options.IncludeMethods && !skipSynthesizedMetricsAndNode)
        {
            if (MetadataTypeClassifier.IsTrackableMethod(reader, md, isDelegate))
            {
                EmitTrackableMethodNodeAndEdges(
                    reader, th, md, mName, isCtor, isCctor, isDelegate, typeKind, typeId,
                    simpleName, projectName, ns, outputKind, baseTypeStructuralKey, baseTypeFormattedId,
                    implementedInterfaceIds, explicitImplInterface, explicitImplDeclHandle, mAttrs,
                    decodedSig, ctorParamCount, ilByteLength, localFields, localCalls,
                    allMethodRefs, edgeLoc, methodLines, methodCc, ctx);
            }
            else if (allMethodRefs.Count > 0)
            {
                // Non-trackable property/indexer/event accessors (get_*, set_*, add_*, remove_*) are not emitted as Method nodes,
                // so record their outgoing method/ctor calls in CalledFromMemberBodyByTarget to match Roslyn dead-code reachability.
                RecordNonTrackableMethodReferences(reader, typeId, allMethodRefs, ctx);
            }
        }
    }

    private static (
        bool IsRecordBoilerplate,
        bool IsCompilerGeneratedMethod,
        bool IsGeneratedPdbMethod,
        bool SkipSyntheticExternalDependencies) ResolveMethodOrigin(
            MetadataReader reader,
            LoadedAssembly asm,
            MethodDefinition md,
            MethodDefinitionHandle mh,
            string mName,
            ModelTypeKind typeKind,
            ExtractionContext ctx)
    {
        var isRecordBoilerplate = typeKind == ModelTypeKind.Record &&
            MetadataTokenResolver.RecordBoilerplateMethods.Contains(mName);
        var isCompilerGeneratedMethod = MetadataTypeClassifier.HasCompilerGeneratedAttribute(reader, md.GetCustomAttributes());
        var rawMethodDoc = MetadataTypeClassifier.TryGetMethodRawPdbDocumentPath(asm.PdbReader, mh);
        var isGeneratedPdbMethod = !ctx.Options.IncludeGeneratedCode &&
            MetadataTypeClassifier.IsGeneratedPdbDocumentPath(rawMethodDoc, ctx.RootDir, ctx.GeneratedPathCache);
        var skipSyntheticExternalDependencies = !ctx.Options.IncludeGeneratedCode &&
            (isRecordBoilerplate || isCompilerGeneratedMethod);
        return (isRecordBoilerplate, isCompilerGeneratedMethod, isGeneratedPdbMethod, skipSyntheticExternalDependencies);
    }

    private static void RecordMethodLocation(
        SourceLocation? methodLoc,
        int methodLines,
        bool isGeneratedPdbMethod,
        HashSet<string> sourceDocuments,
        TypeStatsAccumulator stats)
    {
        if (methodLoc is null || isGeneratedPdbMethod) return;
        sourceDocuments.Add(methodLoc.FilePath);
        stats.RecordLocation(methodLoc, methodLines);
    }

    private static SourceLocation? ResolveEdgeLocation(SourceLocation? methodLoc, TypeStatsAccumulator stats) =>
        methodLoc ?? stats.PrimaryLocation;

    private static int GetConstructorParameterCount(bool isCtor, MethodSignature<string>? decodedSig) =>
        isCtor ? GetMethodParameterCount(decodedSig) : 0;

    private static void RecordMethodMemberStats(
        MethodDefinition md,
        string mName,
        bool isDelegate,
        bool isGeneratedPdbMethod,
        TypeStatsAccumulator stats)
    {
        if (!isDelegate && !isGeneratedPdbMethod &&
            !mName.StartsWith("get_", StringComparison.Ordinal) &&
            !mName.StartsWith("set_", StringComparison.Ordinal))
        {
            stats.MemberCount++;
        }

        if (IsEntryPointMainMethod(mName, md))
        {
            stats.HasEntryPoint = true;
        }
    }

    private static (SourceLocation? Location, int Lines, FoldedMethodContribution? StateMachineFolded, FoldedMethodContribution? NameFolded)
        ResolveMethodSourceLocation(
            LoadedAssembly asm,
            MethodDefinitionHandle mh,
            string mName,
            string? ownStateMachineType,
            Dictionary<string, FoldedMethodContribution> foldedByStateMachineType,
            Dictionary<string, FoldedMethodContribution> foldedHelpers,
            ExtractionContext ctx)
    {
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
        return (methodLoc, methodLines, stateMachineFolded, nameFolded);
    }

    private static List<string> CollectMethodAttributes(
        MetadataReader reader,
        MethodDefinition md,
        string typeId,
        ExtractionContext ctx,
        bool skipSyntheticExternalDependencies,
        HashSet<string> methodAttrNames)
    {
        if (skipSyntheticExternalDependencies) return [];
        var mAttrs = MetadataAttributeReader.CollectCustomAttributes(reader, md.GetCustomAttributes(), typeId, ctx);
        foreach (var a in mAttrs) methodAttrNames.Add(a);
        return mAttrs;
    }

    private static void RecordMethodSignatureAttributesAndConstraints(
        MetadataReader reader,
        MethodDefinition md,
        string typeId,
        SourceLocation? edgeLoc,
        ExtractionContext ctx)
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
            RecordGenericParameterConstraintReferences(reader, genericParameter, typeId, edgeLoc, ctx);
        }
    }

    private static void RecordGenericParameterConstraintReferences(
        MetadataReader reader,
        GenericParameter genericParameter,
        string typeId,
        SourceLocation? edgeLoc,
        ExtractionContext ctx)
    {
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

    private static MethodSignature<string>? DecodeMethodSignatureAndRecordEdges(
        MethodDefinition md,
        string typeId,
        SourceLocation? edgeLoc,
        bool isGeneratedPdbMethod,
        bool skipSyntheticExternalDependencies,
        bool isCtor,
        bool isDelegate,
        ExtractionContext ctx,
        TypeStatsAccumulator stats)
    {
        // Decode method signature WITHOUT emitting bogus Parameter edges for the return type!
        MethodSignature<string>? decodedSig = null;
        try
        {
            decodedSig = md.DecodeSignature(new SignatureTypeProvider(), null);
            if (!isGeneratedPdbMethod && !skipSyntheticExternalDependencies)
            {
                RecordSignatureTypeEdges(typeId, decodedSig.Value, edgeLoc, ctx);
            }

            if (isCtor && !isDelegate && !isGeneratedPdbMethod)
            {
                UpdateConstructorStats(md, decodedSig.Value, stats);
            }
        }
        catch (Exception ex)
        {
            // Ignore malformed generic signature edge cases
            ArchLensDiagnostics.Report("il-metadata", $"Failed to decode method signature for type '{typeId}'.", ex);
        }
        return decodedSig;
    }

    private static void RecordSignatureTypeEdges(
        string typeId,
        MethodSignature<string> decodedSig,
        SourceLocation? edgeLoc,
        ExtractionContext ctx)
    {
        if (!string.IsNullOrEmpty(decodedSig.ReturnType) && decodedSig.ReturnType != "void")
        {
            MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(typeId, decodedSig.ReturnType, DependencyKind.ReturnType, edgeLoc, ctx);
        }

        foreach (var pType in decodedSig.ParameterTypes)
        {
            MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(typeId, pType, DependencyKind.Parameter, edgeLoc, ctx);
        }
    }

    private static void UpdateConstructorStats(
        MethodDefinition md,
        MethodSignature<string> decodedSig,
        TypeStatsAccumulator stats)
    {
        var pCount = decodedSig.ParameterTypes.Length;
        if (pCount > stats.MaxCtorParams) stats.MaxCtorParams = pCount;
        var isPub = (md.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public;
        if (isPub && pCount > stats.BestCtorParamCount)
        {
            stats.BestCtorParamCount = pCount;
            stats.BestCtorParams = string.Join(";", decodedSig.ParameterTypes);
        }
    }

    private static (IlMethodAnalysisResult? Result, int ByteLength, int Complexity) AnalyzeIlBody(
        LoadedAssembly asm,
        MetadataReader reader,
        TypeDefinitionHandle th,
        MethodDefinition md,
        string typeId,
        string structuralKey,
        string? baseTypeStructuralKey,
        bool isGeneratedPdbMethod,
        bool skipSyntheticExternalDependencies,
        MethodSignature<string>? decodedSig,
        ExtractionContext ctx,
        SourceLocation? edgeLoc)
    {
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
                RecordIlBodyReferences(
                    reader, ilResult, decodedSig, typeId, edgeLoc, ctx,
                    isGeneratedPdbMethod, skipSyntheticExternalDependencies);
            }
            catch (Exception ex)
            {
                // Skip unreadable IL body
                ArchLensDiagnostics.Report("il-metadata", $"Failed to analyze IL body for method on type '{typeId}'.", ex);
            }
        }
        return (ilResult, ilByteLength, methodCc);
    }

    private static void RecordIlBodyReferences(
        MetadataReader reader,
        IlMethodAnalysisResult ilResult,
        MethodSignature<string>? decodedSig,
        string typeId,
        SourceLocation? edgeLoc,
        ExtractionContext ctx,
        bool isGeneratedPdbMethod,
        bool skipSyntheticExternalDependencies)
    {
        if (isGeneratedPdbMethod)
        {
            RecordGeneratedCodeReferences(reader, ilResult, decodedSig, typeId, ctx);
            return;
        }
        if (skipSyntheticExternalDependencies) return;
        foreach (var (token, depKind) in ilResult.References)
        {
            MetadataTokenResolver.ResolveAndRecordIlToken(reader, typeId, token, depKind, edgeLoc, ctx);
        }
    }

    private static void RecordGeneratedCodeReferences(
        MetadataReader reader,
        IlMethodAnalysisResult ilResult,
        MethodSignature<string>? decodedSig,
        string typeId,
        ExtractionContext ctx)
    {
        if (decodedSig.HasValue)
        {
            RecordGeneratedTypeReference(decodedSig.Value.ReturnType, typeId, ctx);
            foreach (var pt in decodedSig.Value.ParameterTypes)
            {
                RecordGeneratedTypeReference(pt, typeId, ctx);
            }
        }
        foreach (var (token, _) in ilResult.References)
        {
            MetadataTokenResolver.RecordIlTokenTypeReference(
                reader, token, raw => RecordGeneratedTypeReference(raw, typeId, ctx));
        }
    }

    private static void RecordGeneratedTypeReference(
        string? rawFormatted,
        string typeId,
        ExtractionContext ctx)
    {
        if (string.IsNullOrWhiteSpace(rawFormatted)) return;
        foreach (var part in MetadataTokenResolver.EnumerateFormattedTypeAndGenericArgs(
                     MetadataTypeClassifier.DemangleFileLocalTypeId(rawFormatted, ctx.FileLocalRawToCanonical)))
        {
            var resolved = MetadataEdgeRecorder.ResolveKnownOrCollidingTypeId(part, ctx);
            if (ctx.KnownTypeIds.Contains(resolved) && !string.Equals(resolved, typeId, StringComparison.Ordinal))
            {
                ctx.GeneratedCodeReferencedTypes.Add(resolved);
            }
        }
    }

    private static void ApplyFoldedContribution(
        FoldedMethodContribution? folded,
        ref int methodCc,
        HashSet<string> localFields,
        HashSet<string> localCalls)
    {
        if (folded is null) return;
        methodCc += folded.ExtraComplexity;
        localFields.UnionWith(folded.LocalFields);
        localCalls.UnionWith(folded.LocalMethods);
    }

    private static bool ShouldSkipSynthesizedMetricsAndNode(
        ExtractionContext ctx,
        bool isCtor,
        int ctorParamCount,
        bool isGeneratedPdbMethod,
        bool isRecordBoilerplate,
        bool isCompilerGeneratedMethod,
        SourceLocation? methodLoc,
        int ilByteLength,
        HashSet<string> localFields,
        HashSet<string> localCalls)
    {
        var isCompilerSynthesizedCtor = isCtor && ctorParamCount == 0 && methodLoc is null &&
            ilByteLength is > 0 and <= 8 && localFields.Count == 0 && localCalls.Count == 0;
        return !ctx.Options.IncludeGeneratedCode &&
            (isGeneratedPdbMethod || isRecordBoilerplate || isCompilerGeneratedMethod || isCompilerSynthesizedCtor);
    }

    private static void UpdateMethodComplexityMetrics(
        bool isDelegate,
        bool skipSynthesizedMetricsAndNode,
        int methodCc,
        TypeStatsAccumulator stats)
    {
        if (isDelegate || skipSynthesizedMetricsAndNode) return;
        stats.TotalCc += methodCc;
        if (methodCc > stats.MaxMethodCc) stats.MaxMethodCc = methodCc;
    }

    private static void RecordInstanceMethodOrAccessorLink(
        MethodDefinition md,
        string mName,
        ModelTypeKind typeKind,
        bool isStaticType,
        bool isCtor,
        bool isCctor,
        bool isRecordBoilerplate,
        bool skipSynthesizedMetricsAndNode,
        MethodSignature<string>? decodedSig,
        HashSet<string> localFields,
        HashSet<string> localCalls,
        List<(string Name, HashSet<string> Fields, HashSet<string> Calls)> instanceMethodRefs,
        List<(string PropKey, HashSet<string> Fields, HashSet<string> Calls)> propertyAccessorLinks)
    {
        if (!IsMethodEligibleForLcomTracking(
                md, typeKind, isStaticType, isCtor, isCctor, isRecordBoilerplate, skipSynthesizedMetricsAndNode))
        {
            return;
        }

        if (!md.Attributes.HasFlag(MethodAttributes.SpecialName))
        {
            var lcomMethodKey = decodedSig.HasValue
                ? $"{mName}({string.Join(",", decodedSig.Value.ParameterTypes)})"
                : mName;
            instanceMethodRefs.Add((lcomMethodKey, localFields, localCalls));
            return;
        }

        AddPropertyAccessorLinkIfPresent(mName, localFields, localCalls, propertyAccessorLinks);
    }

    private static bool IsMethodEligibleForLcomTracking(
        MethodDefinition md,
        ModelTypeKind typeKind,
        bool isStaticType,
        bool isCtor,
        bool isCctor,
        bool isRecordBoilerplate,
        bool skipSynthesizedMetricsAndNode)
    {
        if (skipSynthesizedMetricsAndNode) return false;
        if (isStaticType || isCtor || isCctor || isRecordBoilerplate) return false;
        if (typeKind is ModelTypeKind.Interface or ModelTypeKind.Enum or ModelTypeKind.Delegate) return false;
        return !md.Attributes.HasFlag(MethodAttributes.Static) && !md.Attributes.HasFlag(MethodAttributes.Abstract);
    }

    private static bool IsPropertyAccessorMethodName(string mName) =>
        mName.StartsWith("get_", StringComparison.Ordinal) ||
        mName.StartsWith("set_", StringComparison.Ordinal);

    private static void AddPropertyAccessorLinkIfPresent(
        string mName,
        HashSet<string> localFields,
        HashSet<string> localCalls,
        List<(string PropKey, HashSet<string> Fields, HashSet<string> Calls)> propertyAccessorLinks)
    {
        if (!IsPropertyAccessorMethodName(mName)) return;
        if (localFields.Count == 0 && localCalls.Count == 0) return;
        propertyAccessorLinks.Add(($"prop:{mName[4..]}", localFields, localCalls));
    }

    private static List<(EntityHandle Token, DependencyKind Kind)> CollectAllMethodReferences(
        ExtractionContext ctx,
        bool skipSynthesizedMetricsAndNode,
        IlMethodAnalysisResult? ilResult,
        FoldedMethodContribution? stateMachineFolded,
        FoldedMethodContribution? nameFolded)
    {
        var allMethodRefs = new List<(EntityHandle Token, DependencyKind Kind)>();
        if (!ctx.Options.IncludeMethods || skipSynthesizedMetricsAndNode) return allMethodRefs;
        if (ilResult is not null) allMethodRefs.AddRange(ilResult.References);
        if (stateMachineFolded is not null) allMethodRefs.AddRange(stateMachineFolded.IlReferences);
        if (nameFolded is not null) allMethodRefs.AddRange(nameFolded.IlReferences);
        return allMethodRefs;
    }

    private static void EmitTrackableMethodNodeAndEdges(
        MetadataReader reader,
        TypeDefinitionHandle th,
        MethodDefinition md,
        string mName,
        bool isCtor,
        bool isCctor,
        bool isDelegate,
        ModelTypeKind typeKind,
        string typeId,
        string simpleName,
        string projectName,
        string ns,
        string outputKind,
        string? baseTypeStructuralKey,
        string? baseTypeFormattedId,
        List<string> implementedInterfaceIds,
        string? explicitImplInterface,
        EntityHandle explicitImplDeclHandle,
        List<string> mAttrs,
        MethodSignature<string>? decodedSig,
        int ctorParamCount,
        int ilByteLength,
        HashSet<string> localFields,
        HashSet<string> localCalls,
        List<(EntityHandle Token, DependencyKind Kind)> allMethodRefs,
        SourceLocation? edgeLoc,
        int methodLines,
        int methodCc,
        ExtractionContext ctx)
    {
        var methodId = MetadataTokenResolver.FormatMethodDefinitionId(reader, typeId, md, out _, out _, out _, reader.GetTypeDefinition(th));
        var (isDelegateInvoke, hasBaseMethodImpl, isOverride, isExplicitInterfaceImpl, methodGenCount, methodParamCount) =
            ClassifyMethod(md, mName, isCtor, isCctor, isDelegate, typeKind, decodedSig,
                explicitImplDeclHandle, explicitImplInterface, baseTypeFormattedId, baseTypeStructuralKey);

        var (hasExternalInterfaces, matchesInSolutionInterface, isImplicitInterfaceImpl) =
            DetermineInterfaceImplementationFlags(
                md, mName, isCtor, isCctor, isDelegateInvoke, typeKind, isExplicitInterfaceImpl,
                implementedInterfaceIds, methodGenCount, methodParamCount, ctx);

        var isEmptyConstructor = IsEmptyConstructor(isCtor, ctorParamCount, ilByteLength, localFields, localCalls);
        var mMeta = CreateCoreMethodMetadata(
            mName, isCtor, isCctor, isDelegateInvoke, typeId, outputKind, mAttrs, md, isEmptyConstructor,
            !isCtor && !isCctor && decodedSig.HasValue ? decodedSig.Value.ReturnType : null);
        var resolvedBaseOverrideMethodId = ApplyBaseOverrideMetadata(
            mMeta, isOverride, mName, methodParamCount, baseTypeFormattedId, methodGenCount, ctx);
        ApplyInterfaceMetadata(
            mMeta, isExplicitInterfaceImpl, isImplicitInterfaceImpl, explicitImplInterface,
            matchesInSolutionInterface, hasExternalInterfaces, ctx);

        ctx.Nodes.Add(new CodeNode
        {
            Id = methodId,
            Name = isCctor ? ".cctor" : isCtor ? simpleName : mName,
            FullName = methodId,
            Kind = NodeKind.Method,
            ProjectName = projectName,
            Namespace = ns,
            Accessibility = MetadataTypeClassifier.MapMethodAccessibility(md.Attributes),
            IsAbstract = md.Attributes.HasFlag(MethodAttributes.Abstract),
            IsStatic = md.Attributes.HasFlag(MethodAttributes.Static),
            Location = edgeLoc,
            LineCount = Math.Max(1, methodLines),
            CyclomaticComplexity = methodCc,
            ConstructorParameterCount = isCtor ? ctorParamCount : 0,
            Metadata = mMeta,
            ContainingTypeId = typeId
        });

        // Emit explicit Inherits edge for MethodImpl covariant return overrides or normal in-solution overrides
        EmitMethodInheritanceEdge(
            reader, explicitImplDeclHandle, hasBaseMethodImpl, methodId,
            resolvedBaseOverrideMethodId, edgeLoc, ctx);
        EmitMethodReferenceEdges(reader, methodId, allMethodRefs, edgeLoc, ctx);
    }

    private static (
        bool IsDelegateInvoke,
        bool HasBaseMethodImpl,
        bool IsOverride,
        bool IsExplicitInterfaceImpl,
        int MethodGenCount,
        int MethodParamCount) ClassifyMethod(
            MethodDefinition md,
            string mName,
            bool isCtor,
            bool isCctor,
            bool isDelegate,
            ModelTypeKind typeKind,
            MethodSignature<string>? decodedSig,
            EntityHandle explicitImplDeclHandle,
            string? explicitImplInterface,
            string? baseTypeFormattedId,
            string? baseTypeStructuralKey)
    {
        var isDelegateInvoke = isDelegate && mName == "Invoke";
        var hasBaseMethodImpl = HasBaseMethodImplementation(
            explicitImplDeclHandle, explicitImplInterface, baseTypeFormattedId, baseTypeStructuralKey);
        var isOverride = IsOverrideMethod(md, isCtor, isCctor, isDelegateInvoke, typeKind, hasBaseMethodImpl);
        var isExplicitInterfaceImpl = IsExplicitInterfaceImplementation(
            hasBaseMethodImpl, explicitImplInterface, mName);
        var methodGenCount = md.GetGenericParameters().Count;
        var methodParamCount = GetMethodParameterCount(decodedSig);
        return (isDelegateInvoke, hasBaseMethodImpl, isOverride, isExplicitInterfaceImpl, methodGenCount, methodParamCount);
    }

    private static bool HasBaseMethodImplementation(
        EntityHandle explicitImplDeclHandle,
        string? explicitImplInterface,
        string? baseTypeFormattedId,
        string? baseTypeStructuralKey)
    {
        return !explicitImplDeclHandle.IsNil && !string.IsNullOrEmpty(explicitImplInterface) &&
               baseTypeFormattedId is not null &&
               string.Equals(
                   MetadataNameFormatter.ComputeGenericStructuralKey(explicitImplInterface),
                   baseTypeStructuralKey,
                   StringComparison.Ordinal);
    }

    private static bool IsOverrideMethod(
        MethodDefinition md,
        bool isCtor,
        bool isCctor,
        bool isDelegateInvoke,
        ModelTypeKind typeKind,
        bool hasBaseMethodImpl)
    {
        return !isCtor && !isCctor && !isDelegateInvoke &&
               typeKind != ModelTypeKind.Interface &&
               ((md.Attributes.HasFlag(MethodAttributes.Virtual) && !md.Attributes.HasFlag(MethodAttributes.NewSlot)) ||
                hasBaseMethodImpl);
    }

    private static bool IsExplicitInterfaceImplementation(
        bool hasBaseMethodImpl,
        string? explicitImplInterface,
        string mName) =>
        (!hasBaseMethodImpl && explicitImplInterface is not null) || mName.Contains('.');

    private static int GetMethodParameterCount(MethodSignature<string>? decodedSig) =>
        decodedSig?.ParameterTypes.Length ?? 0;

    private static (
        bool HasExternalInterfaces,
        bool MatchesInSolutionInterface,
        bool IsImplicitInterfaceImpl) DetermineInterfaceImplementationFlags(
            MethodDefinition md,
            string mName,
            bool isCtor,
            bool isCctor,
            bool isDelegateInvoke,
            ModelTypeKind typeKind,
            bool isExplicitInterfaceImpl,
            List<string> implementedInterfaceIds,
            int methodGenCount,
            int methodParamCount,
            ExtractionContext ctx)
    {
        var hasExternalInterfaces = implementedInterfaceIds.Any(iid => !IsKnownSolutionType(iid, ctx));
        var matchesInSolutionInterface = IsPublicVirtualInstanceMethod(
                                                 md, isCtor, isCctor, isDelegateInvoke, typeKind, isExplicitInterfaceImpl) &&
                                             implementedInterfaceIds.Count > 0 &&
                                             implementedInterfaceIds.Any(iid =>
                                                 MatchesInSolutionInterfaceMethod(
                                                     iid, mName, methodGenCount, methodParamCount, ctx));
        var isImplicitInterfaceImpl = IsPublicVirtualNewSlotInstanceMethod(
                                              md, isCtor, isCctor, isDelegateInvoke, typeKind, isExplicitInterfaceImpl) &&
                                          implementedInterfaceIds.Count > 0 &&
                                          (matchesInSolutionInterface ||
                                           (hasExternalInterfaces &&
                                            (md.Attributes.HasFlag(MethodAttributes.Final) ||
                                             IsKnownDisposableOrEnumeratorMethodName(mName))));
        return (hasExternalInterfaces, matchesInSolutionInterface, isImplicitInterfaceImpl);
    }

    private static bool IsKnownSolutionType(string rawOrFormattedId, ExtractionContext ctx)
    {
        var resolved = MetadataEdgeRecorder.ResolveKnownOrCollidingTypeId(rawOrFormattedId, ctx);
        return ctx.KnownTypeIds.Contains(resolved) ||
               ctx.OpenGenericIndex.ContainsKey(MetadataNameFormatter.ComputeGenericStructuralKey(resolved));
    }

    private static string ResolveTypeForMethodLookup(string rawOrFormattedId, ExtractionContext ctx)
    {
        var resolved = MetadataEdgeRecorder.ResolveKnownOrCollidingTypeId(rawOrFormattedId, ctx);
        if (ctx.KnownTypeIds.Contains(resolved)) return resolved;
        var key = MetadataNameFormatter.ComputeGenericStructuralKey(resolved);
        return ctx.OpenGenericIndex.TryGetValue(key, out var openId) ? openId : resolved;
    }

    private static bool MatchesInSolutionInterfaceMethod(
        string interfaceId,
        string mName,
        int methodGenCount,
        int methodParamCount,
        ExtractionContext ctx)
    {
        if (!IsKnownSolutionType(interfaceId, ctx)) return false;
        var lookupTypeId = ResolveTypeForMethodLookup(interfaceId, ctx);
        return ctx.MethodIdsBySimpleKey.ContainsKey((lookupTypeId, mName, methodGenCount, methodParamCount));
    }

    private static bool IsPublicVirtualInstanceMethod(
        MethodDefinition md,
        bool isCtor,
        bool isCctor,
        bool isDelegateInvoke,
        ModelTypeKind typeKind,
        bool isExplicitInterfaceImpl)
    {
        if (isExplicitInterfaceImpl || isCtor || isCctor || isDelegateInvoke) return false;
        if (typeKind == ModelTypeKind.Interface) return false;
        if (!md.Attributes.HasFlag(MethodAttributes.Virtual)) return false;
        return (md.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public;
    }

    private static bool IsPublicVirtualNewSlotInstanceMethod(
        MethodDefinition md,
        bool isCtor,
        bool isCctor,
        bool isDelegateInvoke,
        ModelTypeKind typeKind,
        bool isExplicitInterfaceImpl)
    {
        if (!IsPublicVirtualInstanceMethod(md, isCtor, isCctor, isDelegateInvoke, typeKind, isExplicitInterfaceImpl))
        {
            return false;
        }
        return md.Attributes.HasFlag(MethodAttributes.NewSlot);
    }

    private static bool IsKnownDisposableOrEnumeratorMethodName(string mName) => mName is
        "Dispose" or "DisposeAsync" or "GetEnumerator" or "MoveNext" or
        "Reset" or "CompareTo" or "Equals" or "Clone";

    private static bool IsEntryPointMainMethod(string mName, MethodDefinition md) =>
        (mName is "Main" or "<Main>$") && md.Attributes.HasFlag(MethodAttributes.Static);

    private static bool IsEmptyConstructor(
        bool isCtor,
        int ctorParamCount,
        int ilByteLength,
        HashSet<string> localFields,
        HashSet<string> localCalls)
    {
        return isCtor && ctorParamCount == 0 &&
               ilByteLength is > 0 and <= 8 &&
               localFields.Count == 0 && localCalls.Count == 0;
    }

    private static Dictionary<string, string> CreateCoreMethodMetadata(
        string mName,
        bool isCtor,
        bool isCctor,
        bool isDelegateInvoke,
        string typeId,
        string outputKind,
        List<string> mAttrs,
        MethodDefinition md,
        bool isEmptyConstructor,
        string? returnType)
    {
        var mMeta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.ContainingType] = typeId,
            [MetadataKeys.MethodKind] = isCctor ? "StaticConstructor" : isCtor ? "Constructor" : "Ordinary",
            [MetadataKeys.OutputKind] = outputKind
        };
        if (!string.IsNullOrWhiteSpace(returnType)) mMeta[MetadataKeys.ReturnType] = returnType;
        if (isDelegateInvoke) mMeta[MetadataKeys.IsDelegateInvoke] = "true";
        if (mAttrs.Count > 0) mMeta[MetadataKeys.Attributes] = string.Join(",", mAttrs);
        if (IsEntryPointMainMethod(mName, md)) mMeta[MetadataKeys.IsEntryPointMain] = "true";
        if (isEmptyConstructor) mMeta[MetadataKeys.IsEmptyConstructor] = "true";
        return mMeta;
    }

    private static bool IsObjectVirtualMethod(string mName, int methodParamCount) =>
        (mName == "ToString" && methodParamCount == 0) ||
        (mName == "GetHashCode" && methodParamCount == 0) ||
        (mName == "Equals" && methodParamCount == 1) ||
        (mName == "Finalize" && methodParamCount == 0);

    private static string? ApplyBaseOverrideMetadata(
        Dictionary<string, string> mMeta,
        bool isOverride,
        string mName,
        int methodParamCount,
        string? baseTypeFormattedId,
        int methodGenCount,
        ExtractionContext ctx)
    {
        if (!isOverride) return null;
        mMeta[MetadataKeys.IsOverride] = "true";
        var isObjectVirtual = IsObjectVirtualMethod(mName, methodParamCount);
        var isBaseInSolution = baseTypeFormattedId is not null && IsKnownSolutionType(baseTypeFormattedId, ctx);
        string? resolvedBaseOverrideMethodId = null;
        if (isBaseInSolution && baseTypeFormattedId is not null)
        {
            var baseLookupId = ResolveTypeForMethodLookup(baseTypeFormattedId, ctx);
            ctx.MethodIdsBySimpleKey.TryGetValue(
                (baseLookupId, mName, methodGenCount, methodParamCount), out resolvedBaseOverrideMethodId);
        }
        mMeta[MetadataKeys.ImplementsExternalContract] = (isObjectVirtual || !isBaseInSolution) ? "true" : "false";
        return resolvedBaseOverrideMethodId;
    }

    private static void ApplyInterfaceMetadata(
        Dictionary<string, string> mMeta,
        bool isExplicitInterfaceImpl,
        bool isImplicitInterfaceImpl,
        string? explicitImplInterface,
        bool matchesInSolutionInterface,
        bool hasExternalInterfaces,
        ExtractionContext ctx)
    {
        if (!isExplicitInterfaceImpl && !isImplicitInterfaceImpl) return;
        mMeta[MetadataKeys.ImplementsInterface] = "true";
        var isExternalContract = DetermineExternalInterfaceContract(
            isExplicitInterfaceImpl, explicitImplInterface, matchesInSolutionInterface, hasExternalInterfaces, ctx);
        if (isExternalContract || !mMeta.ContainsKey(MetadataKeys.ImplementsExternalContract))
        {
            mMeta[MetadataKeys.ImplementsExternalContract] = isExternalContract ? "true" : "false";
        }
    }

    private static bool DetermineExternalInterfaceContract(
        bool isExplicitInterfaceImpl,
        string? explicitImplInterface,
        bool matchesInSolutionInterface,
        bool hasExternalInterfaces,
        ExtractionContext ctx)
    {
        if (isExplicitInterfaceImpl && !string.IsNullOrEmpty(explicitImplInterface))
        {
            return !IsKnownSolutionType(explicitImplInterface, ctx);
        }
        return !matchesInSolutionInterface && hasExternalInterfaces;
    }

    private static void EmitMethodInheritanceEdge(
        MetadataReader reader,
        EntityHandle explicitImplDeclHandle,
        bool hasBaseMethodImpl,
        string methodId,
        string? resolvedBaseOverrideMethodId,
        SourceLocation? edgeLoc,
        ExtractionContext ctx)
    {
        if (!explicitImplDeclHandle.IsNil && hasBaseMethodImpl)
        {
            var baseMethodId = MetadataTokenResolver.TryResolveTokenToKnownMethodId(reader, explicitImplDeclHandle, ctx);
            if (baseMethodId is not null && !string.Equals(methodId, baseMethodId, StringComparison.Ordinal))
            {
                MetadataEdgeRecorder.AddEdge(ctx.EdgeAggregator, methodId, baseMethodId, DependencyKind.Inherits, edgeLoc);
            }
            return;
        }
        if (resolvedBaseOverrideMethodId is not null &&
            !string.Equals(methodId, resolvedBaseOverrideMethodId, StringComparison.Ordinal))
        {
            MetadataEdgeRecorder.AddEdge(ctx.EdgeAggregator, methodId, resolvedBaseOverrideMethodId, DependencyKind.Inherits, edgeLoc);
        }
    }

    private static void EmitMethodReferenceEdges(
        MetadataReader reader,
        string methodId,
        List<(EntityHandle Token, DependencyKind Kind)> allMethodRefs,
        SourceLocation? edgeLoc,
        ExtractionContext ctx)
    {
        foreach (var (token, depKind) in allMethodRefs)
        {
            if (depKind is not (DependencyKind.MethodCall or DependencyKind.ObjectCreation)) continue;
            var targetMethodId = MetadataTokenResolver.TryResolveTokenToKnownMethodId(reader, token, ctx);
            if (targetMethodId is not null && !string.Equals(methodId, targetMethodId, StringComparison.Ordinal))
            {
                MetadataEdgeRecorder.AddEdge(ctx.EdgeAggregator, methodId, targetMethodId, depKind, edgeLoc);
            }
        }
    }

    private static void RecordNonTrackableMethodReferences(
        MetadataReader reader,
        string typeId,
        List<(EntityHandle Token, DependencyKind Kind)> allMethodRefs,
        ExtractionContext ctx)
    {
        foreach (var (token, depKind) in allMethodRefs)
        {
            if (depKind is not (DependencyKind.MethodCall or DependencyKind.ObjectCreation)) continue;
            var targetMethodId = MetadataTokenResolver.TryResolveTokenToKnownMethodId(reader, token, ctx);
            if (targetMethodId is null) continue;
            if (!ctx.CalledFromMemberBodyByTarget.TryGetValue(targetMethodId, out var callers))
            {
                callers = new HashSet<string>(StringComparer.Ordinal);
                ctx.CalledFromMemberBodyByTarget[targetMethodId] = callers;
            }
            callers.Add(typeId);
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
        var baseStructuralKey = AddBaseTypeAndRecordInheritance(reader, td, typeId, baseTypesList, ctx);

        var rawInterfaces = CollectImplementedInterfaces(reader, td, baseTypesList, ctx);
        RecordDirectInterfaceImplementations(rawInterfaces, baseStructuralKey, typeId, ctx);
        RecordTypeGenericParameterConstraints(reader, td, typeId, ctx);

        typeAttrNames = MetadataAttributeReader.CollectCustomAttributes(reader, td.GetCustomAttributes(), typeId, ctx);
        return baseTypesList;
    }

    private static string? AddBaseTypeAndRecordInheritance(
        MetadataReader reader,
        TypeDefinition td,
        string typeId,
        List<string> baseTypesList,
        ExtractionContext ctx)
    {
        if (td.BaseType.IsNil) return null;
        var baseId = MetadataTypeClassifier.DemangleFileLocalTypeId(
            MetadataNameFormatter.FormatEntityHandleType(reader, td.BaseType), ctx.FileLocalRawToCanonical);
        if (string.IsNullOrEmpty(baseId) ||
            baseId is "System.Object" or "System.ValueType" or "System.Enum")
        {
            return null;
        }
        baseTypesList.Add(baseId);
        var baseStructuralKey = MetadataNameFormatter.ComputeGenericStructuralKey(baseId);
        MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(typeId, baseId, DependencyKind.Inherits, null, ctx);
        return baseStructuralKey;
    }

    private static List<(string Id, string StructuralKey)> CollectImplementedInterfaces(
        MetadataReader reader,
        TypeDefinition td,
        List<string> baseTypesList,
        ExtractionContext ctx)
    {
        var rawInterfaces = new List<(string Id, string StructuralKey)>();
        foreach (var ih in td.GetInterfaceImplementations())
        {
            var ifaceHandle = reader.GetInterfaceImplementation(ih).Interface;
            var ifaceId = MetadataTypeClassifier.DemangleFileLocalTypeId(
                MetadataNameFormatter.FormatEntityHandleType(reader, ifaceHandle), ctx.FileLocalRawToCanonical);
            if (!string.IsNullOrEmpty(ifaceId))
            {
                baseTypesList.Add(ifaceId);
                rawInterfaces.Add((ifaceId, MetadataNameFormatter.ComputeGenericStructuralKey(ifaceId)));
            }
        }
        return rawInterfaces;
    }

    private static void RecordDirectInterfaceImplementations(
        List<(string Id, string StructuralKey)> rawInterfaces,
        string? baseStructuralKey,
        string typeId,
        ExtractionContext ctx)
    {
        // CLR InterfaceImpl flattens all transitive interfaces; subtract interfaces inherited from BaseType
        // or transitively implied by another implemented interface to match C#/Roslyn direct Implements edges.
        var inheritedOrTransitive = new HashSet<string>(StringComparer.Ordinal);
        if (baseStructuralKey is not null && ctx.InterfacesByTypeKey.TryGetValue(baseStructuralKey, out var baseIfaces))
        {
            inheritedOrTransitive.UnionWith(baseIfaces);
        }
        foreach (var (_, ifaceKey) in rawInterfaces)
        {
            if (!ctx.InterfacesByTypeKey.TryGetValue(ifaceKey, out var superIfaces)) continue;
            foreach (var sup in superIfaces)
            {
                if (!string.Equals(sup, ifaceKey, StringComparison.Ordinal))
                {
                    inheritedOrTransitive.Add(sup);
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
    }

    private static void RecordTypeGenericParameterConstraints(
        MetadataReader reader,
        TypeDefinition td,
        string typeId,
        ExtractionContext ctx)
    {
        // Generic type parameter constraints (e.g. `where T : class, IAggregateRoot`)
        foreach (var gph in td.GetGenericParameters())
        {
            var gp = reader.GetGenericParameter(gph);
            RecordGenericParameterConstraintReferences(reader, gp, typeId, edgeLoc: null, ctx);
        }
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
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("il-metadata", $"Failed to decode field signature for type '{typeId}'.", ex);
            }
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
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("il-metadata", $"Failed to decode property signature for type '{typeId}'.", ex);
            }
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
        var byName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var byField = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        IndexMethodsByNameAndFields(methods, byName, byField);
        FoldPropertyAccessorLinks(propertyAccessorLinks, byName, byField);
        UnionFieldGroups(byField, parent);
        UnionCallGraph(methods, byName, parent);

        var roots = new HashSet<int>();
        for (var i = 0; i < methods.Count; i++) roots.Add(FindRoot(parent, i));
        return roots.Count;
    }

    private static int FindRoot(int[] parent, int x)
    {
        while (parent[x] != x)
        {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        return x;
    }

    private static void UnionRoots(int[] parent, int a, int b)
    {
        var ra = FindRoot(parent, a);
        var rb = FindRoot(parent, b);
        if (ra != rb) parent[ra] = rb;
    }

    private static void IndexMethodsByNameAndFields(
        List<(string Name, HashSet<string> Fields, HashSet<string> Calls)> methods,
        Dictionary<string, List<int>> byName,
        Dictionary<string, List<int>> byField)
    {
        for (var i = 0; i < methods.Count; i++)
        {
            MetadataTokenResolver.AddIndex(byName, methods[i].Name, i);
            foreach (var f in methods[i].Fields) MetadataTokenResolver.AddIndex(byField, f, i);
        }
    }

    private static void FoldPropertyAccessorLinks(
        List<(string PropKey, HashSet<string> Fields, HashSet<string> Calls)> propertyAccessorLinks,
        Dictionary<string, List<int>> byName,
        Dictionary<string, List<int>> byField)
    {
        // Fold computed property accessors into the state/method cohesion graph to fixed point so
        // multi-hop property chains (PropA -> PropB -> _field) converge regardless of declaration order.
        var changed = true;
        var maxPasses = Math.Max(1, propertyAccessorLinks.Count);
        for (var pass = 0; changed && pass < maxPasses; pass++)
        {
            changed = false;
            foreach (var (propKey, propFields, propCalls) in propertyAccessorLinks)
            {
                var relatedIndices = CollectPropertyRelatedIndices(propKey, propCalls, byField, byName);
                if (MergePropertyAccessorRelations(propKey, propFields, relatedIndices, byField))
                {
                    changed = true;
                }
            }
        }
    }

    private static HashSet<int> CollectPropertyRelatedIndices(
        string propKey,
        HashSet<string> propCalls,
        Dictionary<string, List<int>> byField,
        Dictionary<string, List<int>> byName)
    {
        var relatedIndices = new HashSet<int>();
        if (byField.TryGetValue(propKey, out var propCallers))
        {
            foreach (var callerIdx in propCallers) relatedIndices.Add(callerIdx);
        }
        foreach (var called in propCalls)
        {
            if (!byName.TryGetValue(called, out var targets)) continue;
            foreach (var t in targets) relatedIndices.Add(t);
        }
        return relatedIndices;
    }

    private static bool MergePropertyAccessorRelations(
        string propKey,
        HashSet<string> propFields,
        HashSet<int> relatedIndices,
        Dictionary<string, List<int>> byField)
    {
        var changed = false;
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
        return changed;
    }

    private static void UnionFieldGroups(
        Dictionary<string, List<int>> byField,
        int[] parent)
    {
        foreach (var group in byField.Values)
        {
            for (var i = 1; i < group.Count; i++) UnionRoots(parent, group[0], group[i]);
        }
    }

    private static void UnionCallGraph(
        List<(string Name, HashSet<string> Fields, HashSet<string> Calls)> methods,
        Dictionary<string, List<int>> byName,
        int[] parent)
    {
        for (var i = 0; i < methods.Count; i++)
        {
            foreach (var called in methods[i].Calls)
            {
                if (!byName.TryGetValue(called, out var targets)) continue;
                foreach (var t in targets) UnionRoots(parent, i, t);
            }
        }
    }

}
