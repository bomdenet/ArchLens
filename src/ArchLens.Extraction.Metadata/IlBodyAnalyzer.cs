using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using ArchLens.Model;

namespace ArchLens.Extraction.Metadata;

internal sealed record IlMethodAnalysisResult(
    int CyclomaticComplexity,
    List<(EntityHandle Token, DependencyKind Kind)> References,
    HashSet<string> AccessedLocalFields,
    HashSet<string> CalledLocalMethods);

/// <summary>
/// Decodes ECMA-335 IL method bodies using System.Reflection.Metadata without loading assemblies into the CLR.
/// Computes IL-based cyclomatic complexity and extracts call, object creation, field, catch, and type token references.
/// Supports generic-type MemberReference/MethodSpecification resolution and auto-property state mapping for LCOM4.
/// </summary>
internal static class IlBodyAnalyzer
{
    private sealed class AnalysisState
    {
        public AnalysisState(
            MetadataReader reader,
            TypeDefinitionHandle declaringTypeHandle,
            string? declaringStructuralKey,
            bool isStateMachine,
            string? baseTypeStructuralKey,
            List<(int Start, int End)> finallyRanges)
        {
            Reader = reader;
            DeclaringTypeHandle = declaringTypeHandle;
            DeclaringStructuralKey = declaringStructuralKey;
            IsStateMachine = isStateMachine;
            BaseTypeStructuralKey = baseTypeStructuralKey;
            FinallyRanges = finallyRanges;
        }

        public MetadataReader Reader { get; }
        public TypeDefinitionHandle DeclaringTypeHandle { get; }
        public string? DeclaringStructuralKey { get; }
        public bool IsStateMachine { get; }
        public string? BaseTypeStructuralKey { get; }
        public List<(int Start, int End)> FinallyRanges { get; }

        public int Branches { get; set; }
        public List<(EntityHandle Token, DependencyKind Kind)> References { get; } = [];
        public HashSet<string> LocalFields { get; } = new(StringComparer.Ordinal);
        public HashSet<string> LocalMethods { get; } = new(StringComparer.Ordinal);
        public HashSet<int> HashLocalSlots { get; } = [];
        public bool JustComputedStringHash { get; set; }
        public bool LastLoadedHashValue { get; set; }
        public string LastCalledMethod { get; set; } = string.Empty;
        public bool LastOpcodeWasHashConst { get; set; }
        public bool SkippedStateMachineDispatch { get; set; }
        public int StateLocalSlot { get; set; } = -1;
        public bool LastLoadedStateValue { get; set; }
        public bool JustLoadedStateField { get; set; }

        public void ResetBranchTracking()
        {
            LastCalledMethod = string.Empty;
            LastOpcodeWasHashConst = false;
            LastLoadedStateValue = false;
            JustLoadedStateField = false;
            JustComputedStringHash = false;
            LastLoadedHashValue = false;
        }
    }

    public static IlMethodAnalysisResult Analyze(
        MethodBodyBlock body,
        MetadataReader reader,
        TypeDefinitionHandle declaringTypeHandle,
        string? declaringTypeStructuralKey = null,
        bool isStateMachine = false,
        string? baseTypeStructuralKey = null)
    {
        var il = body.GetILReader();
        var finallyRanges = new List<(int Start, int End)>();
        var state = new AnalysisState(
            reader, declaringTypeHandle, declaringTypeStructuralKey, isStateMachine, baseTypeStructuralKey, finallyRanges);
        var catchRegions = CollectExceptionRegionsAndReferences(body, finallyRanges, state);
        AnalyzeCatchRegions(catchRegions, state);

        while (il.RemainingBytes > 0)
        {
            var offset = il.Offset;
            var b = il.ReadByte();
            ILOpCode opcode;
            if (b == 0xFE)
            {
                if (il.RemainingBytes <= 0) break;
                opcode = (ILOpCode)(0xFE00 | il.ReadByte());
            }
            else
            {
                opcode = (ILOpCode)b;
            }

            var inFinally = IsOffsetInRanges(offset, state.FinallyRanges);
            if (IsShortConditionalBranch(opcode))
            {
                ProcessConditionalBranch(ref il, 1, state, inFinally, opcode);
            }
            else if (IsLongConditionalBranch(opcode))
            {
                ProcessConditionalBranch(ref il, 4, state, inFinally, opcode);
            }
            else if (opcode == ILOpCode.Switch)
            {
                if (!ProcessSwitch(ref il, inFinally, state)) break;
            }
            else if (TryGetTokenDependencyKind(opcode, out var depKind))
            {
                if (!ProcessTokenOpcode(ref il, opcode, depKind, state)) break;
            }
            else if (opcode == ILOpCode.Ldc_i4)
            {
                if (!ProcessLdcI4(ref il, state)) break;
            }
            else
            {
                ProcessOtherOpcode(ref il, opcode, state);
            }
        }

        return new IlMethodAnalysisResult(1 + state.Branches, state.References, state.LocalFields, state.LocalMethods);
    }

    private static List<ExceptionRegion> CollectExceptionRegionsAndReferences(
        MethodBodyBlock body,
        List<(int Start, int End)> finallyRanges,
        AnalysisState state)
    {
        // Identify Finally/Fault handler ranges (compiler-emitted `using`/`foreach` disposal null-checks)
        var catchRegions = new List<ExceptionRegion>();
        foreach (var region in body.ExceptionRegions)
        {
            if (region.Kind is ExceptionRegionKind.Finally or ExceptionRegionKind.Fault)
            {
                finallyRanges.Add((region.HandlerOffset, region.HandlerOffset + region.HandlerLength));
            }
            else if (region.Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter)
            {
                catchRegions.Add(region);
                if (region.Kind == ExceptionRegionKind.Catch && !region.CatchType.IsNil)
                {
                    state.References.Add((region.CatchType, DependencyKind.TypeReference));
                }
            }
        }
        return catchRegions;
    }

    private static void AnalyzeCatchRegions(List<ExceptionRegion> catchRegions, AnalysisState state)
    {
        // In async MoveNext() state machines, Roslyn wraps the entire body in one synthetic catch (Exception)
        // to forward exceptions to <>t__builder.SetException(e). Exclude that single outermost catch.
        var skippedSyntheticCatch = false;
        var maxTryLength = catchRegions.Count > 0 ? catchRegions.Max(r => r.TryLength) : 0;
        foreach (var region in catchRegions)
        {
            if (TrySkipSyntheticStateMachineCatch(
                    region, state.Reader, state.IsStateMachine, maxTryLength, ref skippedSyntheticCatch))
            {
                continue;
            }
            state.Branches++;
        }
    }

    private static bool TrySkipSyntheticStateMachineCatch(
        ExceptionRegion region,
        MetadataReader reader,
        bool isStateMachine,
        int maxTryLength,
        ref bool skippedSyntheticCatch)
    {
        if (!isStateMachine || skippedSyntheticCatch) return false;
        if (region.Kind != ExceptionRegionKind.Catch) return false;
        if (region.TryLength != maxTryLength) return false;
        if (region.CatchType.IsNil) return false;
        var catchTypeName = MetadataNameFormatter.FormatEntityHandleType(reader, region.CatchType);
        if (catchTypeName != "System.Exception") return false;
        skippedSyntheticCatch = true;
        return true;
    }

    private static void ProcessConditionalBranch(
        ref BlobReader il,
        int branchLength,
        AnalysisState state,
        bool inFinally,
        ILOpCode opcode)
    {
        if (!inFinally &&
            ShouldCountConditionalBranch(
                opcode, state.IsStateMachine, state.LastLoadedHashValue,
                state.LastCalledMethod, state.LastOpcodeWasHashConst, state.LastLoadedStateValue))
        {
            state.Branches++;
        }
        state.ResetBranchTracking();
        SkipBytes(ref il, branchLength);
    }

    private static bool ProcessSwitch(ref BlobReader il, bool inFinally, AnalysisState state)
    {
        if (il.RemainingBytes < 4) return false;
        var count = il.ReadUInt32();
        // Skip compiler-generated state dispatch switches in async/iterator MoveNext() (including nested try/finally resume switches),
        // and skip hash-bucket switches emitted directly on a ComputeStringHash value (each string arm's op_Equality branch is counted).
        var skipSwitch = (state.IsStateMachine && (!state.SkippedStateMachineDispatch || state.LastLoadedStateValue)) ||
                         state.LastLoadedHashValue;
        if (state.IsStateMachine && !state.SkippedStateMachineDispatch)
        {
            state.SkippedStateMachineDispatch = true;
        }
        if (!skipSwitch && !inFinally)
        {
            state.Branches += (int)Math.Min(count, 256);
        }
        state.ResetBranchTracking();
        var maxCount = (uint)(il.RemainingBytes / 4);
        var safeCount = Math.Min(count, maxCount);
        SkipBytes(ref il, (int)safeCount * 4);
        return true;
    }

    private static bool ProcessTokenOpcode(
        ref BlobReader il,
        ILOpCode opcode,
        DependencyKind depKind,
        AnalysisState state)
    {
        if (il.RemainingBytes < 4) return false;
        var token = MetadataTokens.EntityHandle(il.ReadInt32());
        state.References.Add((token, depKind));
        state.LastOpcodeWasHashConst = false;
        state.JustLoadedStateField = false;

        if (depKind == DependencyKind.MethodCall)
        {
            ProcessMethodCallToken(token, state);
        }
        else
        {
            ProcessNonCallToken(opcode, token, state);
        }
        return true;
    }

    private static void ProcessMethodCallToken(EntityHandle token, AnalysisState state)
    {
        state.LastCalledMethod = TryGetMethodName(token, state.Reader) ?? string.Empty;
        if (state.LastCalledMethod.Equals("ComputeStringHash", StringComparison.Ordinal))
        {
            state.JustComputedStringHash = true;
            state.LastLoadedHashValue = true;
        }
        else
        {
            state.JustComputedStringHash = false;
            state.LastLoadedHashValue = false;
        }
        state.LastLoadedStateValue = false;
        RecordIfLocalMethodOrProperty(
            token, state.Reader, state.DeclaringTypeHandle, state.DeclaringStructuralKey,
            state.BaseTypeStructuralKey, state.LocalFields, state.LocalMethods);
    }

    private static void ProcessNonCallToken(ILOpCode opcode, EntityHandle token, AnalysisState state)
    {
        state.LastCalledMethod = string.Empty;
        state.JustComputedStringHash = false;
        state.LastLoadedHashValue = false;
        if (opcode is ILOpCode.Ldfld or ILOpCode.Ldflda or ILOpCode.Stfld)
        {
            ProcessFieldToken(opcode, token, state);
        }
        else
        {
            state.LastLoadedStateValue = false;
        }
    }

    private static void ProcessFieldToken(ILOpCode opcode, EntityHandle token, AnalysisState state)
    {
        if (state.IsStateMachine && opcode == ILOpCode.Ldfld)
        {
            var stateKind = ClassifyStateMachineControlField(token, state.Reader);
            if (stateKind == 1)
            {
                state.LastLoadedStateValue = true;
                state.JustLoadedStateField = true;
            }
            else if (stateKind == 2)
            {
                state.LastLoadedStateValue = true;
            }
            else
            {
                state.LastLoadedStateValue = false;
            }
        }
        else
        {
            state.LastLoadedStateValue = false;
        }
        RecordIfLocalField(
            token, state.Reader, state.DeclaringTypeHandle, state.DeclaringStructuralKey,
            state.BaseTypeStructuralKey, state.LocalFields);
    }

    private static bool ProcessLdcI4(ref BlobReader il, AnalysisState state)
    {
        if (il.RemainingBytes < 4) return false;
        var val = il.ReadInt32();
        // Large 32-bit unsigned FNV-1a hash constants used by Roslyn's string-switch binary search tree
        state.LastOpcodeWasHashConst = state.LastLoadedHashValue && Math.Abs((long)val) > 65536;
        state.LastCalledMethod = string.Empty;
        state.JustLoadedStateField = false;
        state.JustComputedStringHash = false;
        return true;
    }

    private static void ProcessOtherOpcode(ref BlobReader il, ILOpCode opcode, AnalysisState state)
    {
        ProcessStateMachineTracking(opcode, il, state);
        ProcessHashTracking(opcode, il, state);

        // Preserve lastCalledMethod across simple stack/local store-load sequences (e.g. Debug builds: stloc; ldloc; brtrue)
        if (!IsStackNoiseOpcode(opcode))
        {
            state.LastCalledMethod = string.Empty;
            state.LastOpcodeWasHashConst = false;
        }
        var operandSize = GetOperandSize(opcode);
        if (operandSize > 0)
        {
            SkipBytes(ref il, operandSize);
        }
    }

    private static void ProcessStateMachineTracking(ILOpCode opcode, BlobReader il, AnalysisState state)
    {
        if (!state.IsStateMachine) return;
        if (state.JustLoadedStateField && TryGetStlocIndex(opcode, il, out var storedSlot))
        {
            state.StateLocalSlot = storedSlot;
        }
        else if (state.StateLocalSlot >= 0 &&
                 TryGetLdlocIndex(opcode, il, out var loadedSlot) &&
                 loadedSlot == state.StateLocalSlot)
        {
            state.LastLoadedStateValue = true;
        }
        else if (!IsStateCompareNoiseOpcode(opcode))
        {
            state.LastLoadedStateValue = false;
        }
        state.JustLoadedStateField = false;
    }

    private static void ProcessHashTracking(ILOpCode opcode, BlobReader il, AnalysisState state)
    {
        if (TryGetStlocIndex(opcode, il, out var storedHashSlot))
        {
            if (state.JustComputedStringHash || state.LastLoadedHashValue)
            {
                state.HashLocalSlots.Add(storedHashSlot);
            }
            else
            {
                state.HashLocalSlots.Remove(storedHashSlot);
            }
            state.JustComputedStringHash = false;
        }
        else if (TryGetLdlocIndex(opcode, il, out var loadedHashSlot))
        {
            state.LastLoadedHashValue = state.HashLocalSlots.Contains(loadedHashSlot);
            state.JustComputedStringHash = false;
        }
        else if (!IsHashNoiseOpcode(opcode))
        {
            state.LastLoadedHashValue = false;
            state.JustComputedStringHash = false;
        }
    }

    private static bool ShouldCountConditionalBranch(
        ILOpCode opcode,
        bool isStateMachine,
        bool hasComputeStringHash,
        string lastCalledMethod,
        bool lastOpcodeWasHashConst,
        bool lastLoadedStateValue)
    {
        // Every `await` emits `call get_IsCompleted; brtrue` — not a C# source branch
        if (isStateMachine && lastCalledMethod.Equals("get_IsCompleted", StringComparison.Ordinal))
        {
            return false;
        }

        // Compiler-emitted state-machine dispatch checks on `<>1__state` or `<>w__disposeMode`
        if (isStateMachine && lastLoadedStateValue)
        {
            return false;
        }

        // Compiler-emitted string-switch binary search on 32-bit FNV-1a hash constants (actual arm op_Equality is counted)
        if (hasComputeStringHash && lastOpcodeWasHashConst && IsHashComparisonBranchOpcode(opcode))
        {
            return false;
        }

        return true;
    }

    private static bool IsHashComparisonBranchOpcode(ILOpCode opcode) =>
        IsUnsignedHashComparisonBranch(opcode) || IsEqualityHashComparisonBranch(opcode);

    private static bool IsUnsignedHashComparisonBranch(ILOpCode opcode) => opcode is
        ILOpCode.Bgt_un or ILOpCode.Bgt_un_s or ILOpCode.Blt_un or ILOpCode.Blt_un_s or
        ILOpCode.Bge_un or ILOpCode.Bge_un_s or ILOpCode.Ble_un or ILOpCode.Ble_un_s;

    private static bool IsEqualityHashComparisonBranch(ILOpCode opcode) => opcode is
        ILOpCode.Beq or ILOpCode.Beq_s or ILOpCode.Bne_un or ILOpCode.Bne_un_s;

    // Returns 1 for `<>1__state` (tracked into local slot), 2 for async-iterator control flags (`<>w__disposeMode`), 0 otherwise.
    private static int ClassifyStateMachineControlField(EntityHandle token, MetadataReader reader)
    {
        try
        {
            var name = token.Kind switch
            {
                HandleKind.FieldDefinition => reader.GetString(reader.GetFieldDefinition((FieldDefinitionHandle)token).Name),
                HandleKind.MemberReference => reader.GetString(reader.GetMemberReference((MemberReferenceHandle)token).Name),
                _ => null
            };
            if (string.Equals(name, "<>1__state", StringComparison.Ordinal)) return 1;
            if (string.Equals(name, "<>w__disposeMode", StringComparison.Ordinal)) return 2;
            return 0;
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-metadata", "Failed to classify state machine control field token.", ex);
            return 0;
        }
    }

    private static bool TryGetStlocIndex(ILOpCode opcode, BlobReader il, out int slot)
    {
        switch (opcode)
        {
            case ILOpCode.Stloc_0: slot = 0; return true;
            case ILOpCode.Stloc_1: slot = 1; return true;
            case ILOpCode.Stloc_2: slot = 2; return true;
            case ILOpCode.Stloc_3: slot = 3; return true;
            case ILOpCode.Stloc_s when il.RemainingBytes >= 1: slot = il.ReadByte(); return true;
            case ILOpCode.Stloc when il.RemainingBytes >= 2: slot = il.ReadUInt16(); return true;
            default: slot = -1; return false;
        }
    }

    private static bool TryGetLdlocIndex(ILOpCode opcode, BlobReader il, out int slot)
    {
        switch (opcode)
        {
            case ILOpCode.Ldloc_0: slot = 0; return true;
            case ILOpCode.Ldloc_1: slot = 1; return true;
            case ILOpCode.Ldloc_2: slot = 2; return true;
            case ILOpCode.Ldloc_3: slot = 3; return true;
            case ILOpCode.Ldloc_s when il.RemainingBytes >= 1: slot = il.ReadByte(); return true;
            case ILOpCode.Ldloc when il.RemainingBytes >= 2: slot = il.ReadUInt16(); return true;
            default: slot = -1; return false;
        }
    }

    private static bool IsStateCompareNoiseOpcode(ILOpCode opcode) =>
        IsStateCompareArithmeticOpcode(opcode) ||
        IsStateCompareConstantOpcode(opcode) ||
        IsStateLocalOpcode(opcode);

    private static bool IsStateCompareArithmeticOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Nop or ILOpCode.Dup or ILOpCode.Sub or ILOpCode.Add or
        ILOpCode.Ceq or ILOpCode.Cgt or ILOpCode.Cgt_un or ILOpCode.Clt or ILOpCode.Clt_un;

    private static bool IsStateCompareConstantOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Ldc_i4_m1 or ILOpCode.Ldc_i4_0 or ILOpCode.Ldc_i4_1 or ILOpCode.Ldc_i4_2 or
        ILOpCode.Ldc_i4_3 or ILOpCode.Ldc_i4_4 or ILOpCode.Ldc_i4_5 or ILOpCode.Ldc_i4_6 or
        ILOpCode.Ldc_i4_7 or ILOpCode.Ldc_i4_8 or ILOpCode.Ldc_i4_s;

    private static bool IsStateLocalOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Stloc_0 or ILOpCode.Stloc_1 or ILOpCode.Stloc_2 or ILOpCode.Stloc_3 or ILOpCode.Stloc_s or ILOpCode.Stloc or
        ILOpCode.Ldloc_0 or ILOpCode.Ldloc_1 or ILOpCode.Ldloc_2 or ILOpCode.Ldloc_3 or ILOpCode.Ldloc_s or ILOpCode.Ldloc;

    private static bool IsHashNoiseOpcode(ILOpCode opcode) =>
        IsSimpleHashNoiseOpcode(opcode) ||
        IsSmallHashConstantOpcode(opcode) ||
        IsHashComparisonOpcode(opcode);

    private static bool IsSimpleHashNoiseOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Dup or ILOpCode.Nop or ILOpCode.Sub or ILOpCode.Rem_un;

    private static bool IsSmallHashConstantOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Ldc_i4_s or ILOpCode.Ldc_i4_0 or ILOpCode.Ldc_i4_1 or ILOpCode.Ldc_i4_2 or
        ILOpCode.Ldc_i4_3 or ILOpCode.Ldc_i4_4 or ILOpCode.Ldc_i4_5 or ILOpCode.Ldc_i4_6 or
        ILOpCode.Ldc_i4_7 or ILOpCode.Ldc_i4_8 or ILOpCode.Ldc_i4_m1;

    private static bool IsHashComparisonOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Ceq or ILOpCode.Cgt_un or ILOpCode.Clt_un;

    private static bool IsOffsetInRanges(int offset, List<(int Start, int End)> ranges)
    {
        foreach (var (start, end) in ranges)
        {
            if (offset >= start && offset < end)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsStackNoiseOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Nop or ILOpCode.Dup or
        ILOpCode.Stloc_0 or ILOpCode.Stloc_1 or ILOpCode.Stloc_2 or ILOpCode.Stloc_3 or ILOpCode.Stloc_s or ILOpCode.Stloc or
        ILOpCode.Ldloc_0 or ILOpCode.Ldloc_1 or ILOpCode.Ldloc_2 or ILOpCode.Ldloc_3 or ILOpCode.Ldloc_s or ILOpCode.Ldloc;

    private static string? TryGetMethodName(EntityHandle token, MetadataReader reader)
    {
        try
        {
            return token.Kind switch
            {
                HandleKind.MethodDefinition => reader.GetString(reader.GetMethodDefinition((MethodDefinitionHandle)token).Name),
                HandleKind.MemberReference => reader.GetString(reader.GetMemberReference((MemberReferenceHandle)token).Name),
                HandleKind.MethodSpecification => TryGetMethodName(reader.GetMethodSpecification((MethodSpecificationHandle)token).Method, reader),
                _ => null
            };
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-metadata", $"Failed to read method name for token '{token.Kind}'.", ex);
            return null;
        }
    }

    private static bool IsShortConditionalBranch(ILOpCode opcode) => opcode is
        ILOpCode.Brfalse_s or ILOpCode.Brtrue_s or
        ILOpCode.Beq_s or ILOpCode.Bge_s or ILOpCode.Bgt_s or ILOpCode.Ble_s or ILOpCode.Blt_s or
        ILOpCode.Bne_un_s or ILOpCode.Bge_un_s or ILOpCode.Bgt_un_s or ILOpCode.Ble_un_s or ILOpCode.Blt_un_s;

    private static bool IsLongConditionalBranch(ILOpCode opcode) => opcode is
        ILOpCode.Brfalse or ILOpCode.Brtrue or
        ILOpCode.Beq or ILOpCode.Bge or ILOpCode.Bgt or ILOpCode.Ble or ILOpCode.Blt or
        ILOpCode.Bne_un or ILOpCode.Bge_un or ILOpCode.Bgt_un or ILOpCode.Ble_un or ILOpCode.Blt_un;

    private static bool TryGetTokenDependencyKind(ILOpCode opcode, out DependencyKind kind)
    {
        if (TryGetNonTypeReferenceTokenKind(opcode, out kind)) return true;
        if (IsTypeReferenceTokenOpcode(opcode))
        {
            kind = DependencyKind.TypeReference;
            return true;
        }
        kind = default;
        return false;
    }

    private static bool TryGetNonTypeReferenceTokenKind(ILOpCode opcode, out DependencyKind kind)
    {
        switch (opcode)
        {
            case ILOpCode.Call:
            case ILOpCode.Callvirt:
            case ILOpCode.Jmp:
            case ILOpCode.Ldftn:
            case ILOpCode.Ldvirtftn:
                kind = DependencyKind.MethodCall;
                return true;

            case ILOpCode.Newobj:
                kind = DependencyKind.ObjectCreation;
                return true;

            case ILOpCode.Ldfld:
            case ILOpCode.Ldflda:
            case ILOpCode.Stfld:
            case ILOpCode.Ldsfld:
            case ILOpCode.Ldsflda:
            case ILOpCode.Stsfld:
                kind = DependencyKind.FieldOrProperty;
                return true;

            default:
                kind = default;
                return false;
        }
    }

    private static bool IsTypeReferenceTokenOpcode(ILOpCode opcode) =>
        IsTypeReferenceConversionOpcode(opcode) ||
        IsTypeReferenceMemoryOpcode(opcode) ||
        IsTypeReferenceElementOpcode(opcode);

    private static bool IsTypeReferenceConversionOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Castclass or ILOpCode.Isinst or ILOpCode.Box or ILOpCode.Unbox or ILOpCode.Unbox_any or
        ILOpCode.Newarr or ILOpCode.Ldtoken or ILOpCode.Initobj or ILOpCode.Constrained;

    private static bool IsTypeReferenceMemoryOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Sizeof or ILOpCode.Ldobj or ILOpCode.Stobj or ILOpCode.Cpobj or
        ILOpCode.Mkrefany or ILOpCode.Refanyval;

    private static bool IsTypeReferenceElementOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Ldelema or ILOpCode.Ldelem or ILOpCode.Stelem;

    private static void RecordIfLocalField(
        EntityHandle token,
        MetadataReader reader,
        TypeDefinitionHandle declaringType,
        string? declaringStructuralKey,
        string? baseTypeStructuralKey,
        HashSet<string> localFields)
    {
        if (token.Kind == HandleKind.FieldDefinition)
        {
            var field = reader.GetFieldDefinition((FieldDefinitionHandle)token);
            var fieldOwner = field.GetDeclaringType();
            if (fieldOwner == declaringType ||
                (baseTypeStructuralKey is not null && IsParentMatchingType(reader, fieldOwner, declaringType, baseTypeStructuralKey)))
            {
                localFields.Add(NormalizeBackingFieldName(reader.GetString(field.Name)));
            }
        }
        else if (token.Kind == HandleKind.MemberReference && declaringStructuralKey is not null)
        {
            var mr = reader.GetMemberReference((MemberReferenceHandle)token);
            if (IsParentMatchingType(reader, mr.Parent, declaringType, declaringStructuralKey) ||
                (baseTypeStructuralKey is not null && IsParentMatchingType(reader, mr.Parent, declaringType, baseTypeStructuralKey)))
            {
                localFields.Add(NormalizeBackingFieldName(reader.GetString(mr.Name)));
            }
        }
    }

    private static void RecordIfLocalMethodOrProperty(
        EntityHandle token,
        MetadataReader reader,
        TypeDefinitionHandle declaringType,
        string? declaringStructuralKey,
        string? baseTypeStructuralKey,
        HashSet<string> localFields,
        HashSet<string> localMethods)
    {
        if (token.Kind == HandleKind.MethodSpecification)
        {
            var ms = reader.GetMethodSpecification((MethodSpecificationHandle)token);
            RecordIfLocalMethodOrProperty(ms.Method, reader, declaringType, declaringStructuralKey, baseTypeStructuralKey, localFields, localMethods);
            return;
        }

        if (!TryResolveLocalMember(
                token, reader, declaringType, declaringStructuralKey, baseTypeStructuralKey,
                out var memberName, out var isBaseMember))
        {
            return;
        }

        RecordResolvedLocalMember(token, reader, memberName!, isBaseMember, localFields, localMethods);
    }

    private static bool TryResolveLocalMember(
        EntityHandle token,
        MetadataReader reader,
        TypeDefinitionHandle declaringType,
        string? declaringStructuralKey,
        string? baseTypeStructuralKey,
        out string? memberName,
        out bool isBaseMember)
    {
        memberName = null;
        isBaseMember = false;
        if (token.Kind == HandleKind.MethodDefinition)
        {
            var method = reader.GetMethodDefinition((MethodDefinitionHandle)token);
            var owner = method.GetDeclaringType();
            if (owner == declaringType)
            {
                memberName = reader.GetString(method.Name);
            }
            else if (baseTypeStructuralKey is not null &&
                     IsParentMatchingType(reader, owner, declaringType, baseTypeStructuralKey))
            {
                memberName = reader.GetString(method.Name);
                isBaseMember = true;
            }
        }
        else if (token.Kind == HandleKind.MemberReference && declaringStructuralKey is not null)
        {
            var mr = reader.GetMemberReference((MemberReferenceHandle)token);
            if (IsParentMatchingType(reader, mr.Parent, declaringType, declaringStructuralKey))
            {
                memberName = reader.GetString(mr.Name);
            }
            else if (baseTypeStructuralKey is not null &&
                     IsParentMatchingType(reader, mr.Parent, declaringType, baseTypeStructuralKey))
            {
                memberName = reader.GetString(mr.Name);
                isBaseMember = true;
            }
        }
        return !string.IsNullOrEmpty(memberName);
    }

    private static void RecordResolvedLocalMember(
        EntityHandle token,
        MetadataReader reader,
        string memberName,
        bool isBaseMember,
        HashSet<string> localFields,
        HashSet<string> localMethods)
    {
        // Map auto-property getter/setter calls (get_Prop / set_Prop) to shared property state for LCOM4
        if (memberName.StartsWith("get_", StringComparison.Ordinal) ||
            memberName.StartsWith("set_", StringComparison.Ordinal))
        {
            localFields.Add($"prop:{memberName[4..]}");
        }
        else if (isBaseMember)
        {
            if (memberName is not (".ctor" or ".cctor" or "ToString" or "Equals" or "GetHashCode" or "GetType"))
            {
                localFields.Add($"baseMethod:{memberName}");
            }
        }
        else
        {
            localMethods.Add(FormatLocalMethodKey(token, reader, memberName));
        }
    }

    private static string FormatLocalMethodKey(EntityHandle token, MetadataReader reader, string memberName)
    {
        try
        {
            var provider = new SignatureTypeProvider();
            if (token.Kind == HandleKind.MethodDefinition)
            {
                var sig = reader.GetMethodDefinition((MethodDefinitionHandle)token).DecodeSignature(provider, null);
                return $"{memberName}({string.Join(",", sig.ParameterTypes)})";
            }
            if (token.Kind == HandleKind.MemberReference)
            {
                var sig = reader.GetMemberReference((MemberReferenceHandle)token).DecodeMethodSignature(provider, null);
                return $"{memberName}({string.Join(",", sig.ParameterTypes)})";
            }
        }
        catch (Exception ex)
        {
            // Fall back to bare name on unreadable signature
            ArchLensDiagnostics.Report("il-metadata", $"Failed to decode signature while formatting local method key for '{memberName}'.", ex);
        }
        return memberName;
    }

    private static bool IsParentMatchingType(
        MetadataReader reader,
        EntityHandle parent,
        TypeDefinitionHandle declaringType,
        string declaringStructuralKey)
    {
        if (parent.Kind == HandleKind.TypeDefinition)
        {
            var tdHandle = (TypeDefinitionHandle)parent;
            if (tdHandle == declaringType)
            {
                return true;
            }
            var tdFormatted = MetadataNameFormatter.FormatTypeDefinition(reader, tdHandle);
            return !string.IsNullOrEmpty(tdFormatted) &&
                   string.Equals(
                       MetadataNameFormatter.ComputeGenericStructuralKey(tdFormatted),
                       declaringStructuralKey,
                       StringComparison.Ordinal);
        }

        if (parent.Kind is HandleKind.TypeSpecification or HandleKind.TypeReference)
        {
            var formatted = MetadataNameFormatter.FormatEntityHandleType(reader, parent);
            if (!string.IsNullOrEmpty(formatted))
            {
                return string.Equals(
                    MetadataNameFormatter.ComputeGenericStructuralKey(formatted),
                    declaringStructuralKey,
                    StringComparison.Ordinal);
            }
        }

        return false;
    }

    private static string NormalizeBackingFieldName(string fieldName)
    {
        // Map C# auto-property backing field "<PropName>k__BackingField" to "prop:PropName" so
        // direct backing-field accesses and get_Prop/set_Prop accesses share the same LCOM4 state key!
        if (fieldName.StartsWith('<') && fieldName.EndsWith(">k__BackingField", StringComparison.Ordinal))
        {
            return $"prop:{fieldName[1..^">k__BackingField".Length]}";
        }
        return fieldName;
    }

    private static void SkipBytes(ref BlobReader reader, int count)
    {
        var safe = Math.Min(count, reader.RemainingBytes);
        if (safe > 0)
        {
            reader.Offset += safe;
        }
    }

    private static int GetOperandSize(ILOpCode opcode)
    {
        if (IsOneByteOperandOpcode(opcode)) return 1;
        if (IsTwoByteOperandOpcode(opcode)) return 2;
        if (IsFourByteOperandOpcode(opcode)) return 4;
        if (IsEightByteOperandOpcode(opcode)) return 8;
        return 0;
    }

    private static bool IsOneByteOperandOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Br_s or ILOpCode.Leave_s or
        ILOpCode.Ldarg_s or ILOpCode.Ldarga_s or ILOpCode.Starg_s or
        ILOpCode.Ldloc_s or ILOpCode.Ldloca_s or ILOpCode.Stloc_s or
        ILOpCode.Ldc_i4_s or ILOpCode.Unaligned or (ILOpCode)0xFE19;

    private static bool IsTwoByteOperandOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Ldarg or ILOpCode.Ldarga or ILOpCode.Starg or
        ILOpCode.Ldloc or ILOpCode.Ldloca or ILOpCode.Stloc;

    private static bool IsFourByteOperandOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Br or ILOpCode.Leave or ILOpCode.Ldc_i4 or ILOpCode.Ldc_r4 or
        ILOpCode.Ldstr or ILOpCode.Calli;

    private static bool IsEightByteOperandOpcode(ILOpCode opcode) => opcode is
        ILOpCode.Ldc_i8 or ILOpCode.Ldc_r8;
}
