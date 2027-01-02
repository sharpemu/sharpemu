// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Gpu.Direct;

internal sealed unsafe class DirectStage(DirectTable table, ShaderStageResources source, int userDataWords, int wordOffset)
{
    private readonly ShaderResourcePlan _plan = source.Program!.Plan!;
    internal readonly DirectTable Table = table;
    internal readonly ulong ShaderBase = source.ShaderBase;
    internal readonly IShaderFrontend? Frontend = source.Program!.Frontend;
    internal readonly ShaderStage Stage = source.Program.Plan!.Stage;
    internal readonly ulong Hash = source.Program.Plan.Hash;
    internal readonly int UserDataWords = userDataWords;
    internal readonly int WordOffset = wordOffset;
    internal readonly int RangeCount = source.Program.UsesDeviceAddresses ? table.RangeCount : 0;
    // The word of the draw's quad coverage, behind its user data, or -1.
    internal readonly int QuadCoverageWord = source.Program.Bindings is { UsesQuadCoverage: true } ? wordOffset + table.WordCount + userDataWords : -1;
    internal int UserDataOffset => WordOffset + Table.WordCount;
    internal readonly int ClipPlaneWords = (int)(source.Program.Bindings?.PositionClipPlaneCount ?? 0) * 4;
    internal int ClipPlaneOffset => UserDataOffset + UserDataWords + (QuadCoverageWord < 0 ? 0 : 1);
    internal int EndOffset => ClipPlaneOffset + ClipPlaneWords;
    private readonly int[] _sampledTextures = SampledTexturesOf(table, source.Program, wordOffset);

    private static int[] SampledTexturesOf(DirectTable table, ShaderProgramInfo program, int wordOffset)
    {
        var textures = new List<int>();
        for (var index = 0; index < table.ImageCount && index < program.Images.Length; index++)
        {
            var source = table.BufferCount + index;
            if (program.Images[index].Class == Rendering.ImageResourceClass.Sampled && table.SourceOffsets[source + 1] - table.SourceOffsets[source] == 8)
                textures.Add(wordOffset + table.SourceOffsets[source]);
        }

        return textures.ToArray();
    }

    internal void NoteSampledTextures(uint* words, MipStatistics statistics)
    {
        foreach (var offset in _sampledTextures)
        {
            var texture = words + offset;
            if ((texture[5] & ResourceSnapshot.MipStatisticsEnableWordMask) != 0 && (texture[0] | (texture[1] & 0xFF)) != 0)
                statistics.NoteSampled(texture[6]);
        }
    }

    internal DeviceAddressRange RangeOf(int index, uint* words)
    {
        var range = _plan.DeviceAddressRanges[index];
        words += Table.RangeOffset + index * 2;
        return DeviceAddressRangePlanner.EvaluateRange(range, range.Plannable, words[0], words[1]);
    }

    internal BindlessHeapDescriptor HeapOf(int index, uint* words) =>
        ResourceMaterializer.HeapOf(_plan, index, new ReadOnlySpan<uint>(words + Table.HeapOffset + index * 4, 4));
}

internal sealed class DirectState(DirectKey key, bool indirect, int attempt = 0)
{
    internal const int Unknown = 0;
    internal const int Ready = 1;
    internal const int Refused = 2;
    private const int FailedConversionCost = 4;
    private const int MaximumConversionCost = 4096;
    private const int FirstRetry = 256;
    private const int MaximumRetryShift = 8;

    internal readonly DirectKey Key = key;
    internal readonly bool Indirect = indirect;
    internal DirectStage? Vertex;
    internal DirectStage? Pixel;
    internal DirectVertexInput? VertexInput;
    internal int WordCount;
    internal string? Refusal;
    internal DirectVariant? Last;
    internal ulong VertexProgram;
    internal ulong PixelProgram;
    private int _phase;
    private int _skipped;
    private int _refusedDraws;
    private int _conversionCost;
    private bool _storesNothing;

    // Pixels without a sample start no pixel program, so only a store of an earlier stage is left of such a draw.
    internal bool LeavesNothing(uint quadCoverage) => quadCoverage == 0 && _storesNothing;

    internal bool RetriesRefusal() => IsRetryDue(ref _refusedDraws, attempt);

    internal static bool IsRetryDue(ref int refusedDraws, int attempt) => ++refusedDraws >= FirstRetry << Math.Min(attempt * 2, MaximumRetryShift);

    internal DirectState Renewed()
    {
        var digest = new DirectDigest(Key);
        digest.Add((ulong)attempt + 1, 0);
        return new DirectState(digest.Key, Indirect, attempt + 1) { VertexProgram = VertexProgram, PixelProgram = PixelProgram };
    }

    internal bool Skips() => Interlocked.Increment(ref _skipped) <= 32;

    internal bool RanPrograms(ResolvedDraw record)
    {
        if (VertexProgram == 0 || record.State.Programs is not { Available: true } programs) return true;
        return programs.VertexInput.Stage.Program?.Hash == VertexProgram && (!record.State.PixelActive ||
            programs.PixelInput.Stage.Program?.Hash is var pixel && (pixel == PixelProgram || pixel == ShaderProgramCache.EmptyPixel.Hash));
    }

    internal void NoteConversion(bool converted)
    {
        _conversionCost = Math.Max(0, _conversionCost + (converted ? -1 : FailedConversionCost));
        if (_conversionCost > MaximumConversionCost) Refuse("unprepared_images");
    }

    internal int Phase => Volatile.Read(ref _phase);

    internal void Refuse(string reason)
    {
        lock (this)
        {
            Refusal = reason;
            Volatile.Write(ref _phase, Refused);
        }
    }

    internal void Learn(ResolvedDraw record)
    {
        lock (this)
        {
            if (_phase != Unknown) return;
            _storesNothing = record is { Kind: ResolvedDrawKind.Draw, State.Programs: { Available: true, VertexInput.Stage.Program: { } vertex } } &&
                RenderExecutor.StoresNothing(vertex);
            var reason = DirectDraws.Refuses(record, Indirect);
            if (reason is null) reason = Build(record);
            Refusal = reason;
            Volatile.Write(ref _phase, reason is null ? Ready : Refused);
        }
    }

    private string? Build(ResolvedDraw record)
    {
        ref readonly var state = ref record.State;
        if (DirectDraws.TableOf(state.Programs.VertexInput.Stage, out var vertex) is { } vertexRefusal) return "vertex_" + vertexRefusal;
        DirectTable? pixel = null;
        if (state.PixelActive && DirectDraws.TableOf(state.Programs.PixelInput.Stage, out pixel) is { } pixelRefusal) return "pixel_" + pixelRefusal;
        var input = state.Programs.VertexInput;
        var words = DirectDraws.UserDataWordsOf(input.Stage, vertex!);
        if (input.FetchEmbedded) words = Math.Max(words, DirectVertexInput.UserDataWordsOf(input));
        if (words > input.Stage.Resources.UserData.Length) return "vertex_user_data";
        Vertex = new DirectStage(vertex!, state.Programs.VertexInput.Stage, words, 0);
        WordCount = Vertex.EndOffset;
        if (pixel is not null)
        {
            words = DirectDraws.UserDataWordsOf(state.Programs.PixelInput.Stage, pixel);
            if (words > state.Programs.PixelInput.Stage.Resources.UserData.Length) return "pixel_user_data";
            Pixel = new DirectStage(pixel, state.Programs.PixelInput.Stage, words, WordCount);
            WordCount = Pixel.EndOffset;
        }

        if (input.FetchEmbedded)
        {
            WordCount = (WordCount + 1) & ~1;
            VertexInput = new DirectVertexInput(input, WordCount);
            WordCount += VertexInput.WordCount;
        }

        WordCount = (WordCount + 7) & ~7;
        return WordCount > DirectBatch.MaximumDrawWords ? "size" : null;
    }
}

internal sealed class DirectVariant(DirectState state, DirectKey key)
{
    internal readonly DirectState State = state;
    internal readonly DirectKey Key = key;
    internal readonly ResolvedDraw Template = new();
    internal PendingMark[] TargetMarks = [];
    internal PendingMark[] WriteMarks = [];
    internal GuestSpan[] TargetSpans = [];
    internal DirectKey TargetKey;
    internal int VertexStreams;
    internal bool Writes;
    internal bool Groupable;
    internal object? Recipe;
    // The recipe cannot be recorded apart from the pass.
    internal bool Unstrandable;
    internal int FailedCaptures;
    internal volatile bool Refused;
    private int _attempt;
    private int _refusedDraws;

    internal bool RetriesRefusal() => DirectState.IsRetryDue(ref _refusedDraws, _attempt);

    internal DirectVariant Renewed()
    {
        var renewed = (DirectVariant)MemberwiseClone();
        renewed.Recipe = null;
        renewed.Unstrandable = false;
        renewed.FailedCaptures = 0;
        renewed.Refused = false;
        renewed._refusedDraws = 0;
        renewed._attempt = _attempt + 1;
        return renewed;
    }
}

internal sealed class DirectCandidate(DirectState state, DirectKey variant, uint[]? words)
{
    internal readonly DirectState State = state;
    internal readonly DirectKey Variant = variant;
    internal readonly uint[]? Words = words;
}

internal struct DirectDraw
{
    public DirectVariant Variant;
    public uint[]? Offsets;
    public ulong SubmitId;
    public ulong PacketAddress;
    public ulong IndexAddress;
    public ulong Arguments;
    public int Words;
    public uint Count;
    public uint Instances;
    public int VertexOffset;
    public uint FirstVertex;
    public uint FirstInstance;
    public uint ObjectId;
    public float DepthBoundsMin;
    public float DepthBoundsMax;
}

internal sealed unsafe record DirectBatch : AgcExports.DeferredWork
{
    internal const int MaximumDraws = 512;
    internal const int MaximumDrawWords = 16384;
    internal const int SmallDraws = 16;
    internal const int SmallWords = 1 << 12;
    private const int ArenaWords = 1 << 17;

    internal readonly bool Small;
    internal readonly DirectDraw[] Draws;
    internal readonly DirectStrand?[] Strands;
    private readonly uint[] _arena;
    private readonly int _capacity;
    private readonly nint _words;
    internal uint* Words => (uint*)_words;
    internal long Sequence;
    internal long Order;
    internal int Count;
    internal int Used;
    internal DirectKey Targets;
    internal DirectVariant? Written;
    internal int Reached;
    // Positive when most of its first draws cannot be strands. The workers record such a batch in slices; any other runs on the render thread, which splices its strands.
    private int _unstrandable;
    internal bool InSlice => _unstrandable > 0;
    // The draws in front of it have run.
    internal int First;
    internal int Left => Published - First;
    internal bool IsPart;
    private int _state;

    internal DirectBatch(bool small = false)
    {
        Small = small;
        Draws = new DirectDraw[small ? SmallDraws : MaximumDraws];
        Strands = new DirectStrand?[small ? 1 : MaximumDraws / DirectStrand.Draws];
        _capacity = small ? SmallWords : ArenaWords;
        _arena = GC.AllocateUninitializedArray<uint>(_capacity + 16, pinned: true);
        var address = (ulong)Unsafe.AsPointer(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(_arena));
        _words = (nint)((address + 63) & ~63ul);
    }

    public override int CostKind => Diagnostics.ItemCostTally.DirectBatch;

    internal bool Fits(int words) => Count < Draws.Length && Used + words <= _capacity;

    internal bool Open => (Volatile.Read(ref _state) & 1) == 0;

    internal int Published => Volatile.Read(ref _state) >> 1;

    internal int State => Volatile.Read(ref _state);

    // Only the render thread learns the recipe of a draw, when it records one that has none.
    internal bool HasRecipes
    {
        get
        {
            foreach (ref readonly var draw in Draws.AsSpan(0, Published))
                if (draw.Variant.Recipe is null) return false;
            return true;
        }
    }

    internal bool TryPublish()
    {
        if (Interlocked.CompareExchange(ref _state, (Count + 1) << 1, Count << 1) != Count << 1) return false;
        if (Count < DirectStrand.Draws - 1) _unstrandable += Draws[Count].Variant is { Unstrandable: true } ? 1 : -1;
        Count++;
        return true;
    }

    // Some draws as an item of their own. The batch itself runs last: it completes and goes back to its pool.
    internal DirectBatch Part(int first, int end) => this with { First = first, Count = end, IsPart = true, _state = (end << 1) | 1 };

    internal DirectStrand Split(int begin, int end) => Strands[begin / DirectStrand.Draws] = new DirectStrand(this, begin, end);

    internal DirectStrand? Close(bool strands)
    {
        if (!Open) return null;
        var begin = Count & -DirectStrand.Draws;
        var strand = strands && !InSlice && Count - begin >= DirectStrand.MinimumDraws && Volatile.Read(ref Reached) <= begin ? Split(begin, Count) : null;
        return (Interlocked.Or(ref _state, 1) & 1) == 0 ? strand : null;
    }

    internal bool TryFinish(int consumed)
    {
        var state = Volatile.Read(ref _state);
        return state >> 1 == consumed && ((state & 1) != 0 || Interlocked.CompareExchange(ref _state, state | 1, state) == state);
    }

    internal void Reset()
    {
        Sequence = 0;
        Count = 0;
        Used = 0;
        Targets = default;
        Written = null;
        Reached = 0;
        First = 0;
        _unstrandable = 0;
        Array.Clear(Strands);
        Volatile.Write(ref _state, 0);
    }
}

internal static unsafe class DirectDraws
{
    private const int MaximumVariants = 32768;

    private static readonly ConditionalWeakTable<ShaderResourcePlan, Lowered> _tables = new();
    private static readonly AgingMap<DirectKey, DirectVariant> _variants = new(MaximumVariants, 8192, 30_000);

    private sealed record Lowered(DirectTable? Table, string Refusal);

    internal static DirectVariant? Find(DirectKey key) => _variants.TryGet(key, out var variant) ? variant : null;

    internal static void Replace(DirectVariant variant) => _variants.Replace(variant.Key, variant);

    internal static void Forget() => _variants.Clear();

    internal static string? TableOf(in ShaderStageResources stage, out DirectTable? table)
    {
        table = null;
        if (stage.Program is not { Plan: { } plan }) return "no_plan";
        var lowered = _tables.GetValue(plan, static key =>
        {
            var created = DirectTable.Create(key, out var refusal);
            return new Lowered(created, refusal);
        });
        table = lowered.Table;
        if (table is null) return lowered.Refusal;
        var resources = stage.Resources;
        return resources.Buffers.Length != table.BufferCount || resources.Images.Length != table.ImageCount || !HoldsSamplers(resources.Samplers, table.SamplerCount) ||
            resources.FlattenedResourceTable.Length != table.TableWords ? "shape" : null;
    }

    // Integer and comparison images can share a sampler through another slot of the same descriptor.
    private static bool HoldsSamplers(uint[][] samplers, int count)
    {
        for (var index = count; index < samplers.Length; index++)
            if (Array.IndexOf(samplers, samplers[index], 0, count) < 0) return false;
        return samplers.Length >= count;
    }

    internal static int UserDataWordsOf(in ShaderStageResources stage, DirectTable table)
    {
        var words = table.UserDataWords;
        var program = stage.Program!;
        foreach (var register in program.Bindings!.UserDataRegisters) words = Math.Max(words, checked((int)(register - program.UserDataBase)) + 1);
        return words;
    }

    internal static string? Refuses(ResolvedDraw record, bool indirect)
    {
        if (record.Kind != ResolvedDrawKind.Draw) return "kind_" + record.Kind;
        if ((record.Emission.IndirectArgumentsAddress != 0) != indirect) return "cpu_arguments";
        ref readonly var state = ref record.State;
        var programs = state.Programs;
        if (programs is not { Available: true }) return "programs";
        if (programs.Tessellation is not null || programs.VertexInput.Tessellation is not null) return "geometry";
        // The user data of a fused mesh program starts with an address that no direct key holds.
        if (programs.MeshInput is { } mesh && ((mesh.Geometry.TaskLaunched && !indirect) || record.Emission.Indexed ||
            programs.VertexInput.Stage.Program?.Plan?.Graph.Program.IsFusedProgram == true)) return "geometry";
        if (programs.SolidClear is not null || record.Index.HostData is not null) return "adapted";
        var fetches = programs.VertexInput.FetchEmbedded;
        if (fetches ? !DirectVertexInput.Supports(programs.VertexInput) : programs.VertexInput.Buffers.Length != 0 || programs.VertexInput.Attributes.Length != 0) return "vertex_input";
        if (state.ColorCount == 0 && !state.Depth.HasTarget) return "targetless";
        if (record.IndexedTrace is not null) return "trace";
        var vertex = programs.VertexInput.Stage;
        if (RefusesStage(in vertex) is { } vertexReason) return "vertex_" + vertexReason;
        var pixel = programs.PixelInput.Stage;
        if (!state.PixelActive || pixel.Program?.Hash == ShaderProgramCache.EmptyPixel.Hash) return null;
        if (!fetches && vertex.Program!.Buffers.Length == 0 && vertex.Program.Images.Length == 0 && pixel.Program is { Buffers.Length: 0, Images.Length: 0 }) return "fill";
        return RefusesStage(in pixel) is { } pixelReason ? "pixel_" + pixelReason : null;
    }

    private static string? RefusesStage(in ShaderStageResources stage)
    {
        if (stage.Program is not { Bindings: { } layout } program) return "program";
        if (program.IsLinked || program.CallRecordCallees.Count != 0 || layout.CallArgumentCount != 0 || layout.CallTargetCount != 0) return "calls";
        if (program.WritesDeviceAddresses || (program.Frontend is not null && (program.UsesDeviceAddresses || layout.UsesBindlessHeap))) return "device_addresses";
        if (layout.UsesBufferLengths || layout.UsesTessellationData || layout.UsesDispatchThreadLimits) return "parameters";
        if (layout.MipStatisticsCount != 0) return "mip_statistics";
        if (WritesBuffer(program, stage.Resources.Buffers)) return "written_buffer";
        foreach (var descriptor in layout.Descriptors)
        {
            if (ImageDescriptorBinding.ResourceClass(descriptor.Kind) == ShaderCompiler.Resources.ImageResourceClass.None &&
                descriptor.Kind is not (DescriptorBindingKind.Samplers or DescriptorBindingKind.ShaderData) && (program.Frontend is not null || !IsExtendedBinding(descriptor.Kind)))
                return "binding_" + descriptor.Kind;
        }

        return null;
    }

    private static bool WritesBuffer(ShaderProgramInfo program, uint[][] descriptors)
    {
        for (var index = 0; index < program.Buffers.Length; index++)
        {
            if (!program.Buffers[index].Written) continue;
            if (index >= descriptors.Length || descriptors[index].Length < 4) return true;
            var descriptor = BufferDescriptorWords.From(descriptors[index]);
            if (descriptor.Address != 0 && descriptor.Footprint() != 0) return true;
        }

        return false;
    }

    private static bool IsExtendedBinding(DescriptorBindingKind kind) =>
        kind is DescriptorBindingKind.Buffers or DescriptorBindingKind.FlattenedResourceTable or DescriptorBindingKind.DeviceAddressPageTable or
            DescriptorBindingKind.FaultBuffer or DescriptorBindingKind.DeviceAddressFallback;

    internal static void Complete(DirectCandidate candidate, ResolvedDraw? record, RenderExecutor executor)
    {
        if (record is null) return;
        var state = candidate.State;
        if (record.Kind == ResolvedDrawKind.Skipped && state.Skips()) return;
        if (!state.RanPrograms(record))
        {
            if (state.Skips()) return;
            state.Refuse("programs_changed");
            DirectDrawTally.NoteRefusal(state.Refusal!);
            return;
        }

        if (state.Phase == DirectState.Unknown)
        {
            state.Learn(record);
            if (state.Phase == DirectState.Refused) DirectDrawTally.NoteRefusal(state.Refusal!);
            return;
        }

        if (state.Phase != DirectState.Ready || candidate.Words is not { } words || _variants.TryGet(candidate.Variant, out _)) return;
        if (Refuses(record, state.Indirect) is { } reason)
        {
            state.Refuse(reason);
            DirectDrawTally.NoteRefusal(reason);
            return;
        }

        var streams = 0;
        fixed (uint* pointer = words)
        {
            if (Mismatch(state, pointer, record) is { } mismatch)
            {
                DirectDrawTally.NoteRefusal("mismatch_" + mismatch);
                return;
            }

            if (state.VertexInput is { } input) streams = input.StreamCount(pointer);
        }

        var variant = new DirectVariant(state, candidate.Variant) { VertexStreams = streams };
        variant.Template.CopyFrom(record);
        variant.Template.IndirectOffsets = null;
        var marks = new List<PendingMark>();
        RenderExecutor.CollectDrawTargets(record, marks);
        variant.TargetMarks = [.. marks];
        variant.TargetSpans = [.. marks.Select(static mark => new GuestSpan(mark.Address, mark.Size))];
        var digest = new DirectDigest(default);
        foreach (var mark in marks) digest.Add(mark.Address, mark.Size);
        variant.TargetKey = digest.Key;
        marks.Clear();
        executor.CollectDrawStageWrites(record, marks);
        variant.WriteMarks = [.. marks];
        variant.Writes = record.WritesMemory || record.WriteStages != PipelineStageFlags.None || marks.Count != 0;
        variant.Groupable = !variant.Writes && RenderExecutor.SafeForRun(record.State.Programs.VertexInput.Stage.Program) &&
            (!record.State.PixelActive || RenderExecutor.SafeForRun(record.State.Programs.PixelInput.Stage.Program));
        _variants.Add(candidate.Variant, variant);
    }

    internal static string? Mismatch(DirectState state, uint* words, ResolvedDraw record)
    {
        ref readonly var draw = ref record.State;
        if (draw.PixelActive != (state.Pixel is not null)) return "pixel_active";
        if (StageMismatch(state.Vertex!, words, draw.Programs.VertexInput.Stage) is { } vertex) return "vertex_" + vertex;
        if (state.VertexInput is { } input && !input.Matches(words, draw.Programs.VertexInput)) return "vertex_input";
        return state.Pixel is { } stage && StageMismatch(stage, words, draw.Programs.PixelInput.Stage) is { } pixel ? "pixel_" + pixel : null;
    }

    private static string? StageMismatch(DirectStage stage, uint* words, in ShaderStageResources expected)
    {
        var table = stage.Table;
        var resources = expected.Resources;
        if (!MemoryMarshal.Cast<Vector4, uint>(expected.PositionClipPlanes.AsSpan())
            .SequenceEqual(new ReadOnlySpan<uint>(words + stage.ClipPlaneOffset, stage.ClipPlaneWords))) return "clip_planes";
        words += stage.WordOffset;
        if (expected.ShaderBase != stage.ShaderBase || resources.Buffers.Length != table.BufferCount || resources.Images.Length != table.ImageCount ||
            !HoldsSamplers(resources.Samplers, table.SamplerCount) || resources.FlattenedResourceTable.Length != table.TableWords ||
            (stage.RangeCount != 0 && resources.DeviceAddressRanges.Length != stage.RangeCount) || resources.Heaps.Length != table.HeapCount ||
            resources.UserData.Length < stage.UserDataWords || UserDataWordsOf(expected, table) > stage.UserDataWords) return "shape";
        for (var index = 0; index < stage.RangeCount; index++)
            if (resources.DeviceAddressRanges[index] != stage.RangeOf(index, words)) return "range";
        for (var index = 0; index < table.HeapCount; index++)
            if (resources.Heaps[index] != stage.HeapOf(index, words)) return "heap";
        if (!resources.UserData.AsSpan(0, stage.UserDataWords).SequenceEqual(new ReadOnlySpan<uint>(words + table.WordCount, stage.UserDataWords))) return "user_data";
        if (!resources.FlattenedResourceTable.AsSpan().SequenceEqual(new ReadOnlySpan<uint>(words + table.DescriptorWords, table.TableWords))) return "flattened";
        var offsets = table.SourceOffsets;
        for (var index = 0; index < table.BufferCount; index++)
        {
            var descriptor = new ReadOnlySpan<uint>(words + offsets[index], 4);
            var bound = resources.Buffers[index].AsSpan();
            if ((descriptor[3] >> 30) != 0 ? bound.ContainsAnyExcept(0u) : !bound.SequenceEqual(descriptor)) return "buffer";
        }

        for (var index = 0; index < table.ImageCount; index++)
        {
            var at = offsets[table.BufferCount + index];
            var length = offsets[table.BufferCount + index + 1] - at;
            var bound = resources.Images[index].AsSpan();
            if (!bound.ContainsAnyExcept(0u)) continue;
            if (bound.Length != length) return "image_length";
            for (var word = 0; word < length; word++)
            {
                var mask = word == 5 ? ResourceSnapshot.MipStatisticsEnableWordMask : word == 6 ? ResourceSnapshot.MipStatisticsSlotWordMask : 0u;
                if (((bound[word] ^ words[at + word]) & ~mask) != 0) return "image";
            }
        }

        for (var index = 0; index < table.SamplerCount; index++)
        {
            var at = offsets[table.BufferCount + table.ImageCount + index];
            var length = offsets[table.BufferCount + table.ImageCount + index + 1] - at;
            if (!resources.Samplers[index].AsSpan().SequenceEqual(new ReadOnlySpan<uint>(words + at, length))) return "sampler";
        }

        return null;
    }

    internal static void Fill(ResolvedDraw record, in DirectDraw draw, uint* words)
    {
        var variant = draw.Variant;
        var template = variant.Template;
        record.CopyFrom(template);
        record.Sequence = 0;
        record.SubmitId = draw.SubmitId;
        record.PacketAddress = draw.PacketAddress;
        record.ObjectId = draw.ObjectId;
        if (variant.State.Pixel is { QuadCoverageWord: >= 0 and var coverage }) record.QuadCoverage = words[coverage];
        var indexed = template.Emission.Indexed;
        record.Debug = indexed
            ? new DebugInformation(RecordedOperation.DrawIndex, draw.SubmitId, draw.Count, 0, 1, draw.Instances, draw.IndexAddress)
            : new DebugInformation(RecordedOperation.DrawIndexAuto, draw.SubmitId, draw.Count, 0, draw.FirstVertex, draw.Instances, draw.FirstInstance);
        record.Draw = template.Draw with { Count = draw.Count, InstanceCount = draw.Instances, FirstInstance = draw.FirstInstance };
        if (indexed)
        {
            var size = (template.Index.Type == IndexType.Uint16 ? 2ul : 4ul) * draw.Count;
            record.Index = template.Index with { Address = draw.IndexAddress, Size = size };
        }

        record.Emission = new DrawEmission(indexed, draw.VertexOffset, draw.FirstVertex, draw.FirstInstance, draw.Arguments);
        record.IndirectOffsets = draw.Offsets;
        record.IndirectBytes = 0;
        if (draw.Offsets is { } offsets)
        {
            foreach (var offset in offsets) record.IndirectBytes = Math.Max(record.IndirectBytes, offset + 20u);
        }

        record.Dynamic = record.Dynamic with { DepthMinBounds = draw.DepthBoundsMin, DepthMaxBounds = draw.DepthBoundsMax };
        var programs = template.State.Programs;
        var state = variant.State;
        var vertex = StageOf(state.Vertex!, words, programs.VertexInput.Stage);
        record.State.Programs = new GraphicsPrograms(
            state.VertexInput is { } input
                ? programs.VertexInput.CopyWithStage(in vertex, input.BuffersOf(words), input.AttributesOf(words, programs.VertexInput.Attributes))
                : programs.VertexInput.CopyWithStage(in vertex),
            state.Pixel is { } pixel ? programs.PixelInput.CopyWithStage(StageOf(pixel, words, programs.PixelInput.Stage)) : programs.PixelInput)
        {
            Vertex = programs.Vertex,
            Pixel = programs.Pixel,
            MeshInput = programs.MeshInput,
            DisableBlending = programs.DisableBlending,
            DropUnwrittenColorTargets = programs.DropUnwrittenColorTargets,
        };
    }

    private static ShaderStageResources StageOf(DirectStage stage, uint* words, in ShaderStageResources template)
    {
        var table = stage.Table;
        var offsets = table.SourceOffsets;
        words += stage.WordOffset;
        var buffers = new uint[table.BufferCount][];
        for (var index = 0; index < buffers.Length; index++)
        {
            var descriptor = words + offsets[index];
            buffers[index] = (descriptor[3] >> 30) != 0 ? new uint[4] : [descriptor[0], descriptor[1], descriptor[2], descriptor[3]];
        }

        var statistics = new uint[table.ImageCount];
        for (var index = 0; index < statistics.Length; index++)
        {
            var at = offsets[table.BufferCount + index];
            statistics[index] = offsets[table.BufferCount + index + 1] - at == 8 && template.Resources.Images[index].AsSpan().ContainsAnyExcept(0u)
                ? ResourceSnapshot.MipStatisticsOf(words[at + 5], words[at + 6]) : ResourceSnapshot.NoMipStatistics;
        }

        var ranges = stage.RangeCount == 0 ? [] : new DeviceAddressRange[stage.RangeCount];
        for (var index = 0; index < ranges.Length; index++) ranges[index] = stage.RangeOf(index, words);
        var heaps = table.HeapCount == 0 ? [] : new BindlessHeapDescriptor[table.HeapCount];
        for (var index = 0; index < heaps.Length; index++) heaps[index] = stage.HeapOf(index, words);
        return template with
        {
            PositionClipPlanes = stage.ClipPlaneWords == 0 ? null :
                MemoryMarshal.Cast<uint, Vector4>(new ReadOnlySpan<uint>(words + (stage.ClipPlaneOffset - stage.WordOffset), stage.ClipPlaneWords)).ToArray(),
            Resources = new ResourceSnapshot
            {
                DeviceAddressRanges = ranges,
                Heaps = heaps,
                Buffers = buffers,
                Images = template.Resources.Images,
                Samplers = template.Resources.Samplers,
                FlattenedResourceTable = new ReadOnlySpan<uint>(words + table.DescriptorWords, table.TableWords).ToArray(),
                UserData = new ReadOnlySpan<uint>(words + table.WordCount, stage.UserDataWords).ToArray(),
                MipStatistics = statistics,
            },
        };
    }
}
