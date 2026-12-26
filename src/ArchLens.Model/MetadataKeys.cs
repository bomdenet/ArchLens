namespace ArchLens.Model;

/// <summary>
/// Canonical keys used in <see cref="CodeNode.Metadata"/> for extractor-to-analysis contracts.
/// </summary>
public static class MetadataKeys
{
    public const string ActivatorCtorParamTypes = "activatorCtorParamTypes";
    public const string Attributes = "attributes";
    public const string BaseTypes = "baseTypes";
    public const string CalledByGeneratedCode = "calledByGeneratedCode";
    public const string CalledFromMemberBody = "calledFromMemberBody";
    public const string CalledFromMemberBodyBy = "calledFromMemberBodyBy";
    public const string ContainingType = "containingType";
    public const string CtorParamSets = "ctorParamSets";
    public const string CtorParamTypes = "ctorParamTypes";
    public const string DeclarationSpans = "declarationSpans";
    public const string DiWiringServices = "diWiringServices";
    public const string HasBenchmarkMethods = "hasBenchmarkMethods";
    public const string HasEndpointMethods = "hasEndpointMethods";
    public const string HasGeneratedParts = "hasGeneratedParts";
    public const string HasRuntimeEntryMethods = "hasRuntimeEntryMethods";
    public const string HasTestMethods = "hasTestMethods";
    public const string ImplementsExternalContract = "implementsExternalContract";
    public const string ImplementsInterface = "implementsInterface";
    public const string IsCompilerSynthesizedCtor = "isCompilerSynthesizedCtor";
    public const string IsDataType = "isDataType";
    public const string IsDbContext = "isDbContext";
    public const string IsDelegateInvoke = "isDelegateInvoke";
    public const string IsEmptyConstructor = "isEmptyConstructor";
    public const string IsEntryPointMain = "isEntryPointMain";
    public const string IsJsonSerializerContext = "isJsonSerializerContext";
    public const string IsMigration = "isMigration";
    public const string IsMinimalApiHandler = "isMinimalApiHandler";
    public const string IsOverride = "isOverride";
    public const string IsPackAsTool = "isPackAsTool";
    public const string IsPrimaryConstructor = "isPrimaryConstructor";
    public const string IsRazorComponent = "isRazorComponent";
    public const string IsReusableLibrary = "isReusableLibrary";
    public const string IsSynthetic = "isSynthetic";
    public const string IsTestProject = "isTestProject";
    public const string IsTestSupportProject = "isTestSupportProject";
    public const string IsUiEntryPoint = "isUiEntryPoint";
    public const string IsXamlClass = "isXamlClass";
    public const string IsXamlEventHandler = "isXamlEventHandler";
    public const string Lcom4Clusters = "lcom4Clusters";
    public const string MaxMethodCognitiveComplexity = "maxMethodCognitiveComplexity";
    public const string MaxMethodComplexity = "maxMethodComplexity";
    public const string MethodKind = "methodKind";
    public const string OutputKind = "outputKind";
    public const string PeakCognitiveMethod = "peakCognitiveMethod";
    public const string PeakCognitiveMethodName = "peakCognitiveMethodName";
    public const string PeakComplexityMethod = "peakComplexityMethod";
    public const string PeakComplexityMethodName = "peakComplexityMethodName";
    public const string ReferencedByAssemblyAttribute = "referencedByAssemblyAttribute";
    public const string ReferencedByDebuggerDisplay = "referencedByDebuggerDisplay";
    public const string ReferencedByRazorView = "referencedByRazorView";
    public const string ReferencedByTests = "referencedByTests";
    public const string ReturnType = "returnType";
    public const string SyntheticKind = "syntheticKind";
    public const string TestReferencesScanned = "testReferencesScanned";
    public const string TopMethods = "topMethods";
}
