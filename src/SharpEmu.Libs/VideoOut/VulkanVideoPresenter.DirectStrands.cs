// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.Libs.Diagnostics;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private enum StrandHole
    {
        None,
        Recipe,
        Depth,
        Samples,
        PushSet,
        Sets,
        Heap,
        Arguments,
        Indices,
        Streams,
        Table,
        Short,
        Count,
    }

    private enum StrandMiss
    {
        Recipe,
        Sets,
        Targets,
        Buffers,
        Indices,
        Images,
        Heaps,
        Unstable,
        Passed,
        Count,
    }

    private struct StrandBuffer
    {
        public Vector128<uint> Key;
        public Vector128<uint> Record;
        public int Slot;
        public int Uses;
        public int Area;
        public uint ConstantReach;
        public short Draw;
        public short Index;
        public bool Pixel;
    }

    // Ranges of one buffer that lie in one granule of guest memory. While the granule holds the buffer with nothing to do before a read, their
    // records are the ones the worker wrote.
    private struct StrandArea
    {
        public GpuBuffer Buffer;
        public ulong Begin;
        public ulong End;
        public bool Held;
    }

    private struct StrandUse
    {
        public nint Target;
        public int Next;
    }

    private struct StrandRecipe
    {
        public object Recipe;
        public DirectVariant Variant;
        public KeptDescriptorSet? VertexSet;
        public KeptDescriptorSet? PixelSet;
    }

    private struct StrandIndices
    {
        public GpuBuffer Buffer;
        public ulong Begin;
        public ulong End;
    }

    private struct StrandPiece
    {
        public CommandBuffer Commands;
        public CommandBuffer Guards;
        public int First;
        public int Draws;
        public int Records;
        public int Lead;
        public object Leading;
        public uint DepthCountControl;
        public DepthTargetUse DepthUse;
        public ImageAspectFlags SampledDepth;
        public bool Stores;
        public int FirstBuffer;
        public int EndBuffer;
        public int FirstRecipe;
        public int EndRecipe;
        public int FirstIndices;
        public int EndIndices;
        public int FirstArea;
        public int EndArea;
        public bool ReadsAddresses;
        public bool ReadsHeap;
        public int FirstHeap;
        public int EndHeap;
    }

    private readonly struct StrandSlab(GpuBuffer buffer, byte* memory, ulong address)
    {
        public readonly GpuBuffer Buffer = buffer;
        public readonly byte* Memory = memory;
        public readonly ulong Address = address;
    }

    private sealed class StrandStore
    {
        internal const ulong Held = ulong.MaxValue;
        internal readonly List<CommandBuffer> Commands = new();
        internal readonly List<CommandBuffer> Guards = new();
        internal readonly List<StrandSlab> Slabs = new();
        internal readonly List<DescriptorPool> Pools = new();
        internal int UsedPools;
        internal ulong Tick;
    }

    private sealed class RecordedStrand
    {
        internal readonly StrandPiece[] Pieces = new StrandPiece[DirectStrand.Draws];
        internal StrandBuffer[] Buffers = new StrandBuffer[1024];
        internal StrandUse[] Uses = new StrandUse[2048];
        internal StrandArea[] Areas = new StrandArea[256];
        internal StrandRecipe[] Recipes = new StrandRecipe[DirectStrand.Draws];
        internal StrandIndices[] Indices = new StrandIndices[DirectStrand.Draws * 2];
        internal BindlessHeapDescriptor[] Heaps = new BindlessHeapDescriptor[DirectStrand.Draws];
        internal HeapView[] HeapViews = new HeapView[DirectStrand.Draws];
        internal StrandStore Store = null!;
        internal ConcurrentQueue<RecordedStrand> Owner = null!;
        internal int PieceCount;
        internal int BufferCount;
        internal int UseCount;
        internal int RecipeCount;
        internal int IndexCount;
        internal int AreaCount;
        internal int HeapCount;
        internal int Next;
        internal ulong Tick;

        internal void Reset(StrandStore store, ConcurrentQueue<RecordedStrand> owner)
        {
            Store = store;
            Owner = owner;
            PieceCount = 0;
            BufferCount = 0;
            UseCount = 0;
            RecipeCount = 0;
            IndexCount = 0;
            AreaCount = 0;
            HeapCount = 0;
            Next = 0;
            Tick = 0;
        }

        internal void Release()
        {
            Array.Clear(Pieces, 0, PieceCount);
            Array.Clear(Recipes, 0, RecipeCount);
            Array.Clear(Indices, 0, IndexCount);
            Array.Clear(Areas, 0, AreaCount);
            Volatile.Write(ref Store.Tick, Tick);
            Owner.Enqueue(this);
        }
    }

    private sealed partial class Presenter
    {
        private readonly ConcurrentQueue<RecordingHost.StrandRecorder> _strandRecorders = new();

        private bool RecordsStrands => _supportsSecondaryScopes && _workers is not null;

        internal RenderingFlags ScopeContents => RecordsStrands ? RenderingFlags.ContentsSecondaryCommandBuffersBit | RenderingFlags.ContentsInlineBitKhr : 0;

        public bool RecordsDirectStrands => RecordsStrands && !_deviceLost && !LiveComparison.IsActive(LiveComparison.NoDirectStrands);

        public void DispatchDirectStrand(DirectStrand strand) => _workers!.Dispatch(strand);

        public bool ReleaseDirectStrands(DirectBatch batch) => Recording.ReleaseStrands(batch);

        internal uint* DirectBufferTable => Recording.DirectBufferTable;

        internal uint GraphicsQueueFamily => _queueFamilyIndex;

        internal RecordingHost.StrandRecorder CreateStrandRecorder(RecordingHost host)
        {
            var recorder = new RecordingHost.StrandRecorder(host);
            _strandRecorders.Enqueue(recorder);
            return recorder;
        }

        private void DisposeDirect()
        {
            while (_strandRecorders.TryDequeue(out var recorder)) recorder.Dispose();
            _recording?.DisposeDirect();
            _directMemory?.Dispose();
            _directMemory = null;
        }
    }

    private sealed partial class RecordingHost
    {
        private const double StrandWaitMicroseconds = 300;
        private const int StrandImagePasses = 4;

        private static readonly ThreadCounter[] _strandHoles = NewThreadCounters((int)StrandHole.Count);
        private static readonly ThreadCounter[] _strandMisses = NewThreadCounters((int)StrandMiss.Count);
        private StrandRecorder? _strandRecorder;

        internal uint* DirectBufferTable => (uint*)_directBuffers;

        internal void RecordStrand(DirectStrand strand) => (_strandRecorder ??= _presenter.CreateStrandRecorder(this)).Record(strand);

        internal bool ReleaseStrands(DirectBatch batch)
        {
            var reusable = true;
            var strands = batch.Strands;
            for (var index = 0; index < strands.Length; index++)
            {
                if (strands[index] is not { } strand) continue;
                strands[index] = null;
                if (strand.TryTake()) continue;
                if (strand.TryAbandon())
                {
                    reusable = false;
                    continue;
                }

                if (strand.Record is RecordedStrand record) record.Release();
            }

            return reusable;
        }

        private RecordedStrand? FindStrand(DirectBatch batch, int index)
        {
            if (batch.Strands[index / DirectStrand.Draws] is not { } strand) return null;
            if (strand.TryTake()) return null;
            if (strand.IsRunning)
            {
                if (index != strand.Begin) return null;
                var limit = Stopwatch.GetTimestamp() + (long)(StrandWaitMicroseconds * Stopwatch.Frequency / 1e6);
                while (strand.IsRunning && Stopwatch.GetTimestamp() < limit) Thread.SpinWait(8);
            }

            return strand.Record as RecordedStrand;
        }

        private bool TrySpliceNext(DirectBatch batch, RecordedStrand strand, ref int index, ref int records)
        {
            while (strand.Next < strand.PieceCount)
            {
                ref var piece = ref strand.Pieces[strand.Next];
                if (piece.First > index) return false;
                strand.Next++;
                if (piece.First < index)
                {
                    MissStrand(StrandMiss.Passed);
                    continue;
                }

                if (!TrySplice(batch, strand, ref piece)) return false;
                index += piece.Draws;
                records += piece.Records;
                DirectDrawTally.Spliced.Add(piece.Draws);
                return true;
            }

            return false;
        }

        private static bool MissStrand(StrandMiss reason)
        {
            _strandMisses[(int)reason].Increment();
            return false;
        }

        private bool MissSplice(StrandMiss reason, DirectVariant lead, bool opening)
        {
            AbandonDirect(lead, opening);
            return MissStrand(reason);
        }

        private bool TrySplice(DirectBatch batch, RecordedStrand strand, ref StrandPiece piece)
        {
            var recipes = strand.Recipes.AsSpan(piece.FirstRecipe, piece.EndRecipe - piece.FirstRecipe);
            foreach (ref readonly var used in recipes)
            {
                if (!ReferenceEquals(used.Variant.Recipe, used.Recipe)) return MissStrand(StrandMiss.Recipe);
            }

            if (!KeepsStrandSets(recipes)) return MissStrand(StrandMiss.Sets);
            var tick = _scheduler.CurrentTick;
            var lead = batch.Draws[piece.Lead].Variant;
            // What was planned holds for the recipe that led it, also where the lead lies outside its piece.
            if (!ReferenceEquals(lead.Recipe, piece.Leading)) return MissStrand(StrandMiss.Recipe);
            var leading = Unsafe.As<DirectRecipe>(piece.Leading);
            // Secondary command buffers inherit the exact attachment count.
            if (_renderingActive && _renderingState.ColorAttachmentCount != leading.Rendering.ColorAttachmentCount) EndRendering();
            var opening = FindDirectTargets(leading, lead);
            var heaps = strand.Heaps.AsSpan(piece.FirstHeap, piece.EndHeap - piece.FirstHeap);
            if (piece.ReadsHeap && (opening || !HoldsDirectHeaps(heaps)))
            {
                PrepareDirectHeap(leading, heaps, opening);
                opening = opening || FindDirectTargets(leading, lead);
            }

            if (opening && !TryAcquireDirectTargets(leading, lead)) return MissStrand(StrandMiss.Targets);
            // After all of them, because two views can take one run by turns when the table is full.
            for (var index = 0; index < heaps.Length; index++)
                if (!_presenter.HoldsHeapView(heaps[index], strand.HeapViews[piece.FirstHeap + index])) return MissSplice(StrandMiss.Heaps, lead, opening);
            foreach (ref readonly var used in recipes)
            {
                var recipe = Unsafe.As<DirectRecipe>(used.Recipe);
                if (!CoversTargets(leading, recipe) && !TryFollowDirectTargets(recipe, leading)) return MissSplice(StrandMiss.Targets, lead, opening);
                if (piece.ReadsHeap && StoresToHeap(recipe)) return MissSplice(StrandMiss.Heaps, lead, opening);
            }

            if (_directSlow) RefreshDirectEpochs();
            var apart = opening && (uint)(piece.Lead - piece.First) >= (uint)piece.Draws;
            var validated = false;
            var passes = 0;
            for (var attempt = 0; ; attempt++)
            {
                if (attempt == DirectAttempts || passes == StrandImagePasses) return MissSplice(StrandMiss.Unstable, lead, opening);
                var epoch = _directTransientEpoch;
                var proven = TryProveStrandBuffers(batch, strand, in piece);
                var indexed = proven && TryProveStrandIndices(strand, in piece);
                if (_directUploads)
                {
                    _directUploads = false;
                    _bufferCache.EndUploadBatch();
                }

                if (!indexed) return MissSplice(proven ? StrandMiss.Indices : StrandMiss.Buffers, lead, opening);
                if (piece.ReadsAddresses) PrepareStrandAddresses(batch, in piece);
                if (_directSlow)
                {
                    RefreshDirectEpochs();
                    if (_directTransientEpoch != epoch) continue;
                }

                passes++;
                var settled = true;
                if (apart && !validated)
                {
                    if (!ValidateDirectImages(leading, lead, opening)) return MissSplice(StrandMiss.Images, lead, opening);
                    validated = true;
                    settled = false;
                    RefreshDirectEpochs();
                    NoteDirectImages(leading);
                }

                foreach (ref readonly var used in recipes)
                {
                    var recipe = Unsafe.As<DirectRecipe>(used.Recipe);
                    var first = opening && !validated && ReferenceEquals(recipe, leading);
                    if (!first && (DirectImagesHold(recipe) || DirectImagesReady(recipe))) continue;
                    if (!ValidateDirectImages(recipe, used.Variant, opening)) return MissSplice(StrandMiss.Images, lead, opening);
                    validated |= first;
                    settled = false;
                    RefreshDirectEpochs();
                    NoteDirectImages(recipe);
                }

                // Images made ready leave the buffers proven unless something was written, submitted or looked up anew for them.
                settled |= _directTransientEpoch == epoch && HoldsStrandImages(recipes);
                if (settled) break;
            }

            // The elements of the heap views are kept for the submission that was open when they were written.
            if (piece.ReadsHeap && _scheduler.CurrentTick != tick) return MissSplice(StrandMiss.Heaps, lead, opening);
            SetOcclusionCounting(piece.DepthCountControl);
            if (piece.Stores && _globalBarrierAfterRendering) EndRendering(ScopeBreak.DeferredFlush);
            if (piece.Guards.Handle != 0)
            {
                EndRendering();
                RequestGuestMemoryBarrier(ShaderWriteHazardRequest);
                var guards = piece.Guards;
                _vk.CmdExecuteCommands(BeginBatchedGuestCommands(), 1, &guards);
                NativeBindingEpoch.Advance();
            }

            if (opening || !_renderingActive)
            {
                _nextDrawWritesMemory = piece.Stores;
                if (opening)
                {
                    BeginRendering(in _directRendering);
                    _directRecorder!.KeepDirectTargets(lead.Template);
                    ResetBindings();
                }
                else
                {
                    var depthUse = piece.SampledDepth != 0 ? piece.DepthUse : _scopeDepthUse.With(piece.DepthUse);
                    BeginRendering(in leading.CurrentRendering);
                    _scopeDepthUse = depthUse;
                }

                _directTargetsScope = _renderingScopesBegun;
                _directTargets = leading.CurrentTargets;
                _directTargetsRecipe = leading;
                RefreshDirectEpochs();
                foreach (ref readonly var used in recipes) NoteDirectImages(Unsafe.As<DirectRecipe>(used.Recipe));
            }

            NoteDirectDepthWrites(leading, piece.DepthUse.Writes);
            foreach (ref readonly var used in recipes)
            {
                var recipe = Unsafe.As<DirectRecipe>(used.Recipe);
                NoteStencilWrites(recipe.DepthImage, recipe.StencilWriteBits);
            }

            if (piece.Stores)
            {
                _renderingWritesMemory = true;
                NoteShaderMayWriteMappedMemory();
            }

            var commands = piece.Commands;
            var target = BeginBatchedGuestCommands();
            if (_scheduler.CurrentTick != tick && !KeepsStrandSets(recipes)) throw SubmissionScheduler.Fatal("A descriptor set of draws recorded apart was replaced before they ran.");
            CountSamples(target);
            _vk.CmdExecuteCommands(target, 1, &commands);
            strand.Tick = _scheduler.CurrentTick;
            foreach (ref readonly var heap in heaps) _presenter.NoteHeapUse(heap);
            ForgetRecordedState();
            return true;
        }

        // Between a draw that stores to an image of the heap and one that may read it there, the image needs a barrier, and a piece has none inside.
        private static bool StoresToHeap(DirectRecipe recipe)
        {
            for (var index = 0; index < recipe.Images.Length; index++)
                if (recipe.ImageStores[index] && recipe.Images[index].HeapChanged is not null) return true;
            return false;
        }

        // Making the images of one recipe ready can change those of a recipe before it.
        private bool HoldsStrandImages(ReadOnlySpan<StrandRecipe> recipes)
        {
            foreach (ref readonly var used in recipes)
            {
                var recipe = Unsafe.As<DirectRecipe>(used.Recipe);
                if (!DirectImagesHold(recipe) && !DirectImagesReady(recipe)) return false;
            }

            return true;
        }

        private bool KeepsStrandSets(ReadOnlySpan<StrandRecipe> recipes)
        {
            foreach (ref readonly var used in recipes)
            {
                var recipe = Unsafe.As<DirectRecipe>(used.Recipe);
                if ((recipe.KeepsVertexSet && !_directSets!.Keeps(recipe.VertexSet, recipe.VertexImagesOnly, used.VertexSet)) ||
                    (recipe.KeepsPixelSet && !_directSets!.Keeps(recipe.PixelSet, recipe.PixelImagesOnly, used.PixelSet))) return false;
            }

            return true;
        }

        private void ForgetRecordedState()
        {
            _shadowCommand = 0;
            _shadowIndexValid = false;
            _shadowPushLayout = default;
            _lastDynamicStateBuffer = default;
            _directCommandValid = false;
            _directBound = null;
            _directLast = null;
            _directDynamic = 0;
        }

        private bool TryProveStrandBuffers(DirectBatch batch, RecordedStrand strand, in StrandPiece piece)
        {
            var areas = strand.Areas;
            for (var index = piece.FirstArea; index < piece.EndArea; index++)
            {
                // The ranges of one that did not hold are proven one by one, and get other records. It stays with that.
                ref var area = ref areas[index];
                area.Held = area.Held && TryFindInGranule(area.Begin, area.End - area.Begin, out var around) && ReferenceEquals(around, area.Buffer);
            }

            var epoch = _directBufferEpoch;
            var transient = _directTransientEpoch;
            var buffers = strand.Buffers;
            for (var index = piece.FirstBuffer; index < piece.EndBuffer; index++)
            {
                ref var used = ref buffers[index];
                if (used.Area == StrandRecorder.NoMemory) continue;
                var key = used.Key;
                var record = used.Record;
                if (used.Area < 0 || !areas[used.Area].Held)
                {
                    var entry = _directBuffers + used.Slot;
                    if ((entry->Epoch == epoch || entry->Epoch == transient) && entry->Key == key) record = entry->Record;
                    else
                    {
                        var recipe = Unsafe.As<DirectRecipe>(batch.Draws[used.Draw].Variant.Recipe!);
                        if (!TryResolveDirectBuffer(entry, used.Slot, key, (uint*)&key, used.Pixel ? recipe.Pixel! : recipe.Vertex, used.Index, out record)) return false;
                    }
                }

                if (EndsBeforeConstants(record, used.ConstantReach) && !TryExtendDirectConstants((uint*)&key, used.ConstantReach, ref record)) return false;
                if (record == used.Record) continue;
                used.Record = record;
                for (var use = used.Uses; use >= 0; use = strand.Uses[use].Next) record.Store((uint*)strand.Uses[use].Target);
            }

            return true;
        }

        private void PrepareStrandAddresses(DirectBatch batch, in StrandPiece piece)
        {
            for (var index = piece.First; index < piece.First + piece.Draws; index++)
            {
                ref readonly var draw = ref batch.Draws[index];
                var recipe = Unsafe.As<DirectRecipe>(draw.Variant.Recipe!);
                if (recipe.ReadsAddresses) PrepareDirectAddresses(recipe, draw.Variant.Template.State.Programs, batch.Words + draw.Words);
            }
        }

        private bool TryProveStrandIndices(RecordedStrand strand, in StrandPiece piece)
        {
            for (var index = piece.FirstIndices; index < piece.EndIndices; index++)
            {
                ref var used = ref strand.Indices[index];
                if (!ReferenceEquals(ObtainDirectIndices(used.Begin, used.End - used.Begin, allowStream: false).Buffer, used.Buffer)) return false;
            }

            return true;
        }

        internal sealed class StrandRecorder : IDisposable
        {
            private const int KeyBits = 12;
            private const int MaximumBuffers = 1 << (KeyBits - 1);
            // StrandBuffer.Area of a range in no area, and of one that reads zero.
            private const int NoArea = -1;
            internal const int NoMemory = -2;
            private const int NearAreas = 64;
            private const uint SlabBytes = 16 * 1024;
            private const ulong MemoryBytes = 4UL << 20;
            private const int MinimumPiece = 4;
            private const uint PoolSets = DirectStrand.Draws * 2;
            private static readonly DescriptorSetDemand PoolDescriptors = new(PoolSets * 2, 2048, PoolSets, PoolSets * 4);

            private readonly RecordingHost _host;
            private readonly Vk _vk;
            private readonly int _reader;
            private readonly CommandPool _pool;
            private readonly Queue<StrandStore> _stores = new();
            private readonly ConcurrentQueue<RecordedStrand> _spare = new();
            private readonly List<GpuBuffer> _memory = new();
            private ulong _memoryUsed = MemoryBytes;
            private readonly long[] _keys = new long[1 << KeyBits];
            private long _serial;

            private readonly DirectRecipe?[] _recipes = new DirectRecipe?[DirectStrand.Draws];
            private readonly int[] _leads = new int[DirectStrand.Draws];
            private int _firstDraw;

            private RecordedStrand _record = null!;
            private BufferSnapshot _snapshot = null!;
            private DirectBuffer* _known;
            private bool _open;
            private CommandBuffer _command;
            private ulong _pipeline;
            private ulong _layout;
            private int _vertexSet;
            private int _pixelSet;
            private bool _heapBound;
            private readonly List<HeapView> _heapViews = [];
            private int _dynamic;
            private DynamicDrawState _dynamicState;
            private ulong _indexBuffer;
            private ulong _indexOffset;
            private IndexType _indexType;
            private readonly GpuBuffer?[] _streams = new GpuBuffer?[DirectVertexInput.MaximumAttributes];
            private readonly BufferBinding[] _streamBindings = new BufferBinding[DirectVertexInput.MaximumAttributes];
            private readonly BufferBinding[] _boundStreams = new BufferBinding[DirectVertexInput.MaximumAttributes];
            private int _boundStreamCount;
            private CommandBuffer _guards;
            private bool _guarding;
            private int _guardBuffers;
            private uint* _guardWords;
            private int _guardSlot;
            private int _guardRecords;
            private int _slab;
            private uint _slabUsed;
            private readonly DescriptorSet[] _taken = new DescriptorSet[1];
            private uint _poolSets;
            private DescriptorSetDemand _poolDescriptors;

            internal StrandRecorder(RecordingHost host)
            {
                _host = host;
                _vk = host._vk;
                _reader = host._scheduler.HandleReaders.Register();
                host._directPush = (uint*)NativeMemory.AlignedAlloc(PushData.ByteSize, 64);
                host._directArguments = (uint*)NativeMemory.AlignedAlloc(DirectArgumentRecords * IndirectArgumentGuard.SlotWords * sizeof(uint), 64);
                var info = new CommandPoolCreateInfo
                {
                    SType = StructureType.CommandPoolCreateInfo,
                    Flags = CommandPoolCreateFlags.ResetCommandBufferBit | CommandPoolCreateFlags.TransientBit,
                    QueueFamilyIndex = host._presenter.GraphicsQueueFamily,
                };
                CommandPool pool;
                Check(_vk.CreateCommandPool(host._device, &info, null, &pool), "vkCreateCommandPool");
                _pool = pool;
            }

            private static void Check(Result result, string operation)
            {
                if (result != Result.Success) throw SubmissionScheduler.Fatal($"{operation} failed while recording draws apart: {result}.");
            }

            public void Dispose()
            {
                _vk.DestroyCommandPool(_host._device, _pool, null);
                foreach (var store in _stores)
                    foreach (var pool in store.Pools) _vk.DestroyDescriptorPool(_host._device, pool, null);
                foreach (var buffer in _memory) buffer.Dispose();
                _memory.Clear();
                NativeMemory.AlignedFree(_host._directPush);
                NativeMemory.AlignedFree(_host._directArguments);
                _host._directPush = null;
                _host._directArguments = null;
            }

            internal void Record(DirectStrand strand)
            {
                if (!strand.TryStart()) return;
                if (!_spare.TryDequeue(out var record)) record = new RecordedStrand();
                record.Reset(RentStore(), _spare);
                _record = record;
                _host._scheduler.HandleReaders.Enter(_reader);
                try
                {
                    RecordDraws(strand.Batch, strand.Begin, strand.End);
                }
                catch (Exception exception)
                {
                    record.PieceCount = 0;
                    _host._presenter._commandThread?.ReportFailure(exception);
                    Presenter.WakeRenderThread();
                }
                finally
                {
                    _host._scheduler.HandleReaders.Exit(_reader);
                }

                if (!strand.TryFinish(record)) record.Release();
            }

            private StrandStore RentStore()
            {
                StrandStore store;
                if (_stores.TryPeek(out var oldest) && Volatile.Read(ref oldest.Tick) is var tick && tick != StrandStore.Held && _host._scheduler.Timeline.IsTickComplete(tick)) store = _stores.Dequeue();
                else store = new StrandStore();
                for (; store.UsedPools > 0; store.UsedPools--) Check(_vk.ResetDescriptorPool(_host._device, store.Pools[store.UsedPools - 1], 0), "vkResetDescriptorPool");
                store.Tick = StrandStore.Held;
                _stores.Enqueue(store);
                return store;
            }

            private void RecordDraws(DirectBatch batch, int begin, int end)
            {
                _snapshot = _host._bufferCache.Snapshot;
                _known = (DirectBuffer*)_host._presenter.DirectBufferTable;
                if (_known == null) return;
                _open = false;
                _guardBuffers = 0;
                _slab = -1;
                _slabUsed = SlabBytes;
                _poolSets = 0;
                PlanScopes(batch, begin, end);
                for (var index = begin; index < end; index++)
                {
                    var hole = TryRecord(batch, index);
                    if (hole == StrandHole.None) continue;
                    _strandHoles[(int)hole].Increment();
                    Finish();
                }

                Finish();
                Array.Clear(_recipes);
            }

            private void PlanScopes(DirectBatch batch, int begin, int end)
            {
                _firstDraw = begin;
                for (var index = begin; index < end; index++)
                    _recipes[index - begin] = batch.Draws[index].Variant.Recipe is DirectRecipe recipe && !ReferenceEquals(recipe, DirectRecipe.Refused) ? recipe : null;
                for (int first = 0, count = end - begin; first < count;)
                {
                    var lead = first;
                    var next = first + 1;
                    if (_recipes[first] is { } leading)
                    {
                        var sampled = leading.SampledDepth;
                        for (; next < count && _recipes[next] is { } recipe; next++)
                        {
                            sampled |= recipe.SampledDepth;
                            if ((sampled & (leading.DepthWritten | recipe.DepthWritten)) != 0) break;
                            if (Covers(leading, recipe)) continue;
                            if (!CoversAll(recipe, first, next)) break;
                            leading = recipe;
                            lead = next;
                        }
                    }

                    for (; first < next; first++) _leads[first] = begin + lead;
                }
            }

            private bool Covers(DirectRecipe scope, DirectRecipe recipe) =>
                scope.DepthUse.Covers(recipe.DepthUse) && HoldsClears(scope, recipe) && (scope.Targets == recipe.Targets ||
                    // The images of the targets can be new since either recipe was made. One that samples its depth target does not follow to them.
                    ((scope.SampledDepth | recipe.SampledDepth) == 0 && _host.CoversTargetNames(scope, recipe)));

            private static bool HoldsClears(DirectRecipe scope, DirectRecipe recipe)
            {
                if (ReferenceEquals(scope, recipe)) return true;
                if (!HoldsDepthClears(in scope.Depth, in recipe.Depth)) return false;
                // Equal attachment views may have different clear keys.
                var (held, used) = (scope.ColorMetadata, recipe.ColorMetadata);
                if (held == used || (held is not null && used is not null && held.State.Targets.Matches(used.State.Targets))) return true;
                if (held is null) return false;
                for (var index = 0; index < held.State.ColorCount && held.State.Colors[index].Slot < recipe.Rendering.ColorAttachmentCount; index++)
                {
                    ref readonly var color = ref held.State.Colors[index];
                    if (used is null ? color.Resolution.Request.Description.Metadata.Kind != MetadataKind.None
                        : index >= used.State.ColorCount || !RenderRecorder.SameColor(in color, in used.State.Colors[index])) return false;
                }

                return true;
            }

            // The targets are acquired for the lead, which loads their pending clears with its own values. Those have to be the ones the draw would load.
            // One that uses stencil without loading its clear has to find the plane as it was.
            private static bool HoldsDepthClears(in DepthAttachmentState scope, in DepthAttachmentState recipe)
            {
                ref readonly var held = ref scope.Target.Target;
                ref readonly var used = ref recipe.Target.Target;
                if (!held.HasHtile || !used.HasHtile) return held.HasHtile == used.HasHtile;
                ref readonly var clears = ref scope.Target.State;
                ref readonly var loads = ref recipe.Target.State;
                if (held.HtileAddress != used.HtileAddress || held.Request.View.BaseLayer != used.Request.View.BaseLayer ||
                    held.Request.View.LayerCount != used.Request.View.LayerCount ||
                    BitConverter.SingleToUInt32Bits(clears.DepthClearValue) != BitConverter.SingleToUInt32Bits(loads.DepthClearValue)) return false;
                if (!DepthUseOf(in recipe).UsesStencil) return true;
                var loadsStencil = LoadsHtileStencil(in recipe);
                return LoadsHtileStencil(in scope) == loadsStencil && (!loadsStencil || clears.StencilClearValue == loads.StencilClearValue);
            }

            private bool CoversAll(DirectRecipe scope, int first, int end)
            {
                for (var index = first; index < end; index++)
                    if (!Covers(scope, _recipes[index]!)) return false;
                return true;
            }

            private StrandHole TryRecord(DirectBatch batch, int index)
            {
                ref readonly var draw = ref batch.Draws[index];
                if (_recipes[index - _firstDraw] is not { } recipe) return StrandHole.Recipe;
                if (recipe.Unstrandable != StrandHole.None) return recipe.Unstrandable;
                var (vertexKept, pixelKept) = (Volatile.Read(ref recipe.VertexKept), Volatile.Read(ref recipe.PixelKept));
                var (vertexSet, pixelSet) = (vertexKept?.Set.Handle ?? 0, pixelKept?.Set.Handle ?? 0);
                var entry = recipe.Entry;
                var pushes = recipe.VertexWrites != 0 && entry.UsesPushDescriptors;
                if ((recipe.KeepsVertexSet && vertexSet == 0) || (recipe.KeepsPixelSet && pixelSet == 0) || ((pushes || recipe.HasData) && !KeepsImages(recipe))) return StrandHole.Sets;
                if ((recipe.VertexSetHasData && !pushes && !TryTakeSet(entry.SetLayout, in entry.Demand, out vertexSet)) ||
                    (recipe.PixelSetHasData && !TryTakeSet(entry.PixelSetLayout, in entry.PixelDemand, out pixelSet))) return StrandHole.Sets;
                var words = batch.Words + draw.Words;
                var heaps = entry.UsesBindlessHeap ? _host.FindDrawHeaps(recipe, words) : [];
                if (!TryFindHeapViews(heaps)) return StrandHole.Heap;
                var records = 1;
                GpuBuffer? counts = null;
                if (draw.Arguments != 0)
                {
                    if (!_host.TryReadDirectArguments(recipe, in draw, batch.Sequence, out records) || (records < 0 && !TryFindArguments(recipe, in draw, out counts))) return StrandHole.Arguments;
                    records = Math.Abs(records);
                }

                GpuBuffer? indices = null;
                var firstIndex = 0u;
                var copied = false;
                if (recipe.Indexed && !TryFindIndices(recipe, in draw, out indices, out firstIndex))
                {
                    if (!TryCopyIndices(recipe, in draw, batch.Sequence, out indices, out firstIndex)) return StrandHole.Indices;
                    copied = true;
                }

                if (recipe.VertexStreams != 0 && !TryFindStreams(recipe, words + recipe.StreamWords, batch.Sequence)) return StrandHole.Streams;

                uint* vertexBlock = null;
                uint* pixelBlock = null;
                ulong vertexTable = 0;
                ulong pixelTable = 0;
                if ((recipe.Vertex.TableDword >= 0 && !TryReserve(recipe.Vertex.BlockBytes, out vertexBlock, out vertexTable)) ||
                    (recipe.Pixel is { TableDword: >= 0 } reserved && !TryReserve(reserved.BlockBytes, out pixelBlock, out pixelTable))) return StrandHole.Table;
                var vertexData = default(DirectData);
                var pixelData = default(DirectData);
                if (!TryReserveData(recipe.Vertex, out vertexData) || (recipe.Pixel is { } shaded && !TryReserveData(shaded, out pixelData))) return StrandHole.Table;

                var buffers = (vertexBlock == null ? 0 : recipe.Vertex.BufferCount) + (pixelBlock == null ? 0 : recipe.Pixel!.BufferCount);
                // The count passes of a piece all run before its draws. It has only one: the slots of a second can come round to those of the first.
                if (_open && (!Continues(recipe, index, buffers) || (counts is not null &&
                    (_record.Pieces[_record.PieceCount].Stores || (_guarding && _guardRecords + records > IndirectGuardPipeline.BatchRecords))))) Finish();
                if (!_open) Begin(recipe, index);
                ref var piece = ref _record.Pieces[_record.PieceCount];
                var guarded = default(BufferBinding);
                if (counts is not null)
                {
                    if (!TryGuardDraw(recipe, in draw, counts, records, out guarded)) return StrandHole.Table;
                    AddIndices(ref piece, counts, draw.Arguments, DrawArgumentBytes(recipe.Indexed, draw.Offsets));
                }

                AddRecipe(ref piece, recipe, draw.Variant, vertexKept, pixelKept);
                piece.ReadsAddresses |= recipe.ReadsAddresses;
                piece.ReadsHeap |= entry.UsesBindlessHeap;
                AddHeaps(ref piece, heaps);
                if (!copied && indices is not null) AddIndices(ref piece, indices, draw.IndexAddress, (ulong)draw.Count << (recipe.IndexType == IndexType.Uint16 ? 1 : 2));
                for (var stream = 0; stream < recipe.VertexStreams; stream++)
                {
                    if (_streams[stream] is { } source) AddIndices(ref piece, source, DirectVertexInput.StreamAddress(words + recipe.StreamWords, stream), DirectVertexInput.StreamSize(words + recipe.StreamWords, stream));
                }

                if (vertexBlock != null) WriteStage(recipe.Vertex, words, vertexBlock, index, pixel: false);
                if (pixelBlock != null) WriteStage(recipe.Pixel!, words, pixelBlock, index, pixel: true);
                Bind(recipe, in draw, vertexSet, pixelSet);
                if ((recipe.HasPush || recipe.HasData) && _host.TryBeginDirectData(recipe, in draw))
                {
                    WriteHeapViews(recipe.Vertex, 0, _host.FillDirectData(recipe.Vertex, words, vertexTable, vertexData.Words));
                    if (recipe.Pixel is { } pixel) WriteHeapViews(pixel, (int)recipe.Vertex.Layout.HeapViewCount, _host.FillDirectData(pixel, words, pixelTable, pixelData.Words));
                    if (recipe.HasData) BindData(recipe, vertexSet, pixelSet, in vertexData, in pixelData);
                    if (recipe.HasPush) _host.PushDirectData(_command, recipe);
                }

                if (recipe.VertexStreams != 0) BindStreams(recipe.VertexStreams);
                Emit(recipe, in draw, indices, firstIndex, records, guarded);
                NoteDirectTextures(draw.Variant.State, words);
                piece.Stores |= recipe.Stores;
                piece.DepthUse = piece.DepthUse.With(recipe.DepthUse);
                piece.SampledDepth |= recipe.SampledDepth;
                piece.Draws++;
                piece.Records += records;
                return StrandHole.None;
            }

            // Only the render thread gives a heap its elements.
            private bool TryFindHeapViews(ReadOnlySpan<BindlessHeapDescriptor> heaps)
            {
                _heapViews.Clear();
                foreach (ref readonly var heap in heaps)
                {
                    if (_host._presenter.ReserveHeapView(heap) is not { } view) return false;
                    _heapViews.Add(view);
                }

                return true;
            }

            private void WriteHeapViews(DirectRecipeStage stage, int first, uint* data)
            {
                for (var index = 0; index < stage.Layout.HeapViewCount; index++) WriteHeapView(stage, index, _heapViews[first + index], data);
            }

            private void AddHeaps(ref StrandPiece piece, ReadOnlySpan<BindlessHeapDescriptor> heaps)
            {
                for (var index = 0; index < heaps.Length; index++)
                {
                    var known = _record.Heaps.AsSpan(piece.FirstHeap, _record.HeapCount - piece.FirstHeap).IndexOf(heaps[index]);
                    if (known >= 0 && _record.HeapViews[piece.FirstHeap + known] == _heapViews[index]) continue;
                    if (_record.HeapCount == _record.Heaps.Length)
                    {
                        Array.Resize(ref _record.Heaps, _record.HeapCount * 2);
                        Array.Resize(ref _record.HeapViews, _record.HeapCount * 2);
                    }

                    (_record.Heaps[_record.HeapCount], _record.HeapViews[_record.HeapCount]) = (heaps[index], _heapViews[index]);
                    _record.HeapCount++;
                }
            }

            private static bool KeepsImages(DirectRecipe recipe)
            {
                for (var index = 0; index < recipe.Images.Length; index++)
                    if (!recipe.Images[index].KeepsBacking(recipe.ImageBackings[index])) return false;
                return true;
            }

            private bool Continues(DirectRecipe recipe, int index, int buffers)
            {
                ref readonly var piece = ref _record.Pieces[_record.PieceCount];
                return piece.Lead == _leads[index - _firstDraw] && piece.DepthCountControl == recipe.DynamicState.DepthCountControl && _record.BufferCount - piece.FirstBuffer + buffers <= MaximumBuffers;
            }

            private void Begin(DirectRecipe recipe, int index)
            {
                _command = RentCommands(_record.Store.Commands, _record.PieceCount);
                var lead = _leads[index - _firstDraw];
                var leading = _recipes[lead - _firstDraw]!;
                _record.Pieces[_record.PieceCount] = new StrandPiece
                {
                    Commands = _command,
                    First = index,
                    Lead = lead,
                    Leading = leading,
                    DepthCountControl = recipe.DynamicState.DepthCountControl,
                    FirstBuffer = _record.BufferCount,
                    FirstRecipe = _record.RecipeCount,
                    FirstIndices = _record.IndexCount,
                    FirstArea = _record.AreaCount,
                    FirstHeap = _record.HeapCount,
                };
                ref readonly var rendering = ref leading.Rendering;
                var formats = stackalloc Format[RenderingState.ColorAttachmentCapacity];
                for (var color = 0; color < rendering.ColorAttachmentCount; color++)
                {
                    ref readonly var attachment = ref Unsafe.Add(ref Unsafe.As<RenderingColorAttachments, RenderingAttachment>(ref Unsafe.AsRef(in rendering.ColorAttachments)), color);
                    formats[color] = attachment.View.Handle != 0 ? attachment.Format : Format.Undefined;
                }

                var scope = new CommandBufferInheritanceRenderingInfo
                {
                    SType = StructureType.CommandBufferInheritanceRenderingInfo,
                    Flags = RenderingFlags.ContentsInlineBitKhr,
                    ColorAttachmentCount = rendering.ColorAttachmentCount,
                    PColorAttachmentFormats = formats,
                    DepthAttachmentFormat = rendering.DepthFormat,
                    StencilAttachmentFormat = rendering.StencilFormat,
                    RasterizationSamples = ImageDescription.VulkanSampleCount(Math.Max(1, rendering.Samples)),
                };
                var inheritance = new CommandBufferInheritanceInfo
                {
                    SType = StructureType.CommandBufferInheritanceInfo,
                    PNext = &scope,
                    OcclusionQueryEnable = true,
                    QueryFlags = _host._presenter._supportsPreciseOcclusion ? QueryControlFlags.PreciseBit : 0,
                };
                var info = new CommandBufferBeginInfo
                {
                    SType = StructureType.CommandBufferBeginInfo,
                    Flags = CommandBufferUsageFlags.OneTimeSubmitBit | CommandBufferUsageFlags.RenderPassContinueBit,
                    PInheritanceInfo = &inheritance,
                };
                Check(_vk.BeginCommandBuffer(_command, &info), "vkBeginCommandBuffer");
                _open = true;
                _serial++;
                _pipeline = 0;
                _layout = 0;
                _vertexSet = 0;
                _pixelSet = 0;
                _heapBound = false;
                _dynamic = 0;
                _indexBuffer = 0;
                _boundStreamCount = 0;
                _guarding = false;
            }

            private CommandBuffer RentCommands(List<CommandBuffer> commands, int piece)
            {
                if (piece == commands.Count)
                {
                    var allocation = new CommandBufferAllocateInfo
                    {
                        SType = StructureType.CommandBufferAllocateInfo,
                        CommandPool = _pool,
                        Level = CommandBufferLevel.Secondary,
                        CommandBufferCount = 1,
                    };
                    CommandBuffer allocated;
                    Check(_vk.AllocateCommandBuffers(_host._device, &allocation, &allocated), "vkAllocateCommandBuffers");
                    commands.Add(allocated);
                }

                return commands[piece];
            }

            private void Finish()
            {
                if (!_open) return;
                _open = false;
                Check(_vk.EndCommandBuffer(_command), "vkEndCommandBuffer");
                if (_guarding) Check(_vk.EndCommandBuffer(_guards), "vkEndCommandBuffer");
                ref var piece = ref _record.Pieces[_record.PieceCount];
                if (piece.Draws < MinimumPiece)
                {
                    _strandHoles[(int)StrandHole.Short].Add(piece.Draws);
                    _record.BufferCount = piece.FirstBuffer;
                    _record.RecipeCount = piece.FirstRecipe;
                    _record.IndexCount = piece.FirstIndices;
                    _record.AreaCount = piece.FirstArea;
                    _record.HeapCount = piece.FirstHeap;
                    return;
                }

                piece.EndBuffer = _record.BufferCount;
                piece.EndRecipe = _record.RecipeCount;
                piece.EndIndices = _record.IndexCount;
                piece.EndArea = _record.AreaCount;
                piece.EndHeap = _record.HeapCount;
                if (_guarding)
                {
                    piece.Guards = _guards;
                    _guardBuffers++;
                }

                _record.PieceCount++;
            }

            private bool TryFindArguments(DirectRecipe recipe, in DirectDraw draw, out GpuBuffer? source) =>
                _snapshot.TryFind(draw.Arguments, DrawArgumentBytes(recipe.Indexed, draw.Offsets), out source, out _) && source is not GpuRingBuffer && source.CacheIdentifier.IsValid && (source.Offset(draw.Arguments) & 3) == 0;

            private bool TryGuardDraw(DirectRecipe recipe, in DirectDraw draw, GpuBuffer source, int records, out BufferBinding guarded)
            {
                guarded = default;
                ReadOnlySpan<uint> offsets = draw.Offsets;
                if (records > IndirectGuardPipeline.BatchRecords || !source.HasDeviceAddress) return false;
                if (!_guarding)
                {
                    _guards = RentCommands(_record.Store.Guards, _guardBuffers);
                    BeginOutsideScope(_guards);
                    _guarding = true;
                    _guardRecords = IndirectGuardPipeline.BatchRecords;
                }

                if (_guardRecords + records > IndirectGuardPipeline.BatchRecords && !TryOpenGuards(_guards)) return false;
                var pipeline = _host._presenter.GetOrCreateIndirectGuardPipeline();
                guarded = pipeline.ScratchSlot(_guardSlot + _guardRecords);
                for (var record = 0; record < records; record++)
                {
                    var from = source.DeviceAddress + source.Offset(draw.Arguments) + (offsets.IsEmpty ? 0u : offsets[record]);
                    var words = new Span<uint>(_guardWords + SpirvIndirectGuard.BatchHeaderWords + _guardRecords * SpirvIndirectGuard.RecordWords, (int)SpirvIndirectGuard.RecordWords);
                    pipeline.WriteDrawRecord(words, recipe.Indexed, (uint)from, _guardSlot + _guardRecords, draw.Count);
                    words[9] = (uint)(from >> 32);
                    _guardRecords++;
                }

                _guardWords[0] = (uint)_guardRecords;
                return true;
            }

            private void BeginOutsideScope(CommandBuffer command)
            {
                var inheritance = new CommandBufferInheritanceInfo { SType = StructureType.CommandBufferInheritanceInfo };
                var info = new CommandBufferBeginInfo
                {
                    SType = StructureType.CommandBufferBeginInfo,
                    Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
                    PInheritanceInfo = &inheritance,
                };
                Check(_vk.BeginCommandBuffer(command, &info), "vkBeginCommandBuffer");
            }

            private bool TryOpenGuards(CommandBuffer command)
            {
                // The words are bound as a storage buffer.
                if (!TryReserve((uint)IndirectGuardPipeline.BatchWordBytes, out var words, out var target, (uint)_host._deviceInfo.MinStorageBufferOffsetAlignment)) return false;
                words[0] = 0;
                var buffer = _record.Store.Slabs[_slab].Buffer;
                _guardSlot = _host._presenter.GetOrCreateIndirectGuardPipeline().RecordBatch(command, buffer, target - buffer.DeviceAddress);
                _guardWords = words;
                _guardRecords = 0;
                return true;
            }

            private void AddRecipe(ref StrandPiece piece, DirectRecipe recipe, DirectVariant variant, KeptDescriptorSet? vertexSet, KeptDescriptorSet? pixelSet)
            {
                var recipes = _record.Recipes;
                for (var index = _record.RecipeCount - 1; index >= piece.FirstRecipe; index--)
                    if (ReferenceEquals(recipes[index].Recipe, recipe)) return;
                recipes[_record.RecipeCount++] = new StrandRecipe { Recipe = recipe, Variant = variant, VertexSet = vertexSet, PixelSet = pixelSet };
            }

            private void AddIndices(ref StrandPiece piece, GpuBuffer buffer, ulong address, ulong size)
            {
                var indices = _record.Indices;
                for (var index = _record.IndexCount - 1; index >= piece.FirstIndices; index--)
                {
                    ref var known = ref indices[index];
                    if (!ReferenceEquals(known.Buffer, buffer) || known.Begin >> DirectRangeShift != address >> DirectRangeShift ||
                        address > known.End || address + size < known.Begin) continue;
                    known.Begin = Math.Min(known.Begin, address);
                    known.End = Math.Max(known.End, address + size);
                    return;
                }

                if (_record.IndexCount == indices.Length)
                {
                    Array.Resize(ref _record.Indices, indices.Length * 2);
                    indices = _record.Indices;
                }

                indices[_record.IndexCount++] = new StrandIndices { Buffer = buffer, Begin = address, End = address + size };
            }

            private bool TryFindStreams(DirectRecipe recipe, uint* streams, long sequence)
            {
                for (var index = 0; index < recipe.VertexStreams; index++)
                {
                    var address = DirectVertexInput.StreamAddress(streams, index);
                    var size = DirectVertexInput.StreamSize(streams, index);
                    _streams[index] = null;
                    if (size == 0) _streamBindings[index] = ((IRenderHost)_host).NullBuffer;
                    else if (_snapshot.TryFind(address, size, out var buffer, out _) && buffer is not GpuRingBuffer && buffer.CacheIdentifier.IsValid &&
                        !_host._bufferCache.MayHaveCpuDirtyPages(address, size))
                    {
                        _streams[index] = buffer;
                        _streamBindings[index] = new BufferBinding(buffer.Handle.Handle, buffer.Offset(address));
                    }
                    else if (TryCopyGuestBytes(address, size, sequence, out var copy, out var offset)) _streamBindings[index] = new BufferBinding(copy.Handle.Handle, offset);
                    else return false;
                }

                return true;
            }

            private void BindStreams(int count)
            {
                var streams = _streamBindings.AsSpan(0, count);
                if (_boundStreamCount == count && streams.SequenceEqual(_boundStreams.AsSpan(0, count))) return;
                streams.CopyTo(_boundStreams);
                _boundStreamCount = count;
                var buffers = stackalloc VkBuffer[count];
                var offsets = stackalloc ulong[count];
                for (var index = 0; index < count; index++) (buffers[index], offsets[index]) = (new VkBuffer(streams[index].Handle), streams[index].Offset);
                _vk.CmdBindVertexBuffers(_command, 0, (uint)count, buffers, offsets);
            }

            private bool TryFindIndices(DirectRecipe recipe, in DirectDraw draw, out GpuBuffer? buffer, out uint firstIndex)
            {
                var shift = recipe.IndexType == IndexType.Uint16 ? 1 : 2;
                firstIndex = 0;
                var size = (ulong)draw.Count << shift;
                if (!_snapshot.TryFind(draw.IndexAddress, size, out buffer, out _) || buffer is GpuRingBuffer || !buffer.CacheIdentifier.IsValid || _host._bufferCache.MayHaveCpuDirtyPages(draw.IndexAddress, size)) return false;
                var offset = buffer.Offset(draw.IndexAddress);
                firstIndex = (uint)(offset >> shift);
                return (offset & ((1ul << shift) - 1)) == 0 && offset >> shift <= uint.MaxValue;
            }

            private bool TryCopyIndices(DirectRecipe recipe, in DirectDraw draw, long sequence, out GpuBuffer? buffer, out uint firstIndex)
            {
                buffer = null;
                firstIndex = 0;
                var shift = recipe.IndexType == IndexType.Uint16 ? 1 : 2;
                if ((draw.IndexAddress & ((1ul << shift) - 1)) != 0 || !TryCopyGuestBytes(draw.IndexAddress, (ulong)draw.Count << shift, sequence, out buffer, out var offset)) return false;
                firstIndex = (uint)(offset >> shift);
                return true;
            }

            private bool TryCopyGuestBytes(ulong source, ulong size, long sequence, [NotNullWhen(true)] out GpuBuffer? buffer, out ulong offset)
            {
                buffer = null;
                offset = 0;
                if (size == 0 || size > SlabBytes || _host.MayHoldGpuWrites(source, size) ||
                    _host._imageCache.QueryRegion(source, size).GpuImageBytes || !TryReserve((uint)size, out var block, out var address)) return false;
                try
                {
                    if (!_host._presenter._commandThread!.ReadOverlayBefore(source, new Span<byte>(block, (int)size), sequence)) return false;
                }
                catch (SerialResolveRequiredException)
                {
                    return false;
                }

                buffer = _record.Store.Slabs[_slab].Buffer;
                offset = address - buffer.DeviceAddress;
                return true;
            }

            private bool TryTakeSet(DescriptorSetLayout layout, in DescriptorSetDemand demand, out ulong set)
            {
                set = 0;
                if (!demand.Fits(in PoolDescriptors)) return false;
                var store = _record.Store;
                for (;;)
                {
                    var allocation = 1u;
                    if (_poolSets != 0 && DescriptorHeap.TryAllocateBatch(_host._deviceInfo, store.Pools[store.UsedPools - 1], layout, in demand, _taken, ref allocation, ref _poolSets, ref _poolDescriptors))
                    {
                        set = _taken[0].Handle;
                        return true;
                    }

                    if (store.UsedPools == store.Pools.Count) store.Pools.Add(DescriptorHeap.CreatePool(_host._deviceInfo, PoolSets, in PoolDescriptors));
                    store.UsedPools++;
                    _poolSets = PoolSets;
                    _poolDescriptors = PoolDescriptors;
                }
            }

            private bool TryReserveData(DirectRecipeStage stage, out DirectData data)
            {
                data = default;
                if (stage.DataBytes == 0) return true;
                if (!TryReserve(stage.DataBytes, out data.Words, out var address, (uint)_host._deviceInfo.MinStorageBufferOffsetAlignment)) return false;
                var buffer = _record.Store.Slabs[_slab].Buffer;
                data.Info = new DescriptorBufferInfo(buffer.Handle, address - buffer.DeviceAddress, stage.DataBytes);
                return true;
            }

            private bool TryReserve(uint bytes, out uint* block, out ulong address, uint alignment = TableBlockAlignment)
            {
                block = null;
                address = 0;
                bytes = (bytes + TableBlockAlignment - 1) & ~(TableBlockAlignment - 1);
                if (bytes > SlabBytes) return false;
                _slabUsed = (_slabUsed + alignment - 1) & ~(alignment - 1);
                var slabs = _record.Store.Slabs;
                if (_slabUsed + bytes > SlabBytes)
                {
                    if (++_slab == slabs.Count && !TryAddSlab(slabs))
                    {
                        _slab--;
                        return false;
                    }

                    _slabUsed = 0;
                }

                var slab = slabs[_slab];
                block = (uint*)(slab.Memory + _slabUsed);
                address = slab.Address + _slabUsed;
                _slabUsed += bytes;
                return true;
            }

            private bool TryAddSlab(List<StrandSlab> slabs)
            {
                if (_memoryUsed + SlabBytes > MemoryBytes)
                {
                    if (_memory.Count != 0 && !_memory[^1].IsCoherent) return false;
                    _memory.Add(new GpuBuffer(_host._deviceInfo, _host._scheduler, GpuBufferUsage.Stream, 0, GpuBuffer.AddressedFlags, MemoryBytes));
                    _memoryUsed = _memory[^1].IsCoherent ? 0 : MemoryBytes;
                    if (_memoryUsed != 0) return false;
                }

                var buffer = _memory[^1];
                slabs.Add(new StrandSlab(buffer, (byte*)Unsafe.AsPointer(ref buffer.Mapped[(int)_memoryUsed]), buffer.DeviceAddress + _memoryUsed));
                _memoryUsed += SlabBytes;
                return true;
            }

            private void WriteStage(DirectRecipeStage stage, uint* words, uint* block, int draw, bool pixel)
            {
                BindingLayout.WriteTableHeader(new Span<uint>(block, (int)BindingLayout.TableBlockHeaderDwords), (uint)stage.FlattenedWords);
                var target = block + BindingLayout.TableBlockHeaderDwords;
                var descriptor = words + stage.WordOffset;
                var record = _record;
                if (record.UseCount + stage.BufferCount > record.Uses.Length) Array.Resize(ref record.Uses, record.Uses.Length * 2);
                if (record.BufferCount + stage.BufferCount > record.Buffers.Length) Array.Resize(ref record.Buffers, record.Buffers.Length * 2);
                for (var index = 0; index < stage.BufferCount; index++, descriptor += 4, target += BindingLayout.TableBufferDwords)
                {
                    ref var buffer = ref record.Buffers[FindBuffer(descriptor, draw, index, pixel)];
                    buffer.Record.Store(target);
                    buffer.ConstantReach = Math.Max(buffer.ConstantReach, stage.ConstantReach[index]);
                    record.Uses[record.UseCount] = new StrandUse { Target = (nint)target, Next = buffer.Uses };
                    buffer.Uses = record.UseCount++;
                }

                Unsafe.CopyBlock(block + stage.FlattenedTarget, words + stage.FlattenedSource, (uint)stage.FlattenedWords * sizeof(uint));
            }

            private int FindBuffer(uint* descriptor, int draw, int index, bool pixel)
            {
                const int mask = (1 << KeyBits) - 1;
                var key = Vector128.Load(descriptor);
                var slot = (int)((*(ulong*)descriptor * 0x9E37_79B9_7F4A_7C15ul ^ *(ulong*)(descriptor + 2) * 0xC2B2_AE3D_27D4_EB4Ful) >> (64 - DirectBufferBits));
                var buffers = _record.Buffers;
                for (var probe = slot & mask; ; probe = (probe + 1) & mask)
                {
                    var held = _keys[probe];
                    if (held >> 32 == _serial)
                    {
                        if (buffers[(int)held].Key == key) return (int)held;
                        continue;
                    }

                    var added = _record.BufferCount++;
                    _keys[probe] = _serial << 32 | (uint)added;
                    var area = FindArea(descriptor, out var record);
                    if (area == NoArea)
                    {
                        var known = _known + slot;
                        if (known->Key == key) record = known->Record;
                    }

                    buffers[added] = new StrandBuffer { Key = key, Record = record, Slot = slot, Uses = -1, Area = area, Draw = (short)draw, Index = (short)index, Pixel = pixel };
                    return added;
                }
            }

            private int FindArea(uint* descriptor, out Vector128<uint> record)
            {
                record = default;
                if (!TryFindDirectRange(descriptor, out var address, out var size)) return NoArea;
                if (size == 0)
                {
                    record = _host.NullDirectRecord();
                    return NoMemory;
                }

                var granule = address >> DirectGranuleShift;
                if (size > 1 << DirectGranuleShift || address + size - 1 >> DirectGranuleShift != granule) return NoArea;
                // The view ends at a whole dword, which can lie behind the end of the buffer.
                var reach = size + sizeof(uint);
                var areas = _record.Areas;
                var index = _record.AreaCount;
                // Ranges that lie together come together. An area noted again is only asked for again.
                var first = Math.Max(_record.Pieces[_record.PieceCount].FirstArea, index - NearAreas);
                while (--index >= first)
                    if (areas[index].Begin >> DirectGranuleShift == granule && areas[index].Buffer.IsInBounds(address, reach)) break;
                if (index < first)
                {
                    if (!_snapshot.TryFind(address, reach, out var found, out _) || found is GpuRingBuffer || !found.CacheIdentifier.IsValid || !found.HasDeviceAddress) return NoArea;
                    index = _record.AreaCount++;
                    if (index == areas.Length) Array.Resize(ref _record.Areas, index * 2);
                    areas = _record.Areas;
                    areas[index] = new StrandArea { Buffer = found, Begin = address, End = address + size, Held = true };
                }

                ref var area = ref areas[index];
                area.Begin = Math.Min(area.Begin, address);
                area.End = Math.Max(area.End, address + size);
                record = DirectRecordOf(area.Buffer, area.Buffer.Offset(address), size, out _);
                return index;
            }

            private void Bind(DirectRecipe recipe, in DirectDraw draw, ulong vertexSet, ulong pixelSet)
            {
                if (_dynamic != recipe.Dynamic || MovesDepthBounds(recipe, in draw, in _dynamicState))
                {
                    var state = DynamicStateOf(recipe, in draw);
                    _host.EmitDynamicState(_command, in state, in _dynamicState, _dynamic != 0);
                    _dynamicState = state;
                    _dynamic = recipe.Dynamic;
                }

                var entry = recipe.Entry;
                var pipeline = recipe.Pipeline;
                if (pipeline.Handle != _pipeline)
                {
                    _vk.CmdBindPipeline(_command, PipelineBindPoint.Graphics, pipeline);
                    _pipeline = pipeline.Handle;
                }

                if (entry.Layout.Handle != _layout)
                {
                    _layout = entry.Layout.Handle;
                    _vertexSet = 0;
                    _pixelSet = 0;
                    _heapBound = false;
                }

                if (entry.UsesBindlessHeap && !_heapBound)
                {
                    _host._presenter.BindBindlessHeap(_command, PipelineBindPoint.Graphics, entry.Layout);
                    _heapBound = true;
                }

                if (recipe.VertexWrites != 0 && !recipe.VertexSetHasData && _vertexSet != recipe.VertexSet)
                {
                    var set = new DescriptorSet(vertexSet);
                    if (entry.UsesPushDescriptors) _host._presenter._pushDescriptorApi.CmdPushDescriptorSet(_command, PipelineBindPoint.Graphics, entry.Layout, 0, (uint)recipe.VertexWrites, recipe.Writes);
                    else _vk.CmdBindDescriptorSets(_command, PipelineBindPoint.Graphics, entry.Layout, 0, 1, &set, 0, null);
                    _vertexSet = recipe.VertexSet;
                }

                if (recipe.KeepsPixelSet && _pixelSet != recipe.PixelSet)
                {
                    var set = new DescriptorSet(pixelSet);
                    _vk.CmdBindDescriptorSets(_command, PipelineBindPoint.Graphics, entry.Layout, Presenter.PixelDescriptorSet, 1, &set, 0, null);
                    _pixelSet = recipe.PixelSet;
                }
            }

            private void BindData(DirectRecipe recipe, ulong vertexSet, ulong pixelSet, in DirectData vertex, in DirectData pixel)
            {
                var data = stackalloc DescriptorBufferInfo[] { vertex.Info, pixel.Info };
                var writes = stackalloc WriteDescriptorSet[Math.Max(recipe.VertexWrites, recipe.PixelWrites)];
                var entry = recipe.Entry;
                if (recipe.VertexSetHasData)
                {
                    var count = recipe.CopySet(pixel: false, writes, data);
                    if (entry.UsesPushDescriptors) _host._presenter._pushDescriptorApi.CmdPushDescriptorSet(_command, PipelineBindPoint.Graphics, entry.Layout, 0, (uint)count, writes);
                    else _host.BindDirectData(_command, entry.Layout, 0, new DescriptorSet(vertexSet), writes, count);
                    _vertexSet = 0;
                }

                if (!recipe.PixelSetHasData) return;
                _host.BindDirectData(_command, entry.Layout, Presenter.PixelDescriptorSet, new DescriptorSet(pixelSet), writes, recipe.CopySet(pixel: true, writes, data));
                _pixelSet = 0;
            }

            private void Emit(DirectRecipe recipe, in DirectDraw draw, GpuBuffer? indices, uint firstIndex, int records, BufferBinding guarded)
            {
                var arguments = _host._directArguments;
                if (indices is null)
                {
                    if (guarded.Handle != 0) _vk.CmdDrawIndirect(_command, new VkBuffer(guarded.Handle), guarded.Offset, 1, IndirectArgumentGuard.SlotBytes);
                    else if (draw.Arguments == 0) _vk.CmdDraw(_command, draw.Count, draw.Instances, draw.FirstVertex, draw.FirstInstance);
                    else _vk.CmdDraw(_command, arguments[0], arguments[1], arguments[2], arguments[3]);
                    return;
                }

                var handle = indices.Handle;
                var offset = guarded.Handle != 0 ? (ulong)firstIndex << (recipe.IndexType == IndexType.Uint16 ? 1 : 2) : 0ul;
                if (handle.Handle != _indexBuffer || offset != _indexOffset || recipe.IndexType != _indexType)
                {
                    _vk.CmdBindIndexBuffer(_command, handle, offset, recipe.IndexType);
                    _indexBuffer = handle.Handle;
                    _indexOffset = offset;
                    _indexType = recipe.IndexType;
                }

                if (draw.Arguments == 0)
                {
                    _vk.CmdDrawIndexed(_command, draw.Count, draw.Instances, firstIndex, draw.VertexOffset, draw.FirstInstance);
                    return;
                }

                if (guarded.Handle != 0)
                {
                    for (var record = 0; record < records; record++)
                        _vk.CmdDrawIndexedIndirect(_command, new VkBuffer(guarded.Handle), guarded.Offset + (ulong)record * IndirectArgumentGuard.SlotBytes, 1, IndirectArgumentGuard.SlotBytes);
                    return;
                }

                for (var record = 0; record < records; record++, arguments += IndirectArgumentGuard.SlotWords)
                    if (arguments[0] != 0 && arguments[1] != 0) _vk.CmdDrawIndexed(_command, arguments[0], arguments[1], firstIndex + arguments[2], (int)arguments[3], arguments[4]);
            }
        }
    }
}
