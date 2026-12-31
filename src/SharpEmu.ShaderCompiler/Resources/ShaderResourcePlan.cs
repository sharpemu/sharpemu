// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Generic;
using System.Linq;

namespace SharpEmu.ShaderCompiler.Resources;

// Converts a frontend's descriptor to the common buffer layout without changing guest memory.
public delegate uint[] BufferDescriptorNormalizer(ReadOnlySpan<uint> words);
public delegate uint[] ImageDescriptorNormalizer(ReadOnlySpan<uint> words, ShaderStage stage, ulong shaderHash, string source);

// An image access whose descriptor comes from a material-table key: the emitter reads
// the key and selects the heap candidate at run time.
public sealed record IndirectImageAccess(int MemoryIndex, ScalarValue Key, uint HeapSource)
{
    public bool KeyIsAddressOffset { get; init; }
    public uint[]? AlternateDescriptorSlots { get; init; }
}

// The immutable resource analysis of one program: graph, descriptor sources, flattened
// reads and dense tables. Built once, materialised per draw, free of any draw's user data.
public sealed partial class ShaderResourcePlan
{
    private ShaderResourcePlan(ScalarValueGraph graph, ShaderStage stage, ulong hash)
    {
        Graph = graph;
        Stage = stage;
        Hash = hash;
    }

    private static (uint Wait, uint Test, uint Done)? FindPixelOrder(IReadOnlyList<Gen5ShaderInstruction> code)
    {
        static bool TestsExitingWave(Gen5ShaderInstruction add, Gen5ShaderInstruction compare) =>
            add.Opcode == "SAddI32" && add.Sources.Any(s => s.Kind == Gen5OperandKind.EncodedConstant && s.Value == 239) &&
            compare.Opcode == "SCmpGeU32" && compare.Sources[1] == add.Destinations[0];

        // POPS_PACKER, initial test of POPS_EXITING_WAVE_ID, then sleep and retry until the collision clears.
        for (var i = 0; i + 8 < code.Count; i++)
        {
            if (code[i].Opcode != "SSetregB32" || code[i].Sources is not [_, var hwreg] || (hwreg.Value & 63) != 25 ||
                !TestsExitingWave(code[i + 1], code[i + 2]) ||
                code[i + 3].Opcode != "SCbranchScc0" || !Ir.Gen5IrBranchResolver.Instance.TryGetBranchTarget(code[i + 3], out var exit) || exit != code[i + 8].Pc ||
                code[i + 4].Opcode != "SSleep" || !TestsExitingWave(code[i + 5], code[i + 6]) ||
                code[i + 7].Opcode != "SCbranchScc1" || !Ir.Gen5IrBranchResolver.Instance.TryGetBranchTarget(code[i + 7], out var loop) || loop != code[i + 4].Pc)
                continue;

            for (var j = i + 8; j < code.Count; j++)
                if (code[j].Opcode == "SSendmsg" && code[j].Words is [var message] && (message & 15) == 7) return (code[i].Pc, code[i + 2].Pc, code[j].Pc);
        }
        return null;
    }

    public ScalarValueGraph Graph { get; }
    public BufferDescriptorNormalizer? NormalizeBufferDescriptor { get; private init; }
    public Func<uint, (uint DataFormat, uint NumberFormat)?>? DecodeAdditionalBufferFormat { get; private init; }
    public ImageDescriptorNormalizer? NormalizeImageDescriptor { get; private init; }
    public bool HostBoundsConstants { get; private init; }
    public Func<ImageDimension, uint, ImageDimension>? SpecializeSampledImageDimension { get; private init; }
    public Func<long>? ImageNormalizationVersion { get; private init; }
    public ShaderStage Stage { get; }
    public ulong Hash { get; }

    // The layout of this plan's loop-selected image tables: the most candidates and keys any of
    // them has needed so far (see ResourceMaterializer.FitSharedImageTables).
    internal int SharedImageCandidates;
    internal int SharedImageKeys;
    public uint UserDataBase => Graph.UserDataBase;
    public uint UserDataCount => Graph.UserDataCount;
    public MemoryAccessTable Memory => Graph.Memory;
    public IReadOnlyList<DescriptorSource> DescriptorSources { get; private set; } = [];
    public IReadOnlyList<uint> MaterializationSources { get; private set; } = [];
    public IReadOnlyList<ResourceBranchBlock> ResourceBranches { get; private set; } = [];
    // Whether a plan with ResourceBranches writes memory, and the static buffers it writes through, which may be none
    // when it writes only LDS or scratch (ResourceBranchWriteGuard).
    public bool ResourceBranchesWithWrites { get; private set; }
    public IReadOnlyList<uint> ResourceBranchWrites { get; private set; } = [];
    public IReadOnlyList<ResourceTableRead> TableReads { get; private set; } = [];
    public IReadOnlyDictionary<int, uint> FlattenedSlotByMemoryIndex { get; private set; } = new Dictionary<int, uint>();
    public IReadOnlyList<ScalarValue> DynamicReads { get; private set; } = [];
    public IReadOnlyList<byte> CleanFlatSlots { get; private set; } = [];
    public IReadOnlyList<IndirectImageAccess> IndirectImages { get; private set; } = [];
    public IReadOnlyList<BufferCandidateTablePlan> BufferCandidateTables { get; private set; } = [];
    public bool RequiresSpecializationMemory { get; private set; }
    public ShaderResourceInfo Info { get; private set; } = new();

    public bool StableImageBindings { get; private set; }
    internal StableImageDescriptorLimits ImageLimits { get; private set; }
    internal bool FixedDenseStorageTables { get; private set; }

    internal bool SharesTranslation { get; private set; }

    internal RawReadPrefetchPlan? RawReadPrefetch { get; set; }
    private readonly object _compileGate = new();
    private CompiledResourceEvaluator? _compiledEvaluator;
    private CompiledResourceTransaction? _compiledTransaction;
    private CompiledResourceTransaction? _compiledTableTransaction;
    private CompiledBranchTransaction? _compiledBranches;
    internal ResourceMaterializer.SpecializationGuard? SpecializationGuard;
    private int _compiledEvaluatorState;

    private sealed record ProgramBox(MaterializationProgram? Program, string Ineligibility);

    private ProgramBox? _materializationProgram;

    internal MaterializationProgram? MaterializationProgram =>
        (Volatile.Read(ref _materializationProgram) ?? InitializeMaterializationProgram()).Program;

    internal string MaterializationProgramIneligibility =>
        (Volatile.Read(ref _materializationProgram) ?? InitializeMaterializationProgram()).Ineligibility;

    private ProgramBox InitializeMaterializationProgram()
    {
        var program = Resources.MaterializationProgram.Build(this, out var reason);
        var built = new ProgramBox(program, reason);
        return Interlocked.CompareExchange(ref _materializationProgram, built, null) ?? built;
    }

    private sealed record BranchSelectionBox(MaterializationProgram.BranchSelection? Selection);

    private BranchSelectionBox? _branchSelection;

    // The materialization program's branch selection, built on first use; null leaves the selection to the evaluator.
    internal MaterializationProgram.BranchSelection? BranchSelection =>
        (Volatile.Read(ref _branchSelection) ?? InitializeBranchSelection()).Selection;

    private BranchSelectionBox InitializeBranchSelection()
    {
        var built = new BranchSelectionBox(Resources.MaterializationProgram.BranchSelection.Build(this));
        return Interlocked.CompareExchange(ref _branchSelection, built, null) ?? built;
    }

    internal object?[]? SpecializationMemos;
    internal int NextSpecializationMemo;

    // Only whole evaluations count toward compilation. Single values can reuse a compiled plan.
    internal const int CompileAfterRequests = 64;
    private int _compileRequests;

    private bool RequestCompiled()
    {
        if (Volatile.Read(ref _compiledEvaluatorState) == 2) return true;
        if (Interlocked.Increment(ref _compileRequests) >= CompileAfterRequests &&
            Interlocked.CompareExchange(ref _compiledEvaluatorState, 1, 0) == 0) CompiledResourceEvaluator.Enqueue(this);
        return false;
    }

    internal CompiledResourceEvaluator? CompiledEvaluator => Volatile.Read(ref _compiledEvaluatorState) == 2 ? _compiledEvaluator : null;

    internal CompiledResourceEvaluator? CompileEvaluatorNow()
    {
        lock (_compileGate)
        {
            if (Volatile.Read(ref _compiledEvaluatorState) == 2) return _compiledEvaluator;
            CompileRangesNow();
            CompiledResourceEvaluator? compiled;
            try
            {
                compiled = CompiledResourceEvaluator.Build(this);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                compiled = null;
            }

            try
            {
                _compiledTransaction = CompiledResourceTransaction.Build(this);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _compiledTransaction = null;
            }

            try
            {
                _compiledTableTransaction = CompiledResourceTransaction.Build(this, tableOnly: true);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _compiledTableTransaction = null;
            }

            try
            {
                _compiledBranches = CompiledBranchTransaction.Build(this);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _compiledBranches = null;
            }

            _compiledEvaluator = compiled;
            Volatile.Write(ref _compiledEvaluatorState, 2);
            return compiled;
        }
    }

    internal CompiledResourceTransaction? CompiledTransaction => RequestCompiled() ? _compiledTransaction : null;

    internal CompiledResourceTransaction? CompiledTableTransaction => RequestCompiled() ? _compiledTableTransaction : null;

    // The compiled form of a branch plan's selected sources (CompiledBranchTransaction); null for other plans and
    // until the SRT compiler has built it.
    internal CompiledBranchTransaction? CompiledBranches => RequestCompiled() ? _compiledBranches : null;

    // The handles each memory access reads, after flattened reads were replaced.
    public MemoryAccessBinding?[] Accesses { get; private set; } = [];

    // A finished plan evaluates only address windows and the function buffers of a linked program from their accesses.
    internal void ReleaseAccesses()
    {
        Graph.Accesses = null!;
        if (!DeviceAddressReadsWindowed && Graph.Program.FunctionBufferAccesses.Count == 0) Accesses = null!;
    }

    // The image accesses whose image or sampler is a bindless heap record, and the heap V#s they read.
    public IReadOnlyList<HeapRecordAccess> HeapRecords { get; private set; } = [];
    public IReadOnlyList<HeapRecordSource> HeapRecordSources { get; private set; } = [];

    // The heap view a heap record access reads: its heap V#, descriptor kind and immediate offset.
    public HeapRecordSource HeapRecordSourceOf(HeapRecordAccess record)
    {
        var heap = DescriptorSources[(int)record.Source].Heap!;
        return new HeapRecordSource(heap.HeapSource, record.Sampler, heap.Immediate, heap.R128, heap.PointeeOffset);
    }

    // That view's number among HeapRecordSources.
    public int HeapViewOf(HeapRecordAccess record)
    {
        var source = HeapRecordSourceOf(record);
        for (var view = 0; view < HeapRecordSources.Count; view++)
        {
            if (HeapRecordSources[view] == source)
            {
                return view;
            }
        }

        throw new InvalidOperationException("A heap record access has no heap view.");
    }

    // The image accesses whose image or sampler a linked callee's call record holds, and what each callee reads through its
    // records' arguments besides them (by its slot among the program's call targets; empty unless linked with run-time
    // arguments).
    public IReadOnlyList<CallRecordAccess> CallRecords { get; private set; } = [];
    public IReadOnlyList<CallRecordCalleePlan> CallRecordCallees { get; private set; } = [];

    // The argument pair each run-time call entry keeps (ScalarValueGraph.CallRecordArguments), after flattened reads were
    // replaced as in the accesses.
    public IReadOnlyDictionary<uint, (ScalarValue Low, ScalarValue High)> CallRecordArguments { get; private set; } =
        new Dictionary<uint, (ScalarValue Low, ScalarValue High)>();

    // The accesses whose bindless image or sampler descriptor reads as null.
    public IReadOnlyList<uint> NullBindlessDescriptorPcs { get; private set; } = [];

    // Planned with every word the host does not bind with left to the shader (Extract's deviceWords), or able to be. The shader
    // pays for reading them, and a dispatch that could replay its recording by the host words of its table
    // (RenderRecorder.UnreplayableReason) no longer can, so that plan is for a program whose host keeps waiting for the GPU to
    // write its words.
    public bool DeviceWords { get; private set; }
    public bool CanUseDeviceWords { get; private set; }

    // Planned with preferHeapRecords (see ResourceTracker.Track).
    public bool PreferredHeapRecords { get; private set; }

    // An indirect image table candidate of another kind than the table's first image reads as null, as a shared
    // selector's always does, instead of failing the materialization. Set once by the program cache when such a table
    // cannot be read from the bindless heap; tables of one kind materialize the same either way.
    public bool NullIncompatibleImageCandidates { get; set; }

    // A lane-chosen indirect image table too large to enumerate fails the materialization (OversizedImageTable) instead of
    // reading as null, so the program cache can plan it again with heap records, which read the descriptor at run time.
    // Set by the cache for a host with a bindless heap; NullIncompatibleImageCandidates then restores the null read.
    public bool ReplanOversizedImageTables { get; set; }

    public static ShaderResourcePlan Extract(Gen5ShaderProgram program, ShaderStage stage, ulong hash, uint userDataBase, uint userDataCount,
        IReadOnlySet<uint>? fixedFunctionVertexLoads = null, Action<ShaderResourcePlan>? beforeResourceTracking = null, uint waveSize = 64,
        bool bindlessNullDescriptors = false, bool bindlessHeap = false, bool callRecords = false, bool callMarks = false,
        int dynamicUserData = -1, BufferDescriptorNormalizer? normalizeBufferDescriptor = null,
        ImageDescriptorNormalizer? normalizeImageDescriptor = null, Func<long>? imageNormalizationVersion = null,
        StableImageDescriptorLimits stableImageLimits = default, bool? scalarDataOnDevice = null,
        bool? deviceRecordCounts = null, bool? runtimeImageSwizzles = null, bool preferHeapRecords = false,
        bool? runtimeBufferFormats = null, bool deviceWords = false,
        Func<ImageDimension, uint, ImageDimension>? specializeSampledImageDimension = null,
        Func<uint, (uint DataFormat, uint NumberFormat)?>? decodeAdditionalBufferFormat = null,
        bool samplerSelectedImageViews = false, bool hostBoundsConstants = false)
    {
        var finished = program;
        program = program.Held();
        // Mesh system inputs are not uniform user data, even when a GS pointer occupies s0:s1.
        var graph = ScalarGraphDiskCache.Build(program, userDataBase, userDataCount, fixedFunctionVertexLoads, waveSize,
            excludedUserDataRegisters: stage == ShaderStage.Mesh ? 0xFCUL : 0, dynamicUserData: dynamicUserData);
        var plan = new ShaderResourcePlan(graph, stage, hash)
        {
            NormalizeBufferDescriptor = normalizeBufferDescriptor,
            DecodeAdditionalBufferFormat = decodeAdditionalBufferFormat,
            HostBoundsConstants = hostBoundsConstants,
            NormalizeImageDescriptor = normalizeImageDescriptor,
            SpecializeSampledImageDimension = specializeSampledImageDimension,
            ImageNormalizationVersion = imageNormalizationVersion,
        };
        var recordCounts = DeviceRecordCountPlan.Create(graph, stage);
        plan.HasRecordCounts = recordCounts is not null;
        plan.DeviceRecordCounts = (deviceRecordCounts ?? DeviceRecordCountPlan.Enabled) ? recordCounts : null;
        var reads = ResourceTableReadPlanner.Plan(graph, stage, hash, scalarDataOnDevice ?? ScalarDataReadPolicy.Enabled, plan.DeviceRecordCounts,
            deviceWords, bindlessHeap);
        plan.DeviceWords = deviceWords && reads.ScalarDataOnDevice;
        plan.CanUseDeviceWords = !deviceWords && reads.ScalarDataOnDevice && reads.Reads.Count != 0;
        var memo = new Dictionary<ScalarValue, ScalarValue>();
        ScalarValue Rewrite(ScalarValue value) => graph.Substitute(value, reads.Replacements, memo);
        ScalarValue RewriteRead(ScalarValue read)
        {
            // A flattened read keeps its own root; only its handle and offset are rewritten.
            var handle = Rewrite(read.Operands[0]);
            var offset = Rewrite(read.Operands[1]);
            return ReferenceEquals(handle, read.Operands[0]) && ReferenceEquals(offset, read.Operands[1])
                ? read
                : graph.MemoryRead(read.Kind, handle, offset, read.MemoryIndex);
        }

        plan.TableReads = reads.Reads.Select(read => new ResourceTableRead(RewriteRead(read.Value), read.FlatOffset)).ToList();
        plan.FlattenedSlotByMemoryIndex = reads.FlattenedSlotByMemoryIndex;
        plan.DynamicReads = reads.DynamicReads.Select(RewriteRead).ToList();
        plan.Accesses = new MemoryAccessBinding?[graph.Accesses.Length];
        for (var index = 0; index < graph.Accesses.Length; index++)
        {
            if (graph.Accesses[index] is not { } access)
            {
                continue;
            }

            plan.Accesses[index] = new MemoryAccessBinding(
                access.Handle is null ? null : Rewrite(access.Handle),
                access.SamplerHandle is null ? null : Rewrite(access.SamplerHandle),
                access.Read is null ? null : (reads.Replacements.ContainsKey(access.Read) ? RewriteRead(access.Read) : Rewrite(access.Read)),
                access.Offset is null ? null : Rewrite(access.Offset),
                access.Active is null ? null : Rewrite(access.Active));
        }

        plan.CallRecordArguments = graph.CallRecordArguments.ToDictionary(
            static entry => entry.Key, entry => (Rewrite(entry.Value.Low), Rewrite(entry.Value.High)));

        if (stage == ShaderStage.Pixel && FindPixelOrder(program.Instructions) is { } order)
        {
            plan.Memory.PixelOrder = order;
            // A texture fetch can return stale data across a pixel interlock. Read through the matching storage view.
            for (var i = 0; i < plan.Memory.Count; i++)
            {
                var load = plan.Memory[i];
                if (load.Opcode != "ImageLoad" || load.Pc < order.Wait || load.Pc >= order.Done || plan.Accesses[i]?.Handle is not { } handle)
                    continue;
                for (var j = 0; j < plan.Memory.Count; j++)
                {
                    var store = plan.Memory[j];
                    if (store.Opcode == "ImageStore" && store.Pc >= order.Wait && store.Pc < order.Done &&
                        store.ImageDimension == load.ImageDimension && store.ImageR128 == load.ImageR128 &&
                        plan.Accesses[j]?.Handle is { } other && graph.Equivalent(handle, other))
                    {
                        load.ImageClass = ImageResourceClass.Storage;
                        break;
                    }
                }
            }
        }

        // Diagnostics observe rewritten values before descriptor validation.
        beforeResourceTracking?.Invoke(plan);
        var tracked = ResourceTracker.Track(plan, bindlessNullDescriptors, bindlessHeap, callRecords, preferHeapRecords,
            samplerSelectedImageViews);
        plan.DescriptorSources = tracked.Sources;
        plan.Info = tracked.Info;
        plan.Info.NonUniformImageIndexing = bindlessHeap;
        plan.SharesTranslation = SharedTranslationPolicy.Prefers(program, stage);
        if (plan.SharesTranslation) SharedTranslationPolicy.AssignFormatSlots(plan.Info);
        plan.NullBindlessDescriptorPcs = tracked.NullBindlessDescriptorPcs;
        plan.PreferredHeapRecords = preferHeapRecords && bindlessHeap;
        plan.HeapRecords = tracked.HeapRecords;
        plan.CallRecords = tracked.CallRecords;
        plan.HeapRecordSources = tracked.HeapRecords
            .Select(record => plan.HeapRecordSourceOf(record))
            .Distinct()
            .ToList();
        plan.Info.HeapViewCount = (uint)plan.HeapRecordSources.Count;
        // A call of a function that the program does not hold runs none of it and leaves a record in the fault buffer.
        plan.Info.IsLinked = program.Instructions.Any(instruction => instruction.Control is ShaderCallFaultControl);
        plan.Info.UsesDeviceAddresses |= plan.Info.IsLinked;
        // A program with shader calls, or a program with many device-address dwords (CompactMemoryAccessPolicy),
        // reads device addresses without branches; an access it does not make reads the host's fallback address.
        if (plan.Info.UsesDeviceAddresses &&
            (Gen5ShaderCallLinker.IsLinked(program) || CompactMemoryAccessPolicy.Prefers(plan)))
            plan.Info.UsesDeviceAddressFallback = true;
        if (callMarks && program.Instructions.Any(static instruction => instruction.Control is ShaderCallFaultControl { ReturnPc: not null }))
            plan.Info.UsesCallMarks = true;
        // Storage image selects as shader data (RuntimeImageSwizzle, SHARPEMU_RUNTIME_IMAGE_SWIZZLE unless the caller says).
        plan.Info.UsesRuntimeImageSwizzles = runtimeImageSwizzles ?? RuntimeImageSwizzle.Enabled;
        // The formatted loads of a compute program with compact device access or a shared translation read their V#'s word 3
        // from shader data (BindingLayout.BufferFormatsDword), so one module serves every format a dispatch binds; the
        // specialization keeps the invalid format for these buffers. Other programs, other formatted stores and the graphics
        // stages, whose vertex and mesh loads take specialized paths, keep it baked.
        if (stage == ShaderStage.Compute && (runtimeBufferFormats ?? (plan.SharesTranslation || plan.Info.UsesDeviceAddressFallback)))
        {
            var formatSlot = plan.Info.Buffers.Count(static buffer => buffer.FormatSlot >= 0);
            foreach (var buffer in plan.Info.Buffers)
                if (buffer.Formatted && !buffer.Written) buffer.FormatSlot = formatSlot++;
        }
        plan.IndirectImages = tracked.IndirectImages;
        plan.BufferCandidateTables = tracked.BufferCandidateTables;
        plan.DynamicReads = plan.DynamicReads.Where(read => !tracked.IndirectReads.Contains(read)).ToList();

        if (plan.Info.Images.Any(RuntimeDepthCompare.CanPair) && stableImageLimits.Fits(plan, pairedCompare: true))
            RuntimeDepthCompare.AddViews(plan.Info);
        var materialization = new List<uint>();
        foreach (var buffer in plan.Info.Buffers)
        {
            materialization.Add(buffer.Source);
        }

        foreach (var image in plan.Info.Images)
        {
            if (plan.DescriptorSources[(int)image.Source].IndirectImage is not null)
            {
                plan.RequiresSpecializationMemory = true;
            }
            else
            {
                materialization.Add(image.Source);
            }
        }

        foreach (var sampler in plan.Info.Samplers)
        {
            materialization.Add(sampler.Source);
        }

        plan.MaterializationSources = materialization;

        var cleanSlots = new byte[plan.TableReads.Count];
        foreach (var image in plan.Info.Images)
        {
            if (plan.DescriptorSources[(int)image.Source].IndirectImage is not { } indirect)
            {
                continue;
            }

            if (indirect.DirectCandidates is { } directCandidates)
            {
                foreach (var candidate in directCandidates)
                    plan.MarkCleanFlatSlots(plan.DescriptorSources[(int)candidate.Source], cleanSlots);
            }
            else if (indirect.Dense)
            {
                plan.MarkCleanFlatSlots(plan.DescriptorSources[(int)indirect.HeapSource], cleanSlots);
                if (indirect.WaveIndexed is not null)
                    plan.MarkHeapReadSlots(plan.DescriptorSources[(int)indirect.HeapSource], cleanSlots);
            }
            else
            {
                plan.MarkCleanFlatSlots(plan.DescriptorSources[(int)indirect.MaterialSource], cleanSlots);
                plan.MarkCleanFlatSlots(plan.DescriptorSources[(int)indirect.HeapSource], cleanSlots);
            }
        }

        plan.CleanFlatSlots = cleanSlots;
        plan.ResourceBranches = ResourceBranchBlock.Build(plan, Rewrite);
        plan.ResourceBranchesWithWrites = plan.ResourceBranches.Count != 0 && ResourceBranchBlock.Writes(plan);
        plan.ResourceBranchWrites = plan.ResourceBranchesWithWrites ? ResourceBranchBlock.WrittenBuffers(plan) ?? [] : [];
        plan.DeviceAddressRanges = DeviceAddressRangePlanner.Plan(plan, out var readsBounded, out var readsWindowed, out var windowBytes);
        plan.CallRecordCallees = CallRecordPlanner.Plan(plan);
        plan.DeviceAddressReadsBounded = readsBounded && plan.CallRecordCallees.Count == 0;
        plan.DeviceAddressReadsWindowed = !plan.DeviceAddressReadsBounded && readsWindowed && plan.CallRecordCallees.Count == 0;
        plan.DeviceAddressWindowBytes = plan.DeviceAddressReadsWindowed ? windowBytes : 0;

        // Each written handle owns three flattened slots after the table reads: base
        // low, base high and size, which the shader checks every store against.
        var writtenSlots = new Dictionary<uint, uint>();
        foreach (var range in plan.DeviceAddressRanges)
        {
            if (range.Written)
            {
                writtenSlots[range.Handle] = (uint)(plan.TableReads.Count + writtenSlots.Count * WrittenRangeDwordCount);
            }
        }

        plan.WrittenRangeSlotByHandle = writtenSlots;
        plan.StableImageBindings = stableImageLimits.Fits(plan);
        plan.ImageLimits = stableImageLimits;
        plan.FixedDenseStorageTables = stableImageLimits.FitsDenseStorageTables(plan);
        plan.UserDataLoads = [.. graph.Values.Where(static value =>
            value.Kind is ScalarValueKind.ScalarAddressWord or ScalarValueKind.ScalarBufferWord &&
            value.Operands is [{ Operands: [{ Kind: ScalarValueKind.UserData }, _, ..] }, _, ..])];
        plan.UncountedBuffers = FindUncountedBuffers(plan);
        graph.ReleasePlanningTables(finished);
        return plan;
    }

    // Where the V#s start whose record count only the running program knows, as far as the host can tell. No binding names their memory.
    internal IReadOnlyList<(ScalarValue Low, ScalarValue High)> UncountedBuffers { get; private set; } = [];

    private static List<(ScalarValue Low, ScalarValue High)> FindUncountedBuffers(ShaderResourcePlan plan)
    {
        var found = new List<(ScalarValue Low, ScalarValue High)>();
        for (var index = 0; index < plan.Memory.Count; index++)
        {
            if (plan.Memory[index] is { DeviceDescriptor: true } or { BufferDescriptor.Provenance: BufferDescriptorProvenance.Runtime } &&
                plan.Accesses[index]?.Handle is { Kind: ScalarValueKind.BufferHandle, Operands: [var low, var high, var records, _] } &&
                !found.Contains((low, high)) && !plan.ValidateRuntimeValue(records) && plan.ValidateRuntimeValue(low) && plan.ValidateRuntimeValue(high))
                found.Add((low, high));
        }

        return found;
    }

    // Every scalar load of the program through a pointer whose low dword is user data, whether the plan reads it or not.
    internal IReadOnlyList<ScalarValue> UserDataLoads { get; private set; } = [];

    public const int WrittenRangeDwordCount = 3;
    public DeviceRecordCountPlan? DeviceRecordCounts { get; private set; }
    public bool HasRecordCounts { get; private set; }

    // Planned after tracking; optional, and never a reason for the plan to fail.
    public IReadOnlyList<DeviceAddressRangePlan> DeviceAddressRanges { get; private set; } = [];

    public bool DeviceAddressReadsBounded { get; private set; }

    // Every device-address read the plan does not bound exactly is a handle base plus a 32-bit offset, and
    // DeviceAddressWindowBytes from each evaluated range base covers what it reaches.
    public bool DeviceAddressReadsWindowed { get; private set; }

    public ulong DeviceAddressWindowBytes { get; private set; }

    public IReadOnlyDictionary<uint, uint> WrittenRangeSlotByHandle { get; private set; } = new Dictionary<uint, uint>();

    public int WrittenRangeCount => WrittenRangeSlotByHandle.Count;

    // The flattened table the host fills per draw: table reads, then the written ranges.
    public int FlattenedTableReservedCount => TableReads.Count + WrittenRangeCount * WrittenRangeDwordCount;

    // A wave-indexed table picks its keys from a mask word read off the same heap.
    private void MarkHeapReadSlots(DescriptorSource heap, byte[] slots)
    {
        for (var slot = 0; slot < TableReads.Count && slot < slots.Length; slot++)
        {
            var value = TableReads[slot].Value;
            if (value.Kind == ScalarValueKind.ScalarAddressWord && value.Operands.Length != 0 &&
                value.Operands[0].Kind == ScalarValueKind.AddressHandle &&
                value.Operands[0].Operands.Length == heap.Dwords.Length &&
                value.Operands[0].Operands.Zip(heap.Dwords).All(pair => ReferenceEquals(pair.First, pair.Second) || Graph.Equivalent(pair.First, pair.Second)))
            {
                slots[slot] = 1;
            }
        }
    }

    // Every flattened slot an indirect table's descriptor depends on must be read
    // through the clean reader, including the slots those reads depend on.
    private void MarkCleanFlatSlots(DescriptorSource source, byte[] slots)
    {
        var pending = new Stack<ScalarValue>(source.Dwords);
        var visited = new HashSet<ScalarValue>();
        while (pending.Count != 0)
        {
            var value = pending.Pop();
            if (!visited.Add(value))
            {
                continue;
            }

            if (value.Kind == ScalarValueKind.ResourceTableWord)
            {
                var slot = (int)value.Payload;
                if (slot < slots.Length)
                {
                    slots[slot] = 1;
                    pending.Push(TableReads[slot].Value);
                }

                continue;
            }

            foreach (var operand in value.Operands)
            {
                pending.Push(operand);
            }
        }
    }

    public bool ValidateRuntimeValue(ScalarValue value) => ValidateRuntimeValue(value, out _);

    public bool ValidateRuntimeValue(ScalarValue value, out bool controlDependent)
    {
        var validator = new RuntimeValueValidator(Graph, UserDataBase, UserDataCount, TableReads.Count);
        var ok = validator.Validate(value);
        controlDependent = validator.ControlDependent;
        return ok;
    }
}
