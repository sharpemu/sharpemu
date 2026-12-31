// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using ImageResourceClass = SharpEmu.Libs.Gpu.Rendering.ImageResourceClass;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Gpu.Pipelines;

// One program as a draw names it: the registered code, its identity and the user data of the draw.
public sealed record ShaderSource(RegisteredShader Registered, ulong Hash, uint[] UserData, uint UserDataBase, ShaderStage Stage)
{
    public ulong Address => Registered.CodeAddress;

    public uint CodeSize => Registered.TotalCodeSizeBytes;

    public ulong ContinuationAddressOffset => Registered.IsFused
        ? unchecked(Registered.ContinuationAddress - Address)
        : 0;

    public string Label => Stage switch
    {
        ShaderStage.Vertex => "vertex",
        ShaderStage.Pixel => "pixel",
        ShaderStage.Mesh => "mesh",
        ShaderStage.TessellationEvaluation => "domain",
        _ => "compute",
    };
}

// The stage-specific compile inputs one lookup carries beside its static key.
public sealed class StageCompileOptions
{
    public VertexInputInfo? VertexInfo { get; init; }
    public int RequiredVertexOutputCount { get; init; }
    public uint PackedParameterMask { get; init; }
    public uint PositionClipPlaneCount { get; init; }
    public uint? MeshOutputLocationMask { get; init; }
    public PixelInputInfo? PixelInfo { get; init; }
    public IReadOnlyList<Gen5PixelOutputBinding> PixelOutputs { get; init; } = [];
    public uint PixelInputEnable { get; init; }
    public uint PixelInputAddress { get; init; }
    // The draw's color attachments hold fewer samples than it rasterizes: the program shades once per pixel.
    public bool PixelPerPixelSampleInputs { get; init; }
    // The sample-0 interpolation of the draw's sample inputs (PixelSampleZero); zero reads them at the pixel center.
    public ulong PixelSampleZeroState { get; init; }
    internal bool PixelProvokingVertexLast { get; init; }
    public ComputeInputInfo? ComputeInfo { get; init; }
    public Gen5ComputeSystemRegisters? ComputeSystemRegisters { get; init; }
    public DispatchBufferFootprint.Dispatch? ComputeDispatch { get; init; }
    public bool DeviceRecordCounts { get; private set; } = true;
    public StageCompileOptions WithoutDeviceRecordCounts()
    {
        var copy = (StageCompileOptions)MemberwiseClone();
        copy.DeviceRecordCounts = false;
        return copy;
    }
    public MeshDrawConfiguration? MeshInfo { get; init; }
    public Gen5TessellationInfo? Tessellation { get; init; }
    public Gen5TessellationHullInfo? TessellationHull { get; init; }
}

// The key of a program entry: what the emitter reads besides the resource specialization.
public sealed class ProgramKey : IEquatable<ProgramKey>
{
    public ProgramKey(ShaderStage stage, ulong hash, uint userDataCount, uint codeSize,
        ulong continuationAddressOffset, uint[] staticState)
    {
        Stage = stage;
        Hash = hash;
        UserDataCount = userDataCount;
        CodeSize = codeSize;
        ContinuationAddressOffset = continuationAddressOffset;
        StaticState = staticState;
    }

    public ShaderStage Stage { get; }
    public ulong Hash { get; }
    public uint UserDataCount { get; }
    public uint CodeSize { get; }
    public ulong ContinuationAddressOffset { get; }
    public uint[] StaticState { get; }

    public bool Equals(ProgramKey? other) =>
        other is not null && Stage == other.Stage && Hash == other.Hash && UserDataCount == other.UserDataCount &&
        CodeSize == other.CodeSize && ContinuationAddressOffset == other.ContinuationAddressOffset &&
        StaticState.AsSpan().SequenceEqual(other.StaticState);

    public override bool Equals(object? obj) => Equals(obj as ProgramKey);

    // Same-shape variants share a bucket; equality does the one exact comparison of the state words.
    public override int GetHashCode() =>
        HashCode.Combine(Stage, Hash, UserDataCount, CodeSize, ContinuationAddressOffset, StaticState.Length);
}

// A program key as a lookup sees it: the static state words stay in the caller's list, so a draw
// that finds its program does not build a key object or copy the words.
internal readonly ref struct ProgramKeyProbe(ShaderStage stage, ulong hash, uint userDataCount, uint codeSize,
    ulong continuationAddressOffset, ReadOnlySpan<uint> staticState)
{
    public readonly ShaderStage Stage = stage;
    public readonly ulong Hash = hash;
    public readonly uint UserDataCount = userDataCount;
    public readonly uint CodeSize = codeSize;
    public readonly ulong ContinuationAddressOffset = continuationAddressOffset;
    public readonly ReadOnlySpan<uint> StaticState = staticState;
}

internal sealed class ProgramKeyComparer : IEqualityComparer<ProgramKey>, IAlternateEqualityComparer<ProgramKeyProbe, ProgramKey>
{
    public static readonly ProgramKeyComparer Instance = new();

    public bool Equals(ProgramKey? x, ProgramKey? y) => x is null ? y is null : x.Equals(y);

    public int GetHashCode(ProgramKey key) => key.GetHashCode();

    public bool Equals(ProgramKeyProbe alternate, ProgramKey key) =>
        alternate.Stage == key.Stage && alternate.Hash == key.Hash && alternate.UserDataCount == key.UserDataCount &&
        alternate.CodeSize == key.CodeSize && alternate.ContinuationAddressOffset == key.ContinuationAddressOffset &&
        alternate.StaticState.SequenceEqual(key.StaticState);

    // The same value as ProgramKey.GetHashCode.
    public int GetHashCode(ProgramKeyProbe alternate) =>
        HashCode.Combine(alternate.Stage, alternate.Hash, alternate.UserDataCount, alternate.CodeSize,
            alternate.ContinuationAddressOffset, alternate.StaticState.Length);

    public ProgramKey Create(ProgramKeyProbe alternate) =>
        new(alternate.Stage, alternate.Hash, alternate.UserDataCount, alternate.CodeSize,
            alternate.ContinuationAddressOffset, alternate.StaticState.ToArray());
}

// One compiled module of a program entry for one specialization and push-data start.
internal sealed class ProgramPermutation
{
    public required ShaderResourcePlan Plan { get; init; }
    public required ResourceSpecialization Specialization { get; init; }
    public required ShaderProgramInfo Program { get; init; }
    public required ShaderProgram Handle { get; init; }

    // The pipeline of a device-word version (ProgramSourceEntry.DeviceWords) is compiled; until then the host version serves.
    public bool PipelineReady { get; set; }

    public BindingLayout Bindings => Program.Bindings!;
}

// The frames in which the host waited for words of one program. A program that reads its words itself costs the GPU time at
// every dispatch (Ghost of Yotei's volume fog 3.2 instead of 1.3 ms a frame on an RTX 4070 Laptop), so waits in a few frames,
// as while a scene loads, are cheaper. Frames are counted, not the waits' time: a wait drains what is queued, so its length
// says how busy the host is, and a program that keeps waiting must switch on a fast and on a slow host.
internal struct WaitingFrames
{
    private long _last;
    private int _score;

    // Notes a wait in a frame.
    public void Add(long frame)
    {
        if (_score != 0 && frame == _last) return;
        _score = (int)Math.Max(0, _score - (frame - _last)) + 5;
        _last = frame;
    }

    // The program waited in every one of 30 frames, or for longer in more than one of five.
    public readonly bool Due => _score > 120;
}

// One decoded program with its resource plan and every permutation compiled from it.
internal sealed class ProgramSourceEntry
{
    // Replaced once when an indirect image table proves too large to bind (see PreferHeapRecords).
    public required ShaderResourcePlan Plan { get; set; }

    // Plans this program again with heap records by the policy that produced Plan: CreateEntry's, or a link's with its call records.
    public Func<ShaderSource, StageCompileOptions, ShaderResourcePlan>? ReplanWithHeapRecords { get; init; }

    // Set once, when the host keeps waiting for the GPU to write words of this compute program: the program whose shader
    // reads its words itself (ShaderResourcePlan.DeviceWords), planned on a worker, or null when it cannot be made. A
    // dispatch runs it as soon as a worker has made the module and pipeline it needs, and this entry's version until then.
    public Task<ProgramSourceEntry?>? DeviceWords;
    public WaitingFrames WaitingFrames;

    // This entry is another's DeviceWords.
    public bool ServedByHostWords { get; private init; }

    // The version a dispatch evaluates ahead of CompleteProgram (DirectDispatches): DeviceWords once it has served.
    public ProgramSourceEntry Serving => DeviceWords is { IsCompletedSuccessfully: true, Result: { } deviceWords } &&
        Volatile.Read(ref deviceWords.LastPermutation) is { PipelineReady: true } ? deviceWords : this;

    public ProgramSourceEntry WithDeviceWords(ShaderResourcePlan plan, Func<ShaderSource, StageCompileOptions, ShaderResourcePlan> replan) => new()
    {
        Plan = plan, ReplanWithHeapRecords = replan, Program = Program, ServedByHostWords = true,
        HasBitwiseExclusiveOr = HasBitwiseExclusiveOr, HasShaderCalls = HasShaderCalls,
        ConstantFill = ConstantFill, BoundedFill = BoundedFill, HtileMaskShader = HtileMaskShader, BoundedCopy = BoundedCopy,
        HtileMaskedFill = HtileMaskedFill, StoresUniformValues = StoresUniformValues,
    };

    // A heap-record plan of this program gained no heap record: the program is not planned again for it.
    public bool HeapRecordReplanDeclined { get; set; }

    // The image layout of this graphics program's first indexed table (ResourceMaterializer.IndexSampledTables). A draw that
    // needs another layout replans the program to heap records, since every new candidate count would compile a module.
    public ImageSpecialization[]? IndexedImageLayout;
    public required Gen5ShaderProgram Program { get; init; }
    public PreparedComputeProgram? Prepared { get; init; }
    public required bool HasBitwiseExclusiveOr { get; init; }
    public required bool HasShaderCalls { get; init; }

    // Linked with run-time record arguments: one copy of each callee per site (ShaderCallEntryControl.RuntimeArgument), whose
    // addresses the dispatch pushes in this order.
    public bool RuntimeCallRecords { get; init; }
    public ulong[] CallTargets { get; init; } = [];

    // The order of its link among all linked programs: a newer program of a caller replaces an older one as its fallback.
    public long Generation { get; init; }
    public string LibraryIdentity { get; init; } = string.Empty;

    // With RuntimeCallRecords, the hash of the code linked for each of CallTargets, and each site's callees with their code.
    public byte[][] CallTargetCodes { get; init; } = [];
    public Dictionary<uint, UnitedCallee[]>? RuntimeCallees { get; init; }
    public LinkedShaderPrewarm? LinkedPrewarm { get; init; }

    // With RuntimeCallRecords, the permutation whose pipeline was still compiling at this program's last full resolution, with
    // that resolution's stage resources (RuntimePipelineReady polls it with them, as it polls older compiles). Null once it is
    // ready. See SkipPendingPass.
    public (ShaderProgram Handle, ShaderStageResources Stage)? PendingPipeline { get; set; }
    public ConstantFill? ConstantFill { get; init; }
    public BoundedFill? BoundedFill { get; init; }
    public HtileMaskShader? HtileMaskShader { get; init; }
    public BoundedCopy? BoundedCopy { get; init; }
    public HtileMaskedFill? HtileMaskedFill { get; init; }
    public bool StoresUniformValues { get; init; }
    public EmbeddedVertexFetchPlan? EmbeddedFetch { get; init; }
    public ShaderVertexInput[] VertexInputs { get; init; } = [];
    private ProgramPermutation[] _permutations = [];

    public IReadOnlyList<ProgramPermutation> Permutations => Volatile.Read(ref _permutations);

    public ProgramPermutation? LastPermutation;

    // The permutations compiled from a replaced plan belong to a layout no draw can use again.
    public void ClearPermutations() => Volatile.Write(ref _permutations, []);

    public void AddPermutation(ProgramPermutation permutation)
    {
        var current = _permutations;
        var grown = new ProgramPermutation[current.Length + 1];
        current.CopyTo(grown, 0);
        grown[^1] = permutation;
        Volatile.Write(ref _permutations, grown);
    }
}

// Programs keyed by identity and static state; each draw materializes its resources and reuses
// the permutation whose specialization and push-data start match, else compiles one more.
internal sealed partial class ShaderProgramCache
{
    private readonly ImageDescriptorTrace _imageDescriptorTrace = new();
    private ResourceRuntimeInputs? _pixelInputs;
    private ResourceRuntimeInputs? _preRasterInputs;
    private const uint MaxInstructionScan = 16384;

    private readonly CpuContext _context;
    private readonly Func<ulong, ulong, bool> _isRangeMapped;
    private readonly IGuestGpuBackend _compiler;
    private readonly IShaderPipelineHost _host;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ProgramKey, ProgramSourceEntry> _programs = new(ProgramKeyComparer.Instance);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, byte> _unorderedPixelsReported = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, byte> _degenerateCullingReported = new();
    // A plan depends only on its key, and planning a large program takes seconds, so a rejected key stays rejected.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ProgramKey, string> _rejectedPrograms = new(ProgramKeyComparer.Instance);
    private readonly Dictionary<(ProgramKey Key, string Library), ProgramSourceEntry> _linkedPrograms = new();
    // The pixel stage of a draw that has none but drops pixels of its quads: a program that ends at once.
    internal static readonly ShaderSource EmptyPixel = new(new RegisteredShader(0, 0, sizeof(uint), 0, 0, 0, 0), 0xBF81_0000, [], 0, ShaderStage.Pixel);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Hash, uint CodeSize, ulong ContinuationAddressOffset), Gen5ShaderProgram> _decoded = new()
    {
        [(EmptyPixel.Hash, EmptyPixel.CodeSize, 0)] = new(0, [new(0, Gen5ShaderEncoding.Sopp, "SEndpgm", [0xBF81_0000], [], [], null)]),
    };
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Hash, uint CodeSize, ulong ContinuationAddressOffset), ShaderCodeCapture> _codeCaptures = new();
    // One program is planned and translated by one thread at a time, under the gate its hash selects, and its entry, plan and
    // permutations change there. Other programs go on: a scene brings hundreds at once, a few milliseconds of work each.
    private readonly object[] _programGates = [.. Enumerable.Range(0, 64).Select(static _ => new object())];

    private object GateOf(ulong hash) => _programGates[hash % (uint)_programGates.Length];

    [ThreadStatic]
    private static List<uint>? _threadStaticState;
    // Draws that re-bind unchanged resources reuse the last materialization; every thread that
    // resolves draws keeps its own cache. SHARPEMU_RESOURCE_CACHE=0 materializes every draw, for A/B comparisons.
    private static readonly bool MaterializationCacheEnabled = Environment.GetEnvironmentVariable("SHARPEMU_RESOURCE_CACHE") != "0";

    // A program whose materialization binds 64 or more images is
    // planned again with heap records, once. A large indirect image table is enumerated, read and bound again at every
    // draw or dispatch (a ray tracer's material table thousands of times a frame), while a heap record reads its
    // descriptor at run time through descriptor set 1 and the heap view resolves each record once.
    private static readonly int DefaultHeapRecordTableImages =
        Environment.GetEnvironmentVariable("SHARPEMU_HEAP_RECORD_TABLE_IMAGES") == "0" ? 0 : 64;
    internal int HeapRecordTableImages { get; set; } = DefaultHeapRecordTableImages;
    public static long HeapRecordTableReplans;
    [ThreadStatic]
    private static ResourceMaterializationCache? _threadMaterializations;

    // Linking a program with a large hit-group table and planning it takes seconds (about 3 s for a table of 1,381
    // records), and a game that streams callees rebuilds its tables as it plays. With DeferLinking, TryGetProgram
    // links a new layout on a worker and reports the program as not ready, so its dispatches are skipped as they are
    // while its module compiles; each program links one layout at a time.
    public bool DeferLinking { get; init; }
    internal Action<ShaderSource, string>? ComputeTranslationFailed { get; set; }

    // While the newest program of a runtime-record caller compiles and an older ready program serves its dispatches, a
    // dispatch whose resolution selects the permutation still compiling (PendingPermutationServes) polls that compile and,
    // while it still compiles, serves the fallback without the newest program's record ranges and stage resources, which
    // the fallback would discard: it resolves its own. On by default; SHARPEMU_PENDING_PASS_SKIP=0, or any value but 1,
    // turns it off.
    // PendingPassSkips counts the dispatches it served.
    internal bool SkipPendingPass { get; set; } =
        Environment.GetEnvironmentVariable("SHARPEMU_PENDING_PASS_SKIP") is null or "" or "1";
    internal long PendingPassSkips { get; private set; }

    // The pending-pass skip is decided before the newest program's targets, records and linked materialization. When that
    // program has exactly one permutation and it is the one still compiling, every selection serves the fallback: the same
    // selection polls that compile, and a new one cannot compile while the stage's linked module compiles
    // (TryCreateComputePipeline admits one at a time) and is served by the fallback meanwhile. So the compile is polled
    // first, exactly as the late check polls it, and while it still compiles the fallback serves without the
    // materialization the late check would have discarded. A new specialization's translation then starts at the first
    // full resolution after the compile, not before it; what is served is unchanged. SHARPEMU_PENDING_PASS_EARLY=0 leaves
    // the decision to the late check.
    internal bool SkipPendingPassEarly { get; set; } =
        Environment.GetEnvironmentVariable("SHARPEMU_PENDING_PASS_EARLY") != "0";
    internal long PendingPassEarlySkips { get; private set; }

    // Whether a layout starts its push data where BindingLayout.Allocate would start it at this cursor.
    private static bool StartsAt(BindingLayout layout, uint pushDataCursor) => layout.PushDataStartDword == layout.PushStartFor(pushDataCursor);

    // Whether the stage step serves this permutation for the push-data cursor and specialization (it takes the first that does).
    internal static bool Selects(ProgramPermutation candidate, uint pushDataCursor, ResourceSpecialization specialization) =>
        StartsAt(candidate.Bindings, pushDataCursor) && candidate.Specialization.Equals(specialization);

    // SHARPEMU_VERTEX_PUSH_AT_TOP (on by default; =0 turns it off): a graphics pipeline's pixel stage takes the push
    // range first, and its vertex or mesh stage takes the top of the rest (PushData.TopFor), not the place after the
    // pixel stage's data. The vertex module then reads its push data at one place for every pixel stage it is paired
    // with, so one translation and one pre-rasterization part serve every pairing; a stage whose data does not fit
    // beside the pixel stage's uses the shader data block.
    internal static readonly bool VertexPushAtTop = Environment.GetEnvironmentVariable("SHARPEMU_VERTEX_PUSH_AT_TOP") != "0";

    private static bool PushDataAtTop(ShaderStage stage) => VertexPushAtTop && stage is ShaderStage.Vertex or ShaderStage.Mesh;

    // Whether the stage step would select the pending permutation: then it would poll that compile and, while it compiles,
    // serve the caller's fallback. Any other selection, or none, is left to the stage step.
    internal static bool PendingPermutationServes(IReadOnlyList<ProgramPermutation> permutations, ShaderProgram pending,
        uint pushDataCursor, ResourceSpecialization specialization)
    {
        foreach (var candidate in permutations)
        {
            if (Selects(candidate, pushDataCursor, specialization)) return candidate.Handle.Id == pending.Id;
        }

        return false;
    }
    private readonly Dictionary<ulong, ((ProgramKey Key, string Library) LinkedKey, Task<ProgramSourceEntry?> Link)> _pendingLinks = new();

    // Callers whose callees cannot read their records at run time: they link a copy per record.
    private readonly HashSet<ulong> _perRecordCallers = [];

    // A caller linked with run-time call records keeps dispatching the newest of its programs whose pipeline is ready while a
    // newer one links, translates or compiles, with each dispatch's own records: a record whose callee that program lacks
    // returns from its call at once (ShaderCallFaultControl.ReturnPc), so only those hits go unshaded until the newer one is
    // ready, instead of every dispatch of the caller being skipped.
    private readonly Dictionary<ProgramKey, ProgramSourceEntry> _runtimeFallbacks = new(ProgramKeyComparer.Instance);

    // The programs of each runtime-record caller whose pipeline was still compiling when the caller moved on to a newer one;
    // each dispatch of the caller polls them, and one that is ready serves until a newer one is.
    private readonly Dictionary<ProgramKey, List<(ProgramSourceEntry Entry, ShaderProgram Handle, ShaderStageResources Stage)>> _runtimeCompiles =
        new(ProgramKeyComparer.Instance);

    // The callees each runtime-record caller's sites have named so far (ShaderCallLibrary.Unite), and the ones an earlier
    // session kept for it (ShaderCallUnionStore).
    private readonly Dictionary<ProgramKey, Dictionary<uint, Dictionary<ulong, UnitedCallee>>> _calleeUnions =
        new(ProgramKeyComparer.Instance);
    private readonly Dictionary<ProgramKey, Dictionary<uint, Dictionary<ulong, UnitedCallee>>> _keptCallees =
        new(ProgramKeyComparer.Instance);
    private ShaderCallUnionStore? _callUnionStore;

    // The callees each runtime-record caller's calls reach (ShaderCalleeTiers), when the host marks calls; without marks a
    // caller links every callee its tables name.
    private readonly Dictionary<ProgramKey, ShaderCalleeTiers> _calleeTiers = new(ProgramKeyComparer.Instance);

    // The linked programs and the call-linking state above belong to the thread holding this lock. It is taken before a program's
    // gate and never inside it: a link, a pipeline poll and a fallback's recursion happen under it, a permutation compile does not.
    private readonly object _callGate = new();

    private bool CalleeTiering => _host.CallMarksSupported;

    private const int MaxUnitedCallees = 192;

    private static long _linkGenerations;

    // Starts or polls the compute pipeline of a program for the stage it was prepared with and reports whether it is ready
    // (ShaderPipelineCache.TryCreateComputePipeline).
    public Func<ShaderProgram, ShaderStageResources, ComputeInputInfo, bool>? TryComputePipeline { get; set; }

    // See IShaderPipelineProvider.
    public Func<ShaderProgram, Task?>? SmallModuleCompile { get; set; }

    // A linked compute program's translation takes up to a second or two, and its module then compiles for minutes while
    // its dispatches are skipped. With DeferLinking the translation runs on a worker too, one at a time per program like
    // its link, so the command stream does not stop for it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, PendingTranslation> _pendingTranslations = new();

    private sealed record DeferredTranslation(SpecializedResourceInfo Resources, BindingLayout Layout, ShaderCompileRequest Request,
        bool Translated, IGuestCompiledShader? Compiled, string Error);

    private sealed record PendingTranslation(ProgramSourceEntry Entry, ShaderResourcePlan Plan, ResourceSpecialization Specialization,
        uint PushDataCursor, Task<DeferredTranslation> Translation);
    private ulong _nextProgramId;

    private static List<uint> StaticState => _threadStaticState ??= new List<uint>(StageStaticKey.MaxWords);

    public static ResourceMaterializationCache? Materializations =>
        MaterializationCacheEnabled ? _threadMaterializations ??= new ResourceMaterializationCache(limitChurn: true) : null;

    public bool Revalidate(in ShaderStageResources stage)
    {
        if (stage.Program is null)
        {
            return false;
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        if (ResourceMaterializer.TryProveUnchanged(stage.Resources))
        {
            MaterializationTally.Note(MaterializationTally.Outcome.KeptProven, System.Diagnostics.Stopwatch.GetTimestamp() - started, stage.Resources);
            return true;
        }

        var fast = ResourceMaterializer.RevalidateFast(stage.Resources);
        var current = fast ?? (Materializations is { } materializations && materializations.Revalidate(stage.Resources, _readResidentGuestBytes));
        var outcome = current ? MaterializationTally.Outcome.KeptRevalidated
            : fast is not null && ResourceMaterializer.LastRevalidateRefused ? MaterializationTally.Outcome.RevalidateRefused
            : MaterializationTally.Outcome.KeptStale;
        MaterializationTally.Note(outcome, System.Diagnostics.Stopwatch.GetTimestamp() - started, stage.Resources);
        return current;
    }

    // Read once: the draw path asked the environment on every draw and dispatch
    // (~4 % of the Demon's Souls render thread) for a debug dump that is almost never on.
    private readonly bool _spirvDumpEnabled = string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_DUMP_SPIRV"), "1", StringComparison.Ordinal);

    private readonly GuestWordReader _readGuestWord;
    private readonly GuestWordReadsPreparer _prepareGuestWordReads;
    private readonly GuestWordReader _readCleanGuestWord;
    private readonly ResidentGuestBytesReader _readResidentGuestBytes;
    private readonly ResidentGuestBytesReader? _prefetchResidentGuestBytes;

    // The functions the call tables name, decoded once while their code stays the same.
    private readonly ShaderFunctionCache _functions;

    // Call-library reuse (SHARPEMU_CALL_LIBRARY_REUSE), on by default. Null on a cache made without its initializers.
    private ShaderCallLibraryMemo? _libraryMemo = ShaderCallLibraryMemo.Enabled ? new() : null;

    private static readonly bool PrefetchEnabled = Environment.GetEnvironmentVariable("SHARPEMU_RESOURCE_PREFETCH") != "0";

    private readonly ResourceProofReader? _proveReads;

    // An image or sampler descriptor loaded at an index the host cannot evaluate (a bindless heap entry) reads as a null
    // descriptor, so the draw or dispatch that uses it still runs. SHARPEMU_BINDLESS_NULL=0 skips that work instead; it is
    // read whenever a program is planned.
    private static bool BindlessNullDescriptors => Environment.GetEnvironmentVariable("SHARPEMU_BINDLESS_NULL") != "0";

    // On a host that reads call records at run time (descriptor set 1), a linked program keeps one copy of each callee per
    // call site and reads its records' images and samplers at run time, so tables that gain or lose records, or move their
    // arguments, link to the same program; only a new callee links a new one. SHARPEMU_RUNTIME_CALL_RECORDS=0 links a copy
    // per record instead.
    private static readonly bool RuntimeCallRecordsDisabled = Environment.GetEnvironmentVariable("SHARPEMU_RUNTIME_CALL_RECORDS") == "0";

    private bool RuntimeCallRecords => _host.RuntimeCallRecordsSupported && !RuntimeCallRecordsDisabled;

    public ShaderProgramCache(CpuContext context, IGuestGpuBackend compiler, IShaderPipelineHost host)
    {
        _context = context;
        _isRangeMapped = context.Memory.CanRead;
        _compiler = compiler;
        _host = host;
        if (host.SupportsBindlessHeap && host.HeapRecordPath is { } path)
        {
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists || file.Length <= 1024 * 1024)
                {
                    _heapPrograms = new();
                    if (file.Exists)
                        foreach (var key in File.ReadLines(path))
                            _heapPrograms.TryAdd(key, 0);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        _readGuestWord = host.TryReadGuestWord;
        _prepareGuestWordReads = host.PrepareGuestWordReads;
        _readCleanGuestWord = host.TryReadCleanGuestWord;
        _readResidentGuestBytes = host.TryReadResidentGuestBytes;
        _prefetchResidentGuestBytes = PrefetchEnabled ? _readResidentGuestBytes : null;
        _proveReads = host.ProofReader;
        _functions = new ShaderFunctionCache(_readResidentGuestBytes);
        // The timer must not keep the cache alive.
        _releaseTimer = new Timer(static cache =>
        {
            if (((WeakReference<ShaderProgramCache>)cache!).TryGetTarget(out var live)) live.ReleaseUnusedInstructions();
        }, new WeakReference<ShaderProgramCache>(this), 20_000, 20_000);
    }

    private readonly Timer _releaseTimer;

    internal void ReleaseUnusedInstructions()
    {
        foreach (var instructions in _decoded.Values.Concat(_programs.Values.Select(static entry => entry.Program))
                     .Select(static program => program.Instructions).OfType<RemadeInstructions>().Distinct())
        {
            instructions.ReleaseUnused();
        }
    }

    private ImageDescriptorNormalizer? ImageNormalizer(IShaderFrontend? frontend)
    {
        if (frontend?.NormalizeImageDescriptor is not { } normalizer)
        {
            return null;
        }

        return frontend.RequiresOrderedImagePreparation
            ? (words, stage, hash, source) => _host.NormalizeImageDescriptor(frontend, words, stage, hash, source)
            : normalizer;
    }

    public int ProgramCount => _programs.Count;

    public IEnumerable<ProgramSourceEntry> Entries
    {
        get
        {
            lock (_callGate)
            {
                return [.. _programs.Values, .. _linkedPrograms.Values];
            }
        }
    }

    private readonly Dictionary<(BindingLayout Layout, Gen5TessellationDomain Domain), (ShaderProgram Vertex, ShaderProgram Control)> _tessellationBridges = [];

    // The fixed-function control stage beside a domain stage, and the vertex stage a tessellated pipeline requires.
    public (ShaderProgram Vertex, ShaderProgram Control) GetTessellationBridge(BindingLayout layout, Gen5TessellationDomain domain)
    {
        if (_tessellationBridges.TryGetValue((layout, domain), out var bridge)) return bridge;
        var shaders = _compiler.CompileTessellationBridge(layout, domain);
        ShaderProgram Create(IGuestCompiledShader shader, ShaderStage stage)
        {
            var id = Interlocked.Increment(ref _nextProgramId);
            return new(id, _host.CreateShaderModule(shader, stage, 0, id));
        }

        bridge = (Create(shaders.Vertex, ShaderStage.Vertex), Create(shaders.Control, ShaderStage.TessellationEvaluation));
        _tessellationBridges.Add((layout, domain), bridge);
        return bridge;
    }

    // The decoded instructions of a program, shared by every static variant of the same code.
    public Gen5ShaderProgram Decode(ShaderSource source)
    {
        var key = (source.Hash, source.CodeSize, source.ContinuationAddressOffset);
        if (_decoded.TryGetValue(key, out var decoded))
        {
            return decoded;
        }

        var program = DecodeCore(source, key);
        _decoded.TryAdd(key, program);
        return program;
    }

    private Gen5ShaderProgram DecodeCore(ShaderSource source, (ulong Hash, uint CodeSize, ulong ContinuationAddressOffset) key)
    {
        using var decodeScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramDecode);
        var recording = new RecordingCpuMemory(_context.Memory);
        var context = new CpuContext(recording, _context.TargetGeneration);
        Gen5ShaderProgram program;
        var decoded = source.Registered.Frontend is { } frontend
            ? frontend.TryDecode(context, source.Registered, source.Stage, out program, out var error)
            : Gen5ShaderTranslator.TryDecodeProgram(context, source.Address, out program, out error);
        if (!decoded)
        {
            var userData = source.Registered.Frontend is null ? "" : $" user_data=[{string.Join(',', source.UserData.Select(word => word.ToString("X8")))}]";
            throw SubmissionScheduler.Fatal($"The shader program cannot be decoded: stage={source.Label} hash=0x{source.Hash:X16} shader=0x{source.Address:X16} error={error}.{userData}");
        }

        var external = source.Registered.Frontend;
        // Only the prewarm lists read the code of a program that keeps its instructions.
        if (_host.ShaderPrewarm is null && (external is not null || CallsShaders(program))) return program;
        var code = _codeCaptures[key] = new ShaderCodeCapture
        {
            Hash = source.Hash,
            CodeSize = source.CodeSize,
            Address = source.Address,
            Generation = _context.TargetGeneration,
            Fused = external is null && Gen5ShaderTranslator.TryGetFusedProgramParts(
                _context, source.Address, out var entryHeader, out var continuation, out var continuationHeader)
                ? new FusedCodeParts(entryHeader, continuation, continuationHeader)
                {
                    Descriptor = Gen5ShaderTranslator.TryGetFusedProgramDescriptor(_context, source.Address, out var descriptor)
                        ? descriptor
                        : null,
                }
                : null,
            Ranges = recording.TakeRanges(),
            FrontendDomain = external?.CacheDomain ?? 0,
            FrontendUserData = external is null ? [] : source.Registered.FrontendUserData.ToArray(),
            FrontendContinuationOffset = external is null ? 0 : source.ContinuationAddressOffset,
            FrontendEntryCodeSize = external is not null && source.Registered.IsFused ? source.Registered.CodeSizeBytes : 0,
        };
        return external is null ? WithRemadeInstructions(program, code) : program;
    }

    private static bool CallsShaders(Gen5ShaderProgram program) => program.Instructions.Any(static instruction => instruction.Opcode == "SSwappcB64");

    // A program with shader calls reads its instructions at every dispatch and keeps them.
    private static Gen5ShaderProgram WithRemadeInstructions(Gen5ShaderProgram program, ShaderCodeCapture code) =>
        CallsShaders(program) ? program : program with
        {
            Instructions = new RemadeInstructions(program.Instructions, () =>
                Gen5ShaderTranslator.TryDecodeProgram(code.CreateContext(), code.Address, out var again, out var error) ? again.Instructions
                    : throw new InvalidOperationException($"The kept code of shader 0x{code.Hash:X16} cannot be decoded: {error}")),
        };

    internal (ShaderProgram Handle, ShaderProgramInfo Program) CompilePrewarmStage(ShaderSource source, StageCompileOptions options,
        ResourceSpecialization specialization, uint pushDataCursor)
    {
        var entry = CreateEntry(source, options);
        specialization = ResourceMaterializer.CanonicalPrewarm(entry.Plan, specialization);
        var permutation = CompilePermutation(source, options, entry, specialization, pushDataCursor, KeyFor(source, options),
            sourceWasCached: false, snapshot: null!);
        return (permutation.Handle, permutation.Program);
    }

    // Links a program with shader calls before it returns.
    public ShaderProgram GetOrCompile(ShaderSource source, StageCompileOptions options, ref uint pushDataCursor, out ShaderStageResources stage)
    {
        try
        {
            return GetOrCompileCore(source, options, ref pushDataCursor, out stage, deferLinking: false);
        }
        catch (ShaderProgramRejectedException exception)
        {
            throw SubmissionScheduler.Fatal(exception.Message);
        }
    }

    // False with no rejection while the program's link runs on a worker (DeferLinking).
    public bool TryGetProgram(ShaderSource source, StageCompileOptions options, bool strictShaders,
        ref uint pushDataCursor, out ShaderProgram program, out ShaderStageResources stage, out string rejection)
    {
        rejection = string.Empty;
        try
        {
            program = GetOrCompileCore(source, options, ref pushDataCursor, out stage, DeferLinking);
            return true;
        }
        catch (ShaderProgramPendingException)
        {
            program = default;
            stage = default;
            return false;
        }
        catch (ShaderProgramRejectedException exception)
        {
            if (strictShaders)
            {
                if (_speculative)
                {
                    throw new GpuCommands.SerialResolveRequiredException("speculative strict rejection");
                }

                throw SubmissionScheduler.Fatal(exception.Message);
            }

            program = default;
            stage = default;
            rejection = exception.Message;
            return false;
        }
    }

    private sealed class ShaderProgramRejectedException(string message) : Exception(message);

    private sealed class ShaderProgramPendingException() : Exception("The linked program is still being prepared.");

    [ThreadStatic]
    private static ProgramSourceEntry? _lastEntry;

    // A speculative resolve (a compute ticket worker) never raises a fatal, compiles or links: where the command thread would,
    // it asks for the serial resolve instead, so a ticket made from bytes the guest is still writing only costs its refusal.
    [ThreadStatic]
    private static bool _speculative;

    internal static bool SpeculativeResolve
    {
        get => _speculative;
        set => _speculative = value;
    }

    internal static ProgramSourceEntry? LastEntry => _lastEntry;

    private static ShaderProgram RefuseProgram(out ShaderStageResources stage, out bool refused)
    {
        refused = true;
        stage = default;
        return default;
    }

    internal bool TryGetProgramForEntry(ProgramSourceEntry entry, ShaderSource source, StageCompileOptions options, bool strictShaders,
        ref uint pushDataCursor, out ShaderProgram program, out ShaderStageResources stage, out string rejection)
    {
        rejection = string.Empty;
        try
        {
            program = CompleteProgram(entry, sourceWasCached: true, key: null, source, options, ref pushDataCursor, out stage,
                DeferLinking, _speculative, out var refused);
            return !refused;
        }
        catch (ShaderProgramPendingException)
        {
            program = default;
            stage = default;
            return false;
        }
        catch (ShaderProgramRejectedException exception)
        {
            if (strictShaders)
            {
                if (_speculative)
                {
                    program = RefuseProgram(out stage, out _);
                    return false;
                }

                throw SubmissionScheduler.Fatal(exception.Message);
            }

            program = default;
            stage = default;
            rejection = exception.Message;
            return false;
        }
    }

    // A draw or dispatch never skips because its program's link or translation still runs on a worker (DeferLinking): it
    // waits for that work with the guest clock held and resolves again, as if it translated and linked it in the
    // dispatch path. A runtime-record caller with an older ready program is served by it without a wait (the cache
    // reports such a caller ready with its fallback), and a refused program keeps its rejection. A speculative resolve
    // never waits: it never links (SerialResolveRequiredException) and its refusals are not pending work.
    public bool TryGetProgramForOperation(ShaderSource source, StageCompileOptions options, bool strictShaders,
        ref uint pushDataCursor, out ShaderProgram program, out ShaderStageResources stage, out string rejection)
    {
        var cursor = pushDataCursor;
        var idleRetries = 0;
        for (var attempt = 0; ; attempt++)
        {
            if (TryGetProgram(source, options, strictShaders, ref pushDataCursor, out program, out stage, out rejection))
                return true;
            if (rejection.Length != 0 || attempt == MaxPendingAttempts || !WaitOrRetry(source, ref idleRetries))
                return false;
            pushDataCursor = cursor;
        }
    }

    internal bool TryGetProgramForEntryForOperation(ProgramSourceEntry entry, ShaderSource source, StageCompileOptions options,
        bool strictShaders, ref uint pushDataCursor, out ShaderProgram program, out ShaderStageResources stage, out string rejection)
    {
        var cursor = pushDataCursor;
        var idleRetries = 0;
        for (var attempt = 0; ; attempt++)
        {
            if (TryGetProgramForEntry(entry, source, options, strictShaders, ref pushDataCursor, out program, out stage, out rejection))
                return true;
            if (rejection.Length != 0 || attempt == MaxPendingAttempts || !WaitOrRetry(source, ref idleRetries))
                return false;
            pushDataCursor = cursor;
        }
    }

    // A link resolves into a translation, and a caller refused run-time records links a copy per record: a few rounds.
    private const int MaxPendingAttempts = 8;

    // Waits for the worker's link or translation of this program. Without one, only a caller that was just refused run-time
    // records resolves once more: it reported pending before starting its link of a copy per record, which the next resolve
    // starts and the loop then waits for. Any other pending program without work (a runtime-record caller whose newest
    // module, a large one, still compiles and whose ready program cannot serve this operation) is skipped as before. False
    // for a speculative resolve.
    private bool WaitOrRetry(ShaderSource source, ref int idleRetries)
    {
        if (_speculative)
            return false;
        if (WaitForPendingWork(source))
            return true;
        bool relinks;
        lock (_callGate)
        {
            relinks = _perRecordCallers.Contains(source.Hash);
        }

        return relinks && ++idleRetries == 1;
    }

    // The wait cannot deadlock, because the work it waits for never waits for this thread:
    // - Locks: this thread holds none of this cache's locks while it waits. A pending resolve leaves _callGate and its
    //   program's gate as its exception unwinds; the link is read under _callGate and the translation without a lock, and
    //   both are waited on outside the locks.
    // - The worker runs on the thread pool and uses only what was captured before it started. A link takes the caller,
    //   its callee library and the library's code, which this thread read before the link started. A translation takes
    //   the plan, the specialization and the compile request, generates SPIR-V and uses the translation disk cache, which
    //   holds no lock across a translation (a join waits only for another translation of the same key). Neither reads
    //   guest memory or needs command-thread, render-thread or guest-thread work, and neither takes a lock a caller of
    //   this cache can hold.
    // - The guest clock: only guest audio outputs block while it is held (GuestClockHold.WaitWhilePaused), and the
    //   worker never does.
    // - Task.WaitAny neither runs the task inline on this thread nor throws for a failed task, and the thread pool grows
    //   when its threads block, so the worker always gets a thread.
    private bool WaitForPendingWork(ShaderSource source)
    {
        Task? work = null;
        lock (_callGate)
        {
            if (_pendingLinks.TryGetValue(source.Hash, out var link))
                work = link.Link;
        }

        if (work is null && _pendingTranslations.TryGetValue(source.Hash, out var translation))
            work = translation.Translation;

        var bound = Timeout.InfiniteTimeSpan;
        if (work is null && SmallModuleCompile is { } compileOf)
        {
            // No program can serve this operation until the newest module is compiled, and what it sets up would be missing for good.
            lock (_callGate)
            {
                work = _runtimeCompiles.Where(compiles => compiles.Key.Hash == source.Hash).SelectMany(static compiles => compiles.Value).Reverse()
                    .Select(compile => compileOf(compile.Handle)).FirstOrDefault(static compile => compile is not null);
            }

            bound = TimeSpan.FromMinutes(1);
        }

        if (work is null)
            return false;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        // The dispatch waits for the worker's link or translation as it waits for a pipeline compile (HostCompileStall).
        using (GuestClockHold.Scope.Begin())
        using (HostCompileStall.Shared.Begin())
        {
            // A failed link or translation is reported by the next resolve, as it is without the wait. On the window's
            // thread the window keeps reading its messages meanwhile.
            HostWindowPump.Wait(work, bound);
        }

        var waited = System.Diagnostics.Stopwatch.GetTimestamp() - started;
        UnavailableProgramTally.NoteWait(source.Stage, source.Hash, waited);
        return true;
    }

    // With runtimeFallback, the caller's dispatch runs that ready program of it (see _runtimeFallbacks). With preparation, it
    // continues from the caller's own preparation (CallDispatchPreparation) instead of redoing it.
    private ShaderProgram GetOrCompileCore(ShaderSource source, StageCompileOptions options, ref uint pushDataCursor, out ShaderStageResources stage,
        bool deferLinking, ProgramSourceEntry? runtimeFallback = null, CallDispatchPreparation? preparation = null)
    {
        var key = preparation?.Key;
        var entry = preparation?.Entry;
        if (preparation is null)
        {
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramCacheLookup))
            {
                entry = FindEntry(source, options, out key);
            }
        }

        var sourceWasCached = entry is not null;
        if (RenderTrace.Enabled && RenderTrace.Pipeline())
        {
            RenderTrace.Write($"ProgramCache lookup stage={source.Label} hash=0x{source.Hash:X16} cached={entry is not null} permutations={entry?.Permutations.Count ?? 0}");
        }

        if (entry is null)
        {
            // The stream waits while its program is planned: the guest clock stands still, and the draw waits as it waits
            // for a pipeline compile.
            using var clockHold = _speculative ? default : GuestClockHold.Scope.Begin();
            using var stall = _speculative ? default : HostCompileStall.Shared.Begin();
            lock (GateOf(source.Hash))
            {
                entry = FindEntry(source, options, out key);
                sourceWasCached = entry is not null;
                if (entry is null)
                {
                    try
                    {
                        entry = CreateEntry(source, options);
                    }
                    catch (ShaderProgramRejectedException exception)
                    {
                        _rejectedPrograms.TryAdd(KeyFor(source, options), exception.Message);
                        throw;
                    }

                    BuildStaticState(source.Stage, options);
                    key = BuildProgramKey(source);
                    _programs.TryAdd(key, entry);
                    ShaderCacheCounters.CountProgram();
                }
            }
        }

        return CompleteProgram(entry, sourceWasCached, key, source, options, ref pushDataCursor, out stage, deferLinking,
            false, out _, runtimeFallback, preparation);
    }

    // The entry of this source and static state, or null; a key whose plan was rejected throws its rejection again.
    private ProgramSourceEntry? FindEntry(ShaderSource source, StageCompileOptions options, out ProgramKey? key)
    {
        BuildStaticState(source.Stage, options);
        var probe = new ProgramKeyProbe(source.Stage, source.Hash, (uint)source.UserData.Length, source.CodeSize,
            source.ContinuationAddressOffset, CollectionsMarshal.AsSpan(StaticState));
        if (_programs.GetAlternateLookup<ProgramKeyProbe>().TryGetValue(probe, out var found, out var entry))
        {
            key = found;
            return entry;
        }

        if (_rejectedPrograms.GetAlternateLookup<ProgramKeyProbe>().TryGetValue(probe, out _, out var rejection))
        {
            throw new ShaderProgramRejectedException(rejection);
        }

        key = null;
        return null;
    }

    private ShaderProgram CompleteProgram(ProgramSourceEntry entry, bool sourceWasCached, ProgramKey? key, ShaderSource source, StageCompileOptions options,
        ref uint pushDataCursor, out ShaderStageResources stage, bool deferLinking, bool canRefuse, out bool refused, ProgramSourceEntry? runtimeFallback = null,
        CallDispatchPreparation? preparation = null, bool replanRetry = false, bool mayRestoreHostWords = true)
    {
        refused = false;
        if (entry.DeviceWords is { IsCompletedSuccessfully: true, Result: { } deviceWords })
        {
            var cursor = pushDataCursor;
            try
            {
                var served = CompleteProgram(deviceWords, sourceWasCached: true, key, source, options, ref pushDataCursor, out stage, deferLinking,
                    canRefuse, out var unready);
                _lastEntry = entry;
                if (!unready) return served;
            }
            catch (ShaderProgramRejectedException exception)
            {
                Console.Error.WriteLine($"[GPU][WARN] A shader keeps the words its host reads: hash=0x{source.Hash:X16} reason={exception.Message}");
                entry.DeviceWords = Task.FromResult<ProgramSourceEntry?>(null);
                pushDataCursor = cursor;
            }
        }

        // Planned so from its first use on (CreateEntry), it has no host version beside it that could serve instead.
        if (entry.Plan.DeviceWords && !entry.ServedByHostWords && mayRestoreHostWords)
        {
            var cursor = pushDataCursor;
            try
            {
                return CompleteProgram(entry, sourceWasCached, key, source, options, ref pushDataCursor, out stage, deferLinking, canRefuse, out refused,
                    runtimeFallback, preparation, replanRetry, mayRestoreHostWords: false);
            }
            catch (ShaderProgramRejectedException exception) when (!_speculative)
            {
                if (!RestoreHostWords(source, options, entry, exception.Message)) throw;
                pushDataCursor = cursor;
            }
        }

        var sourceEntry = entry;
        if (runtimeFallback is null)
        {
            _lastEntry = entry;
        }

        var callPreparation = preparation;
        var materializedPlan = entry.Plan;
        var inputs = preparation?.Inputs ?? InputsFor(materializedPlan, source, options);
        if (materializedPlan.DeviceRecordCounts is { } counts && !counts.SupportsDescriptors(materializedPlan, inputs))
        {
            if (_speculative)
            {
                if (canRefuse) return RefuseProgram(out stage, out refused);
                throw new GpuCommands.SerialResolveRequiredException("speculative device record fallback");
            }

            var handle = GetOrCompileCore(source, options.WithoutDeviceRecordCounts(), ref pushDataCursor, out stage, deferLinking);
            if (runtimeFallback is null)
            {
                _lastEntry = entry;
            }

            return handle;
        }

        var hasShaderCalls = entry.HasShaderCalls;
        if (hasShaderCalls && _speculative)
        {
            if (canRefuse) return RefuseProgram(out stage, out refused);
            throw new GpuCommands.SerialResolveRequiredException("speculative shader calls");
        }

        if (hasShaderCalls && !_compiler.LinkedShaderCallsSupported)
            throw new ShaderProgramRejectedException(
                $"The backend does not support linked shader calls: backend={_compiler.BackendName} stage={source.Label} hash=0x{source.Hash:X16}.");

        // Both are assigned by the materialization that follows; a failed one throws.
        ResourceSnapshot snapshot = preparation?.Snapshot!;
        ResourceSpecialization specialization = preparation?.Specialization!;
        var captureIndirectImageFailure = _spirvDumpEnabled ? ShaderPermutationDump.CreateFailureCapture(source) : null;
        if (Diagnostics.GpuReadTrace.Enabled)
        {
            Diagnostics.GpuReadTrace.CurrentShader = source.Hash;
            Diagnostics.GpuReadTrace.CurrentStage = source.Label;
        }

        if (preparation is null)
        {
            var gpuWaits = _gpuWaits;
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ResourceMaterialization))
            {
                // Failure capture needs the full walk, so a dump run bypasses the cache.
                ResourceMaterializationFailure materializationFailure;
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                bool materialized;
                MaterializationTally.Outcome outcome;
                if (captureIndirectImageFailure is null && ResourceMaterializer.CanMaterializeFast(materializedPlan))
                {
                    materialized = ResourceMaterializer.MaterializeFast(materializedPlan, inputs, ref snapshot, ref specialization, out materializationFailure,
                        canRefuse, out var readRefused);
                    if (readRefused) return RefuseProgram(out stage, out refused);
                    outcome = ResourceMaterializer.LastFastOutcome;
                }
                else if (Materializations is { } materializations && captureIndirectImageFailure is null)
                {
                    materialized = materializations.Materialize(materializedPlan, inputs, _readResidentGuestBytes, ref snapshot, ref specialization,
                        out materializationFailure);
                    outcome = MaterializationTally.FromCache(materializations.LastOutcome);
                }
                else
                {
                    materialized = ResourceMaterializer.Materialize(materializedPlan, inputs, ref snapshot, ref specialization, out materializationFailure,
                        captureIndirectImageFailure);
                    outcome = MaterializationTally.Outcome.Full;
                }

                if (!materialized &&
                    (materializationFailure is ResourceMaterializationFailure.IncompatibleImageCandidates or ResourceMaterializationFailure.ImageCapacityExceeded
                        or ResourceMaterializationFailure.OversizedImageTable ||
                     materializedPlan.IndirectImages.Count != 0) &&
                    preparation is null && PreferHeapRecords(source, options, entry,
                        materializationFailure is ResourceMaterializationFailure.IncompatibleImageCandidates or ResourceMaterializationFailure.ImageCapacityExceeded or ResourceMaterializationFailure.OversizedImageTable
                            ? "its image table selects more images than a draw can bind"
                            : "its image table cannot be enumerated on the host"))
                {
                    // The table binds every image it can select, and this one either exceeds what a draw may bind or
                    // probes past the guest's mapped records. The heap records of the new plan read their descriptors
                    // at run time instead.
                    outcome = MaterializationTally.Outcome.Full;
                    materialized = ResourceMaterializer.Materialize(materializedPlan = entry.Plan, inputs, ref snapshot, ref specialization,
                        out materializationFailure, captureIndirectImageFailure);
                }

                if (!materialized && materializationFailure is ResourceMaterializationFailure.IncompatibleImageCandidates or ResourceMaterializationFailure.OversizedImageTable &&
                    !entry.Plan.NullIncompatibleImageCandidates)
                {
                    // No heap record serves the table, and an image of another kind cannot share its binding. That image
                    // reads as null, as main read a candidate it could not use, so the operation still runs instead of
                    // being skipped every time the table selects it.
                    Console.Error.WriteLine(
                        $"[GPU][INFO] Shader reads the images of another kind in its image table as null: stage={source.Label} " +
                        $"hash=0x{source.Hash:X16} shader=0x{source.Address:X16}.");
                    materializedPlan = entry.Plan;
                    materializedPlan.NullIncompatibleImageCandidates = true;
                    outcome = MaterializationTally.Outcome.Full;
                    materialized = ResourceMaterializer.Materialize(materializedPlan, inputs, ref snapshot, ref specialization, out materializationFailure,
                        captureIndirectImageFailure);
                }

                // Whoever resolves ahead of the stream leaves a refused read to the serial resolve. Behind that one nobody reads
                // again, so it waits for the GPU's bytes before the guest ends over them.
                if (!materialized && materializationFailure == ResourceMaterializationFailure.Other && !_speculative && !_host.ResolvesAhead)
                {
                    outcome = MaterializationTally.Outcome.Full;
                    materialized = ResourceMaterializer.Materialize(materializedPlan, inputs.WithCleanReader(_host.TryReadBackGuestWord), ref snapshot,
                        ref specialization, out materializationFailure, captureIndirectImageFailure);
                }

                if (materialized && HeapRecordTableImages > 0 && snapshot.Images.Length >= HeapRecordTableImages &&
                    _host.SupportsBindlessHeap &&
                    !entry.Plan.PreferredHeapRecords && !entry.HeapRecordReplanDeclined &&
                    PreferHeapRecords(source, options, entry, $"its image tables bind {snapshot.Images.Length} images at every use"))
                {
                    Interlocked.Increment(ref HeapRecordTableReplans);
                    outcome = MaterializationTally.Outcome.Full;
                    materialized = ResourceMaterializer.Materialize(materializedPlan = entry.Plan, inputs, ref snapshot, ref specialization,
                        out materializationFailure, captureIndirectImageFailure);
                }

                if (materialized && source.Stage != ShaderStage.Compute && snapshot.CompactImageSpecialization is not null &&
                    !entry.Plan.PreferredHeapRecords && !entry.HeapRecordReplanDeclined && IndexedLayoutChanged(entry, specialization) &&
                    PreferHeapRecords(source, options, entry, "its image table layout changes between draws"))
                {
                    outcome = MaterializationTally.Outcome.Full;
                    materialized = ResourceMaterializer.Materialize(materializedPlan = entry.Plan, inputs, ref snapshot, ref specialization,
                        out materializationFailure, captureIndirectImageFailure);
                }

                MaterializationTally.Note(materialized ? outcome : MaterializationTally.Outcome.Failed,
                    System.Diagnostics.Stopwatch.GetTimestamp() - started, materialized ? snapshot : null);
                if (!materialized)
                {
                    if (_speculative)
                    {
                        if (canRefuse) return RefuseProgram(out stage, out refused);
                        throw new GpuCommands.SerialResolveRequiredException("speculative materialization failure");
                    }

                    var message = $"The shader resources could not be materialized: stage={source.Label} hash=0x{source.Hash:X16} shader=0x{source.Address:X16} reason={materializationFailure} trail={ResourceMaterializer.FailureTrail()}.";
                    if (materializationFailure is ResourceMaterializationFailure.IncompatibleImageCandidates or ResourceMaterializationFailure.ImageCapacityExceeded
                        or ResourceMaterializationFailure.OversizedImageTable)
                        throw new ShaderProgramRejectedException(message);
                    // A worker may have been refused a table word still owned by earlier GPU work.
                    if (_host.ResolvesAhead)
                        throw new GpuCommands.SerialResolveRequiredException("resource table unavailable on worker");
                    throw SubmissionScheduler.Fatal(message);
                }
            }

            if (_gpuWaits != gpuWaits) NoteWaitingFrame(entry);
            if (entry.WaitingFrames.Due && entry.DeviceWords is null) MakeDeviceWords(entry, source, options);
        }
        else
        {
            CallDispatchReuses++;
        }

        ulong[] callArguments = [];
        ulong[] callTargets = [];
        (ulong Target, ulong Argument)[]? callRecords = null;
        DeviceAddressRange[]? callRecordRanges = null;
        if (hasShaderCalls)
        {
            ShaderResourcePlan? failedLinkedPlan = null;
            var captureLinkedImages = CompiledShaderDump.ShouldWrite(source.Address, source.Hash);
            var programKey = key ??= KeyFor(source, options);
            lock (_callGate)
            {
                try
                {
                    var caller = entry.Program with { Address = source.Address };
                    // Tables and function code are read like the caller's code: a stale image over reused memory must not hide them.
                    var runtimeRecords = runtimeFallback is not null || (RuntimeCallRecords && !_perRecordCallers.Contains(source.Hash));
                    var library = preparation?.Library ?? (_libraryMemo is { } readMemo
                        ? readMemo.Read(caller, entry.Plan.Memory, snapshot, _readGuestWord, _functions, runtimeRecords, source.UserDataBase,
                            _readResidentGuestBytes)
                        : ShaderCallLibrary.Read(caller, entry.Plan.Memory, snapshot, _readGuestWord, _functions, runtimeRecords,
                            source.UserDataBase, _readResidentGuestBytes));
                    if (runtimeRecords && preparation is null)
                    {
                        if (!_calleeUnions.TryGetValue(programKey, out var union))
                        {
                            var kept = (_callUnionStore ??= ShaderCallUnionStore.Open()).Load(programKey.Stage, programKey.Hash);
                            _keptCallees.Add(programKey, kept);
                            union = kept.ToDictionary(static site => site.Key, static site => new Dictionary<ulong, UnitedCallee>(site.Value));
                            _calleeUnions.Add(programKey, union);
                            if (CalleeTiering)
                            {
                                _calleeTiers.Add(programKey, new ShaderCalleeTiers(kept));
                            }
                        }

                        bool unionChanged;
                        try
                        {
                            library = _libraryMemo is { } uniteMemo
                                ? uniteMemo.Unite(library, caller.Address, union, MaxUnitedCallees, out unionChanged)
                                : library.Unite(caller.Address, union, MaxUnitedCallees, out unionChanged);
                        }
                        catch
                        {
                            // A failed unite may have changed the union, so no earlier scan of it stands.
                            if (_calleeTiers.TryGetValue(programKey, out var failedTiers)) failedTiers.NoteUnionChanged();
                            throw;
                        }

                        if (unionChanged && _calleeTiers.TryGetValue(programKey, out var changedTiers)) changedTiers.NoteUnionChanged();
                        if (runtimeFallback is null && ReuseCallDispatch && captureIndirectImageFailure is null && !captureLinkedImages)
                        {
                            callPreparation = new(programKey, entry, inputs, snapshot, specialization, library);
                        }

                        if (_calleeTiers.TryGetValue(programKey, out var tiers))
                        {
                            if (runtimeFallback is null)
                            {
                                tiers.Observe(library, programKey.Hash, _host);
                                var chosen = tiers.Choose(union, FallbackGeneration(programKey), _host.CallMarkSnapshots);
                                library = _libraryMemo is { } chosenMemo
                                    ? chosenMemo.WithSiteCallees(library, caller.Address, chosen)
                                    : library.WithSiteCallees(caller.Address, chosen);
                            }
                        }
                        else if (runtimeFallback is null && !_runtimeFallbacks.ContainsKey(programKey))
                        {
                            // A caller with no ready program first links the callees an earlier session kept for it, whose pipeline
                            // the linked cache holds, or none, so its dispatches run within seconds instead of being skipped until
                            // the driver has compiled the callees' code.
                            library = _libraryMemo is { } keptMemo
                                ? keptMemo.WithSiteCallees(library, caller.Address, _keptCallees[programKey])
                                : library.WithSiteCallees(caller.Address, _keptCallees[programKey]);
                        }
                    }

                    var linkedKey = (programKey, library.LayoutIdentity);
                    var linked = runtimeFallback;
                    if (linked is null && !_linkedPrograms.TryGetValue(linkedKey, out linked))
                    {
                        var waveSize = source.Stage == ShaderStage.Mesh
                            ? options.MeshInfo!.Geometry.WaveSize : options.ComputeInfo?.WaveSize ?? 32u;
                        if (deferLinking && !captureLinkedImages)
                        {
                            try
                            {
                                linked = TakeDeferredLink(linkedKey, caller, library, source, waveSize, runtimeRecords);
                            }
                            catch (ShaderProgramPendingException) when (runtimeRecords && _runtimeFallbacks.TryGetValue(programKey, out var ready))
                            {
                                return GetOrCompileFallback(source, options, ref pushDataCursor, out stage, deferLinking, ready,
                                    null, library.LayoutIdentity, "link", callPreparation);
                            }
                        }
                        else
                        {
                            linked = LinkProgram(caller, library, source.Stage, source.Hash, source.UserDataBase, (uint)source.UserData.Length,
                                waveSize, captureLinkedImages ? plan => failedLinkedPlan = plan : null, runtimeRecords, runtimeRecords && CalleeTiering,
                                _host.SupportsBindlessHeap, _host.ShaderPrewarm is not null, source.Registered.Frontend, PrefersHeapRecords(source)) ??
                                RefuseRuntimeCallRecords(source.Hash);
                            failedLinkedPlan = null;
                        }

                        _linkedPrograms.Add(linkedKey, linked);
                    }

                    entry = linked;
                    if (runtimeFallback is null && linked.RuntimeCallRecords && _calleeTiers.TryGetValue(programKey, out var linkedTiers))
                    {
                        linkedTiers.LinkedGeneration = linked.Generation;
                    }

                    if (runtimeFallback is null && SkipPendingPassEarly && SkipPendingPass &&
                        linked.RuntimeCallRecords && linked.PendingPipeline is { } earlyPending && linked.Permutations.Count == 1 &&
                        linked.Permutations[0].Handle.Id == earlyPending.Handle.Id &&
                        _runtimeFallbacks.TryGetValue(programKey, out var earlyFallback) && !ReferenceEquals(earlyFallback, linked))
                    {
                        if (RuntimePipelineReady(programKey, linked, earlyPending.Handle, earlyPending.Stage, options, null))
                        {
                            linked.PendingPipeline = null;
                        }
                        // The poll can promote an older compile that finished meanwhile; the fallback it leaves serves.
                        else if (_runtimeFallbacks.TryGetValue(programKey, out var earlyServing) && !ReferenceEquals(earlyServing, linked))
                        {
                            PendingPassSkips++;
                            PendingPassEarlySkips++;
                            return GetOrCompileFallback(source, options, ref pushDataCursor, out stage, deferLinking, earlyServing,
                                linked.Generation, linked.LibraryIdentity, "pipeline", callPreparation);
                        }
                    }

                    callArguments = library.Arguments;
                    if (linked.RuntimeCallRecords)
                    {
                        (callTargets, callRecords, var unservedCopy) = CurrentTargets(linked, library);
                        if (unservedCopy && runtimeFallback is null && _calleeTiers.TryGetValue(programKey, out var unservedTiers))
                        {
                            unservedTiers.NoteUnservedCopy(_host.CallMarkSnapshots);
                        }
                    }
                    else
                    {
                        callTargets = Gen5ShaderCallLinker.CallTargets(library.Calls);
                    }

                    materializedPlan = entry.Plan;
                    if (!linked.RuntimeCallRecords && materializedPlan.Graph.CallArgumentRegisters != 0 &&
                        materializedPlan.Graph.CallArgumentRegisters != library.Arguments.Length * 2)
                        throw new InvalidOperationException("The linked plan reads a different number of call arguments than the tables hold.");
                    var linkedInputs = materializedPlan.Graph.CallArgumentRegisters != 0
                        ? inputs.WithCallArguments(source.UserDataBase, library.Arguments) : inputs;
                    bool linkedMaterialized;
                    if (captureIndirectImageFailure is null && ResourceMaterializer.CanMaterializeFast(materializedPlan))
                        linkedMaterialized = ResourceMaterializer.MaterializeFast(materializedPlan, linkedInputs, ref snapshot, ref specialization, out _);
                    else if (captureIndirectImageFailure is null && Materializations is { } cache)
                        linkedMaterialized = cache.Materialize(materializedPlan, linkedInputs, _readResidentGuestBytes, ref snapshot, ref specialization, out _);
                    else
                        linkedMaterialized = ResourceMaterializer.Materialize(materializedPlan, linkedInputs, ref snapshot, ref specialization);
                    if (!linkedMaterialized && _host.ResolvesAhead)
                        throw new GpuCommands.SerialResolveRequiredException("linked resource table unavailable on worker");
                    if (!linkedMaterialized && !ResourceMaterializer.Materialize(materializedPlan,
                        linkedInputs.WithCleanReader(_host.TryReadBackGuestWord), ref snapshot, ref specialization))
                        throw new InvalidOperationException("The linked shader resources could not be materialized.");
                    if (runtimeFallback is null && linked.PendingPipeline is { } pending && SkipPendingPass &&
                        PendingPermutationServes(linked.Permutations, pending.Handle, pushDataCursor, specialization) &&
                        _runtimeFallbacks.TryGetValue(programKey, out var fallbackBefore) && !ReferenceEquals(fallbackBefore, linked))
                    {
                        if (RuntimePipelineReady(programKey, linked, pending.Handle, pending.Stage, options, null))
                        {
                            linked.PendingPipeline = null;
                        }
                        // The poll can promote an older compile that finished meanwhile; the fallback it leaves serves, as after
                        // the stage step's own poll.
                        else if (_runtimeFallbacks.TryGetValue(programKey, out var servingWhilePending) && !ReferenceEquals(servingWhilePending, linked))
                        {
                            PendingPassSkips++;
                            return GetOrCompileFallback(source, options, ref pushDataCursor, out stage, deferLinking, servingWhilePending,
                                linked.Generation, linked.LibraryIdentity, "pipeline", callPreparation);
                        }
                    }

                    if (linked.RuntimeCallRecords)
                        (callRecords, callRecordRanges) = CallRecordRanges(materializedPlan, callRecords!, callTargets, linkedInputs, source.UserDataBase);
                }
                catch (Exception exception) when (exception is InvalidOperationException or ResourcePlanException)
                {
                    if (failedLinkedPlan is not null) ShaderImageDescriptorDump.Write(source, failedLinkedPlan, inputs);
                    if (CompiledShaderDump.ShouldWrite(source.Address, source.Hash))
                        ShaderCallDump.Write(CompiledShaderDump.GetBasePath(source.Label, source.Address, source.Hash),
                            entry.Program, snapshot, entry.Plan.Memory, _host.TryReadCleanGuestWord, exception as ShaderFunctionReadException);
                    var readState = exception is ShaderFunctionReadException failedRead ? _host.DescribeCleanRead(failedRead.Address) : "";
                    throw new ShaderProgramRejectedException($"The shader call library cannot be linked: hash=0x{source.Hash:X16} error={exception.Message}" +
                        (readState.Length != 0 ? $" read_state: {readState}" : ""));
                }
            }
        }

        _imageDescriptorTrace.Record(source, materializedPlan, snapshot);
        var canRetryReplan = preparation is null && !replanRetry;
        var permutation = CurrentPermutation(entry, materializedPlan, specialization, pushDataCursor);
        if (permutation is null)
        {
            // A ready program serves while this one is prepared; it is never translated again for another specialization.
            if (runtimeFallback is not null)
                throw new ShaderProgramPendingException();
            if (_speculative)
            {
                if (canRefuse || entry.ServedByHostWords) return RefuseProgram(out stage, out refused);
                throw new GpuCommands.SerialResolveRequiredException("speculative permutation compile");
            }
            try
            {
                // Layout, translation and module of a new permutation: the guest clock stands still while the stream waits.
                using var clockHold = GuestClockHold.Scope.Begin();
                permutation = MakePermutation(source, options, entry, materializedPlan, specialization, pushDataCursor, key, sourceWasCached,
                    snapshot, hasShaderCalls, deferLinking);
            }
            catch (ShaderProgramPendingException) when (entry.RuntimeCallRecords)
            {
                var ready = ReadyFallback(key!, entry);
                if (ready is null)
                    throw;
                return GetOrCompileFallback(source, options, ref pushDataCursor, out stage, deferLinking, ready,
                    entry.Generation, entry.LibraryIdentity, "permutation", callPreparation);
            }
        }
        else if (RenderTrace.Enabled && RenderTrace.Pipeline())
        {
            RenderTrace.Write($"ProgramCache hit stage={source.Label} hash=0x{source.Hash:X16} id=0x{permutation.Handle.Id:X16}");
        }

        // A concurrent replan may have replaced the plan that materialized this snapshot. The plan changes only once.
        if (canRetryReplan && (permutation is null || !ReferenceEquals(materializedPlan, entry.Plan)))
        {
            return CompleteProgram(sourceEntry, sourceWasCached, key, source, options, ref pushDataCursor, out stage, deferLinking,
                canRefuse, out refused, runtimeFallback, preparation, replanRetry: true);
        }

        if (permutation is null)
            throw new ShaderProgramPendingException();

        if (ReferenceEquals(permutation.Specialization, specialization))
        {
            Volatile.Write(ref entry.LastPermutation, permutation);
        }

        stage = CreateStageResources(permutation.Program, snapshot, source, options, callArguments, callTargets, callRecords, callRecordRanges);
        if (entry.RuntimeCallRecords)
        {
            lock (_callGate)
            {
                var pipelineReady = RuntimePipelineReady(key!, entry, permutation.Handle, stage, options, runtimeFallback);
                if (runtimeFallback is null)
                {
                    entry.PendingPipeline = pipelineReady ? null : (permutation.Handle, stage);
                }

                if (!pipelineReady)
                {
                    if (runtimeFallback is not null)
                        throw new ShaderProgramPendingException();
                    if (ReadyFallback(key!, entry) is { } ready)
                        return GetOrCompileFallback(source, options, ref pushDataCursor, out stage, deferLinking, ready,
                            entry.Generation, entry.LibraryIdentity, "pipeline", callPreparation);
                }
            }
        }

        if (entry.ServedByHostWords && !permutation.PipelineReady)
        {
            if (permutation.Program.TranslationRejected)
                throw new ShaderProgramRejectedException("the version that reads them itself cannot be translated");
            // The first call starts the compile, for which no dispatch waits.
            permutation.Program.SpareCompile = true;
            if (_speculative || TryComputePipeline is { } tryPipeline && !tryPipeline(permutation.Handle, stage, options.ComputeInfo!))
                return RefuseProgram(out stage, out refused);
            permutation.PipelineReady = true;
            if (_host.ShaderPrewarm?.RecordDeviceWords(source.Hash, source.CodeSize, source.ContinuationAddressOffset) != false)
                Console.Error.WriteLine($"[GPU][INFO] Shader reads its words itself, its host kept waiting for the GPU to write them: hash=0x{source.Hash:X16}.");
        }

        permutation.Bindings.AdvancePushData(ref pushDataCursor);
        if (deferLinking || permutation.Program.ComputeModule is not { } module)
            return permutation.Handle;
        if (module.Value == 0)
            throw new ShaderProgramRejectedException($"The compute shader translation failed: hash=0x{source.Hash:X16}.");
        return permutation.Handle with { Module = module.Value };
    }

    // How often this thread waited for the GPU to write guest memory it reads. Around the reads of a program's words it tells
    // whether its host waited for one.
    [ThreadStatic]
    private static int _gpuWaits;

    internal static int GpuWaits => _gpuWaits;

    internal static void NoteGpuWait() => _gpuWaits++;

    // The host waited for the GPU to write a word of this program, while it bound the program or compared the words of a kept one.
    internal void NoteWaitingFrame(ProgramSourceEntry entry)
    {
        lock (entry) entry.WaitingFrames.Add(_host.GuestFlips);
    }

    // A program whose LDS is in device memory already (physics solvers) grows to several megabytes of code when it also reads
    // its words itself, and its compile takes minutes. Its host keeps reading them.
    private bool KeepsHostWords(ComputeInputInfo info) =>
        SpillsLocalDataShare(info, null, _host.MaxComputeSharedMemoryBytes, _host.ComputeWave64SubgroupNative, _host.ComputeRunsOn32LaneSubgroups(info));

    // The host keeps waiting for the GPU to write words of this program: from now on its shader reads its words itself, as soon
    // as a worker has made that version (ProgramSourceEntry.DeviceWords). It never goes back, and later sessions start with it.
    private void MakeDeviceWords(ProgramSourceEntry entry, ShaderSource source, StageCompileOptions options)
    {
        if (!entry.Plan.CanUseDeviceWords || options.TessellationHull is not null || KeepsHostWords(options.ComputeInfo!)) return;
        lock (GateOf(source.Hash))
        {
            if (entry.DeviceWords is not null) return;
            var heapRecords = entry.Plan.PreferredHeapRecords;
            // The dispatch may change its info once it moves on; planning reads the wave size alone.
            var planned = new StageCompileOptions { ComputeInfo = new ComputeInputInfo { WaveSize = options.ComputeInfo!.WaveSize } };
            if (!options.DeviceRecordCounts) planned = planned.WithoutDeviceRecordCounts();
            entry.DeviceWords = Task.Run(() =>
            {
                ShaderResourcePlan Replan(bool heap) => ExtractPlan(source, planned, entry.Program, null, heap, dumpPlanning: false, deviceWords: true);
                try
                {
                    return entry.WithDeviceWords(Replan(heapRecords), (_, _) => Replan(heap: true));
                }
                catch (ResourcePlanException)
                {
                    return null;
                }
            });
        }
    }

    // An earlier session switched this program to device words, and a version of it that this one needs cannot be made with them. It goes back to the words
    // its host reads, for all its versions; the host can switch it again (MakeDeviceWords). False when it cannot be planned that way either.
    private bool RestoreHostWords(ShaderSource source, StageCompileOptions options, ProgramSourceEntry entry, string reason)
    {
        lock (GateOf(source.Hash))
        {
            if (!entry.Plan.DeviceWords) return true;
            try
            {
                entry.Plan = ExtractPlan(source, options, entry.Program, null, entry.Plan.PreferredHeapRecords, dumpPlanning: false);
            }
            catch (ResourcePlanException)
            {
                return false;
            }

            entry.ClearPermutations();
            Console.Error.WriteLine($"[GPU][WARN] A shader goes back to the words its host reads: hash=0x{source.Hash:X16} reason={reason}");
            return true;
        }
    }

    // The permutation another thread added meanwhile, else one compiled under the program's gate; a deferred translation of a compute
    // program with shader calls leaves the program pending until its worker is done.
    private ProgramPermutation? MakePermutation(ShaderSource source, StageCompileOptions options, ProgramSourceEntry entry,
        ShaderResourcePlan materializedPlan, ResourceSpecialization specialization, uint pushDataCursor, ProgramKey? key, bool sourceWasCached,
        ResourceSnapshot snapshot, bool hasShaderCalls, bool deferLinking)
    {
        lock (GateOf(source.Hash))
        {
            // The specialization belongs to the snapshot's plan. Rematerialize it before compiling against the new plan.
            if (!ReferenceEquals(materializedPlan, entry.Plan))
            {
                return null;
            }

            if (FindPermutation(entry, materializedPlan, specialization, pushDataCursor) is { } found)
            {
                return found;
            }

            var programKey = key ?? KeyFor(source, options);
            ProgramPermutation permutation;
            if (deferLinking && hasShaderCalls && source.Stage == ShaderStage.Compute && !CompiledShaderDump.ShouldWrite(source.Address, source.Hash))
            {
                permutation = TakeDeferredPermutation(source, options, entry, specialization, pushDataCursor, programKey, sourceWasCached, snapshot);
            }
            else
            {
                // The draw waits while its permutation is translated, as it waits for a pipeline compile.
                using var stall = HostCompileStall.Shared.Begin();
                permutation = CompilePermutation(source, options, entry, specialization, pushDataCursor, programKey, sourceWasCached, snapshot,
                    pipelineTranslation: deferLinking && !hasShaderCalls);
            }

            entry.AddPermutation(permutation);
            ShaderCacheCounters.CountPermutation();
            if (RenderTrace.Enabled && RenderTrace.Pipeline())
            {
                RenderTrace.Write($"ProgramCache insert stage={source.Label} hash=0x{source.Hash:X16} id=0x{permutation.Handle.Id:X16} permutation={entry.Permutations.Count - 1}");
            }

            return permutation;
        }
    }

    private ProgramKey KeyFor(ShaderSource source, StageCompileOptions options)
    {
        BuildStaticState(source.Stage, options);
        return BuildProgramKey(source);
    }

    // The components a program's parameter exports write at one location, as an EXP enable mask.
    private static uint ExportedComponents(Gen5ShaderProgram program, uint location) =>
        program.Instructions.Select(instruction => instruction.Control).OfType<Gen5ExportControl>()
            .Where(export => export.Target == 32 + location).Aggregate(0u, (mask, export) => mask | export.EnableMask);

    private static ProgramPermutation? CurrentPermutation(ProgramSourceEntry entry, ShaderResourcePlan plan,
        ResourceSpecialization specialization, uint pushDataCursor) =>
        Volatile.Read(ref entry.LastPermutation) is { } last && ReferenceEquals(last.Plan, plan) &&
            ReferenceEquals(last.Specialization, specialization) && StartsAt(last.Bindings, pushDataCursor)
            ? last
            : FindPermutation(entry, plan, specialization, pushDataCursor);

    private static ProgramPermutation? FindPermutation(ProgramSourceEntry entry, ShaderResourcePlan plan,
        ResourceSpecialization specialization, uint pushDataCursor)
    {
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramPermutationLookup))
        {
            foreach (var candidate in entry.Permutations)
            {
                if (ReferenceEquals(candidate.Plan, plan) && Selects(candidate, pushDataCursor, specialization))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private ProgramSourceEntry? ReadyFallback(ProgramKey key, ProgramSourceEntry entry)
    {
        lock (_callGate)
        {
            return _runtimeFallbacks.TryGetValue(key, out var ready) && !ReferenceEquals(ready, entry) ? ready : null;
        }
    }

    // A recursive GetOrCompileCore that serves a ready program; its stage names the fallback (CompileFallback).
    private ShaderProgram GetOrCompileFallback(ShaderSource source, StageCompileOptions options, ref uint pushDataCursor,
        out ShaderStageResources stage, bool deferLinking, ProgramSourceEntry fallback,
        long? requestedGeneration, string requestedLibrary, string reason, CallDispatchPreparation? preparation)
    {
        var handle = GetOrCompileCore(source, options, ref pushDataCursor, out stage, deferLinking, fallback, preparation);
        var selection = new LinkedCompileFallback(source.Hash, requestedGeneration, fallback.Generation,
            requestedLibrary, fallback.LibraryIdentity, reason);
        stage = stage with { CompileFallback = selection };
        return handle;
    }

    // The key of the entry the static state was just built for.
    private ProgramKey BuildProgramKey(ShaderSource source) =>
        new(source.Stage, source.Hash, (uint)source.UserData.Length, source.CodeSize,
            source.ContinuationAddressOffset, StaticState.ToArray());

    private ResourceRuntimeInputs InputsFor(ShaderResourcePlan plan, ShaderSource source, StageCompileOptions options)
    {
        // The readers belong to this cache. A graphics binding has no dispatch state and holds the
        // original user-data array, so its contents and guest descriptor memory are still read live.
        ref var last = ref (source.Stage == ShaderStage.Pixel ? ref _pixelInputs : ref _preRasterInputs);
        bool keep = source.Stage != ShaderStage.Compute && !SharpEmu.Libs.Gpu.Images.ImageClearTrace.Enabled;
        if (keep && Volatile.Read(ref last) is { } previous && ReferenceEquals(previous.OriginPlan, plan) &&
            previous.ShaderBase == source.Address && ReferenceEquals(previous.UserData, source.UserData))
            return previous;

        var inputs = new ResourceRuntimeInputs
        {
            OriginPlan = plan, UserData = source.UserData, ShaderBase = source.Address,
            ReadMemory = _readGuestWord, PrepareWordReads = _prepareGuestWordReads, ReadCleanMemory = _readCleanGuestWord,
            ReadResidentMemory = _prefetchResidentGuestBytes, IsRangeMapped = _isRangeMapped,
            ComputeState = ComputeStateOf(source, options), ProveReads = _proveReads,
            TraceImageCandidate = SharpEmu.Libs.Gpu.Images.ImageClearTrace.Enabled ? TraceCandidates(source.Hash) : null,
        };
        if (keep) Volatile.Write(ref last, inputs);
        return inputs;
    }

    private Action<uint, uint, ulong, ulong, ReadOnlyMemory<uint>> TraceCandidates(ulong hash) =>
        (descriptorSource, candidateKey, heap, address, words) =>
            _imageDescriptorTrace.RecordCandidate(hash, descriptorSource, candidateKey, heap, address, words.Span);

    // The compute selector state of a compute stage's inputs, with the dispatch its record counts are proven against.
    private static ComputeSelectorState? ComputeStateOf(ShaderSource source, StageCompileOptions options) =>
        source.Stage == ShaderStage.Compute && options.ComputeInfo is { } computeState
            ? new ComputeSelectorState(computeState.WaveSize, Math.Max(computeState.ThreadsX, 1),
                Math.Max(computeState.ThreadsY, 1), Math.Max(computeState.ThreadsZ, 1), computeState.DispatchThreadDimensions,
                computeState.LocalDataShareDwords, computeState.ThreadIdCount)
            {
                Dispatch = options.ComputeDispatch,
                DeviceCountProof = DeviceRecordCountPlan.Enabled,
            }
            : null;

    // With runtimeRecords, a program whose callees cannot read their records at run time is refused (null), and its caller
    // links a copy per record from then on (RefuseRuntimeCallRecords).
    private ProgramSourceEntry? LinkProgram(Gen5ShaderProgram caller, ShaderCallLibrary library, ShaderStage stage, ulong hash,
        uint userDataBase, uint userDataCount, uint waveSize, Action<ShaderResourcePlan>? beforeResourceTracking, bool runtimeRecords = false,
        bool callMarks = false, bool bindlessHeap = false, bool capturePrewarm = false, IShaderFrontend? frontend = null,
        bool preferHeapRecords = false)
    {
        Gen5ShaderProgram program;
        ShaderResourcePlan plan;
        Func<ShaderSource, StageCompileOptions, ShaderResourcePlan> replan;
        try
        {
            program = runtimeRecords
                ? ShaderCallLibrary.LinkLeavingOutUnlinkable(caller, ref library, failure => ReportLeftOutCallee(hash, failure))
                : Gen5ShaderCallLinker.Link(caller, library.Calls, runtimeRecords);
            var linkedProgram = program;
            ShaderResourcePlan Extract(bool heapRecords, Action<ShaderResourcePlan>? beforeTracking) =>
                ShaderResourcePlan.Extract(linkedProgram, stage, hash, userDataBase, userDataCount,
                    beforeResourceTracking: beforeTracking, waveSize: waveSize, bindlessNullDescriptors: BindlessNullDescriptors,
                    bindlessHeap: bindlessHeap, callRecords: runtimeRecords, callMarks: callMarks,
                    normalizeBufferDescriptor: frontend?.NormalizeBufferDescriptor,
                    hostBoundsConstants: frontend is { HostBoundsConstants: true },
                    decodeAdditionalBufferFormat: frontend?.DecodeAdditionalBufferFormat,
                    normalizeImageDescriptor: ImageNormalizer(frontend),
                    imageNormalizationVersion: frontend?.ImageNormalizationVersion,
                    preferHeapRecords: heapRecords, specializeSampledImageDimension: frontend?.SpecializeSampledImageDimension,
                    samplerSelectedImageViews: frontend?.SamplerSelectedImageViews == true);
            replan = (_, _) => Extract(heapRecords: true, beforeTracking: null);
            try
            {
                plan = Extract(preferHeapRecords, beforeResourceTracking);
            }
            catch (ResourcePlanException) when (preferHeapRecords)
            {
                // Only the heap attempt falls back, as CreateEntry's does; the plan without it refuses call records as before.
                plan = Extract(heapRecords: false, beforeResourceTracking);
            }
        }
        catch (Exception exception) when (runtimeRecords && exception is InvalidOperationException or ResourcePlanException)
        {
            Console.Error.WriteLine($"[GPU][WARN][LINKED_PROGRAM] Run-time call records refused, the caller links a copy per record: " +
                $"hash=0x{hash:X16} error={exception.Message}");
            return null;
        }

        ulong[] callTargets = runtimeRecords ? Gen5ShaderCallLinker.CallTargets(program) : [];
        return new ProgramSourceEntry { Program = program, Plan = plan, ReplanWithHeapRecords = replan, RuntimeCallRecords = runtimeRecords,
            CallTargets = callTargets,
            CallTargetCodes = [.. callTargets.Select(address => library.CodeHashes[address])],
            RuntimeCallees = runtimeRecords ? library.SiteCallees() : null,
            LinkedPrewarm = capturePrewarm && stage == ShaderStage.Compute
                ? LinkedShaderPrewarm.Capture(library, runtimeRecords, callMarks, bindlessHeap) : null,
            Generation = Interlocked.Increment(ref _linkGenerations),
            LibraryIdentity = library.LayoutIdentity,
            HasShaderCalls = program.Instructions.Any(instruction => instruction.Opcode == "SSwappcB64"),
            HasBitwiseExclusiveOr = program.Instructions.Any(instruction => instruction.Opcode.Contains("Xor", StringComparison.Ordinal)) };
    }

    private static int _leftOutCalleeReports;

    private static void ReportLeftOutCallee(ulong hash, ShaderCallLinkException failure)
    {
        if (Interlocked.Increment(ref _leftOutCalleeReports) <= 16)
        {
            Console.Error.WriteLine($"[GPU][WARN][LINKED_PROGRAM] A callee cannot be linked and is left out; its calls return at once: " +
                $"hash=0x{hash:X16} {failure.Message}");
        }
    }

    // The program linked for linkedKey once its worker is done; until then the program is pending. A finished link of
    // the program's earlier layout is kept, as the game can return to that table, and a failed one is rejected as a
    // link on the command stream would be.
    // The buffers each record's callee computes a V# for from its argument; the host resolves the rest (PrepareCallRecords).
    // The memory each record's callee reads through its buffers, and the records left: a record whose buffer descriptor
    // describes no buffer is left out, so its call returns at once instead of reading through it.
    private static ((ulong Target, ulong Argument)[] Records, DeviceAddressRange[] Ranges) CallRecordRanges(ShaderResourcePlan plan,
        (ulong Target, ulong Argument)[] records, ulong[] callTargets, ResourceRuntimeInputs inputs, uint userDataBase)
    {
        if (!plan.CallRecordCallees.Any(static callee => callee.BufferWords.Length != 0))
        {
            return (records, []);
        }

        var slotOf = new Dictionary<ulong, int>(callTargets.Length);
        for (var slot = 0; slot < callTargets.Length; slot++)
        {
            slotOf.TryAdd(callTargets[slot], slot);
        }

        var ranges = new List<DeviceAddressRange>();
        var kept = new List<(ulong Target, ulong Argument)>(records.Length);
        foreach (var record in records)
        {
            var first = ranges.Count;
            if (slotOf.TryGetValue(record.Target, out var slot) &&
                (!CallRecordPlanner.AddRecordRanges(plan, slot, record.Argument, inputs, userDataBase, ranges) ||
                 ranges.Skip(first).Any(static range =>
                     ClassifyRecordBuffer(range.Base, range.Size, range.Written) == RecordBuffer.LeaveRecordOut)))
            {
                ranges.RemoveRange(first, ranges.Count - first);
                if (_invalidRecordReports++ < 8)
                {
                    Console.Error.WriteLine($"[GPU][WARN][LINKED_PROGRAM] A call record's buffer describes no buffer; its call returns at once: " +
                        $"hash=0x{plan.Hash:X16} target=0x{record.Target:X} argument=0x{record.Argument:X}.");
                }

                continue;
            }

            for (var index = ranges.Count - 1; index >= first; index--)
            {
                if (ClassifyRecordBuffer(ranges[index].Base, ranges[index].Size, ranges[index].Written) != RecordBuffer.Resident)
                {
                    ranges.RemoveAt(index);
                }
            }

            kept.Add(record);
        }

        return (kept.Count == records.Length ? records : [.. kept], [.. ranges]);
    }

    private static int _invalidRecordReports;

    // A record names a buffer of at most 4 GiB inside the address space the device-address cache maps (PageOwnerTable). Other
    // words in its place (material constants, say, on a record whose callee does not read the buffer) describe no buffer.
    internal static bool DescribesRecordBuffer(ulong address, ulong size) =>
        size <= 1UL << 32 && address < Buffers.PageOwnerTable.AddressSpaceSize &&
        size <= Buffers.PageOwnerTable.AddressSpaceSize - address;

    internal enum RecordBuffer
    {
        Resident,
        NotResident,
        LeaveRecordOut,
    }

    // What a buffer a callee reads through its record's argument needs at a dispatch. A buffer is made resident. Words that
    // describe no buffer are not, and a read through them returns zeros, as through any page the cache does not hold; when the
    // callee writes the buffer, its record is left out instead (its call returns at once), so no store lands through them.
    internal static RecordBuffer ClassifyRecordBuffer(ulong address, ulong size, bool written) =>
        address == 0 || size == 0 ? RecordBuffer.NotResident
        : DescribesRecordBuffer(address, size) ? RecordBuffer.Resident
        : written ? RecordBuffer.LeaveRecordOut
        : RecordBuffer.NotResident;

    // Whether a runtime-record program's pipeline is ready for this compute dispatch; its compile starts or is polled here, and a
    // ready program becomes the caller's fallback. Without a pipeline host every pipeline counts as ready.
    private bool RuntimePipelineReady(ProgramKey key, ProgramSourceEntry entry, ShaderProgram handle, ShaderStageResources stage,
        StageCompileOptions options, ProgramSourceEntry? runtimeFallback)
    {
        if (TryComputePipeline is not { } tryPipeline || options.ComputeInfo is not { } input)
        {
            return true;
        }

        if (runtimeFallback is not null)
        {
            return tryPipeline(handle, stage, input);
        }

        // Older programs whose compile finished meanwhile serve while this one compiles.
        _runtimeCompiles.TryGetValue(key, out var compiles);
        if (compiles is not null)
        {
            for (var index = compiles.Count - 1; index >= 0; index--)
            {
                var (older, olderHandle, olderStage) = compiles[index];
                if (ReferenceEquals(older, entry))
                {
                    continue;
                }

                if (FallbackGeneration(key) >= older.Generation)
                {
                    compiles.RemoveAt(index);
                }
                else if (tryPipeline(olderHandle, olderStage, input))
                {
                    PromoteRuntimeFallback(key, older);
                    compiles.RemoveAt(index);
                }
            }
        }

        if (tryPipeline(handle, stage, input))
        {
            PromoteRuntimeFallback(key, entry);
            compiles?.RemoveAll(compile => ReferenceEquals(compile.Entry, entry));
            return true;
        }

        if (compiles is null)
        {
            compiles = [];
            _runtimeCompiles.Add(key, compiles);
        }

        if (!compiles.Any(compile => ReferenceEquals(compile.Entry, entry) && compile.Handle.Id == handle.Id))
        {
            compiles.Add((entry, handle, stage));
            if (compiles.Count > 4)
            {
                compiles.RemoveAt(0);
            }
        }

        return false;
    }

    private long FallbackGeneration(ProgramKey key) => _runtimeFallbacks.TryGetValue(key, out var ready) ? ready.Generation : -1;

    // A newer program than the caller's fallback becomes it.
    private void PromoteRuntimeFallback(ProgramKey key, ProgramSourceEntry entry)
    {
        if (FallbackGeneration(key) >= entry.Generation)
        {
            return;
        }

        _runtimeFallbacks[key] = entry;
        if (entry.CallTargets.Length != 0 && entry.RuntimeCallees is { } callees)
        {
            (_callUnionStore ??= ShaderCallUnionStore.Open()).Save(key.Stage, key.Hash, callees);
        }
    }

    // The address each callee slot of a runtime-record program serves at this dispatch, and the records it serves. A slot serves
    // the address it was linked with while that address holds the code linked for it, else an address the tables name with
    // that code at one of the slot's sites (the game loaded the function elsewhere, as it does in another session), else none
    // (ulong.MaxValue matches no call). A record no slot serves returns at once and never runs the code that used to be at
    // its address. UnservedCopy is whether the tables name code the program holds at an address no slot serves.
    private static (ulong[] Targets, (ulong Target, ulong Argument)[] Records, bool UnservedCopy) CurrentTargets(ProgramSourceEntry program,
        ShaderCallLibrary library)
    {
        const ulong NoTarget = ulong.MaxValue;
        var targets = new ulong[program.CallTargets.Length];
        var served = new HashSet<ulong>();
        var unserved = false;
        for (var slot = 0; slot < targets.Length; slot++)
        {
            var address = program.CallTargets[slot];
            var same = slot < program.CallTargetCodes.Length && library.CurrentCodeHashes.TryGetValue(address, out var code) &&
                code.AsSpan().SequenceEqual(program.CallTargetCodes[slot]);
            targets[slot] = same && served.Add(address) ? address : NoTarget;
            unserved |= targets[slot] == NoTarget;
        }

        if (unserved)
        {
            var slotSites = new Dictionary<ulong, HashSet<uint>>();
            foreach (var (pc, callees) in program.RuntimeCallees ?? [])
            {
                foreach (var callee in callees)
                {
                    if (!slotSites.TryGetValue(callee.Target.Address, out var sites))
                    {
                        slotSites.Add(callee.Target.Address, sites = []);
                    }

                    sites.Add(pc);
                }
            }

            var byCode = new Dictionary<string, List<ulong>>();
            foreach (var (address, code) in library.CurrentCodeHashes)
            {
                if (!served.Contains(address))
                {
                    var key = ShaderCallLibrary.CodeKey(code);
                    if (!byCode.TryGetValue(key, out var addresses))
                    {
                        byCode.Add(key, addresses = []);
                    }

                    addresses.Add(address);
                }
            }

            for (var slot = 0; slot < targets.Length; slot++)
            {
                if (targets[slot] != NoTarget || slot >= program.CallTargetCodes.Length ||
                    !byCode.TryGetValue(ShaderCallLibrary.CodeKey(program.CallTargetCodes[slot]), out var candidates))
                {
                    continue;
                }

                var sites = slotSites.GetValueOrDefault(program.CallTargets[slot]) ?? [];
                var best = NoTarget;
                var bestSites = 0;
                foreach (var candidate in candidates)
                {
                    var shared = served.Contains(candidate) || !library.CurrentSites.TryGetValue(candidate, out var namedAt)
                        ? 0 : namedAt.Count(sites.Contains);
                    if (shared > bestSites)
                    {
                        (best, bestSites) = (candidate, shared);
                    }
                }

                if (best != NoTarget)
                {
                    targets[slot] = best;
                    served.Add(best);
                }
            }
        }

        var codes = program.CallTargetCodes.Select(ShaderCallLibrary.CodeKey).ToHashSet();
        var unservedCopy = library.CurrentCodeHashes.Any(named =>
            !served.Contains(named.Key) && codes.Contains(ShaderCallLibrary.CodeKey(named.Value)));
        return (targets, [.. library.Records.Where(record => served.Contains(record.Target))], unservedCopy);
    }

    // A caller whose callees cannot read their records at run time skips this dispatch and links a copy per record next.
    private ProgramSourceEntry RefuseRuntimeCallRecords(ulong hash)
    {
        _perRecordCallers.Add(hash);
        throw new ShaderProgramPendingException();
    }

    private ProgramSourceEntry TakeDeferredLink((ProgramKey Key, string Library) linkedKey, Gen5ShaderProgram caller,
        ShaderCallLibrary library, ShaderSource source, uint waveSize, bool runtimeRecords)
    {
        if (_pendingLinks.TryGetValue(source.Hash, out var pending))
        {
            if (!pending.Link.IsCompleted)
            {
                throw new ShaderProgramPendingException();
            }

            _pendingLinks.Remove(source.Hash);
            var linked = pending.Link.GetAwaiter().GetResult() ?? RefuseRuntimeCallRecords(source.Hash);
            if (pending.LinkedKey.Equals(linkedKey))
            {
                return linked;
            }

            _linkedPrograms.TryAdd(pending.LinkedKey, linked);
        }

        var (stage, hash, userDataBase, userDataCount) = (source.Stage, source.Hash, source.UserDataBase, (uint)source.UserData.Length);
        var callMarks = runtimeRecords && CalleeTiering;
        var bindlessHeap = _host.SupportsBindlessHeap;
        var capturePrewarm = _host.ShaderPrewarm is not null;
        var frontend = source.Registered.Frontend;
        var preferHeapRecords = PrefersHeapRecords(source);
        _pendingLinks.Add(source.Hash, (linkedKey, Task.Run(() =>
            LinkProgram(caller, library, stage, hash, userDataBase, userDataCount, waveSize, null, runtimeRecords, callMarks, bindlessHeap,
                capturePrewarm, frontend, preferHeapRecords))));
        throw new ShaderProgramPendingException();
    }

    private static ShaderStageResources CreateStageResources(
        ShaderProgramInfo program, ResourceSnapshot snapshot, ShaderSource source, StageCompileOptions options, ulong[] callArguments,
        ulong[] callTargets, (ulong Target, ulong Argument)[]? callRecords, DeviceAddressRange[]? callRecordRanges)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramResourceAssembly);
        return new(program, snapshot, source.Address)
        {
            CallArguments = callArguments,
            CallTargets = callTargets,
            CallRecords = callRecords,
            CallRecordRanges = callRecordRanges,
            ThreadLimits = source.Stage == ShaderStage.Compute &&
                options.ComputeInfo is { DispatchThreadDimensions: true, IndirectThreadCounts: false } compute
                ? new DispatchThreadLimits(compute.DispatchThreadsX, compute.DispatchThreadsY, compute.DispatchThreadsZ)
                : null,
            GpuThreadLimits = source.Stage == ShaderStage.Compute && options.ComputeInfo is { IndirectThreadCounts: true },
        };
    }

    // Marks the static state of a pixel program translated to shade once per pixel (mixed attachment samples).
    private const uint PerPixelSampleInputsIdentity = 0x5050534Du;
    private const uint SampleZeroIdentity = 0x535A4C30u;
    private const uint LastProvokingVertexIdentity = 0x50564C31u;

    private static void BuildStaticState(ShaderStage stage, StageCompileOptions options) => BuildStaticState(stage, options, StaticState);

    // Into a list of the caller's: the prewarm builds its own.
    private static void BuildStaticState(ShaderStage stage, StageCompileOptions options, List<uint> state)
    {
        switch (stage)
        {
            case ShaderStage.Vertex:
            case ShaderStage.TessellationEvaluation:
                StageStaticKey.Build(options.VertexInfo ?? throw new ArgumentException("The vertex lookup has no vertex input info."), options.RequiredVertexOutputCount, state);
                if (options.PackedParameterMask != 0) state.Add(options.PackedParameterMask);
                if (options.PositionClipPlaneCount != 0)
                {
                    state.Add(0x50434C50);
                    state.Add(options.PositionClipPlaneCount);
                }
                break;
            case ShaderStage.Pixel:
                StageStaticKey.Build(options.PixelInfo ?? throw new ArgumentException("The pixel lookup has no pixel input info."), state);
                foreach (var output in options.PixelOutputs)
                {
                    state.Add(output.GuestSlot);
                    state.Add(output.HostLocation);
                    state.Add(output.ExportTarget);
                    state.Add(output.Index);
                    state.Add(output.DualSourceAlpha ? 1u : 0u);
                    state.Add((uint)output.ObjectId);
                }
                if (options.PixelPerPixelSampleInputs) state.Add(PerPixelSampleInputsIdentity);
                if (options.PixelSampleZeroState != 0)
                {
                    state.Add(SampleZeroIdentity);
                    state.Add((uint)options.PixelSampleZeroState);
                    state.Add((uint)(options.PixelSampleZeroState >> 32));
                }
                if (options.PixelProvokingVertexLast) state.Add(LastProvokingVertexIdentity);
                break;
            case ShaderStage.Mesh:
                StageStaticKey.Build(options.MeshInfo ?? throw new ArgumentException("The mesh lookup has no mesh input info."), options.RequiredVertexOutputCount, state);
                state.Add(options.MeshOutputLocationMask.HasValue ? 1u : 0u);
                state.Add(options.MeshOutputLocationMask.GetValueOrDefault());
                if (options.PackedParameterMask != 0) state.Add(options.PackedParameterMask);
                break;
            default:
                StageStaticKey.Build(options.ComputeInfo ?? throw new ArgumentException("The compute lookup has no compute input info."), state);
                if (ScalarDataReadPolicy.Enabled) state.Add(ScalarDataReadPolicy.CacheIdentity);
                if (DeviceRecordCountPlan.Enabled && options.DeviceRecordCounts) state.Add(DeviceRecordCountPlan.CacheIdentity);
                break;
        }

        if (options.Tessellation is { } tessellation)
        {
            state.Add((uint)tessellation.Domain);
            state.Add((uint)tessellation.Spacing);
            state.Add(tessellation.PointMode ? 1u : 0);
            state.Add(tessellation.Clockwise ? 1u : 0);
        }

        if (options.TessellationHull is { } hull)
        {
            state.Add(hull.InputControlPoints);
            state.Add(hull.OutputControlPoints);
            state.Add(hull.PatchesPerGroup);
            state.Add(hull.HullEntryPc);
        }
    }

    private ShaderResourcePlan ExtractPlan(ShaderSource source, StageCompileOptions options, Gen5ShaderProgram program,
        EmbeddedVertexFetchPlan? fetch, bool preferHeapRecords, bool dumpPlanning, bool deviceWords = false)
    {
        var plan = ShaderResourcePlan.Extract(program, source.Stage, source.Hash, source.UserDataBase, (uint)source.UserData.Length,
            fetch?.Loads.Select(load => load.Pc).ToHashSet(),
            beforeResourceTracking: dumpPlanning ? resourcePlan => ShaderPlanningDump.WriteGraph(source, resourcePlan) : null,
            // Resource planning must use the guest wave size of shader compilation.
            waveSize: source.Stage switch
            {
                ShaderStage.Mesh => options.MeshInfo!.Geometry.WaveSize,
                ShaderStage.Compute => options.ComputeInfo?.WaveSize ?? 64u,
                _ => 32u,
            }, dynamicUserData: options.VertexInfo?.StartInstanceUserData ?? -1,
            bindlessNullDescriptors: BindlessNullDescriptors, bindlessHeap: _host.SupportsBindlessHeap,
            stableImageLimits: StableImageLimits(_host, source.Stage),
            deviceRecordCounts: DeviceRecordCountPlan.Enabled && options.DeviceRecordCounts,
            normalizeBufferDescriptor: source.Registered.Frontend?.NormalizeBufferDescriptor,
            hostBoundsConstants: source.Registered.Frontend is { HostBoundsConstants: true },
            decodeAdditionalBufferFormat: source.Registered.Frontend?.DecodeAdditionalBufferFormat,
            normalizeImageDescriptor: ImageNormalizer(source.Registered.Frontend),
            imageNormalizationVersion: source.Registered.Frontend?.ImageNormalizationVersion,
            preferHeapRecords: preferHeapRecords, deviceWords: deviceWords,
            specializeSampledImageDimension: source.Registered.Frontend?.SpecializeSampledImageDimension,
            samplerSelectedImageViews: source.Registered.Frontend?.SamplerSelectedImageViews == true);
        // An image table too large to enumerate is replanned with heap records (see PreferHeapRecords) before it reads as null.
        plan.ReplanOversizedImageTables = _host.SupportsBindlessHeap;
        plan.ReleaseAccesses();
        return plan;
    }

    // Whether this draw's indexed image layout differs from the first one the program used; the first draw records its own.
    private static bool IndexedLayoutChanged(ProgramSourceEntry entry, ResourceSpecialization specialization)
    {
        var layout = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(specialization.Images);
        if (Volatile.Read(ref entry.IndexedImageLayout) is { } first) return !first.AsSpan().SequenceEqual(layout);
        Interlocked.CompareExchange(ref entry.IndexedImageLayout, layout.ToArray(), null);
        return false;
    }

    // The programs that outgrew their image bindings, for a start without a prewarm list.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte>? _heapPrograms;

    private static string HeapKey(ShaderSource source) =>
        $"{(byte)source.Stage:X2}{source.Hash:X16}{source.CodeSize:X8}{source.ContinuationAddressOffset:X16}{source.UserDataBase:X8}{source.UserData.Length:X8}";

    private bool PrefersHeapRecords(ShaderSource source) =>
        _host.SupportsBindlessHeap && (_host.ShaderPrewarm?.PrefersHeapRecords(source.Hash, source.CodeSize, source.ContinuationAddressOffset)
            ?? _heapPrograms?.ContainsKey(HeapKey(source)) == true);

    private void RememberHeapRecords(ShaderSource source)
    {
        if (_heapPrograms is null || _host.HeapRecordPath is not { } path) return;
        var key = HeapKey(source);
        if (!_heapPrograms.TryAdd(key, 0)) return;
        try
        {
            new FileInfo(path).Directory?.Create();
            // Another program's thread may append now, and the file opens for one writer at a time.
            lock (_heapPrograms) File.AppendAllText(path, key + "\n");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // An indirect image table binds every image it can select, and this program's selects more than a draw may bind. Plans
    // it again so the sampled images the bindless heap can serve are heap records, read at run time through descriptor set 1,
    // instead of table candidates. Only a program that gains a heap record changes; the permutations compiled from the old
    // plan belong to a layout no draw can use again. Returns whether the plan was replaced, by this thread or another.
    private bool PreferHeapRecords(ShaderSource source, StageCompileOptions options, ProgramSourceEntry entry,
        string reason = "its image table selects more images than a draw can bind")
    {
        if (!_host.SupportsBindlessHeap)
        {
            return false;
        }

        lock (GateOf(source.Hash))
        {
            if (entry.Plan.PreferredHeapRecords)
            {
                // Another thread replanned this program meanwhile; the caller materializes with its plan.
                return true;
            }

            ShaderResourcePlan plan;
            try
            {
                if (entry.ReplanWithHeapRecords is not { } replan)
                {
                    entry.HeapRecordReplanDeclined = true;
                    return false;
                }

                plan = replan(source, options);
            }
            catch (ResourcePlanException)
            {
                entry.HeapRecordReplanDeclined = true;
                return false;
            }

            if (!plan.Info.UsesBindlessHeap || plan.HeapRecords.Count <= entry.Plan.HeapRecords.Count)
            {
                entry.HeapRecordReplanDeclined = true;
                return false;
            }

            Console.Error.WriteLine(
                $"[GPU][INFO] Shader reads its image descriptors from the bindless heap at run time: stage={source.Label} hash=0x{source.Hash:X16} " +
                $"shader=0x{source.Address:X16} ({reason}).");
            RememberHeapRecords(source);
            entry.Plan = plan;
            entry.ClearPermutations();
            return true;
        }
    }

    private PreparedComputeProgram? TakePrepared(ShaderSource source, StageCompileOptions options, bool preferHeapRecords) =>
        source.Stage == ShaderStage.Compute && source.Registered.Frontend is null && options.TessellationHull is null &&
        _host.ShaderPrewarm is { } prewarm
            ? prewarm.Prepared.Take(KeyFor(source, options), source.UserDataBase, preferHeapRecords)
            : null;

    private ProgramSourceEntry CreateEntry(ShaderSource source, StageCompileOptions options)
    {
        using var planningScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramPlanning);
        var program = Decode(source);
        if (options.TessellationHull is not null && source.Registered.Frontend is null)
        {
            program = program.FusedContinuationPc is null
                ? Gen5TessellationLowering.PrepareCombinedHull(program)
                : Gen5TessellationLowering.PrepareMergedHull(program,
                    checked(source.UserDataBase + (uint)source.UserData.Length - 2));
        }

        var dumpPlanning = CompiledShaderDump.ShouldWrite(source.Address, source.Hash);
        if (dumpPlanning) ShaderPlanningDump.WriteInput(source, program);
        EmbeddedVertexFetchPlan? fetch = null;
        ShaderVertexInput[] vertexInputs = [];
        if (source.Stage == ShaderStage.Vertex && options.VertexInfo is { FetchEmbedded: true } vertexInfo)
        {
            (fetch, vertexInputs, program) = PrepareEmbeddedFetch(program, vertexInfo, source.UserDataBase,
                (uint)source.UserData.Length, source.Hash, source.Address);
        }

        var preferHeapRecords = PrefersHeapRecords(source);
        // A program a session switched to device words (MakeDeviceWords) is planned so from the start, as its prewarm is.
        var deviceWords = source.Stage == ShaderStage.Compute &&
            _host.ShaderPrewarm?.UsesDeviceWords(source.Hash, source.CodeSize, source.ContinuationAddressOffset) == true &&
            !KeepsHostWords(options.ComputeInfo!);
        var prepared = dumpPlanning ? null : TakePrepared(source, options, preferHeapRecords);
        ShaderResourcePlan plan;
        try
        {
            try
            {
                if (prepared is not null)
                {
                    program = prepared.Program;
                    plan = prepared.Plan;
                    plan.ReplanOversizedImageTables = _host.SupportsBindlessHeap;
                }
                else
                {
                    plan = ExtractPlan(source, options, program, fetch, preferHeapRecords, dumpPlanning, deviceWords);
                }
            }
            catch (ResourcePlanException) when (preferHeapRecords || deviceWords)
            {
                // The choice of an earlier session may not fit this use of the program.
                plan = ExtractPlan(source, options, program, fetch, preferHeapRecords: false, dumpPlanning, deviceWords: false);
            }
        }
        catch (ResourcePlanException exception)
        {
            if (dumpPlanning) ShaderPlanningDump.WriteFailure(source, exception.Message);
            throw new ShaderProgramRejectedException($"The shader resource plan is invalid: stage={source.Label} hash=0x{source.Hash:X16} shader=0x{source.Address:X16} error={exception.Message}.");
        }

        if (plan.NullBindlessDescriptorPcs.Count != 0)
        {
            Console.Error.WriteLine(
                $"[GPU][WARN] Bindless descriptors read as null: stage={source.Label} hash=0x{source.Hash:X16} shader=0x{source.Address:X16} " +
                $"pcs={string.Join(',', plan.NullBindlessDescriptorPcs.Select(pc => $"0x{pc:X}"))}");
        }

        var exclusiveOr = false;
        foreach (var instruction in program.Instructions)
        {
            exclusiveOr |= instruction.Opcode.Contains("Xor", StringComparison.Ordinal);
        }

        ProgramSourceEntry entry = null!;
        return entry = new ProgramSourceEntry
        {
            Plan = plan,
            ReplanWithHeapRecords = (replanSource, replanOptions) =>
                ExtractPlan(replanSource, replanOptions, program, fetch, preferHeapRecords: true, dumpPlanning: false, entry.Plan.DeviceWords),
            Program = program,
            Prepared = prepared,
            HasBitwiseExclusiveOr = exclusiveOr,
            HasShaderCalls = program.Instructions.Any(instruction => instruction.Opcode == "SSwappcB64"),
            ConstantFill = source.Stage == ShaderStage.Compute ? ConstantFillDetector.Detect(program) : null,
            BoundedFill = source.Stage == ShaderStage.Compute ? BoundedFillDetector.Detect(program) : null,
            HtileMaskShader = source.Stage == ShaderStage.Compute && source.Registered.Frontend is null ? HtileMaskShader.Detect(program) : null,
            BoundedCopy = source.Stage == ShaderStage.Compute ? BoundedFillDetector.DetectCopy(program, source.Hash) : null,
            HtileMaskedFill = source.Stage == ShaderStage.Compute ? HtileMaskedFillDetector.Detect(program) : null,
            StoresUniformValues = source.Stage == ShaderStage.Compute && GuardedStoreDetector.StoresOnlyUniformValues(program),
            EmbeddedFetch = fetch,
            VertexInputs = vertexInputs,
        };
    }

    // The embedded vertex fetch of a vertex program: its plan, the fixed-function inputs it becomes, and the program
    // without the table loads they replace. The graphics prewarm prepares a recorded program the same way.
    private static (EmbeddedVertexFetchPlan Fetch, ShaderVertexInput[] Inputs, Gen5ShaderProgram Program) PrepareEmbeddedFetch(
        Gen5ShaderProgram program, VertexInputInfo info, uint userDataBase, uint userDataCount, ulong hash, ulong address)
    {
        var fetch = EmbeddedVertexFetchDetector.Detect(program, (int)userDataBase + info.FetchAttributeRegister,
            (int)userDataBase + info.FetchBufferRegister, userDataBase, userDataCount, waveSize: 32);
        var replaced = fetch.RemoveReplacedTableLoads(program);
        if (program.Instructions is RemadeInstructions)
            replaced = replaced with { Instructions = new RemadeInstructions(replaced.Instructions, () => fetch.RemoveReplacedTableLoads(program).Instructions) };
        return (fetch, BuildVertexInputs(fetch, info, hash, address), replaced);
    }

    // One fixed-function input per fetched attribute; later loads of the same attribute alias the first.
    private static ShaderVertexInput[] BuildVertexInputs(EmbeddedVertexFetchPlan fetch, VertexInputInfo info, ulong hash, ulong address)
    {
        var inputs = new List<ShaderVertexInput>();
        var inputByLocation = new Dictionary<int, int>();
        foreach (var load in fetch.Loads)
        {
            var location = -1;
            if ((uint)load.AttributeId < (uint)info.Attributes.Length &&
                info.Attributes[load.AttributeId].AttributeId == load.AttributeId)
            {
                location = load.AttributeId;
            }

            if (location < 0)
            {
                for (var index = 0; index < info.Attributes.Length; index++)
                {
                    if (info.Attributes[index].AttributeId == load.AttributeId &&
                        info.Attributes[index].RegisterCount >= load.Components)
                    {
                        location = index;
                        break;
                    }
                }
            }

            if (location < 0)
            {
                for (var index = 0; index < info.Attributes.Length; index++)
                {
                    if (info.Attributes[index].AttributeId == load.AttributeId)
                    {
                        location = index;
                        break;
                    }
                }
            }

            if (location < 0)
            {
                throw SubmissionScheduler.Fatal(
                    $"The vertex program fetches an attribute the tables do not declare: hash=0x{hash:X16} shader=0x{address:X16} attribute={load.AttributeId} pc=0x{load.Pc:X}.");
            }

            var attribute = info.Attributes[location];
            var numberFormat = 0u;
            if (Gfx10UnifiedFormat.TryDecodeBuffer(attribute.Descriptor.Format, out _, out var decodedNumberFormat))
            {
                numberFormat = decodedNumberFormat;
            }

            var requiredComponents = 0u;
            var destinationSelect = attribute.Descriptor.DestinationSelectXYZW;
            for (uint component = 0; component < load.Components; component++)
            {
                var selector = (destinationSelect >> (int)(component * 3)) & 0x7u;
                if (selector is >= 4u and <= 7u)
                {
                    requiredComponents = Math.Max(requiredComponents, selector - 3u);
                    continue;
                }

                if (selector is 0u or 1u)
                {
                    continue;
                }

                throw SubmissionScheduler.Fatal(
                    $"The vertex program uses an unsupported attribute destination selector: hash=0x{hash:X16} shader=0x{address:X16} attribute={load.AttributeId} pc=0x{load.Pc:X} component={component} selector={selector}.");
            }

            if (requiredComponents == 0)
            {
                throw SubmissionScheduler.Fatal(
                    $"The vertex program fetches an attribute without a memory component: hash=0x{hash:X16} shader=0x{address:X16} attribute={load.AttributeId} pc=0x{load.Pc:X}.");
            }

            if (inputByLocation.TryGetValue(location, out var existingIndex))
            {
                var existing = inputs[existingIndex];
                ((List<uint>)existing.AliasPcs).Add(load.Pc);
                inputs[existingIndex] = existing with
                {
                    FetchComponentCount = Math.Max(existing.FetchComponentCount, load.Components),
                    ComponentCount = Math.Max(existing.ComponentCount, requiredComponents),
                };
                continue;
            }

            var aliasPcs = new List<uint>();
            inputByLocation.Add(location, inputs.Count);
            inputs.Add(new ShaderVertexInput(
                load.Pc,
                (uint)location,
                load.Components,
                requiredComponents,
                numberFormat,
                destinationSelect,
                attribute.FetchIndex != 0,
                aliasPcs));
        }

        return inputs.ToArray();
    }

    // The permutation a worker translated for this program, once it is done; until then the program is pending. A
    // translation for a layout or specialization the program has since left is dropped, and the current one starts.
    private ProgramPermutation TakeDeferredPermutation(ShaderSource source, StageCompileOptions options, ProgramSourceEntry entry,
        ResourceSpecialization specialization, uint pushDataCursor, ProgramKey key, bool sourceWasCached, ResourceSnapshot snapshot)
    {
        var plan = entry.Plan;
        if (_pendingTranslations.TryGetValue(source.Hash, out var pending))
        {
            if (!pending.Translation.IsCompleted)
            {
                throw new ShaderProgramPendingException();
            }

            _pendingTranslations.TryRemove(source.Hash, out _);
            if (ReferenceEquals(pending.Entry, entry) && ReferenceEquals(pending.Plan, plan) && pending.Specialization.Equals(specialization) &&
                pending.PushDataCursor == pushDataCursor)
            {
                DeferredTranslation translation;
                try
                {
                    translation = pending.Translation.GetAwaiter().GetResult();
                }
                catch (ResourcePlanException exception)
                {
                    throw SubmissionScheduler.Fatal($"The shader binding layout is invalid: stage={source.Label} hash=0x{source.Hash:X16} error={exception.Message}.");
                }

                return CompilePermutation(source, options, entry, specialization, pushDataCursor, key, sourceWasCached, snapshot, translation);
            }
        }

        var (program, compiler) = (entry.Program, _compiler);
        var (userDataBase, userDataCount) = (source.UserDataBase, (uint)source.UserData.Length);
        var current = options.ComputeInfo!;
        // The fields the request and the layout read, taken now: the dispatch may change its info once it moves on.
        var info = new ComputeInputInfo
        {
            ThreadsX = current.ThreadsX,
            ThreadsY = current.ThreadsY,
            ThreadsZ = current.ThreadsZ,
            DispatchThreadDimensions = current.DispatchThreadDimensions,
            WaveSize = current.WaveSize,
            LocalDataShareDwords = current.LocalDataShareDwords,
            FloatMode = current.FloatMode,
            ScratchDwords = current.ScratchDwords,
        };
        var systemRegisters = options.ComputeSystemRegisters;
        var (sharedInt64Atomics, execGuardElision, signedZeroInfNanPreserve, wave64Native, imageInt64Atomics) =
            (_host.SharedInt64AtomicsEnabled, _host.ExecGuardElisionEnabled, _host.ShaderSignedZeroInfNanPreserveFloat32Supported,
                _host.ComputeWave64SubgroupNative, _host.ImageInt64AtomicsEnabled);
        var bufferInt64Atomics = _host.BufferInt64AtomicsEnabled;
        var robustBufferAccess2 = _host.RobustBufferAccess2Enabled;
        var nativeFloat16 = _host.NativeFloat16Conversions;
        var keepsFloat16Denormals = _host.KeepsFloat16Denormals;
        var ordersFloat16Zeros = _host.OrdersFloat16Zeros;
        var denormFlushFloat32 = _host.ShaderDenormFlushFloat32Supported;
        var denormPreserveFloat32 = _host.ShaderDenormPreserveFloat32Supported;
        var fmaFloat16 = _host.SupportsFmaFloat16;
        var subgroupQuad = _host.ComputeSubgroupQuad;
        var maximalReconvergence = _host.MaximalReconvergence;
        var subgroupVotesAsBallots = _host.SubgroupVotesAsBallots;
        var nonUniformImages = _host.NonUniformSampledImageIndexingEnabled;
        var roundingModeRte = _host.ShaderRoundingModeRteFloat32Supported;
        var subgroup32 = _host.ComputeRunsOn32LaneSubgroups(current);
        var usesBufferLengths = source.Registered.Frontend?.RequiresExplicitBufferLengths ?? false;
        var tessellationHull = options.TessellationHull;
        var usesTessellationData = options.Tessellation is not null || tessellationHull is not null;
        _pendingTranslations[source.Hash] = new(entry, plan, specialization, pushDataCursor, Task.Run(() =>
        {
            var resources = ResourceMaterializer.ApplyTo(plan, specialization);
            var layout = AllocateLayout(program, plan, resources, userDataBase, userDataCount, pushDataCursor, info.DispatchThreadDimensions,
                usesBufferLengths: usesBufferLengths, usesTessellationData: usesTessellationData, tableBlocks: _host.TableBlocks,
                usesLocalDataShareSpill: SpillsLocalDataShare(info, tessellationHull, _host.MaxComputeSharedMemoryBytes, wave64Native, subgroup32));
            var request = BuildComputeRequest(plan, resources, layout, info, systemRegisters, sharedInt64Atomics, execGuardElision,
                signedZeroInfNanPreserve, wave64Native, subgroup32, imageInt64Atomics, bufferInt64Atomics: bufferInt64Atomics,
                robustBufferAccess2: robustBufferAccess2, nativeFloat16Conversions: nativeFloat16, tessellationHull: tessellationHull,
                maxComputeSharedMemoryBytes: _host.MaxComputeSharedMemoryBytes, subgroupVotesAsBallots: subgroupVotesAsBallots,
                nonUniformSampledImageIndexing: nonUniformImages, roundingModeRteFloat32: roundingModeRte,
                fmaFloat16: fmaFloat16, subgroupQuad: subgroupQuad, maximalReconvergence: maximalReconvergence,
                keepsFloat16Denormals: keepsFloat16Denormals, denormPreserveFloat32: denormPreserveFloat32,
                ordersFloat16Zeros: ordersFloat16Zeros, denormFlushFloat32: denormFlushFloat32);
            var translated = TranslationDiskCache.TryTranslate(compiler, request,
                TranslationDiskCache.Key(key, userDataBase, specialization, pushDataCursor, request), out var compiled, out var error);
            return new DeferredTranslation(resources, layout, request, translated, compiled, error);
        }));
        throw new ShaderProgramPendingException();
    }

    // A native compute program with a full-range V# can require more bytes than a Vulkan storage descriptor can expose.
    // Use device addresses for that program's bindings. Ordinary compute keeps its descriptor bindings.
    private static bool UsesComputeTableBlock(ShaderResourcePlan plan, bool supported)
    {
        if (!supported || plan.NormalizeBufferDescriptor is not null)
        {
            return false;
        }

        foreach (var buffer in plan.Info.Buffers)
        {
            var recordCount = plan.DescriptorSources[(int)buffer.Source].Dwords[2];
            if (recordCount is { IsConstant: true, ConstantU32: uint.MaxValue })
            {
                return true;
            }
        }

        return false;
    }

    private static bool UsesTableBlocks(IShaderPipelineHost host, ShaderStage stage) =>
        host.TableBlocks && stage != ShaderStage.Mesh;

    private ProgramPermutation CompilePermutation(
        ShaderSource source,
        StageCompileOptions options,
        ProgramSourceEntry entry,
        ResourceSpecialization specialization,
        uint pushDataCursor,
        ProgramKey key,
        bool sourceWasCached,
        ResourceSnapshot snapshot,
        DeferredTranslation? deferred = null, bool pipelineTranslation = false)
    {
        var program = entry.Program;
        var plan = entry.Plan;
        SpecializedResourceInfo resources;
        BindingLayout layout;
        if (deferred is not null)
        {
            (resources, layout) = (deferred.Resources, deferred.Layout);
        }
        else
        {
            try
            {
                using var layoutScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramLayoutRequest);
                resources = ResourceMaterializer.ApplyTo(plan, specialization);
                layout = AllocateLayout(program, plan, resources, source.UserDataBase, (uint)source.UserData.Length, pushDataCursor,
                    source.Stage == ShaderStage.Compute && options.ComputeInfo!.DispatchThreadDimensions,
                    usesMeshDrawParameters: source.Stage == ShaderStage.Mesh, pushDataAtTop: PushDataAtTop(source.Stage),
                    tableBlocks: UsesTableBlocks(_host, source.Stage),
                    usesBufferLengths: source.Registered.Frontend?.RequiresExplicitBufferLengths ?? false,
                    usesTessellationData: options.Tessellation is not null || options.TessellationHull is not null,
                    usesObjectId: source.Stage == ShaderStage.Pixel && options.PixelOutputs.Any(static output => output.ObjectId != Gen5PixelObjectId.None),
                    usesQuadCoverage: options.PixelInfo is { QuadDrop: not QuadDrop.None },
                    usesLocalDataShareSpill: source.Stage == ShaderStage.Compute &&
                        SpillsLocalDataShare(options.ComputeInfo!, options.TessellationHull, _host.MaxComputeSharedMemoryBytes,
                            _host.ComputeWave64SubgroupNative, _host.ComputeRunsOn32LaneSubgroups(options.ComputeInfo!)),
                    usesMeshLocalDataPool: UsesMeshLocalDataPool(_host, options.MeshInfo), positionClipPlaneCount: options.PositionClipPlaneCount);
            }
            catch (ResourcePlanException exception)
            {
                throw SubmissionScheduler.Fatal($"The shader binding layout is invalid: stage={source.Label} hash=0x{source.Hash:X16} error={exception.Message}.");
            }
        }

        ShaderCompileRequest request;
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramLayoutRequest))
        {
            request = deferred?.Request ?? BuildRequest(source, options, entry, resources, layout);
        }
        if (request.Mesh is { } mesh)
        {
            var limits = _host.MeshLimits;
            var parameterLocations = MeshShaderConfiguration.ParameterLocations(request);
            var parameterCount = parameterLocations.Length;
            var outputs = SharpEmu.ShaderCompiler.Vulkan.Gen5SpirvTranslator.ScanAuxPositionOutputs(request.Program, request.PositionExportControl);
            if (outputs.ClipCount > limits.MaxClipDistances || outputs.CullCount > limits.MaxCullDistances ||
                outputs.ClipCount + outputs.CullCount > limits.MaxCombinedClipAndCullDistances)
                throw new ShaderProgramRejectedException($"The mesh output exceeds a device distance limit: " +
                    $"clip={outputs.ClipCount}/{limits.MaxClipDistances} cull={outputs.CullCount}/{limits.MaxCullDistances} " +
                    $"combined={outputs.ClipCount + outputs.CullCount}/{limits.MaxCombinedClipAndCullDistances}.");
            var payloadBytes = MeshPayloadBytes(mesh);
            var sharedBytes = MeshDrawPlanner.SharedMemoryBytes(mesh.LocalDataShareDwords, mesh.OutputVertexCapacity, outputs.SharedWordsPerVertex);
            if (sharedBytes > limits.MaxSharedMemoryBytes || sharedBytes + payloadBytes > limits.MaxPayloadAndSharedMemoryBytes)
                throw new ShaderProgramRejectedException($"The mesh program exceeds device shared memory limits: bytes={sharedBytes} " +
                    $"payload={payloadBytes} shared_limit={limits.MaxSharedMemoryBytes} payload_shared_limit={limits.MaxPayloadAndSharedMemoryBytes}.");
            // The interface locations the module declares: position, the point size and each clip and cull distance element
            // per vertex, then CullPrimitive (unless the request culls with degenerate triangles), layer and viewport index
            // per primitive when written. No parameter location may lie past the limit either. The output memory below
            // packs the distances instead (AuxiliaryPositionOutputs.VertexLocations).
            var outputLocations = Math.Max(parameterCount + 1 + (int)outputs.InterfaceLocations +
                (mesh.CullsByDegenerateIndices ? 0 : 1) + (outputs.Layer ? 1 : 0) + (outputs.Viewport ? 1 : 0),
                parameterCount == 0 ? 0 : (int)parameterLocations[^1] + 1);
            if ((ulong)outputLocations * 4 > limits.MaxOutputComponents)
                throw new ShaderProgramRejectedException($"The mesh output exceeds the device component limit: " +
                    $"components={outputLocations * 4} limit={limits.MaxOutputComponents}.");
            // BuildMeshRequest already dropped the per-primitive cull output when the program did not fit with it (culled
            // primitives made degenerate instead): a Vulkan mesh shader reserves its whole declared output.
            var outputBytes = MeshOutputBytes(request, limits);
            if (outputBytes > limits.MaxOutputMemoryBytes || outputBytes + payloadBytes > limits.MaxPayloadAndOutputMemoryBytes)
                throw new ShaderProgramRejectedException($"The mesh output exceeds device memory limits: bytes={outputBytes} payload={payloadBytes} " +
                    $"output_limit={limits.MaxOutputMemoryBytes} payload_output_limit={limits.MaxPayloadAndOutputMemoryBytes} " +
                    $"vertices={mesh.OutputVertexCapacity} primitives={mesh.OutputPrimitiveCapacity} parameters={parameterCount} " +
                    $"auxiliary_locations={outputs.VertexLocations} layer={outputs.Layer} viewport={outputs.Viewport} " +
                    $"degenerate_culling={mesh.CullsByDegenerateIndices} hash=0x{source.Hash:X16} shader=0x{source.Address:X16} " +
                    $"input_primitives={mesh.InputPrimitiveCountPerWorkgroup} input_vertices={mesh.InputVertexCountPerWorkgroup} " +
                    $"lds_dwords={mesh.LocalDataShareDwords} point_size={outputs.PointSize} clip={outputs.ClipCount} cull={outputs.CullCount} " +
                    $"parameter_components=[{string.Join(' ', parameterLocations.Select(location => $"{location}:{ExportedComponents(request.Program, location):X}"))}].");
            // Reported once a program fits only without its cull output, and only when it does fit that way.
            if (mesh.CullsByDegenerateIndices && _degenerateCullingReported.TryAdd(source.Hash, 0))
            {
                var cullOutputBytes = (mesh with { CullsByDegenerateIndices = false }).OutputMemoryBytes(parameterCount,
                    limits.OutputPerVertexGranularity, limits.OutputPerPrimitiveGranularity, outputs.VertexLocations, outputs.Layer,
                    outputs.Viewport);
                Console.Error.WriteLine($"[GPU][INFO] The mesh program culls by degenerate indices to fit the device's output memory: " +
                    $"hash=0x{source.Hash:X16} bytes={cullOutputBytes} degenerate_bytes={outputBytes} output_limit={limits.MaxOutputMemoryBytes}.");
            }
        }
        var permutationDump = ShaderPermutationDump.WriteInputs(
            source, key, sourceWasCached, _programs.Keys, entry.Permutations,
            specialization, request, pushDataCursor, _nextProgramId + 1);
        Action? archive = null;
        if (source.Stage == ShaderStage.Compute && options.TessellationHull is null &&
            _host.ShaderPrewarm is { } prewarm &&
            (!Gen5ShaderCallLinker.IsLinked(program) || entry.LinkedPrewarm is not null) &&
            _codeCaptures.TryGetValue((source.Hash, source.CodeSize, source.ContinuationAddressOffset), out var capture))
        {
            var record = new ComputePrewarmRecord
            {
                Hash = source.Hash,
                CodeSize = source.CodeSize,
                Address = capture.Address,
                ContinuationAddressOffset = source.ContinuationAddressOffset,
                UserDataBase = source.UserDataBase,
                UserDataCount = (uint)source.UserData.Length,
                PushDataCursor = pushDataCursor,
                Info = options.ComputeInfo!,
                SystemRegisters = options.ComputeSystemRegisters,
                Specialization = (snapshot?.CompactImageSpecialization ?? specialization).Clone(),
                Linked = entry.LinkedPrewarm,
                DeviceRecordCounts = plan.DeviceRecordCounts is not null,
                PreferHeapRecords = plan.PreferredHeapRecords,
            };
            archive = () => prewarm.RecordCompute(capture, record);
        }

        var translationKey = deferred is null && entry.Prepared is { } prepared && ReferenceEquals(prepared.Plan, plan)
            ? prepared.TakeTranslationKey(specialization, layout.AllocationCursor, options.ComputeSystemRegisters)
            : null;
        var id = Interlocked.Increment(ref _nextProgramId);
        // A program that started with device words has no host version beside it: a refused translation must show before its dispatch is recorded (RestoreHostWords).
        var background = pipelineTranslation && source.Stage == ShaderStage.Compute && options.TessellationHull is null &&
            (entry.ServedByHostWords || !plan.DeviceWords) &&
            ComputeTranslationFailed is not null && !CompiledShaderDump.ShouldWrite(source.Address, source.Hash);
        uint? inputMask = null;
        var module = background ? 0 : CompileModule(source, plan, request, key, specialization, translationKey, id,
            snapshot, permutationDump, deferred, out inputMask);
        var info = CreateProgramInfo(source, entry, resources, layout, request, inputMask);
        if (background)
        {
            // Only immutable translation inputs cross to the pipeline worker. The dispatch keeps its own snapshot.
            info.ComputeModule = new Lazy<ulong>(() =>
            {
                try
                {
                    var handle = CompileModule(source, plan, request, key, specialization, translationKey, id,
                        null, null, null, out _);
                    archive?.Invoke();
                    return handle;
                }
                catch (ShaderProgramRejectedException error)
                {
                    // No dispatch needs a device-word version: the host version goes on serving.
                    if (!entry.ServedByHostWords) ComputeTranslationFailed!(source, error.Message);
                    return 0;
                }
            });
        }
        else
        {
            archive?.Invoke();
        }

        var permutation = new ProgramPermutation
        {
            Plan = plan,
            Specialization = specialization,
            Program = info,
            Handle = new ShaderProgram(id, module),
        };
        if (source.Stage != ShaderStage.Compute)
            RecordGraphicsProgram(source, options, entry, key, permutation, snapshot?.CompactImageSpecialization ?? specialization, pushDataCursor);
        return permutation;
    }

    private ulong CompileModule(ShaderSource source, ShaderResourcePlan plan, ShaderCompileRequest request, ProgramKey key,
        ResourceSpecialization specialization, string? translationKey, ulong id, ResourceSnapshot? snapshot,
        string? permutationDump, DeferredTranslation? deferred, out uint? inputMask)
    {
        var resources = request.Resources;
        var layout = request.Bindings;
        IGuestCompiledShader? compiled;
        string error;
        bool translated;
        if (deferred is not null)
        {
            (translated, compiled, error) = (deferred.Translated, deferred.Compiled, deferred.Error);
        }
        else
        {
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramTranslation))
            {
                translated = TranslationDiskCache.TryTranslate(_compiler, request,
                    translationKey ?? TranslationDiskCache.Key(key, source.UserDataBase, specialization, layout.AllocationCursor, request),
                    out compiled, out error);
            }
        }

        if (!translated || compiled is null)
        {
            ShaderCallDump.Write(permutationDump, request.Program, snapshot!, plan.Memory, _host.TryReadCleanGuestWord);
            throw new ShaderProgramRejectedException($"The shader program cannot be compiled: stage={source.Label} hash=0x{source.Hash:X16} shader=0x{source.Address:X16} error={error}.");
        }

        ShaderCacheCounters.CountCompile();
        if (SharpEmu.HLE.BranchPathCounters.Enabled && request.PixelSampleZeroState != 0)
            SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.SampleZeroPrograms);
        if (RenderPhaseProfile.Enabled && request.Mesh is not null && compiled.PayloadFileExtension == "spv")
        {
            var payload = compiled.Payload;
            var barriers = 0;
            var loops = 0;
            var elections = 0;
            var atomicOrs = 0;
            var loads = 0;
            var stores = 0;
            var instructions = 0;
            var functionInstructions = 0;
            var beforeFirstLoop = 0;
            var insideFunction = false;
            for (var offset = 20; offset < payload.Length;)
            {
                var instruction = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(offset));
                var wordCount = (int)(instruction >> 16);
                if (wordCount == 0 || wordCount > (payload.Length - offset) / 4) break;
                instructions++;
                switch ((SharpEmu.ShaderCompiler.Vulkan.SpirvOp)(instruction & 0xffff))
                {
                    case SharpEmu.ShaderCompiler.Vulkan.SpirvOp.Function: insideFunction = true; break;
                    case SharpEmu.ShaderCompiler.Vulkan.SpirvOp.FunctionEnd: insideFunction = false; break;
                    case SharpEmu.ShaderCompiler.Vulkan.SpirvOp.ControlBarrier: barriers++; break;
                    case SharpEmu.ShaderCompiler.Vulkan.SpirvOp.LoopMerge:
                        if (loops == 0) beforeFirstLoop = functionInstructions;
                        loops++;
                        break;
                    case SharpEmu.ShaderCompiler.Vulkan.SpirvOp.GroupNonUniformElect: elections++; break;
                    case SharpEmu.ShaderCompiler.Vulkan.SpirvOp.AtomicOr: atomicOrs++; break;
                    case SharpEmu.ShaderCompiler.Vulkan.SpirvOp.Load: loads++; break;
                    case SharpEmu.ShaderCompiler.Vulkan.SpirvOp.Store: stores++; break;
                }
                if (insideFunction) functionInstructions++;
                offset += wordCount * 4;
            }
            Console.Error.WriteLine($"[PERF][MESH_COMPILE] hash=0x{source.Hash:X16} bytes={payload.Length} " +
                $"static_barriers={barriers} static_loops={loops} static_elections={elections} static_atomic_or={atomicOrs} " +
                $"static_instructions={instructions} static_loads={loads} static_stores={stores} " +
                $"static_before_first_loop={beforeFirstLoop} " +
                $"bound_format_specialization=enabled buffer_formats={string.Join(',', resources.Info.Buffers.Select(buffer => buffer.DescriptorFormat))}");
        }
        if (resources.Info.UsesDeviceAddresses)
        {
            ShaderCacheCounters.CountDeviceAddressProgram();
            if (VideoOut.BufferUploadProfile.Enabled || SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.TraceEnabled)
            {
                var accesses = plan.Memory.Entries.Where(memory => !memory.PlanningOnly &&
                    memory.Kind is MemoryResourceKind.ScalarAddress or MemoryResourceKind.Flat or MemoryResourceKind.Global).ToArray();
                var instructions = accesses.Select(memory => $"0x{memory.Pc:X}:{memory.Kind}:{memory.Access}").Distinct().ToArray();
                Console.Error.WriteLine($"[PERF][DEVICE_ADDRESS_PROGRAM] stage={source.Stage} hash=0x{source.Hash:X16} " +
                    $"address=0x{source.Address:X16} accesses={accesses.Length} " +
                    $"bounded_ranges={plan.DeviceAddressRanges.Count(range => range.Bounded && range.Plannable)} " +
                    $"unbounded_ranges={plan.DeviceAddressRanges.Count(range => !range.Bounded || !range.Plannable)} " +
                    $"instructions={string.Join(',', instructions.Take(32))} omitted={Math.Max(0, instructions.Length - 32)}");
            }
        }

        if (!layout.UsesPushData)
        {
            ShaderCacheCounters.CountShaderDataFallback();
        }

        _compiler.CountShaderCompilation();
        ShaderPermutationDump.WriteModule(permutationDump, compiled.Payload, compiled.PayloadFileExtension);
        CompiledShaderDump.Write(source.Label, source.Address, source.Hash, compiled, request.Program);
        var module = _host.CreateShaderModule(compiled, source.Stage, source.Hash, id);
        inputMask = compiled.InputLocationMask;
        return module;
    }

    private void RecordGraphicsProgram(ShaderSource source, StageCompileOptions options, ProgramSourceEntry entry, ProgramKey key,
        ProgramPermutation permutation, ResourceSpecialization specialization, uint pushDataCursor)
    {
        var module = permutation.Handle.Module;
        if (source.Stage == ShaderStage.Pixel)
        {
            _host.PixelProgramCreated(permutation.Program, module);
            if (_host.ShaderPrewarm is { } pixelPrewarm && options.PixelInfo is { } pixelInfo && !entry.HasShaderCalls &&
                _codeCaptures.TryGetValue((source.Hash, source.CodeSize, source.ContinuationAddressOffset), out var pixelCapture))
            {
                var pixelRecord = new PixelPrewarmRecord
                {
                    Hash = source.Hash,
                    CodeSize = source.CodeSize,
                    Address = pixelCapture.Address,
                    ContinuationAddressOffset = source.ContinuationAddressOffset,
                    UserDataBase = source.UserDataBase,
                    UserDataCount = (uint)source.UserData.Length,
                    PushDataCursor = pushDataCursor,
                    Info = pixelInfo,
                    Outputs = [.. options.PixelOutputs],
                    InputEnable = options.PixelInputEnable,
                    InputAddress = options.PixelInputAddress,
                    PerPixelSampleInputs = options.PixelPerPixelSampleInputs,
                    SampleZeroState = options.PixelSampleZeroState,
                    ProvokingVertexLast = options.PixelProvokingVertexLast,
                    Specialization = specialization.Clone(),
                    DeviceRecordCounts = permutation.Plan.DeviceRecordCounts is not null,
                    PreferHeapRecords = permutation.Plan.PreferredHeapRecords,
                };
                pixelPrewarm.RecordPixel(pixelCapture, pixelRecord);
            }
        }

        // Vertex and mesh programs, for the graphics prewarm; the host records their parts' states under the identity. The
        // part of a task-launched mesh program also takes the generic task stage, which its record determines (TaskLaunch).
        if (source.Stage is ShaderStage.Vertex or ShaderStage.Mesh && options.PositionClipPlaneCount == 0 && _host.ShaderPrewarm is { } vertexPrewarm &&
            !entry.HasShaderCalls &&
            _codeCaptures.TryGetValue((source.Hash, source.CodeSize, source.ContinuationAddressOffset), out var vertexCapture))
        {
            var identity = vertexPrewarm.RecordVertex(vertexCapture, new VertexPrewarmRecord
            {
                Mesh = source.Stage == ShaderStage.Mesh,
                Hash = source.Hash,
                CodeSize = source.CodeSize,
                Address = vertexCapture.Address,
                ContinuationAddressOffset = source.ContinuationAddressOffset,
                UserDataBase = source.UserDataBase,
                UserDataCount = (uint)source.UserData.Length,
                PushDataCursor = permutation.Bindings.AllocationCursor,
                VertexInfo = options.VertexInfo,
                MeshInfo = options.MeshInfo,
                RequiredVertexOutputCount = options.RequiredVertexOutputCount,
                PackedParameterMask = options.PackedParameterMask,
                MeshOutputLocationMask = options.MeshOutputLocationMask,
                Specialization = specialization.Clone(),
                DeviceRecordCounts = permutation.Plan.DeviceRecordCounts is not null,
                PreferHeapRecords = permutation.Plan.PreferredHeapRecords,
            });
            _host.VertexProgramRecorded(module, identity);
        }

        if (source.Stage is ShaderStage.Vertex or ShaderStage.Pixel && options.Tessellation is null && options.PositionClipPlaneCount == 0 && !entry.HasShaderCalls &&
            _host.ShaderPrewarm is { } stagePrewarm &&
            _programs.TryGetValue(key, out var canonical) && ReferenceEquals(canonical, entry) &&
            _codeCaptures.TryGetValue((source.Hash, source.CodeSize, source.ContinuationAddressOffset), out var stageCapture))
        {
            stagePrewarm.RecordStage(stageCapture, module, new StagePrewarmRecord
            {
                Stage = source.Stage,
                CodeKey = stageCapture.Key,
                Registered = source.Registered with
                {
                    CodeAddress = stageCapture.Address,
                    ContinuationAddress = source.Registered.IsFused ? stageCapture.Address + source.ContinuationAddressOffset : 0,
                },
                Hash = source.Hash,
                UserDataBase = source.UserDataBase,
                UserDataCount = (uint)source.UserData.Length,
                PushDataCursor = pushDataCursor,
                Options = options,
                Specialization = specialization,
                PreferHeapRecords = permutation.Plan.PreferredHeapRecords,
            });
        }
    }

    // The vertex or domain request of a program; the prewarm (TryCompileVertexPrewarm) builds the same one.
    private static ShaderCompileRequest BuildVertexRequest(IShaderPipelineHost host, ShaderResourcePlan plan,
        SpecializedResourceInfo resources, BindingLayout layout, StageCompileOptions options, ShaderVertexInput[] vertexInputs,
        bool tessellationEvaluation = false)
    {
        var info = options.VertexInfo!;
        return new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = 32,
            TraceDeviceAddressFaults = SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.TraceEnabled && plan.Info.UsesDeviceAddresses,
            IeeeMode = info.IeeeMode,
            ScratchDwords = info.ScratchDwords,
            EnableGraphicsSubgroupOperations = !tessellationEvaluation && host.GraphicsSubgroupOperationsEnabled,
            SupportsSharedInt64Atomics = host.SharedInt64AtomicsEnabled,
            SupportsImageInt64Atomics = host.ImageInt64AtomicsEnabled,
            SupportsBufferInt64Atomics = host.BufferInt64AtomicsEnabled,
            SupportsShaderDeviceClock = host.ShaderDeviceClockEnabled,
            SupportsNonUniformSampledImageIndexing = host.NonUniformSampledImageIndexingEnabled,
            ShaderSignedZeroInfNanPreserveFloat32Supported = host.ShaderSignedZeroInfNanPreserveFloat32Supported,
            ShaderRoundingModeRteFloat32Supported = host.ShaderRoundingModeRteFloat32Supported,
            RobustBufferAccess2 = host.RobustBufferAccess2Enabled,
            NativeFloat16Conversions = host.NativeFloat16Conversions,
            KeepsFloat16Denormals = host.KeepsFloat16Denormals && !info.FloatMode.Preserve32,
            OrdersFloat16Zeros = host.OrdersFloat16Zeros,
            PreserveFloat32Denormals = host.ShaderDenormPreserveFloat32Supported && info.FloatMode.Preserve32,
            FlushFloat32Denormals = host.ShaderDenormFlushFloat32Supported && info.FloatMode.Flush32,
            SupportsFmaFloat16 = host.SupportsFmaFloat16,
            SubgroupVotesAsBallots = host.SubgroupVotesAsBallots,
            RequiredVertexOutputCount = options.RequiredVertexOutputCount,
            PackedParameterMask = options.PackedParameterMask,
            Tessellation = options.Tessellation,
            VertexInputs = vertexInputs,
            PositionExportControl = info.PositionExportControl,
            SupportsClipDistance = host.ClipDistanceEnabled,
            SupportsDrawParameters = host.ShaderDrawParametersSupported,
            StartInstanceUserData = info.StartInstanceUserData,
            BaseVertexUserData = info.BaseVertexUserData,
            ClipSpace = new ShaderClipSpaceTransform(
                info.ClipSpace.Enabled,
                info.ClipSpace.ScaleX,
                info.ClipSpace.ScaleY,
                info.ClipSpace.OffsetX,
                info.ClipSpace.OffsetY,
                info.ClipSpace.HalfExtentX,
                info.ClipSpace.HalfExtentY),
        };
    }

    // The mesh request of a program; the prewarm (TryCompileVertexPrewarm) builds the same one. A program whose outputs
    // do not fit the device's output memory with a CullPrimitiveEXT output culls with degenerate triangles instead (the
    // limit check then judges that form); every program that fits keeps its translation.
    private static ShaderCompileRequest BuildMeshRequest(IShaderPipelineHost host, ShaderResourcePlan plan,
        SpecializedResourceInfo resources, BindingLayout layout, StageCompileOptions options)
    {
        var request = BuildMeshRequest(host, plan, resources, layout, options, degenerateCulledPrimitives: false);
        var limits = host.MeshLimits;
        return limits.OutputPerVertexGranularity == 0 || limits.OutputPerPrimitiveGranularity == 0 || MeshOutputsFit(request, limits)
            ? request
            : BuildMeshRequest(host, plan, resources, layout, options, degenerateCulledPrimitives: true);
    }

    // The output storage of a mesh request as the device limit counts it (MeshShaderConfiguration.OutputMemoryBytes).
    private static ulong MeshOutputBytes(ShaderCompileRequest request, MeshShaderLimits limits)
    {
        var outputs = SharpEmu.ShaderCompiler.Vulkan.Gen5SpirvTranslator.ScanAuxPositionOutputs(request.Program, request.PositionExportControl);
        return request.Mesh!.Value.OutputMemoryBytes(MeshShaderConfiguration.ParameterLocations(request).Length,
            limits.OutputPerVertexGranularity, limits.OutputPerPrimitiveGranularity, outputs.VertexLocations, outputs.Layer, outputs.Viewport);
    }

    private static bool UsesMeshLocalDataPool(IShaderPipelineHost host, MeshDrawConfiguration? mesh) =>
        mesh is not null && host.MeshLimits.FastSharedMemoryBytes is var fast and not 0 && mesh.Geometry.LocalDataShareDwords * sizeof(uint) is var bytes &&
        bytes > fast && bytes <= MeshLocalDataPool.SlotBytes;

    private static uint MeshPayloadBytes(MeshShaderConfiguration mesh) =>
        !mesh.TaskLaunched ? 0u
            : (mesh.TaskIndexed ? SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.IndexedPayloadWordCount
                : SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.PayloadWordCount) * 4;

    private static bool MeshOutputsFit(ShaderCompileRequest request, MeshShaderLimits limits)
    {
        var bytes = MeshOutputBytes(request, limits);
        return bytes <= limits.MaxOutputMemoryBytes &&
            bytes + MeshPayloadBytes(request.Mesh!.Value) <= limits.MaxPayloadAndOutputMemoryBytes;
    }

    private static ShaderCompileRequest BuildMeshRequest(IShaderPipelineHost host, ShaderResourcePlan plan,
        SpecializedResourceInfo resources, BindingLayout layout, StageCompileOptions options, bool degenerateCulledPrimitives)
    {
        var info = options.MeshInfo!;
        return new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = info.Geometry.WaveSize,
            TraceDeviceAddressFaults = SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.TraceEnabled && plan.Info.UsesDeviceAddresses,
            IeeeMode = info.Geometry.IeeeMode,
            ScratchDwords = info.Geometry.ScratchDwords,
            EnableGraphicsSubgroupOperations = host.GraphicsSubgroupOperationsEnabled,
            SupportsImageInt64Atomics = host.ImageInt64AtomicsEnabled,
            SupportsBufferInt64Atomics = host.BufferInt64AtomicsEnabled,
            SupportsShaderDeviceClock = host.ShaderDeviceClockEnabled,
            SupportsNonUniformSampledImageIndexing = host.NonUniformSampledImageIndexingEnabled,
            RobustBufferAccess2 = host.RobustBufferAccess2Enabled,
            NativeFloat16Conversions = host.NativeFloat16Conversions,
            KeepsFloat16Denormals = host.KeepsFloat16Denormals && !info.Geometry.FloatMode.Preserve32,
            OrdersFloat16Zeros = host.OrdersFloat16Zeros,
            PreserveFloat32Denormals = host.ShaderDenormPreserveFloat32Supported && info.Geometry.FloatMode.Preserve32,
            FlushFloat32Denormals = host.ShaderDenormFlushFloat32Supported && info.Geometry.FloatMode.Flush32,
            SupportsFmaFloat16 = host.SupportsFmaFloat16,
            SubgroupVotesAsBallots = host.SubgroupVotesAsBallots,
            RequiredVertexOutputCount = options.RequiredVertexOutputCount,
            PositionExportControl = info.Geometry.PositionExportControl,
            PackedParameterMask = options.PackedParameterMask,
            MeshOutputLocationMask = options.MeshOutputLocationMask,
            ClipSpace = new ShaderClipSpaceTransform(
                info.Geometry.ClipSpace.Enabled,
                info.Geometry.ClipSpace.ScaleX,
                info.Geometry.ClipSpace.ScaleY,
                info.Geometry.ClipSpace.OffsetX,
                info.Geometry.ClipSpace.OffsetY,
                info.Geometry.ClipSpace.HalfExtentX,
                info.Geometry.ClipSpace.HalfExtentY),
            LocalSizeX = info.Geometry.ThreadsPerGroup,
            Mesh = new MeshShaderConfiguration(info.Geometry.OutputVertexCapacity, info.Geometry.OutputPrimitiveCapacity,
                info.Geometry.ProvokingVertex, info.Geometry.InputPrimitiveCountPerWorkgroup, info.Geometry.InputVertexCountPerWorkgroup,
                info.Geometry.LocalDataShareDwords, info.Geometry.InputTriangleStrip, info.Execution.DeviceSubgroupLaneCount,
                info.Geometry.InputPointList, info.Geometry.InputLineList, TaskLaunched: info.Geometry.TaskLaunched,
                CullsByDegenerateIndices: degenerateCulledPrimitives,
                ExportRingItemSize: info.Geometry.ExportRingItemSize.GetValueOrDefault(4u),
                TaskIndexed: info.Geometry.TaskIndexed,
                IndexGroups: MeshIndexGroups.Enabled && !info.Geometry.TaskLaunched && !info.Geometry.InputTriangleStrip &&
                    !info.Geometry.InputPointList && !info.Geometry.InputLineList),
        };
    }

    // The pixel request of a program; the prewarm (TryCompilePixelPrewarm) builds the same one.
    private static ShaderCompileRequest BuildPixelRequest(IShaderPipelineHost host, ShaderResourcePlan plan,
        SpecializedResourceInfo resources, BindingLayout layout, StageCompileOptions options)
    {
        if (plan.Memory.PixelOrder is not null && !host.PixelInterlockSupported && _unorderedPixelsReported.TryAdd(plan.Hash, 0))
        {
            Console.Error.WriteLine($"[GPU][WARN] hash=0x{plan.Hash:X16} overlapping fragments are not ordered on this GPU: no fragment shader interlock");
        }

        var info = options.PixelInfo!;
        var interpolators = new uint[info.InputCount];
        Array.Copy(info.InterpolatorSettings, interpolators, interpolators.Length);
        return new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = 32,
            TraceDeviceAddressFaults = SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.TraceEnabled && plan.Info.UsesDeviceAddresses,
            IeeeMode = info.IeeeMode,
            ScratchDwords = info.ScratchDwords,
            EnableGraphicsSubgroupOperations = host.GraphicsSubgroupOperationsEnabled,
            SupportsSharedInt64Atomics = host.SharedInt64AtomicsEnabled,
            SupportsImageInt64Atomics = host.ImageInt64AtomicsEnabled,
            SupportsBufferInt64Atomics = host.BufferInt64AtomicsEnabled,
            SupportsShaderDeviceClock = host.ShaderDeviceClockEnabled,
            SupportsNonUniformSampledImageIndexing = host.NonUniformSampledImageIndexingEnabled,
            ShaderSignedZeroInfNanPreserveFloat32Supported = host.ShaderSignedZeroInfNanPreserveFloat32Supported,
            ShaderRoundingModeRteFloat32Supported = host.ShaderRoundingModeRteFloat32Supported,
            RobustBufferAccess2 = host.RobustBufferAccess2Enabled,
            NativeFloat16Conversions = host.NativeFloat16Conversions,
            KeepsFloat16Denormals = host.KeepsFloat16Denormals && !info.FloatMode.Preserve32,
            OrdersFloat16Zeros = host.OrdersFloat16Zeros,
            PreserveFloat32Denormals = host.ShaderDenormPreserveFloat32Supported && info.FloatMode.Preserve32,
            FlushFloat32Denormals = host.ShaderDenormFlushFloat32Supported && info.FloatMode.Flush32,
            SupportsFmaFloat16 = host.SupportsFmaFloat16,
            SubgroupVotesAsBallots = host.SubgroupVotesAsBallots,
            PixelOutputs = options.PixelOutputs,
            PixelDepthExportEnable = info.DepthExportEnable,
            PixelStencilRefExportEnable = info.StencilRefExportEnable,
            SupportsShaderStencilExport = host.ShaderStencilExportSupported,
            SupportsPixelInterlock = host.PixelInterlockSupported,
            PixelEarlyDepth = info.EarlyDepth,
            PixelQuadSamples = info.QuadDrop.HasFlag(QuadDrop.Samples),
            PixelInputEnable = options.PixelInputEnable,
            PixelPerPixelSampleInputs = options.PixelPerPixelSampleInputs,
            PixelSampleZeroState = options.PixelSampleZeroState,
            PixelProvokingVertexLast = options.PixelProvokingVertexLast,
            PixelFrontFaceAllBits = info.FrontFaceAllBits,
            PixelCustomInterpolationMask = info.CustomInterpolationMask,
            SupportsPerVertexPixelInputs = host.PerVertexPixelInputsSupported,
            PixelInputAddress = options.PixelInputAddress,
            PixelInputCntl = interpolators,
            MipStatisticsSubgroupReduction = host.MipStatisticsSubgroupReduction,
            SubgroupArithmetic = host.PixelSubgroupArithmetic,
            FragmentSubgroupQuad = host.FragmentSubgroupQuad,
        };
    }

    private ShaderCompileRequest BuildRequest(
        ShaderSource source,
        StageCompileOptions options,
        ProgramSourceEntry entry,
        SpecializedResourceInfo resources,
        BindingLayout layout)
    {
        var sharedInt64Atomics = _host.SharedInt64AtomicsEnabled;
        var imageInt64Atomics = _host.ImageInt64AtomicsEnabled;
        var bufferInt64Atomics = _host.BufferInt64AtomicsEnabled;
        var shaderDeviceClock = _host.ShaderDeviceClockEnabled;
        var signedZeroInfNanPreserve = _host.ShaderSignedZeroInfNanPreserveFloat32Supported;
        switch (source.Stage)
        {
            case ShaderStage.Vertex:
            case ShaderStage.TessellationEvaluation:
                return BuildVertexRequest(_host, entry.Plan, resources, layout, options, entry.VertexInputs,
                    tessellationEvaluation: source.Stage == ShaderStage.TessellationEvaluation);

            case ShaderStage.Pixel:
                return BuildPixelRequest(_host, entry.Plan, resources, layout, options);

            case ShaderStage.Mesh:
                return BuildMeshRequest(_host, entry.Plan, resources, layout, options);

            default:
                return BuildComputeRequest(entry.Plan, resources, layout, options.ComputeInfo!, options.ComputeSystemRegisters,
                    sharedInt64Atomics, _host.ExecGuardElisionEnabled, signedZeroInfNanPreserve, _host.ComputeWave64SubgroupNative,
                    _host.ComputeRunsOn32LaneSubgroups(options.ComputeInfo!), imageInt64Atomics, shaderDeviceClock,
                    bufferInt64Atomics, _host.RobustBufferAccess2Enabled, _host.NativeFloat16Conversions, options.TessellationHull,
                    _host.MaxComputeSharedMemoryBytes, _host.SubgroupVotesAsBallots, _host.NonUniformSampledImageIndexingEnabled,
                    _host.ShaderRoundingModeRteFloat32Supported, _host.SupportsFmaFloat16, _host.ComputeSubgroupQuad, _host.MaximalReconvergence,
                    _host.KeepsFloat16Denormals, _host.ShaderDenormPreserveFloat32Supported, _host.OrdersFloat16Zeros,
                    _host.ShaderDenormFlushFloat32Supported);
        }
    }

    // The budget within which a program's images bind one per slot, whatever descriptors a draw repeats (StableImageBindings).
    private static StableImageDescriptorLimits StableImageLimits(IShaderPipelineHost host, ShaderStage stage) =>
        stage == ShaderStage.Compute ? host.ComputeImageDescriptorLimits : host.GraphicsImageDescriptorLimits;

    private static BindingLayout AllocateLayout(Gen5ShaderProgram program, ShaderResourcePlan plan, SpecializedResourceInfo resources,
        uint userDataBase, uint userDataCount, uint pushDataCursor, bool usesDispatchThreadLimits, bool usesMeshDrawParameters = false,
        bool pushDataAtTop = false, bool usesBufferLengths = false, bool usesTessellationData = false, bool tableBlocks = false,
        bool usesObjectId = false, bool usesLocalDataShareSpill = false, bool usesQuadCoverage = false, bool usesMeshLocalDataPool = false, uint positionClipPlaneCount = 0)
    {
        // On large or linked programs the driver can lower uniform reads to more loads than storage reads.
        var uniformTables = plan.Stage is ShaderStage.Compute or ShaderStage.Mesh &&
            program.Instructions.Count <= 4096 && !Gen5ShaderCallLinker.IsLinked(program);
        return BindingLayout.Allocate(
            resources.Info,
            BindingLayout.CollectUserDataRegisters(program, userDataBase, userDataCount, plan.Graph.ExcludedUserDataRegisters),
            BindingLayout.UsesGlobalDataShare(program),
            ShaderCompileRequest.RequiresFlattenedTable(plan, resources),
            BindingLayout.ReadsShaderBase(program),
            pushDataCursor,
            usesDispatchThreadLimits: usesDispatchThreadLimits,
            usesMeshDrawParameters: usesMeshDrawParameters,
            callArgumentCount: BindingLayout.CountCallArguments(program),
            callTargetCount: BindingLayout.CountCallTargets(program),
            pushDataAtTop: pushDataAtTop,
            usesBufferLengths: usesBufferLengths,
            usesTessellationData: usesTessellationData, usesObjectId: usesObjectId,
            tableBlock: plan.Stage == ShaderStage.Compute ? UsesComputeTableBlock(plan, tableBlocks) : tableBlocks,
            tableAddress: tableBlocks && plan.Stage == ShaderStage.Compute && plan.NormalizeBufferDescriptor is null && resources.Info.UsesDeviceAddresses,
            usesLocalDataShareSpill: usesLocalDataShareSpill, usesQuadCoverage: usesQuadCoverage,
            usesMeshLocalDataPool: usesMeshLocalDataPool,
            positionClipPlaneCount: positionClipPlaneCount,
            uniformShaderData: uniformTables,
            uniformFlattenedTable: uniformTables && plan.FlattenedTableReservedCount <= BindingLayout.UniformWordLimit &&
                ShaderCompileRequest.NamesFlattenedWords(plan, resources));
    }

    // A compute program whose LDS does not fit the device's shared memory, beside the wave exchange words the translator adds
    // there, keeps it in device memory (LocalDataShareSpill). A merged hull program keeps its LDS ring path.
    private static bool SpillsLocalDataShare(ComputeInputInfo info, Gen5TessellationHullInfo? tessellationHull,
        uint maxComputeSharedMemoryBytes, bool hostWave64Supported, bool hostComputeSubgroup32) =>
        tessellationHull is null && ShaderCompiler.Vulkan.Gen5SpirvTranslator.ComputeLdsSpills(info.LocalDataShareDwords, info.WaveSize,
            (ulong)Math.Max(info.ThreadsX, 1) * Math.Max(info.ThreadsY, 1) * Math.Max(info.ThreadsZ, 1),
            hostWave64Supported, hostComputeSubgroup32, maxComputeSharedMemoryBytes);

    internal static ShaderCompileRequest BuildComputeRequest(ShaderResourcePlan plan, SpecializedResourceInfo resources, BindingLayout layout,
        ComputeInputInfo info, Gen5ComputeSystemRegisters? systemRegisters, bool sharedInt64Atomics, bool execGuardElision,
        bool signedZeroInfNanPreserve, bool hostWave64Supported = false, bool hostComputeSubgroup32 = false,
        bool imageInt64Atomics = false, bool shaderDeviceClock = false, bool bufferInt64Atomics = false,
        bool robustBufferAccess2 = false, bool nativeFloat16Conversions = false, Gen5TessellationHullInfo? tessellationHull = null,
        uint maxComputeSharedMemoryBytes = ShaderCompileRequest.OfflineComputeSharedMemoryBytes, bool subgroupVotesAsBallots = false,
        bool nonUniformSampledImageIndexing = false, bool roundingModeRteFloat32 = false, bool fmaFloat16 = false,
        bool subgroupQuad = false, bool maximalReconvergence = false, bool keepsFloat16Denormals = false,
        bool denormPreserveFloat32 = false, bool ordersFloat16Zeros = false, bool denormFlushFloat32 = false) =>
        new(plan, resources, layout)
        {
            WaveSize = info.WaveSize,
            TessellationHull = tessellationHull,
            CooperativeWave64Workgroup = tessellationHull is not null,
            HostWave64Supported = info.WaveSize == 64 && hostWave64Supported,
            HostComputeSubgroup32 = info.WaveSize == 64 && !hostWave64Supported && hostComputeSubgroup32,
            MaxComputeSharedMemoryBytes = maxComputeSharedMemoryBytes,
            EnableExecGuardElision = info.WaveSize != 64 || execGuardElision,
            IeeeMode = info.IeeeMode,
            DeviceAddressPageCount = (uint)Buffers.GuestBufferCache.CachingPageCount,
            TraceDeviceAddressFaults = SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.TraceEnabled && plan.Info.UsesDeviceAddresses,
            ScratchDwords = info.ScratchDwords,
            SupportsSharedInt64Atomics = sharedInt64Atomics,
            SupportsImageInt64Atomics = imageInt64Atomics,
            SupportsBufferInt64Atomics = bufferInt64Atomics,
            SupportsShaderDeviceClock = shaderDeviceClock,
            SupportsNonUniformSampledImageIndexing = nonUniformSampledImageIndexing,
            ShaderSignedZeroInfNanPreserveFloat32Supported = signedZeroInfNanPreserve,
            ShaderRoundingModeRteFloat32Supported = roundingModeRteFloat32,
            RobustBufferAccess2 = robustBufferAccess2,
            NativeFloat16Conversions = nativeFloat16Conversions,
            KeepsFloat16Denormals = keepsFloat16Denormals && !info.FloatMode.Preserve32,
            OrdersFloat16Zeros = ordersFloat16Zeros,
            PreserveFloat32Denormals = denormPreserveFloat32 && info.FloatMode.Preserve32,
            FlushFloat32Denormals = denormFlushFloat32 && info.FloatMode.Flush32,
            SupportsFmaFloat16 = fmaFloat16,
            ComputeSubgroupQuad = subgroupQuad,
            MaximalReconvergence = maximalReconvergence && hostComputeSubgroup32,
            SubgroupVotesAsBallots = subgroupVotesAsBallots,
            ComputeSystemRegisters = systemRegisters,
            LocalDataShareDwords = info.LocalDataShareDwords,
            LocalSizeX = Math.Max(info.ThreadsX, 1),
            LocalSizeY = Math.Max(info.ThreadsY, 1),
            LocalSizeZ = Math.Max(info.ThreadsZ, 1),
        };

    internal static bool TryCompilePrewarm(ComputePrewarmRecord record, ShaderCodeCapture code, IGuestGpuBackend compiler,
        bool sharedInt64Atomics, bool execGuardElision, bool signedZeroInfNanPreserve, out IGuestCompiledShader? compiled,
        out BindingLayout? layout, out string error, bool hostWave64Supported = false, bool hostComputeSubgroup32 = false,
        bool imageInt64Atomics = false, bool shaderDeviceClock = false, bool bindlessHeap = false,
        StableImageDescriptorLimits stableImageLimits = default, bool bufferInt64Atomics = false, bool robustBufferAccess2 = false,
        bool nativeFloat16Conversions = false, bool tableBlocks = false, Func<ulong, IShaderFrontend?>? frontendOf = null,
        uint maxComputeSharedMemoryBytes = ShaderCompileRequest.OfflineComputeSharedMemoryBytes, bool subgroupVotesAsBallots = false,
        bool nonUniformSampledImageIndexing = false, bool roundingModeRteFloat32 = false, bool fmaFloat16 = false,
        PreparedComputePrograms? prepared = null, bool subgroupQuad = false, bool maximalReconvergence = false, bool keepsFloat16Denormals = false,
        bool denormPreserveFloat32 = false, bool ordersFloat16Zeros = false, bool denormFlushFloat32 = false, bool deviceWords = false)
    {
        compiled = null;
        layout = null;
        try
        {
            IShaderFrontend? frontend = null;
            Gen5ShaderProgram program;
            if (code.FrontendDomain != 0)
            {
                frontend = frontendOf?.Invoke(code.FrontendDomain);
                if (frontend is null)
                {
                    error = $"The shader frontend 0x{code.FrontendDomain:X16} is not registered.";
                    return false;
                }

                var shader = new RegisteredShader(code.Address, 0, code.CodeSize, 0, 0, 0, 0)
                {
                    Frontend = frontend,
                    FrontendUserData = code.FrontendUserData,
                };
                if (!frontend.TryDecode(code.CreateContext(), shader, ShaderStage.Compute, out program, out error))
                {
                    return false;
                }
            }
            else if (!Gen5ShaderTranslator.TryDecodeProgram(code.CreateContext(), code.Address, out program, out error))
            {
                return false;
            }

            var linked = record.Linked;
            if (linked is not null)
            {
                if (linked.BindlessHeap != bindlessHeap)
                    throw new InvalidOperationException("The linked prewarm binding policy differs from the host.");
                program = linked.Link(program);
            }
            if (CallsShaders(program))
                throw new InvalidOperationException("The prewarm program has unresolved shader calls.");
            if (linked is null && frontend is null) program = WithRemadeInstructions(program, code);
            var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, record.Hash, record.UserDataBase, record.UserDataCount,
                waveSize: record.Info.WaveSize, bindlessNullDescriptors: BindlessNullDescriptors, bindlessHeap: bindlessHeap,
                // Match LinkProgram's extraction policy; linked plans currently do not use stable image tables.
                stableImageLimits: linked is null ? stableImageLimits : default,
                callRecords: linked?.RuntimeRecords ?? false, callMarks: linked?.CallMarks ?? false,
                deviceRecordCounts: record.DeviceRecordCounts,
                normalizeBufferDescriptor: frontend?.NormalizeBufferDescriptor,
                hostBoundsConstants: frontend is { HostBoundsConstants: true },
                decodeAdditionalBufferFormat: frontend?.DecodeAdditionalBufferFormat,
                normalizeImageDescriptor: frontend?.NormalizeImageDescriptor,
                imageNormalizationVersion: frontend?.ImageNormalizationVersion,
                preferHeapRecords: record.PreferHeapRecords,
                deviceWords: deviceWords && !SpillsLocalDataShare(record.Info, null, maxComputeSharedMemoryBytes, hostWave64Supported, hostComputeSubgroup32),
                specializeSampledImageDimension: frontend?.SpecializeSampledImageDimension,
                samplerSelectedImageViews: frontend?.SamplerSelectedImageViews == true);
            // A record's storage image selects as the session keeps them (RuntimeImageSwizzle.Canonical).
            var specialization = ResourceMaterializer.CanonicalPrewarm(plan, record.Specialization);
            if (ResourceMaterializer.RecordsRetiredRuntimeFormat(plan, specialization))
            {
                error = string.Empty;
                return false;
            }

            var resources = ResourceMaterializer.ApplyTo(plan, specialization);
            layout = AllocateLayout(program, plan, resources, record.UserDataBase, record.UserDataCount, record.PushDataCursor,
                record.Info.DispatchThreadDimensions, usesBufferLengths: frontend?.RequiresExplicitBufferLengths ?? false,
                tableBlocks: tableBlocks, usesLocalDataShareSpill: SpillsLocalDataShare(record.Info, null, maxComputeSharedMemoryBytes,
                    hostWave64Supported, hostComputeSubgroup32));
            var request = BuildComputeRequest(plan, resources, layout, record.Info, record.SystemRegisters,
                sharedInt64Atomics, execGuardElision, signedZeroInfNanPreserve, hostWave64Supported, hostComputeSubgroup32,
                imageInt64Atomics, shaderDeviceClock, bufferInt64Atomics, robustBufferAccess2, nativeFloat16Conversions,
                maxComputeSharedMemoryBytes: maxComputeSharedMemoryBytes, subgroupVotesAsBallots: subgroupVotesAsBallots,
                nonUniformSampledImageIndexing: nonUniformSampledImageIndexing, roundingModeRteFloat32: roundingModeRteFloat32,
                fmaFloat16: fmaFloat16, subgroupQuad: subgroupQuad, maximalReconvergence: maximalReconvergence,
                keepsFloat16Denormals: keepsFloat16Denormals, denormPreserveFloat32: denormPreserveFloat32,
                ordersFloat16Zeros: ordersFloat16Zeros, denormFlushFloat32: denormFlushFloat32);
            // A linked record compiles without the translation cache. Its session looks the program up under the caller's
            // key, which carries the caller's device record count option; the record keeps only whether the linked plan has
            // counts (it never does), so a store under the key rebuilt below would never be read.
            if (record.Linked is not null)
            {
                return compiler.TryCompileProgram(request, out compiled, out error) && compiled is not null;
            }

            // A plain record translates through the translation cache under the key its session's translation has
            // (BuildProgramKey: the compute static state of its input, with the device record counts it was planned with;
            // CompilePermutation adds its user data, specialization and push data cursor), so the next prewarm of this build,
            // and the session's request for the variant, take the SPIR-V from disk instead of translating it again (seconds
            // each for the largest programs).
            var options = new StageCompileOptions { ComputeInfo = record.Info, ComputeSystemRegisters = record.SystemRegisters };
            if (!record.DeviceRecordCounts && plan.HasRecordCounts)
            {
                options = options.WithoutDeviceRecordCounts();
            }

            var state = new List<uint>();
            BuildStaticState(ShaderStage.Compute, options, state);
            var key = new ProgramKey(ShaderStage.Compute, record.Hash, record.UserDataCount, record.CodeSize,
                record.ContinuationAddressOffset, [.. state]);
            var translationKey = TranslationDiskCache.Key(key, record.UserDataBase, specialization, record.PushDataCursor, request);
            if (!TranslationDiskCache.TryTranslate(compiler, request, translationKey, out compiled, out error) || compiled is null)
            {
                return false;
            }

            if (translationKey is not null && frontend is null && (!record.DeviceRecordCounts || DeviceRecordCountPlan.Enabled) && !TranslationDiskCache.AddressInKey)
            {
                prepared?.Add(key, record.UserDataBase, record.PreferHeapRecords, program, plan, specialization,
                    record.PushDataCursor, record.SystemRegisters, translationKey);
            }

            return true;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static bool TryDecodeGraphicsPrewarm(ShaderCodeCapture code, ShaderStage stage, Func<ulong, IShaderFrontend?>? frontendOf,
        out Gen5ShaderProgram program, out IShaderFrontend? frontend, out string error)
    {
        frontend = null;
        if (code.FrontendDomain == 0)
        {
            return Gen5ShaderTranslator.TryDecodeProgram(code.CreateContext(), code.Address, out program, out error);
        }

        frontend = frontendOf?.Invoke(code.FrontendDomain);
        if (frontend is null)
        {
            program = default!;
            error = $"The shader frontend 0x{code.FrontendDomain:X16} is not registered.";
            return false;
        }

        var continuation = code.FrontendContinuationOffset == 0 ? 0 : unchecked(code.Address + code.FrontendContinuationOffset);
        var entrySize = code.FrontendEntryCodeSize;
        if (entrySize == 0)
        {
            entrySize = code.CodeSize;
            if (continuation != 0)
            {
                foreach (var range in code.Ranges)
                {
                    if (code.Address >= range.Address && code.Address - range.Address < (ulong)range.Bytes.Length)
                    {
                        entrySize = Math.Min(entrySize, (uint)((ulong)range.Bytes.Length - (code.Address - range.Address)));
                        break;
                    }
                }

                if (continuation > code.Address)
                {
                    entrySize = (uint)Math.Min(entrySize, continuation - code.Address);
                }
            }
        }

        var shader = new RegisteredShader(code.Address, 0, entrySize, 0, 0, continuation, checked(code.CodeSize - entrySize))
        {
            Frontend = frontend,
            FrontendUserData = code.FrontendUserData,
        };
        return frontend.TryDecode(code.CreateContext(), shader, stage, out program, out error);
    }

    private static SpecializedResourceInfo? GraphicsPrewarmResources(ShaderResourcePlan plan, ResourceSpecialization recorded,
        out ResourceSpecialization specialization)
    {
        specialization = ResourceMaterializer.CanonicalPrewarm(plan, recorded);
        if (plan.StableImageBindings != specialization.StableImageBindings ||
            plan.Info.Buffers.Count != specialization.BaseBufferCount || plan.Info.Images.Count > specialization.Images.Count)
        {
            return null;
        }

        return ResourceMaterializer.ApplyTo(plan, specialization);
    }

    // A recorded pixel program translated again as its session translated it (CreateEntry, then the specialized
    // translation through the translation cache); the caller compiles its pixel library.
    internal static bool TryCompilePixelPrewarm(PixelPrewarmRecord record, ShaderCodeCapture code, IGuestGpuBackend compiler,
        IShaderPipelineHost host, out IGuestCompiledShader? compiled, out BindingLayout? layout, out string error, out bool stale,
        Func<ulong, IShaderFrontend?>? frontendOf = null)
    {
        compiled = null;
        layout = null;
        stale = false;
        try
        {
            if (!TryDecodeGraphicsPrewarm(code, ShaderStage.Pixel, frontendOf, out var program, out var frontend, out error))
            {
                return false;
            }

            if (program.Instructions.Any(static instruction => instruction.Opcode == "SSwappcB64"))
            {
                error = "the recorded pixel program has shader calls";
                return false;
            }

            var plan = ShaderResourcePlan.Extract(program, ShaderStage.Pixel, record.Hash, record.UserDataBase, record.UserDataCount,
                waveSize: 32, bindlessNullDescriptors: BindlessNullDescriptors, bindlessHeap: host.SupportsBindlessHeap,
                stableImageLimits: host.GraphicsImageDescriptorLimits,
                deviceRecordCounts: DeviceRecordCountPlan.Enabled && record.DeviceRecordCounts,
                normalizeBufferDescriptor: frontend?.NormalizeBufferDescriptor,
                hostBoundsConstants: frontend is { HostBoundsConstants: true },
                decodeAdditionalBufferFormat: frontend?.DecodeAdditionalBufferFormat,
                normalizeImageDescriptor: frontend?.NormalizeImageDescriptor,
                imageNormalizationVersion: frontend?.ImageNormalizationVersion,
                preferHeapRecords: record.PreferHeapRecords, specializeSampledImageDimension: frontend?.SpecializeSampledImageDimension,
                samplerSelectedImageViews: frontend?.SamplerSelectedImageViews == true);
            if (GraphicsPrewarmResources(plan, record.Specialization, out var specialization) is not { } resources)
            {
                stale = true;
                return false;
            }

            layout = AllocateLayout(program, plan, resources, record.UserDataBase, record.UserDataCount, record.PushDataCursor, false,
                usesBufferLengths: frontend?.RequiresExplicitBufferLengths ?? false,
                tableBlocks: UsesTableBlocks(host, ShaderStage.Pixel),
                usesObjectId: record.Outputs.Any(static output => output.ObjectId != Gen5PixelObjectId.None),
                usesQuadCoverage: record.Info.QuadDrop != QuadDrop.None);
            var options = new StageCompileOptions
            {
                PixelInfo = record.Info,
                PixelOutputs = record.Outputs,
                PixelInputEnable = record.InputEnable,
                PixelInputAddress = record.InputAddress,
                PixelPerPixelSampleInputs = record.PerPixelSampleInputs,
                PixelSampleZeroState = record.SampleZeroState,
                PixelProvokingVertexLast = record.ProvokingVertexLast,
            };
            var request = BuildPixelRequest(host, plan, resources, layout, options);
            var state = new List<uint>();
            BuildStaticState(ShaderStage.Pixel, options, state);
            var key = new ProgramKey(ShaderStage.Pixel, record.Hash, record.UserDataCount, record.CodeSize,
                record.ContinuationAddressOffset, [.. state]);
            return TranslationDiskCache.TryTranslate(compiler, request,
                    TranslationDiskCache.Key(key, record.UserDataBase, specialization, record.PushDataCursor, request),
                    out compiled, out error) && compiled is not null;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return false;
        }
    }

    // A recorded vertex or mesh program translated again as its session translated it (CreateEntry, then the specialized
    // translation through the translation cache), with the task launch of a task-launched mesh program; the caller compiles
    // its pre-rasterization libraries.
    internal static bool TryCompileVertexPrewarm(VertexPrewarmRecord record, ShaderCodeCapture code, IGuestGpuBackend compiler,
        IShaderPipelineHost host, out IGuestCompiledShader? compiled, out BindingLayout? layout, out MeshTaskLaunchInfo? task,
        out string error, out bool stale, Func<ulong, IShaderFrontend?>? frontendOf = null)
    {
        compiled = null;
        layout = null;
        task = null;
        stale = false;
        try
        {
            var stage = record.Mesh ? ShaderStage.Mesh : ShaderStage.Vertex;
            if (!TryDecodeGraphicsPrewarm(code, stage, frontendOf, out var program, out var frontend, out error))
            {
                return false;
            }

            if (program.Instructions.Any(static instruction => instruction.Opcode == "SSwappcB64"))
            {
                error = "the recorded vertex program has shader calls";
                return false;
            }

            var options = new StageCompileOptions
            {
                VertexInfo = record.VertexInfo,
                MeshInfo = record.MeshInfo,
                RequiredVertexOutputCount = record.RequiredVertexOutputCount,
                PackedParameterMask = record.PackedParameterMask,
                MeshOutputLocationMask = record.MeshOutputLocationMask,
            };
            EmbeddedVertexFetchPlan? fetch = null;
            ShaderVertexInput[] vertexInputs = [];
            if (!record.Mesh && record.VertexInfo is { FetchEmbedded: true } vertexInfo)
            {
                (fetch, vertexInputs, program) = PrepareEmbeddedFetch(program, vertexInfo, record.UserDataBase, record.UserDataCount,
                    record.Hash, record.Address);
            }

            var plan = ShaderResourcePlan.Extract(program, stage, record.Hash, record.UserDataBase, record.UserDataCount,
                fetch?.Loads.Select(load => load.Pc).ToHashSet(), waveSize: record.Mesh ? record.MeshInfo!.Geometry.WaveSize : 32u,
                dynamicUserData: record.VertexInfo?.StartInstanceUserData ?? -1,
                bindlessNullDescriptors: BindlessNullDescriptors, bindlessHeap: host.SupportsBindlessHeap,
                stableImageLimits: host.GraphicsImageDescriptorLimits,
                deviceRecordCounts: DeviceRecordCountPlan.Enabled && record.DeviceRecordCounts,
                normalizeBufferDescriptor: frontend?.NormalizeBufferDescriptor,
                hostBoundsConstants: frontend is { HostBoundsConstants: true },
                decodeAdditionalBufferFormat: frontend?.DecodeAdditionalBufferFormat,
                normalizeImageDescriptor: frontend?.NormalizeImageDescriptor,
                imageNormalizationVersion: frontend?.ImageNormalizationVersion,
                preferHeapRecords: record.PreferHeapRecords, specializeSampledImageDimension: frontend?.SpecializeSampledImageDimension,
                samplerSelectedImageViews: frontend?.SamplerSelectedImageViews == true);
            if (GraphicsPrewarmResources(plan, record.Specialization, out var specialization) is not { } resources)
            {
                stale = true;
                return false;
            }

            layout = AllocateLayout(program, plan, resources, record.UserDataBase, record.UserDataCount, record.PushDataCursor, false,
                usesMeshDrawParameters: record.Mesh, pushDataAtTop: PushDataAtTop(stage), tableBlocks: UsesTableBlocks(host, stage),
                usesBufferLengths: frontend?.RequiresExplicitBufferLengths ?? false, usesMeshLocalDataPool: UsesMeshLocalDataPool(host, record.MeshInfo));
            var request = record.Mesh
                ? BuildMeshRequest(host, plan, resources, layout, options)
                : BuildVertexRequest(host, plan, resources, layout, options, vertexInputs);
            task = TaskLaunch(request);
            var state = new List<uint>();
            BuildStaticState(stage, options, state);
            var key = new ProgramKey(stage, record.Hash, record.UserDataCount, record.CodeSize, record.ContinuationAddressOffset,
                [.. state]);
            return TranslationDiskCache.TryTranslate(compiler, request,
                    TranslationDiskCache.Key(key, record.UserDataBase, specialization, layout.AllocationCursor, request),
                    out compiled, out error) && compiled is not null;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return false;
        }
    }

    // A fill kernel computes its thread index, moves one constant into a VGPR and stores it once.
    internal static uint? FindConstantStoreValue(Gen5ShaderProgram program)
    {
        var constants = new Dictionary<uint, uint>();
        uint? stored = null;
        foreach (var instruction in program.Instructions)
        {
            switch (instruction.Opcode)
            {
                case "SEndpgm" or "SWaitcnt" or "SNop" or "SInstPrefetch":
                    continue;
                case "VLshlAddU32" or "VMadU32U24" or "VAddU32" or "VAddI32" or "VAddNcU32" or "VLshlrevB32":
                    // Index arithmetic; a register it writes is no longer a known constant.
                    foreach (var destination in instruction.Destinations)
                    {
                        if (destination.Kind == Gen5OperandKind.VectorRegister) constants.Remove(destination.Value);
                    }

                    continue;
                case "VMovB32":
                {
                    if (instruction.Destinations.Count != 1 || instruction.Destinations[0].Kind != Gen5OperandKind.VectorRegister ||
                        instruction.Sources.Count != 1 || !TryDecodeIntegerConstant(instruction.Sources[0], out var value))
                    {
                        return null;
                    }

                    constants[instruction.Destinations[0].Value] = value;
                    continue;
                }

                case "BufferStoreFormatX" or "BufferStoreDword":
                {
                    if (stored.HasValue || instruction.Control is not Gen5BufferMemoryControl control ||
                        !constants.TryGetValue(control.VectorData, out var value))
                    {
                        return null;
                    }

                    stored = value;
                    continue;
                }

                default:
                    return null;
            }
        }

        return stored;
    }

    private static bool TryDecodeIntegerConstant(Gen5Operand operand, out uint value)
    {
        value = 0;
        if (operand.Kind == Gen5OperandKind.LiteralConstant)
        {
            value = operand.Value;
            return true;
        }

        if (operand.Kind != Gen5OperandKind.EncodedConstant)
        {
            return false;
        }

        // Inline integers: 128..192 are 0..64, 193..208 are -1..-16.
        if (operand.Value is >= 128 and <= 192)
        {
            value = operand.Value - 128;
            return true;
        }

        if (operand.Value is >= 193 and <= 208)
        {
            value = unchecked((uint)(192 - (int)operand.Value));
            return true;
        }

        return false;
    }

    private static ShaderProgramInfo CreateProgramInfo(
        ShaderSource source,
        ProgramSourceEntry entry,
        SpecializedResourceInfo resources,
        BindingLayout layout,
        ShaderCompileRequest request, uint? inputLocationMask)
    {
        var info = resources.Info;
        var buffers = new BufferResourceInfo[info.Buffers.Count];
        for (var index = 0; index < buffers.Length; index++)
        {
            var buffer = info.Buffers[index];
            buffers[index] = new BufferResourceInfo(buffer.Read, buffer.Written, buffer.Atomic, buffer.Formatted, buffer.Scalar, buffer.MaxByteExtent,
                index < request.ConstantReach.Length ? request.ConstantReach[index] : 0);
        }

        var images = new ImageResourceInfo[info.Images.Count];
        for (var index = 0; index < images.Length; index++)
        {
            var image = info.Images[index];
            var resourceClass = image.ResourceClass switch
            {
                ShaderCompiler.Resources.ImageResourceClass.Sampled => ImageResourceClass.Sampled,
                ShaderCompiler.Resources.ImageResourceClass.Storage => ImageResourceClass.Storage,
                _ => ImageResourceClass.None,
            };
            images[index] = new ImageResourceInfo(resourceClass, image.Written);
        }

        var fetchComponents = new byte[VertexInputInfo.MaxBuffers];
        foreach (var input in entry.VertexInputs)
        {
            if (input.Location < (uint)fetchComponents.Length)
            {
                fetchComponents[input.Location] = (byte)input.ComponentCount;
            }
        }

        return new ShaderProgramInfo
        {
            Stage = source.Stage switch
            {
                ShaderStage.Vertex => ShaderStageKind.Vertex,
                ShaderStage.Pixel => ShaderStageKind.Pixel,
                ShaderStage.Mesh => ShaderStageKind.Mesh,
                ShaderStage.TessellationEvaluation => ShaderStageKind.TessellationEvaluation,
                _ => ShaderStageKind.Compute,
            },
            Hash = source.Hash,
            Frontend = source.Registered.Frontend,
            TessellationFactorBuffer = request.TessellationHull is { } hull
                ? checked((int)Gen5TessellationLowering.FindFactorBuffer(entry.Plan, hull.HullEntryPc)) : -1,
            UsesTessellationLocalDataRing = request.TessellationHull is not null && entry.Program.TessellationRegisters.LocalDataRing,
            UserDataBase = source.UserDataBase,
            UserDataCount = (uint)source.UserData.Length,
            ParameterExportMask = entry.Program.ParameterExportMask,
            InputLocationMask = inputLocationMask,
            PixelProvokingVertexLast = request.PixelProvokingVertexLast,
            PixelColorExportMasks = entry.Program.PixelColorExportMasks,
            VertexOffsetScalarRegister = entry.EmbeddedFetch?.VertexOffsetScalarRegister ?? ShaderProgramInfo.NoScalarRegister,
            InstanceOffsetScalarRegister = entry.EmbeddedFetch?.InstanceOffsetScalarRegister ?? ShaderProgramInfo.NoScalarRegister,
            UsesDeviceAddresses = info.UsesDeviceAddresses,
            WritesDeviceAddresses = info.WritesDeviceAddresses,
            CountsThroughDeviceAddresses = info.CountsThroughDeviceAddresses,
            IsLinked = info.IsLinked,
            DeviceAddressReadsBounded = entry.Plan.DeviceAddressReadsBounded,
            DeviceAddressReadsWindowed = entry.Plan.DeviceAddressReadsWindowed,
            DeviceAddressWindowBytes = entry.Plan.DeviceAddressWindowBytes,
            ConstantStoreValue = FindConstantStoreValue(entry.Program),
            HasBitwiseExclusiveOr = entry.HasBitwiseExclusiveOr,
            ConstantFill = entry.ConstantFill,
            BoundedFill = entry.BoundedFill,
            HtileMaskShader = entry.HtileMaskShader,
            BoundedCopy = entry.BoundedCopy,
            HtileMaskedFill = entry.HtileMaskedFill,
            StoresUniformValues = entry.StoresUniformValues,
            Buffers = buffers,
            Images = images,
            SamplerCount = info.Samplers.Count,
            WaveSize = request.WaveSize,
            ScratchDwords = request.ScratchDwords,
            VertexFetchComponents = fetchComponents,
            Resources = resources,
            ComputeSystemRegisters = request.ComputeSystemRegisters,
            Plan = entry.Plan,
            Bindings = layout,
            CallRecordCallees = request.CallRecordCallees,
            MeshTask = TaskLaunch(request),
        };
    }

    // What a task-launched mesh program's pipelines specialize the generic task stage with; the prewarm takes the same.
    internal static MeshTaskLaunchInfo? TaskLaunch(ShaderCompileRequest request) => request.Mesh is { TaskLaunched: true } mesh
        ? new MeshTaskLaunchInfo(mesh.InputPrimitiveCountPerWorkgroup, mesh.InputPointList,
            MeshInstancePacking.Enabled && !mesh.InputTriangleStrip && !mesh.InputLineList, mesh.TaskIndexed)
        : null;
}

// Writes each compiled module and its decoded listing when the dump switch is on.
internal static class CompiledShaderDump
{
    internal static bool ShouldWrite(ulong shaderAddress, ulong? shaderHash)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_DUMP_SPIRV"), "1", StringComparison.Ordinal))
        {
            return false;
        }

        var addressFilter = Environment.GetEnvironmentVariable("SHARPEMU_DUMP_SPIRV_ADDRESS");
        if (!string.IsNullOrWhiteSpace(addressFilter))
        {
            var span = addressFilter.AsSpan();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                span = span[2..];
            }

            if (!ulong.TryParse(span, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var filteredAddress) ||
                shaderAddress != filteredAddress)
            {
                return false;
            }
        }

        var hashFilter = Environment.GetEnvironmentVariable("SHARPEMU_DUMP_SPIRV_HASH");
        if (!string.IsNullOrWhiteSpace(hashFilter))
        {
            foreach (var filter in hashFilter.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var span = filter.AsSpan();
                if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    span = span[2..];
                }

                if (ulong.TryParse(span, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var filteredHash) &&
                    shaderHash == filteredHash)
                {
                    return true;
                }
            }

            return false;
        }

        return true;
    }

    internal static string GetBasePath(string stage, ulong shaderAddress, ulong hash)
    {
        var directory = Environment.GetEnvironmentVariable("SHARPEMU_SHADER_SPIRV_DUMP_DIR");
        if (string.IsNullOrWhiteSpace(directory))
        {
            directory = Path.Combine(SharpEmuPaths.DataRoot, "shader-dumps");
        }

        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{shaderAddress:X16}-{hash:X16}.{stage}");
    }

    public static void Write(string stage, ulong shaderAddress, ulong hash, IGuestCompiledShader shader, Gen5ShaderProgram program)
    {
        if (shader.Payload.Length == 0 || !ShouldWrite(shaderAddress, hash)) return;
        var basePath = GetBasePath(stage, shaderAddress, hash);
        var lines = new List<string>(program.Instructions.Count + 2)
        {
            $"address=0x{program.Address:X16}",
            "pc words opcode destinations <- sources control",
        };
        foreach (var instruction in program.Instructions)
        {
            lines.Add(
                $"0x{instruction.Pc:X4} {string.Join('_', instruction.Words.Select(static word => $"{word:X8}"))} {instruction.Opcode} " +
                $"{string.Join(',', instruction.Destinations)} <- {string.Join(',', instruction.Sources)} {instruction.Control}");
        }

        try
        {
            File.WriteAllBytes($"{basePath}.{shader.PayloadFileExtension}", shader.Payload);
            File.WriteAllLines($"{basePath}.ir.txt", lines);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[SHADER][WARN] Cannot write the compiled shader dump: {exception.Message}");
        }
    }
}
