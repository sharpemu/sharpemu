// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

// This partial binds the resources of one stage: storage buffers, images, samplers and push data.
internal static unsafe partial class VulkanVideoPresenter
{
    [Flags]
    private enum WindowProof { None = 0, Narrowed = 1, Unknown = 2 }

    // The shader bounds a storage binding in whole dwords (OpArrayLength), so the view ends on a dword: a 16-bit element
    // in the binding's last partial dword stays in range. A view that would not fit ends on the dword before, which
    // ArrayLength leaves out as well, so robustBufferAccess2 bounds a dword where ArrayLength does; under four bytes it
    // keeps its exact size.
    internal static ulong StorageBufferViewRange(ulong bytes, ulong available, ulong maxRange)
    {
        var rounded = (bytes + 3) & ~3UL;
        return rounded <= available && rounded <= maxRange ? rounded : bytes >= 4 ? bytes & ~3UL : bytes;
    }

    private static long _stageMemoHits;
    private static readonly ThreadCounter _stageMemoMisses = new();
    private static long _stageMemoCaptures;
    private static long _stageMemoStale;
    private static long _stageMemoInvalidations;
    private static long _stageMemoAcquireReuses;
    private static long _stageMemoContentHits;
    private static long _stageMemoEvictions;
    private static readonly ThreadCounter _stageMemoDeferred = new();
    private static readonly ThreadCounter _nullImageHits = new();
    private static readonly ThreadCounter _nullImageVerified = new();
    private static readonly ThreadCounter _nullImageMismatches = new();
    private static int _nullImageMismatchReports;

    internal enum NullImageMemoMode
    {
        Off,
        On,
        Verify,
    }

    // The image binding memo keeps the binding of a descriptor that names no memory like any other.
    // SHARPEMU_NULL_IMAGE_MEMO=0 keeps none; =verify looks the placeholder up again on every use and counts the uses where
    // the lookup found another image.
    internal static readonly NullImageMemoMode ConfiguredNullImageMemo =
        Environment.GetEnvironmentVariable("SHARPEMU_NULL_IMAGE_MEMO") switch
        {
            "0" => NullImageMemoMode.Off,
            "verify" => NullImageMemoMode.Verify,
            _ => NullImageMemoMode.On,
        };

    internal static string TakeStagePreparationReport() =>
        FormattableString.Invariant($"[PERF][STAGE_MEMO] proven={Interlocked.Exchange(ref RecordingHost._stageMemoProven, 0)} hits={Interlocked.Exchange(ref _stageMemoHits, 0)} misses={_stageMemoMisses.Take()} captures={Interlocked.Exchange(ref _stageMemoCaptures, 0)} ") +
        FormattableString.Invariant($"stale={Interlocked.Exchange(ref _stageMemoStale, 0)} invalidations={Interlocked.Exchange(ref _stageMemoInvalidations, 0)} acquire_reuses={Interlocked.Exchange(ref _stageMemoAcquireReuses, 0)} ") +
        FormattableString.Invariant($"content_hits={Interlocked.Exchange(ref _stageMemoContentHits, 0)} evictions={Interlocked.Exchange(ref _stageMemoEvictions, 0)} deferred={_stageMemoDeferred.Take()} ") +
        FormattableString.Invariant($"null_images=hits:{_nullImageHits.Take()},verified:{_nullImageVerified.Take()},mismatches:{_nullImageMismatches.Take()} ") +
        TakeRepeatedImageBindingReport();

    private sealed class StagePreparationSet
    {
        public StagePreparationMemo? Last;
        public Dictionary<ulong, StagePreparationMemo> ByContent = new();
        // A lookup promotes an entry from the previous generation.
        public Dictionary<ulong, StagePreparationMemo>? Aged;
        // Contents that missed once and were not captured (NoteStagePreparation captures on the second miss).
        public HashSet<ulong>? SeenOnce;
    }

    private sealed class StagePreparationMemo
    {
        public ulong ContentKey;
        public uint[][] Images = [];
        public uint[][] Samplers = [];
        public uint[][] Buffers = [];
        public DeviceAddressRange[] Ranges = [];
        public ulong ShaderBase;
        public long RegistrationSerial;
        public long Spans;
        public TextureResource[] Textures = [];
        public GuestSpan[] TextureRanges = [];
        public ulong LookupGeneration;
        public ulong ProvenGeneration = ulong.MaxValue;
        public ulong ProvenCollection;
        public long ProvenRemovals;
        public ulong ProvenTick;
        public long ProvenIn;
        public bool SharedSamplers, SharedSources;
        public Sampler[] SamplerHandles = [];
        public (BufferDescriptorWords Descriptor, ResourceSlotIdentifier Buffer, ulong MappedSize)[] Sources = [];
        // A source binds a buffer whose start was unreadable as a null buffer; a draw that reuses it is not kept for replay.
        public bool BindsUnreadable;
        public bool Valid;
        // The earlier slot each texture repeats, or -1 (FindRepeatedImageBindings); null when no slot repeats another.
        public int[]? Repeats;

        public void Invalidate()
        {
            (ProvenGeneration, ProvenIn) = (ulong.MaxValue, 0);
            if (Valid)
            {
                Valid = false;
                Interlocked.Increment(ref _stageMemoInvalidations);
            }
        }
    }

    private sealed partial class RecordingHost
    {
        private const ulong NullStorageBufferBytes = 16;
        private const uint MaxMemoryOffsetAdjustment = 256;
        private const uint TransientDataAlignment = 256;
        private const int MaxImageOccurrences = 64;

        private readonly record struct BufferView(VkBuffer Buffer, ulong Offset, ulong Range);

        private sealed class DescriptorScratch
        {
            public readonly RenderScratchPool<TextureResource> Images = new();
            public GuestImageCache.RememberedTexture[] Remembered = [];
            public readonly RenderScratchPool<Sampler> Samplers = new();
            public readonly RenderScratchPool<byte> SamplerClasses = new();
            public readonly RenderScratchPool<uint> ShaderData = new();
            public readonly RenderScratchPool<BufferView> Buffers = new();
            public readonly RenderScratchPool<(BufferDescriptorWords Descriptor, ResourceSlotIdentifier Buffer, ulong MappedSize)> Sources = new();
        }

        private DescriptorScratch? _descriptorScratch;
        private DescriptorScratch Scratch => _descriptorScratch ??= new();

        // The host descriptors of one stage in the order its binding layout names them.
        private sealed class StageDescriptors
        {
            public BufferView[] Buffers = [];
            public TextureResource[] Images = [];
            public Sampler[] Samplers = [];
            public BufferView GlobalDataShare;
            public BufferView FlattenedTable;
            public BufferView ShaderData;
            public BufferView CallRecords;
        }

        private sealed class PreparedStageBindings : IPreparedBindings
        {
            private ShaderStageResources _stage;
            private ShaderProgramInfo _program = null!;

            public ShaderStageResources Stage => _stage;

            public ShaderProgramInfo Program => _program;

            public void Reset(ShaderStageResources stage, ShaderProgramInfo program)
            {
                _stage = stage;
                _program = program;
                SharesMemoInputs = SharedSources = false;
                Memoized = false;
                TexturesKept = false;
                Memo = null;
                Repeats = null;
                // Only programs with call records prepare these; a reused stage must not hand the previous program's
                // records and ranges to the next one, which would bind, upload and mark written memory it never uses.
                CallRecordWords = [];
                CallRecordRanges = [];
                Descriptors.GlobalDataShare = default;
                Descriptors.FlattenedTable = default;
                Descriptors.ShaderData = default;
                Descriptors.CallRecords = default;
            }

            public SpecializedResourceInfo Resources => _program.Resources!;

            public BindingLayout Layout => _program.Bindings!;

            public StageDescriptors Descriptors { get; } = new();

            public (BufferDescriptorWords Descriptor, ResourceSlotIdentifier Buffer, ulong MappedSize)[] BufferSources { get; set; } = [];

            public uint[] ShaderData { get; set; } = [];

            // The call records the shader's call entries search, and the memory their callees read through them
            // (PrepareCallRecords).
            public uint[] CallRecordWords { get; set; } = [];

            public DeviceAddressRange[] CallRecordRanges { get; set; } = [];
            public DeviceAddressRange[] DeviceAddressRanges { get; set; } = [];

            public TextureResource[] Textures => Descriptors.Images;

            public bool SharesMemoInputs, SharedSources;
            public bool Memoized { get; set; }

            public bool TexturesKept { get; set; }

            public StagePreparationMemo? Memo { get; set; }

            // The earlier slot each texture repeats, or -1, while every repeated slot holds its earlier slot's binding; null
            // when none does. It is this stage's own buffer or its memo's map.
            public int[]? Repeats;

            private int[] _ownRepeats = [];

            public int[] RepeatBuffer(int count)
            {
                if (_ownRepeats.Length < count)
                {
                    _ownRepeats = new int[count];
                }

                return _ownRepeats;
            }
        }

        private static ShaderStage StageOf(ShaderProgramInfo program) => program.Stage switch
        {
            ShaderStageKind.Vertex => ShaderStage.Vertex,
            ShaderStageKind.Pixel => ShaderStage.Pixel,
            ShaderStageKind.Compute => ShaderStage.Compute,
            ShaderStageKind.Mesh => ShaderStage.Mesh,
            ShaderStageKind.TessellationEvaluation => ShaderStage.TessellationEvaluation,
            _ => throw SubmissionScheduler.Fatal($"The stage kind is unknown: stage={program.Stage} hash=0x{program.Hash:X16}."),
        };

        private static ShaderProgramInfo RequireProgram(ShaderStageResources stage)
        {
            var program = stage.Program ?? throw SubmissionScheduler.Fatal("The stage has no program.");
            if (program.Resources is null || program.Bindings is null)
            {
                throw SubmissionScheduler.Fatal($"The stage program has no resource plan: stage={program.Stage} hash=0x{program.Hash:X16}.");
            }

            return program;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _tracedTextureBindings = new();
        // The last lookup of one image of one program. A draw binds the same descriptor as the
        // previous draw of its program most of the time; while no image the lookup could find has
        // changed (the cache's lookup generation), the request and the image found are the same.
        private struct ImageBindingMemo
        {
            public ulong Generation;
            public ulong Begin;
            public ulong End;
            public TextureResolutionBox Resolution;
            public TextureResolutionBox OriginalResolution;
            public ResourceSlotIdentifier Found;
            public uint MetadataBaseLayer;
            public bool CompletesLookup;
            // Found is the image cache's placeholder for a descriptor that names no memory. The cache keeps each placeholder
            // for its lifetime, so it stays the lookup's answer for these words whatever images are created or removed.
            public bool NullImage;
        }

        // Tests choose the mode per host.
        internal NullImageMemoMode NullImageMemo = ConfiguredNullImageMemo;

        // Null bindings this host served from the memo, looked up again in verify mode, and found to differ.
        internal long NullImageHits { get; private set; }

        internal long NullImageVerifications { get; private set; }

        internal long NullImageMismatches { get; private set; }

        private void NoteNullImageVerification(ResourceSlotIdentifier kept, ResourceSlotIdentifier found, ShaderProgramInfo program, int index)
        {
            NullImageVerifications++;
            _nullImageVerified.Increment();
            if (kept == found)
            {
                return;
            }

            NullImageMismatches++;
            _nullImageMismatches.Increment();
            if (Interlocked.Increment(ref _nullImageMismatchReports) <= 16)
            {
                Console.Error.WriteLine(
                    $"[GPU][WARN] The image binding memo's placeholder differs from the lookup: stage={program.Stage} hash=0x{program.Hash:X16} " +
                    $"image={index} memo={kept} found={found}");
            }
        }

        private readonly record struct ImageBindingKey(ulong Words01, ulong Words23, ulong Words45, ulong Words67, int Length,
            ShaderImageShape Shape, Format SelectedView)
        {
            public static ImageBindingKey Of(uint[] words, ShaderImageShape shape, Format selectedView = Format.Undefined)
            {
                Span<uint> padded = stackalloc uint[8];
                words.AsSpan(0, Math.Min(words.Length, 8)).CopyTo(padded);
                return new ImageBindingKey(
                    padded[0] | ((ulong)padded[1] << 32), padded[2] | ((ulong)padded[3] << 32),
                    padded[4] | ((ulong)padded[5] << 32), padded[6] | ((ulong)padded[7] << 32), words.Length, shape, selectedView);
            }
        }

        private const int ImageBindingMemoCapacity = 1 << 16;
        private Dictionary<ImageBindingKey, ImageBindingMemo>? _imageBindingMemos;

        private readonly record struct BufferSourceMemo(ulong Address, ulong Requested, long RegionStamp, long Spans, ResourceSlotIdentifier Buffer, ulong Size);
        private Dictionary<ShaderProgramInfo, BufferSourceMemo[]>? _bufferSourceMemos;
        private ShaderProgramInfo? _lastBufferMemoProgram;
        private BufferSourceMemo[] _lastBufferMemos = [];

        private BufferSourceMemo[] BufferSourceMemosOf(ShaderProgramInfo program, int count)
        {
            if (!ReferenceEquals(program, _lastBufferMemoProgram) || _lastBufferMemos.Length < count)
            {
                var all = _bufferSourceMemos ??= new Dictionary<ShaderProgramInfo, BufferSourceMemo[]>(ReferenceEqualityComparer.Instance);
                if (!all.TryGetValue(program, out var memos) || memos.Length < count)
                {
                    memos = new BufferSourceMemo[count];
                    all[program] = memos;
                }

                _lastBufferMemoProgram = program;
                _lastBufferMemos = memos;
            }

            return _lastBufferMemos;
        }

        private readonly HashSet<string> _imageLookupTraceEntries = new(StringComparer.Ordinal);

        private void TraceImageLookup(ImageResource image, uint[] words, ShaderProgramInfo program, int index, in ImageRequest request)
        {
            if (!ImageClearTrace.Enabled ||
                !ImageTraceRange.Overlaps(request.Description.Data.Address, 1) ||
                _imageLookupTraceEntries.Count >= 256)
                return;

            var description = request.Description;
            var message = $"ImageLookup shader=0x{program.Hash:X16} stage={program.Stage} image={index} indirectRoot={image.IndirectRoot} " +
                $"address=0x{description.Data.Address:X16} size=0x{description.Data.Size:X} type={description.Type} tile={description.TileMode} " +
                $"extent={description.Extent.Width}x{description.Extent.Height}x{description.Extent.Depth} levels={description.Resources.Levels} layers={description.Resources.Layers} format={description.PixelFormat} " +
                $"view={request.View} words={string.Join(',', words.Select(word => word.ToString("X8")))}";
            if (!_imageLookupTraceEntries.Add(message)) return;
            Console.Error.WriteLine($"[GPU][TRACE] {message}");
            if (_imageLookupTraceEntries.Count == 256)
                Console.Error.WriteLine("[GPU][TRACE] ImageLookup limit=256. Further entries are omitted.");
        }

        // Render-state discovery for one shader image; the view is acquired later with the draw.
        private const int StagePreparationCapacity = 1024;
        private Dictionary<ShaderProgramInfo, StagePreparationSet>? _stagePreparations;
        private uint[] _contentWords = new uint[256];

        // Rotate at most once per period on the recording host that owns these caches.
        private const long MemoAgingMilliseconds = 30_000;
        private long _memoAgedAt = Environment.TickCount64;
        private Dictionary<ImageBindingKey, ImageBindingMemo>? _imageBindingMemosAged;

        private void AgeDrawMemos()
        {
            var now = Environment.TickCount64;
            if (now - _memoAgedAt < MemoAgingMilliseconds)
            {
                return;
            }

            _memoAgedAt = now;
            _imageBindingMemosAged = _imageBindingMemos is { Count: > 0 } images ? images : null;
            if (_imageBindingMemosAged is not null)
            {
                _imageBindingMemos = new Dictionary<ImageBindingKey, ImageBindingMemo>();
            }

            if (_stagePreparations is not { } all)
            {
                return;
            }

            foreach (var set in all.Values)
            {
                set.SeenOnce?.Clear();
                if (set.Aged is { } dropped)
                {
                    foreach (var memo in dropped.Values)
                    {
                        memo.Invalidate();
                    }

                    if (set.Last is { Valid: false })
                    {
                        set.Last = null;
                    }
                }

                if (set.ByContent.Count == 0)
                {
                    set.Aged = null;
                    continue;
                }

                set.Aged = set.ByContent;
                set.ByContent = new Dictionary<ulong, StagePreparationMemo>();
                // The last memo serves its program's repeat draws without a content lookup, so it stays current.
                if (set.Last is { } last && set.Aged.Remove(last.ContentKey))
                {
                    set.ByContent[last.ContentKey] = last;
                }
            }
        }

        private StagePreparationSet StagePreparationsOf(ShaderProgramInfo program)
        {
            var all = _stagePreparations ??= new Dictionary<ShaderProgramInfo, StagePreparationSet>(ReferenceEqualityComparer.Instance);
            if (!all.TryGetValue(program, out var set))
            {
                set = new StagePreparationSet();
                all[program] = set;
            }

            return set;
        }

        private ulong ContentKeyOf(ResourceSnapshot snapshot, ulong shaderBase)
        {
            // One hash over the gathered words: the hasher's own buffering costs more than the copy for such short pieces.
            _contentWords[0] = (uint)shaderBase;
            _contentWords[1] = (uint)(shaderBase >> 32);
            var length = Gather(snapshot.Samplers, Gather(snapshot.Images, 2));
            return XxHash3.HashToUInt64(MemoryMarshal.AsBytes(_contentWords.AsSpan(0, length)));

            int Gather(uint[][] descriptors, int end)
            {
                foreach (var words in descriptors)
                {
                    if (_contentWords.Length - end < words.Length)
                    {
                        Array.Resize(ref _contentWords, Math.Max(end + words.Length, _contentWords.Length * 2));
                    }

                    words.CopyTo(_contentWords, end);
                    end += words.Length;
                }

                return end;
            }
        }

        private static bool SameWords(uint[][] left, uint[][] right)
        {
            if (left.Length != right.Length)
            {
                return false;
            }

            for (var index = 0; index < left.Length; index++)
            {
                if (!ReferenceEquals(left[index], right[index]) && !left[index].AsSpan().SequenceEqual(right[index]))
                {
                    return false;
                }
            }

            return true;
        }

        private bool TryFindStagePreparation(StagePreparationSet set, ResourceSnapshot snapshot, ulong shaderBase, out StagePreparationMemo memo)
        {
            if (set.Last is { } last && last.ShaderBase == shaderBase &&
                ReferenceEquals(last.Images, snapshot.Images) && ReferenceEquals(last.Samplers, snapshot.Samplers) && IsFreshStagePreparation(last))
            {
                memo = last;
                if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref _stageMemoHits);
                return true;
            }

            var key = ContentKeyOf(snapshot, shaderBase);
            if (!set.ByContent.TryGetValue(key, out var found) && set.Aged is { } aged && aged.Remove(key, out found))
            {
                set.ByContent[key] = found;
            }

            if (found is not null && found.ShaderBase == shaderBase &&
                SameWords(snapshot.Images, found.Images) && SameWords(snapshot.Samplers, found.Samplers) && IsFreshStagePreparation(found))
            {
                found.Images = snapshot.Images;
                found.Samplers = snapshot.Samplers;
                found.Ranges = snapshot.DeviceAddressRanges;
                set.Last = found;
                memo = found;
                if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref _stageMemoContentHits);
                return true;
            }

            memo = null!;
            return false;
        }

        private const ulong ProvenMemoTicks = 8;
        internal static long _stageMemoProven;

        private bool IsFreshStagePreparation(StagePreparationMemo memo)
        {
            if (!memo.Valid)
            {
                return false;
            }

            // The join of a segment looks at its uses again, from the first on.
            if (_worker && memo.ProvenIn == SegmentSerial) return true;
            var proofGeneration = _imageCache.LookupGeneration;
            var proofCollection = _imageCache.CollectionTick;
            var proofRemovals = _imageCache.Removals;
            var proofTick = _scheduler.CurrentTick;
            // The render thread also has to touch the textures again. Those of a recording are touched when it is joined.
            if (memo.ProvenGeneration == proofGeneration && memo.ProvenCollection == proofCollection && memo.ProvenRemovals == proofRemovals &&
                (_worker || proofTick - memo.ProvenTick < ProvenMemoTicks))
            {
                if (!_worker) Interlocked.Increment(ref _stageMemoProven);
                return true;
            }

            var generation = memo.LookupGeneration;
            var textures = memo.Textures;
            if (textures.Length != 0)
            {
                // A repeated slot remembers what the slot it repeats remembers.
                var repeats = memo.Repeats;
                ref var remembered = ref Scratch.Remembered;
                if (remembered.Length < textures.Length)
                {
                    remembered = new GuestImageCache.RememberedTexture[textures.Length];
                }

                var cursor = 0;
                for (var index = 0; index < textures.Length; index++)
                {
                    if (repeats is not null && repeats[index] >= 0)
                    {
                        continue;
                    }

                    var texture = textures[index];
                    var range = memo.TextureRanges[index];
                    remembered[cursor++] = new GuestImageCache.RememberedTexture(texture.ImageIdentifier,
                        !ImageDescription.IsEmptyRange(texture.Request.Description.Data), range.Address, range.End);
                }

                var distinct = remembered.AsSpan(0, cursor);
                if (!(_worker
                        ? _imageCache.TryRememberedSetForSlice(distinct, ref generation)
                        : _imageCache.TryTouchRememberedSet(distinct, ref generation)))
                {
                    memo.Invalidate();
                    Interlocked.Increment(ref _stageMemoStale);
                    return false;
                }
            }

            memo.LookupGeneration = generation;
            memo.ProvenGeneration = proofGeneration;
            memo.ProvenCollection = proofCollection;
            memo.ProvenRemovals = proofRemovals;
            memo.ProvenTick = proofTick;
            memo.ProvenIn = SegmentSerial;
            return true;
        }

        private uint[] AssembleShaderData(ShaderStageResources stage, ShaderProgramInfo program, BindingLayout layout, ReadOnlySpan<uint> heapViews)
        {
            var snapshot = stage.Resources;
            var shaderData = Scratch.ShaderData.Rent(checked((int)layout.ShaderDataDwordCount));
            for (var index = 0; index < layout.UserDataRegisters.Count; index++)
            {
                var register = layout.UserDataRegisters[index];
                var userIndex = (int)(register - program.UserDataBase);
                if (register < program.UserDataBase || userIndex >= snapshot.UserData.Length)
                {
                    throw SubmissionScheduler.Fatal($"A user register is outside the draw's user data: register={register} base={program.UserDataBase} count={snapshot.UserData.Length} hash=0x{program.Hash:X16}.");
                }

                shaderData[index] = snapshot.UserData[userIndex];
            }

            if (layout.UsesShaderBase)
            {
                shaderData[layout.ShaderBaseDword] = (uint)stage.ShaderBase;
                shaderData[layout.ShaderBaseDword + 1] = (uint)(stage.ShaderBase >> 32);
            }

            heapViews.CopyTo(shaderData.AsSpan((int)layout.HeapViewsDword));
            stage.WriteDispatchThreadLimits(shaderData);
            stage.WriteMeshDrawParameters(shaderData);
            stage.WriteObjectId(shaderData);
            stage.WriteQuadCoverage(shaderData);
            stage.WritePositionClipPlanes(shaderData);
            stage.WriteTessellationData(shaderData);
            stage.WriteCallData(shaderData);
            return shaderData;
        }

        private PreparedStageBindings ReuseStagePreparation(RenderPreparation preparation, ShaderStageResources stage, ShaderProgramInfo program,
            StagePreparationMemo memo, ReadOnlySpan<uint> heapViews)
        {
            var prepared = RentStage(stage, program);
            prepared.Memoized = true;
            prepared.Memo = memo;
            preparation.Stages.Add(prepared);
            var descriptors = prepared.Descriptors;
            // BindImages can replace stale texture slots independently for each prepared stage.
            descriptors.Images = Scratch.Images.Rent(memo.Textures.Length);
            memo.Textures.CopyTo(descriptors.Images, 0);
            prepared.SharesMemoInputs = true;
            descriptors.Samplers = memo.SamplerHandles;
            memo.SharedSamplers = true;
            // A repeated slot binds its earlier slot's image with the same request: its publications, metadata, clear and
            // binding are done once.
            var repeats = memo.Repeats;
            for (var index = 0; index < memo.Textures.Length; index++)
            {
                if (repeats is not null && repeats[index] >= 0)
                {
                    continue;
                }

                var texture = memo.Textures[index];
                CompleteOverlappingPublications(texture.Request.Description.Data.Address,
                    texture.Request.Description.Data.Size, includeLabels: false);
                SynchronizeColorMetadata(texture.Request);
                EnsureBatchedGuestCommands();
                ApplyNativeColorClear(texture.ImageIdentifier, texture.Request);
                BindImage(texture.ImageIdentifier, texture.IsStorage);
            }

            prepared.Repeats = repeats;

            var layout = program.Bindings!;
            prepared.ShaderData = AssembleShaderData(stage, program, layout, heapViews);
            if (layout.Find(DescriptorBindingKind.GlobalDataShare) is not null)
            {
                descriptors.GlobalDataShare = new BufferView(_bufferCache.GdsBuffer.Handle, 0, Vk.WholeSize);
            }

            FindDeviceAddressBuffers(prepared);
            var spans = GuestGpuMemoryHook.Current?.SpanVersion ?? 0;
            var sameBuffers = memo.Spans == spans && SameWords(memo.Buffers, stage.Resources.Buffers);
            if (sameBuffers)
            {
                var buffers = prepared.Resources.Info.Buffers;
                for (var index = 0; index < memo.Sources.Length; index++)
                {
                    if (memo.Sources[index].MappedSize != 0)
                    {
                        PublishImagesUnderAccess(buffers[index], memo.Sources[index].Descriptor.Address, memo.Sources[index].MappedSize, prepared.Program.Stage == ShaderStageKind.Compute);
                    }
                }
            }

            if (!sameBuffers || memo.RegistrationSerial != _bufferCache.RegistrationSerial)
            {
                FindBuffers(prepared);
                if (memo.SharedSources)
                {
                    memo.Sources = new (BufferDescriptorWords, ResourceSlotIdentifier, ulong)[prepared.BufferSources.Length];
                    memo.SharedSources = false;
                }
                prepared.BufferSources.CopyTo(memo.Sources, 0);
                memo.BindsUnreadable = BindsUnreadableBuffer(prepared.BufferSources);
                memo.Buffers = stage.Resources.Buffers;
                memo.RegistrationSerial = _bufferCache.RegistrationSerial;
                memo.Spans = spans;
            }
            else
            {
                prepared.BufferSources = memo.Sources;
                memo.SharedSources = prepared.SharedSources = true;
                if (memo.BindsUnreadable)
                {
                    NoteUnreadableBinding();
                }
            }

            return prepared;
        }

        private void NoteStagePreparation(StagePreparationSet set, PreparedStageBindings prepared, ResourceSnapshot snapshot, ulong shaderBase)
        {
            var key = ContentKeyOf(snapshot, shaderBase);
            if (!set.ByContent.TryGetValue(key, out var memo) && set.Aged is { } aged && aged.Remove(key, out memo))
            {
                set.ByContent[key] = memo;
            }

            if (memo is null)
            {
                // A content is captured the second time a stage misses with it. Most contents of a busy scene come once
                // (per-object constants and tables), and a memo copies every image binding of its stage (one large object
                // each), so capturing on the first miss spent most of the memos' allocations on entries no draw used again.
                var seen = set.SeenOnce ??= new HashSet<ulong>();
                if (!seen.Remove(key))
                {
                    if (seen.Count >= StagePreparationCapacity * 4)
                    {
                        seen.Clear();
                    }

                    seen.Add(key);
                    _stageMemoDeferred.Increment();
                    return;
                }

                if (set.ByContent.Count >= StagePreparationCapacity)
                {
                    foreach (var entry in set.ByContent.Values)
                    {
                        entry.Invalidate();
                    }

                    set.ByContent.Clear();
                    set.Last = null;
                    Interlocked.Increment(ref _stageMemoEvictions);
                }

                memo = new StagePreparationMemo();
                set.ByContent[key] = memo;
            }

            memo.ContentKey = key;
            var images = prepared.Descriptors.Images;
            if (memo.Textures.Length != images.Length)
            {
                foreach (var old in memo.Textures)
                {
                    old.Preparation = null;
                }

                memo.Textures = new TextureResource[images.Length];
                for (var index = 0; index < images.Length; index++)
                {
                    memo.Textures[index] = new TextureResource { Preparation = memo };
                }
            }

            if (memo.TextureRanges.Length != images.Length)
            {
                memo.TextureRanges = new GuestSpan[images.Length];
            }

            var repeats = prepared.Repeats;
            if (repeats is null)
            {
                memo.Repeats = null;
            }
            else
            {
                if (memo.Repeats is not { } kept || kept.Length != images.Length)
                {
                    memo.Repeats = kept = new int[images.Length];
                }

                repeats.AsSpan(0, images.Length).CopyTo(kept);
            }

            for (var index = 0; index < images.Length; index++)
            {
                memo.Textures[index].CopyBindingFrom(images[index]);
                // Recycling an invalid memo clears the binding's owner before this recapture.
                memo.Textures[index].Preparation = memo;
                memo.TextureRanges[index] = repeats is not null && repeats[index] >= 0
                    ? memo.TextureRanges[repeats[index]]
                    : _imageCache.RememberedRange(images[index].ImageIdentifier, images[index].Request);
            }

            var samplers = prepared.Descriptors.Samplers;
            if (memo.SharedSamplers || memo.SamplerHandles.Length != samplers.Length)
            {
                memo.SamplerHandles = new Sampler[samplers.Length];
                memo.SharedSamplers = false;
            }

            memo.LookupGeneration = _imageCache.LookupGeneration;

            samplers.CopyTo(memo.SamplerHandles, 0);
            var sources = prepared.BufferSources;
            if (memo.SharedSources || memo.Sources.Length != sources.Length)
            {
                memo.Sources = new (BufferDescriptorWords, ResourceSlotIdentifier, ulong)[sources.Length];
                memo.SharedSources = false;
            }

            sources.CopyTo(memo.Sources, 0);
            memo.BindsUnreadable = BindsUnreadableBuffer(sources);
            memo.Images = snapshot.Images;
            memo.Samplers = snapshot.Samplers;
            memo.Buffers = snapshot.Buffers;
            memo.Ranges = snapshot.DeviceAddressRanges;
            memo.ShaderBase = shaderBase;
            (memo.ProvenGeneration, memo.ProvenIn) = (ulong.MaxValue, 0);
            memo.RegistrationSerial = _bufferCache.RegistrationSerial;
            memo.Spans = GuestGpuMemoryHook.Current?.SpanVersion ?? 0;
            memo.Valid = true;
            set.Last = memo;
            Interlocked.Increment(ref _stageMemoCaptures);
        }

        private static uint[] BoundImageWords(ImageResource image, uint[] words) =>
            (image.ColorCompareView >= 0 && RuntimeDepthCompare.UsesColor(words)) ||
            (image.NativeCompareView >= 0 && !RuntimeDepthCompare.UsesColor(words)) ? NullImageWords : words;

        // One warning per distinct shader, image slot and descriptor, with no total cap.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Hash, int Image, string Words), byte> _skippedTextureWarnings = new();

        // A direct binding is held to the rule the bindless heap applies (RejectInvalidDescriptors): the console reads a
        // T# only when an image instruction runs, and games leave words that describe no texture in slots their shaders
        // skip. Such a descriptor binds as null; a shader that did sample it would fault on the console too.
        private static TextureRequestResolution ResolveDirectTexture(uint[] words, ShaderImageShape shape, ShaderProgramInfo program, int index)
        {
            try
            {
                using (ImageRequestBuilders.RejectInvalidDescriptors())
                {
                    var resolution = program.Frontend is { } frontend
                        ? frontend.ResolveTexture(words, shape, program.Hash, index)
                        : ImageRequestBuilders.Texture(words, shape, program.Hash, index);
                    resolution.Request.Description.Validate();
                    return resolution;
                }
            }
            catch (TextureDescriptorRejectedException rejection)
            {
                if (SharpEmu.HLE.BranchPathCounters.Enabled)
                    SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.NullDirectTextureSkips);
                ReportSkippedTexture(program, index, words, rejection.Message);
                return ImageRequestBuilders.Texture(new uint[8], shape, program.Hash, index);
            }
        }

        private static void ReportSkippedTexture(ShaderProgramInfo program, int index, uint[] words, string reason)
        {
            var text = string.Join(",", words.Select(word => word.ToString("X8")));
            if (_skippedTextureWarnings.TryAdd((program.Hash, index, text), 0))
                Console.Error.WriteLine($"[GPU][WARN] Texture descriptor that describes no texture binds as null: hash=0x{program.Hash:X16} " +
                    $"image={index} words={text} reason={reason}");
        }

        private TextureResource ResolveImageBinding(ImageResource image, uint[] words, ShaderProgramInfo program, int index, uint[][] samplers)
        {
            if (words.Length < 4)
            {
                throw SubmissionScheduler.Fatal($"An image descriptor is too short: image={index} words={words.Length} hash=0x{program.Hash:X16}.");
            }

            words = BoundImageWords(image, words);
            var storage = image.ResourceClass == ShaderCompiler.Resources.ImageResourceClass.Storage;
            EnsureBatchedGuestCommands();
            if (!_worker && program.Frontend?.PrepareTexture(words) == false)
                words = new uint[8];
            var shape = ImageRequestBuilders.ShapeOf(image);
            var selectedView = image.ViewSampler >= 0 && program.Frontend is { } frontend &&
                samplers[image.ViewSampler] is { Length: >= 4 } sampler &&
                new TextureDescriptorWords(words).BaseAddress != 0
                ? frontend.SelectSampledViewFormat(words, sampler)
                : Format.Undefined;
            var key = ImageBindingKey.Of(words, shape, selectedView);
            var memos = _imageBindingMemos ??= new Dictionary<ImageBindingKey, ImageBindingMemo>();
            ref var memo = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(memos, key);
            var known = !System.Runtime.CompilerServices.Unsafe.IsNullRef(ref memo);
            if (!known && _imageBindingMemosAged is { } agedBindings && agedBindings.Remove(key, out var kept))
            {
                memos[key] = kept;
                memo = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(memos, key);
                known = true;
            }
            var originalSource = known ? memo.OriginalResolution : null;
            TextureRequestResolution built = default;
            if (originalSource is null)
            {
                built = ResolveDirectTexture(words, shape, program, index);
                if (selectedView != Format.Undefined && !ImageDescription.IsEmptyRange(built.Request.Description.Data) &&
                    !built.Request.Description.IsDepth)
                {
                    built.Request.View = built.Request.View with { Format = selectedView };
                    built.ViewFormat = selectedView;
                }
            }

            ref readonly var originalResolution = ref (originalSource is not null ? ref originalSource.Value : ref built);
            TraceImageLookup(image, words, program, index, originalResolution.Request);
            CompleteOverlappingPublications(originalResolution.Request.Description.Data.Address,
                originalResolution.Request.Description.Data.Size, includeLabels: false);
            SynchronizeColorMetadata(originalResolution.Request);
            EnsureBatchedGuestCommands();
            TextureResolutionBox resolutionSource;
            ResourceSlotIdentifier imageIdentifier;
            if (known &&
                (memo.NullImage
                    ? NullImageMemo == NullImageMemoMode.On
                    : _worker
                        ? _imageCache.TryRememberedForSlice(memo.Found, ref memo.Generation, memo.Begin, memo.End)
                        : _imageCache.TryTouchRemembered(memo.Found, ref memo.Generation, memo.Begin, memo.End)))
            {
                GuestImageCache.CountBindingMemo(hit: true);
                if (memo.NullImage)
                {
                    NullImageHits++;
                    _nullImageHits.Increment();
                }

                resolutionSource = memo.Resolution;
                imageIdentifier = memo.Found;
                if (memo.CompletesLookup)
                {
                    if (_worker)
                    {
                        if (!_imageCache.CanCompleteLookupForSlice(imageIdentifier, resolutionSource.Value.Request, memo.MetadataBaseLayer, out var redescribes))
                        {
                            throw FailedLookup(resolutionSource.Value.Request.Description.Data.Address, "dcc lookup", "repeated dcc lookup");
                        }

                        if (redescribes || FollowsNativeKeys(in resolutionSource.Value.Request)) NoteDccRedescription(imageIdentifier, resolutionSource.Value.Request, memo.MetadataBaseLayer);
                    }
                    else
                    {
                        _imageCache.CompleteLookup(imageIdentifier, resolutionSource.Value.Request, memo.MetadataBaseLayer);
                    }
                }
            }
            else
            {
                // Read before the memo is replaced: the placeholder a kept null binding would have served (verify mode).
                var keptPlaceholder = known && memo.NullImage && NullImageMemo == NullImageMemoMode.Verify
                    ? memo.Found : ResourceSlotIdentifier.Invalid;
                GuestImageCache.CountBindingMemo(hit: false);
                var request = originalResolution.Request;
                var metadataBaseLayer = request.View.BaseLayer;
                imageIdentifier = LookUpImage(ref request, originalResolution.ExactFormat, nativeClearFollows: true);
                originalSource ??= new TextureResolutionBox(built);
                resolutionSource = originalSource.Holds(request) ? originalSource
                    : known && memo.Resolution.Holds(request) ? memo.Resolution
                    : new TextureResolutionBox(originalSource.Value with { Request = request });
                var nullImage = ImageDescription.IsEmptyRange(request.Description.Data);
                if (keptPlaceholder.IsValid)
                {
                    NoteNullImageVerification(keptPlaceholder, imageIdentifier, program, index);
                }

                if (!nullImage || NullImageMemo != NullImageMemoMode.Off)
                {
                    if (memos.Count >= ImageBindingMemoCapacity)
                    {
                        memos.Clear();
                    }

                    // The lookup returns a placeholder without completing a lookup, so a kept placeholder completes none.
                    var remembered = nullImage ? default : _imageCache.RememberedRange(imageIdentifier, request);
                    memos[key] = new ImageBindingMemo
                    {
                        Generation = _imageCache.LookupGeneration,
                        Begin = remembered.Address,
                        End = remembered.End,
                        Resolution = resolutionSource,
                        OriginalResolution = originalSource,
                        Found = imageIdentifier,
                        MetadataBaseLayer = metadataBaseLayer,
                        CompletesLookup = !nullImage && (request.Description.Metadata.Kind == MetadataKind.Dcc ||
                            Image(imageIdentifier).Description.DccSliceSize != 0),
                        NullImage = nullImage,
                    };
                }
            }

            ref readonly var resolution = ref resolutionSource.Value;
            _imageCache.TraceTextureMetadata(resolution.Request);
            if (Gpu.Images.ImageClearTrace.Enabled)
            {
                Gpu.Images.ImageTraceRange.NoteFollowedImage(program.Hash, index,
                    resolution.Request.Description.Data.Address, resolution.Request.Description.Data.Size);
                _imageCache.TraceTextureBinding(program.Hash, index, words, resolution.Request);
            }
            if (MeshDrawTrace.Active) MeshDrawTrace.Write("image-binding", $"stage={program.Stage} hash=0x{program.Hash:X16} slot={index} storage={storage} address=0x{resolution.Request.Description.Data.Address:X16} size=0x{resolution.Request.Description.Data.Size:X} view={resolution.Request.View} words={string.Join(",", words.Select(value => value.ToString("X8")))}");
            imageIdentifier = ImageRequestBuilders.ValidateTextureOwner(_imageCache, imageIdentifier, resolution);
            ApplyNativeColorClear(imageIdentifier, resolution.Request);
            if (Gpu.Images.ImageClearTrace.Enabled)
                _imageCache.TraceVolumeClear("resolved-shader-image", resolution.Request, _imageCache.GetImage(imageIdentifier),
                    $"stage={program.Stage} hash=0x{program.Hash:X16} slot={index}");
            BindImage(imageIdentifier, storage);
            var descriptor = new TextureDescriptorWords(words);
            if (Presenter.ShouldTraceTextureBindings() &&
                (!Presenter._traceVolumeTextureBindingsOnly || image.Dimension == ImageDimension.Dim3D))
            {
                var cached = Image(imageIdentifier);
                var description = cached.Description;
                var line =
                    $"TextureBinding stage={program.Stage} hash=0x{program.Hash:X16} index={index} " +
                    $"address=0x{new TextureDescriptorWords(words).BaseAddress:X16} " +
                    $"descriptor={descriptor.BaseAddress:X16} size={descriptor.Width + 1}x{descriptor.Height + 1} " +
                    $"format={(uint)descriptor.Format} tile={(uint)descriptor.TileMode} " +
                    $"image=0x{description.Data.Address:X16} size=0x{description.Data.Size:X} " +
                    $"extent={description.Extent.Width}x{description.Extent.Height} pitch={description.Pitch} " +
                    $"guestFormat={(uint)description.GuestFormat} imageTile={(uint)description.TileMode} " +
                    $"backing={cached.Backing.Extent.Width}x{cached.Backing.Extent.Height} format={cached.Backing.Format} view={resolution.Request.View.Format} " +
                    $"depth={descriptor.Depth + 1} type={descriptor.Type} dcc={descriptor.MetadataCompress} " +
                    $"metadata=0x{descriptor.MetadataAddress << 8:X} metaKind={description.Metadata.Kind} " +
                    $"words={string.Join(',', words.Select(static word => word.ToString("X8")))}";
                if (!Presenter._traceVolumeTextureBindingsOnly || _tracedTextureBindings.TryAdd(line, 0))
                {
                    Console.Error.WriteLine(line);
                }
            }
            var texture = RentTextureResource();
            texture.Address = descriptor.BaseAddress;
            texture.ImageIdentifier = imageIdentifier;
            texture.RequestSource = resolutionSource;
            texture.IsStorage = storage;
            texture.DestinationSelect = words[3] & 0xFFFu;
            texture.Width = descriptor.Width;
            texture.Height = descriptor.Height;
            return texture;
        }

        // Each recording host rents and returns its own CPU binding descriptions within a preparation.
        private Stack<TextureResource>? _texturePool;

        private TextureResource RentTextureResource()
        {
            if (_texturePool is { } pool && pool.TryPop(out var texture))
            {
                texture.InPool = false;
                return texture;
            }

            return new TextureResource { Pooled = true };
        }

        internal void ReturnTextureResource(TextureResource texture)
        {
            if (!texture.Pooled)
            {
                if (texture.Preparation is not { Valid: true })
                {
                    texture.Reset();
                }

                return;
            }

            if (texture.InPool)
            {
                return;
            }

            texture.Reset();
            texture.InPool = true;
            (_texturePool ??= new Stack<TextureResource>()).Push(texture);
        }

        // A float view overrides integer views (bit 1 integer, bit 2 float); bit 4 marks a paired view whose format cannot be
        // min/max filtered. Unpaired and movie-only samplers stay unclassified.
        internal const byte UnfilterableMinmaxView = 4;
        private const byte SelectedImageView = 8;
        private const byte IndependentImageView = 16;

        private static void ClassifySamplerViews(ShaderResourceInfo info, TextureResource[] images, byte[] classes,
            Func<Format, bool> minmaxFilterable)
        {
            Array.Clear(classes);
            if (classes.Length == 0) return;
            foreach (var pair in info.SampledPairs)
            {
                if (pair.Sampler >= info.Samplers.Count || pair.Image >= images.Length || images[pair.Image].IsHostMovie)
                {
                    continue;
                }

                var format = images[pair.Image].Request.View.Format;
                classes[pair.Sampler] |= ViewFormatRules.IsIntegerFormat(format) ? (byte)1 : (byte)2;
                classes[pair.Sampler] |= info.Images[(int)pair.Image].ViewSampler == pair.Sampler
                    ? SelectedImageView : IndependentImageView;
                if (!minmaxFilterable(format))
                {
                    classes[pair.Sampler] |= UnfilterableMinmaxView;
                }
            }
        }

        private Sampler ResolveSampler(SamplerResource sampler, uint[] words, ShaderProgramInfo program, int index, ShaderStageResources stage,
            bool integerView, bool minmaxFilterable, bool imageViewSelected)
        {
            if (words.Length < 4)
            {
                throw SubmissionScheduler.Fatal($"A sampler descriptor is too short: sampler={index} words={words.Length} hash=0x{program.Hash:X16}.");
            }

            Span<uint> native = stackalloc uint[4] { words[0], words[1], words[2], words[3] };
            if (imageViewSelected && program.Frontend is { } frontend)
                native[0] = frontend.NormalizeSamplerForSelectedView(native[0]);
            if (!sampler.DepthCompare)
            {
                native[0] &= ~(0x7u << 12);
            }

            if (sampler.ForcePointFiltering)
            {
                var mipmapped = ((native[2] >> 26) & 0x3u) != 0;
                native[2] &= ~(0xFFu << 20);
                native[2] |= 1u << 24;
                if (mipmapped)
                {
                    native[2] |= 1u << 26;
                }
            }

            var descriptor = new SamplerDescriptorWords(native);
            if (descriptor.MaxAnisotropyRatio > 4 &&
                (descriptor.MagnifyFilter >= (uint)SamplerFilter.AnisotropicPoint ||
                 descriptor.MinifyFilter >= (uint)SamplerFilter.AnisotropicPoint))
            {
                Console.Error.WriteLine(
                    $"[GPU][ERROR] Sampler source: stage={program.Stage} hash=0x{program.Hash:X16} shader=0x{stage.ShaderBase:X16} " +
                    $"sampler={index} source={sampler.Source} pc=0x{sampler.FirstUsePc:X} " +
                    $"descriptor=[{string.Join(",", words.Select(word => $"{word:X8}"))}] " +
                    $"user_data=[{string.Join(",", stage.Resources.UserData.Select(word => $"{word:X8}"))}]");
            }

            return _samplerStore.GetSampler(descriptor, integerView, sampler.DepthCompare, minmaxFilterable);
        }

        // The guest textures the movie path matches; built only while a decoded frame is active.
        private static List<GuestDrawTexture>? MovieCandidates(SpecializedResourceInfo resources, ResourceSnapshot snapshot)
        {
            var textures = new List<GuestDrawTexture>(resources.Info.Images.Count);
            for (var index = 0; index < resources.Info.Images.Count; index++)
            {
                var words = BoundImageWords(resources.Info.Images[index], snapshot.Images[index]);
                var storage = resources.Info.Images[index].ResourceClass == ShaderCompiler.Resources.ImageResourceClass.Storage;
                textures.Add(AgcExports.TryDecodeTextureDescriptor(words, out var descriptor)
                    ? new GuestDrawTexture(descriptor.Address, descriptor.Width, descriptor.Height, descriptor.Format, descriptor.NumberType, [], false, storage, DstSelect: descriptor.DstSelect)
                    : new GuestDrawTexture(0, 1, 1, 0, 0, [], true, storage));
            }

            return textures;
        }

        public void UpdateTessellationData(IPreparedBindings prepared, uint[] data)
        {
            var stage = (PreparedStageBindings)prepared;
            (stage.Stage with { TessellationData = data }).WriteTessellationData(stage.ShaderData);
        }

        [SkipLocalsInit]
        public IPreparedBindings PrepareBindings(ShaderStageResources stage)
        {
            if (MeshDrawTrace.Active) MeshDrawTrace.Write("stage-binding", $"stage={stage.Program?.Stage} hash=0x{stage.Program?.Hash:X16} shaderBase=0x{stage.ShaderBase:X16} userData={string.Join(",", stage.Resources.UserData.Select(value => value.ToString("X8")))}");
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DescriptorPreparation);
            var program = RequireProgram(stage);
            if (_worker && program.Frontend is { RequiresOrderedImagePreparation: true } orderedFrontend)
            {
                foreach (var words in stage.Resources.Images)
                {
                    if (!orderedFrontend.IsTexturePrepared(words, ordered: false, out var source, out var sourceBytes))
                    {
                        throw Serial("frontend image preparation", resumable: true);
                    }

                    if (sourceBytes == 0)
                    {
                        continue;
                    }

                    if (Requests.WritesImageRange(new GuestSpan(source, sourceBytes)))
                    {
                        throw Serial("frontend image preparation", resumable: true);
                    }

                    Requests.FrontendTextures.Add((orderedFrontend, words));
                }
            }

            var preparation = RequirePreparation();
            var resources = program.Resources!;
            var layout = program.Bindings!;
            var snapshot = stage.Resources;
            var info = resources.Info;
            if (layout.UsesBindlessHeap && _worker)
            {
                if (Requests.WritesRowsOfHeap(_imageCache, Requests.PublicationsInFrontOfHeap, _mark.Publications)) throw NextSegment("heap over a buffer write");
                Requests.PublicationsInFrontOfHeap = _mark.Publications;
                TransitionForHeapRead();
            }
            else if (layout.UsesBindlessHeap)
            {
                // One preparation object serves every draw: the first stage of a draw that reads set 1 prepares the heap again.
                if (!ReadsBindlessHeap(preparation.Stages))
                {
                    _presenter.ForgetHeapPreparation(preparation);
                }

                _presenter.PrepareBindlessHeap(preparation);
            }

            // Where the stage's heap views have their elements, found before the stage's own images: a run that moved
            // to another heap gets the images of its records here.
            Span<uint> heapViews = layout.HeapViewCount <= 32 ? stackalloc uint[(int)(layout.HeapViewCount * HeapView.DwordCount)] : new uint[layout.HeapViewCount * HeapView.DwordCount];
            if (layout.HeapViewCount != 0)
            {
                if (snapshot.Heaps.Length != layout.HeapViewCount)
                {
                    throw SubmissionScheduler.Fatal($"The heap views do not match the layout: views={snapshot.Heaps.Length} layout={layout.HeapViewCount} hash=0x{program.Hash:X16}.");
                }

                if (_worker) WriteHeapViewsForSlice(snapshot.Heaps, heapViews);
                else _presenter.WriteHeapViews(snapshot.Heaps, heapViews);
            }

            if (layout.Find(DescriptorBindingKind.CallMarks) is not null)
            {
                // The join takes the marks in front of the segment, as its first dispatch that marks would.
                if (!_worker) _presenter.PollCallMarks();
                else if (_presenter.HasCallMarks) Requests.MarksCalls = true;
                else throw Serial("call marks", resumable: true);
            }

            // Making the fallback records its address into the render thread's command buffer, before this dispatch.
            if (layout.Find(DescriptorBindingKind.DeviceAddressFallback) is not null && !_bufferCache.HasDeviceAddressFallback)
            {
                if (_worker)
                {
                    throw Serial("device address fallback", resumable: true);
                }

                _ = _bufferCache.DeviceAddressFallbackBuffer;
            }

            using var stallProfile = DescriptorStallProfile.Measure(DescriptorStallProfile.Operation.Prepare, program.Hash, info.Buffers.Count, info.Images.Count, info.Samplers.Count);
            if (snapshot.Images.Length != info.Images.Count || snapshot.Samplers.Length != info.Samplers.Count || snapshot.Buffers.Length != info.Buffers.Count)
            {
                throw SubmissionScheduler.Fatal(
                    $"The resource snapshot does not match the program: hash=0x{program.Hash:X16} images={snapshot.Images.Length}/{info.Images.Count} " +
                    $"samplers={snapshot.Samplers.Length}/{info.Samplers.Count} buffers={snapshot.Buffers.Length}/{info.Buffers.Count}.");
            }

            var frontendReady = true;
            if (!_worker && program.Frontend is { RequiresOrderedImagePreparation: true } frontend)
            {
                foreach (var words in snapshot.Images)
                    frontendReady &= frontend.PrepareTexture(words);
            }

            AgeDrawMemos();

            var preparations = StagePreparationsOf(program);
            var movieActive = _presenter._hostMovieFramePixels is not null;
            if (movieActive && _worker)
            {
                throw Serial("host movie");
            }

            if (frontendReady && !movieActive && !Gpu.Images.ImageClearTrace.Enabled && !MeshDrawTrace.Active &&
                TryFindStagePreparation(preparations, snapshot, stage.ShaderBase, out var memo))
            {
                return ReuseStagePreparation(preparation, stage, program, memo, heapViews);
            }

            _stageMemoMisses.Increment();
            var prepared = RentStage(stage, program);
            // Register ownership before preparation can fail halfway through.
            preparation.Stages.Add(prepared);
            var descriptors = prepared.Descriptors;
            descriptors.Images = Scratch.Images.Rent(info.Images.Count);
            var movieCandidates = _presenter._hostMovieFramePixels is null ? null : MovieCandidates(resources, snapshot);
            var hostMovie = movieCandidates is null ? Presenter.HostMovieTextureBindings.None : _presenter.FindHostMovieTextureBindings(movieCandidates);
            var repeats = movieCandidates is null ? FindRepeatedImageBindings(program, info, snapshot.Images, prepared) : null;
            using (DescriptorStallProfile.Measure(DescriptorStallProfile.Operation.ResolveImages, program.Hash, info.Buffers.Count, info.Images.Count, info.Samplers.Count))
            for (var index = 0; index < info.Images.Count; index++)
            {
                if (repeats is not null && repeats[index] is var first and >= 0)
                {
                    descriptors.Images[index] = RepeatImageBinding(descriptors.Images[first]);
                    continue;
                }

                descriptors.Images[index] = index == hostMovie.Luma
                    ? _presenter.CreateHostMovieTextureResource(movieCandidates![index], plane: 0)
                    : index == hostMovie.Chroma
                        ? _presenter.CreateHostMovieTextureResource(movieCandidates![index], plane: 1)
                        : ResolveImageBinding(info.Images[index], snapshot.Images[index], program, index, snapshot.Samplers);
            }

            prepared.Repeats = repeats;

            descriptors.Samplers = Scratch.Samplers.Rent(info.Samplers.Count);
            var samplerClasses = Scratch.SamplerClasses.Rent(info.Samplers.Count);
            try
            {
                using var samplerProfile = DescriptorStallProfile.Measure(DescriptorStallProfile.Operation.ResolveSamplers, program.Hash, info.Buffers.Count, info.Images.Count, info.Samplers.Count);
                ClassifySamplerViews(info, descriptors.Images, samplerClasses, _presenter._deviceInfo.SupportsMinmaxFiltering);
                for (var index = 0; index < info.Samplers.Count; index++)
                {
                    var classes = samplerClasses[index];
                    descriptors.Samplers[index] = ResolveSampler(info.Samplers[index], snapshot.Samplers[index], program, index, stage,
                        (classes & 3) == 1, (classes & UnfilterableMinmaxView) == 0,
                        (classes & (SelectedImageView | IndependentImageView)) == SelectedImageView);
                }
            }
            finally
            {
                Scratch.SamplerClasses.Return(samplerClasses);
            }

            var shaderData = AssembleShaderData(stage, program, layout, heapViews);
            prepared.ShaderData = shaderData;
            if (layout.Find(DescriptorBindingKind.GlobalDataShare) is not null)
            {
                descriptors.GlobalDataShare = new BufferView(_bufferCache.GdsBuffer.Handle, 0, Vk.WholeSize);
            }

            if (program.CallRecordCallees.Count != 0)
            {
                (prepared.CallRecordWords, prepared.CallRecordRanges) = _worker
                    ? PrepareCallRecordsForSlice(program, stage)
                    : _presenter.PrepareCallRecords(program, stage);
            }

            using (DescriptorStallProfile.Measure(DescriptorStallProfile.Operation.FindAddressBuffers, program.Hash, info.Buffers.Count, info.Images.Count, info.Samplers.Count))
                FindDeviceAddressBuffers(prepared);
            using (DescriptorStallProfile.Measure(DescriptorStallProfile.Operation.FindBuffers, program.Hash, info.Buffers.Count, info.Images.Count, info.Samplers.Count))
                FindBuffers(prepared);
            using (DescriptorStallProfile.Measure(DescriptorStallProfile.Operation.ValidateImages, program.Hash, info.Buffers.Count, info.Images.Count, info.Samplers.Count))
                ValidateDrawImageTypes(prepared);
            // A stage that reads the bindless heap is kept like any other: the heap and its views were prepared above, before
            // the memo is looked up, and a reuse writes this draw's views. Call records are made per draw, so their stages are not.
            if (!movieActive && layout.CallTargetCount == 0 && layout.CallArgumentCount == 0 &&
                (!layout.UsesBindlessHeap || program.CallRecordCallees.Count == 0))
            {
                if (frontendReady)
                    NoteStagePreparation(preparations, prepared, snapshot, stage.ShaderBase);
            }

            if (RenderTrace.Enabled && RenderTrace.Pipeline())
            {
                RenderTrace.Write(
                    $"Bindings prepared stage={program.Stage} hash=0x{program.Hash:X16} buffers={info.Buffers.Count} images={info.Images.Count} " +
                    $"samplers={info.Samplers.Count} userData={snapshot.UserData.Length} flattened={snapshot.FlattenedResourceTable.Length} shaderData={shaderData.Length}");
            }

            return prepared;
        }

        private static bool ReadsBindlessHeap(List<PreparedStageBindings> stages)
        {
            foreach (var stage in stages)
            {
                if (stage.Layout.UsesBindlessHeap)
                {
                    return true;
                }
            }

            return false;
        }

        // Reject incompatible draw views before buffer writes or image transitions are recorded.
        private void ValidateDrawImageTypes(PreparedStageBindings prepared)
        {
            if (prepared.Program.Stage == ShaderStageKind.Compute)
            {
                return;
            }

            foreach (var binding in prepared.Textures)
            {
                if (binding.IsHostMovie || IsStaleImage(binding.ImageIdentifier, out var image) || image is null)
                {
                    continue;
                }

                var view = binding.IsStorage ? binding.Request.View with { LevelCount = 1 } : binding.Request.View;
                if (!image.SupportsViewType(view))
                {
                    throw new DrawImageTypeMismatchException(
                        prepared.Program.Hash, binding.Address, image.Backing.ImageType, view.Type);
                }
            }
        }

        private const int FoundRangeSetSlots = 16;
        private (DeviceAddressRange[]? Ranges, long RegionStamp, long Spans)[]? _foundRangeSets;
        private int _foundRangeSetNext;

        private void FindDeviceAddressBuffers(PreparedStageBindings prepared)
        {
            // No native binding covers the pages behind a GPU-counted descriptor.
            foreach (var buffer in prepared.Program.UncountedBuffers)
            {
                if (!SnapshotAddressWindows.TryGetStart(buffer, prepared.ShaderData, prepared.Stage.Resources.FlattenedResourceTable, out var start)) continue;
                // As under a binding. Where the buffer ends is not known here, so a store takes the images that a binding would cover whole, too.
                var stores = prepared.Program.WritesDeviceAddresses;
                if (_bufferCache.DeviceAddressWindowEnd(start) is var end && end > start)
                    PublishImagesUnderAccess(formatted: stores, written: stores, start, end - start, prepared.Program.Stage == ShaderStageKind.Compute);
                if (!_worker) _bufferCache.HoldDeviceAddressWindow(start);
                else if (!_bufferCache.HoldsDeviceAddressWindow(start, _buffers) &&
                    (WaitsForStores || !_bufferCache.HoldDeviceAddressWindowAhead(start, _itemSequence, Requests.BuffersAhead))) throw Serial("buffer lookup", resumable: true);
                else (Requests.UncountedStarts ??= []).Add(start);
            }

            DeviceAddressRange[] ranges = prepared.CallRecordRanges.Length == 0
                ? prepared.Stage.Resources.DeviceAddressRanges
                : [.. prepared.Stage.Resources.DeviceAddressRanges, .. prepared.CallRecordRanges];
            prepared.DeviceAddressRanges = ranges;
            if (ranges.Length == 0)
            {
                return;
            }

            var spans = GuestGpuMemoryHook.Current?.SpanVersion ?? 0;
            var foundSets = _worker ? null : _foundRangeSets ??= new (DeviceAddressRange[]?, long, long)[FoundRangeSetSlots];
            var found = false;
            if (foundSets is not null)
            {
                long? stamp = null;
                foreach (var set in foundSets)
                {
                    if (set.Ranges is { } known && set.Spans == spans &&
                        (ReferenceEquals(known, ranges) || known.AsSpan().SequenceEqual(ranges)) &&
                        set.RegionStamp == (stamp ??= RegionStampOf(ranges)))
                    {
                        _foundSetsHit.Increment();
                        found = true;
                        break;
                    }
                }
            }

            foreach (var range in ranges)
            {
                if ((found && !range.Written) || !range.Planned || range.Size == 0 ||
                    range.Base >= PageOwnerTable.AddressSpaceSize || range.Size > PageOwnerTable.AddressSpaceSize - range.Base ||
                    ((!range.Written || _preparation is { GpuCountedDispatch: true }) && !CanReadDeviceAddressRange(range.Base)))
                {
                    continue;
                }

                var size = ClampMappedSize(range.Base, range.Size);
                if (range.Written)
                {
                    PublishImagesUnderAccess(formatted: false, written: true, range.Base, size);
                }

                if (!found)
                {
                    _ = FindBuffer(range.Base, size);
                }
            }

            if (!found && foundSets is not null)
            {
                foundSets[_foundRangeSetNext] = (ranges, RegionStampOf(ranges), spans);
                _foundRangeSetNext = (_foundRangeSetNext + 1) % FoundRangeSetSlots;
            }
        }

        private static int _unresidentPrtBufferLines;

        // The open preparation bound a buffer with a nonzero address and footprint as a null buffer, because the guest could
        // not read its start, or a texture as a null image, because its memory is not mapped. A replay checks owners, not
        // mappings, so it would keep that null binding after the page is mapped: such a preparation is not kept for replay.
        // A stage memo finds its buffers again when mappings change, and it keeps the texture's own image.
        private bool _preparationBoundUnreadable;

        private void NoteUnreadableBinding()
        {
            _preparationBoundUnreadable = true;
            NoteUnmappedRead();
        }

        private void NoteUnmappedRead()
        {
            if (_worker)
            {
                Requests.ReadsUnmappedMemory = true;
            }
        }

        private bool CanReadDeviceAddressRange(ulong address)
        {
            if (_guestMemory.CanRead(address, 1))
            {
                return true;
            }

            NoteUnmappedRead();
            return false;
        }

        private static bool BindsUnreadableBuffer(
            ReadOnlySpan<(BufferDescriptorWords Descriptor, ResourceSlotIdentifier Buffer, ulong MappedSize)> sources)
        {
            foreach (var source in sources)
            {
                if (source.MappedSize == 0 && source.Descriptor.Address != 0 && source.Descriptor.Footprint() is not (null or 0))
                {
                    return true;
                }
            }

            return false;
        }

        // Called once the buffer's start reads as unmapped: true when it lies in a PRT range, where an unresident page binds as
        // a null buffer. The caller's one read decides both this and the ordinary unmapped case.
        private bool IsUnresidentPrtPage(ulong address)
        {
            if (!Kernel.KernelRuntimeCompatExports.ContainsPrtRange(address, 1))
            {
                return false;
            }

            // A worker records ahead of the render thread, which applies the mapping changes handed to the GPU queue before
            // each item it records, and a join checks only the buffers an item obtained. A null buffer decided here could
            // outlive a change that lands before this item, so the render thread decides it in order.
            if (_worker)
            {
                throw Serial("unresident buffer", resumable: true);
            }

            if (Interlocked.Exchange(ref _unresidentPrtBufferLines, 1) == 0)
            {
                Console.Error.WriteLine($"[GPU][INFO] A buffer starts in an unresident PRT page and binds as a null buffer: address=0x{address:X16}.");
            }

            return true;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Hash, int Buffer), byte> _unmappedBufferStarts = new();

        private void NoteUnmappedBufferStart(PreparedStageBindings prepared, int index, ulong address)
        {
            if (IsUnresidentPrtPage(address))
            {
                return;
            }

            if (_unmappedBufferStarts.TryAdd((prepared.Program.Hash, index), 0))
            {
                var resource = prepared.Resources.Info.Buffers[index];
                Console.Error.WriteLine($"[GPU][WARN] A buffer descriptor starts in unmapped memory and binds as a null buffer: " +
                    $"address=0x{address:X16} stage={prepared.Program.Stage} hash=0x{prepared.Program.Hash:X16} " +
                    $"shader=0x{prepared.Stage.ShaderBase:X16} buffer={index} pc=0x{resource.FirstUsePc:X} " +
                    $"written={resource.Written} descriptor=[{string.Join(",", prepared.Stage.Resources.Buffers[index].Select(word => $"{word:X8}"))}] " +
                    $"user_data=[{string.Join(",", prepared.Stage.Resources.UserData.Select(word => $"{word:X8}"))}]" +
                    $"{DescribeUserDataPointers(prepared.Stage.Resources.UserData)}.");
            }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Hash, int Buffer), byte> _buffersCutAtGaps = new();

        private void NoteBufferCutAtGap(PreparedStageBindings prepared, int index, ulong address, ulong size, ulong prefix)
        {
            if (_worker || _buffersCutAtGaps.ContainsKey((prepared.Program.Hash, index)) || _bufferCache.SparseBindingSize(address, size) == 0 ||
                !_buffersCutAtGaps.TryAdd((prepared.Program.Hash, index), 0))
            {
                return;
            }

            var resource = prepared.Resources.Info.Buffers[index];
            Console.Error.WriteLine($"[GPU][WARN] A buffer mapped in pieces binds only its first piece: address=0x{address:X16} size=0x{size:X} " +
                $"bound=0x{prefix:X} stage={prepared.Program.Stage} hash=0x{prepared.Program.Hash:X16} buffer={index} pc=0x{resource.FirstUsePc:X} " +
                $"written={resource.Written} formatted={resource.Formatted}.");
        }

        private string DescribeUserDataPointers(uint[] userData)
        {
            var text = new System.Text.StringBuilder();
            Span<uint> words = stackalloc uint[12];
            for (var index = 0; index + 1 < userData.Length; index += 2)
            {
                var pointer = userData[index] | ((ulong)(userData[index + 1] & 0xFFFF) << 32);
                if ((userData[index + 1] & 0xFFFF) == 0 || !_guestMemory.TryRead(pointer, System.Runtime.InteropServices.MemoryMarshal.AsBytes(words)))
                {
                    continue;
                }

                text.Append($" pointer[{index}]=0x{pointer:X}:[{string.Join(",", words.ToArray().Select(word => $"{word:X8}"))}]");
            }

            return text.ToString();
        }

        // Publishing a partly written image can grow a buffer past this range:
        // every stage prepares here before any stage takes a buffer handle.
        // A read-only binding takes the same images as a raw write: the shader reads their bytes from memory.
        private void PublishImagesUnderAccess(BufferResource resource, ulong address, ulong size, bool computeStage) =>
            PublishImagesUnderAccess(resource.Formatted, resource.Written, address, size, computeStage);

        private void PublishImagesUnderAccess(bool formatted, bool written, ulong address, ulong size, bool computeStage = false)
        {
            // Only a formatted write takes whole images; every other access publishes partly covered or exactly named ones.
            var wholeImages = formatted && written;
            if (written && SharpEmu.Libs.Gpu.Images.FormattedWriteExact.Bounded)
            {
                if (_worker)
                {
                    // The exact range matters only to images under the binding.
                    if (_imageCache.MayHaveImageBytes(address, size))
                    {
                        throw Serial("bounded write", resumable: true);
                    }
                }
                else if (!_imageCache.ClipBoundedWrite(ref address, ref size, publishing: true))
                {
                    return;
                }
            }

            if (_worker)
            {
                ref var use = ref SliceUse(address, size);
                var known = use.IsOf(address, size, written, formatted);
                if (known && LookedForImages(use)) return;

                // Whether its words are stale is the render thread's to decide in stream order, as are the binds before this one.
                if (_imageCache.OverlapsRegisteredHtile(address, size))
                {
                    throw Serial("htile read", resumable: true);
                }

                // The join refuses a segment that uses an image registered here after it began.
                if (!_imageCache.MayHaveImageBytes(address, size))
                {
                    Requests.AccessesWithoutImages.Add(new GuestSpan(address, size));
                    if (known) (use.LookedIn, use.LookedImages) = (SegmentSerial, -1);
                    return;
                }

                PublishAtJoin(new ImagePublication(address, size, formatted, written, computeStage, GuestImageCache.DenseWriteNow, _mark));

                if (written && Requests.SamplesImageUnder(new GuestSpan(address, size))) throw NextSegment("sampled image overwrite");
                if (written) Requests.NoteWriteOverImages(new GuestSpan(address, size));

                // The join looks for images again: work in front of the segment can still write one.
                if (known) (use.LookedIn, use.LookedImages) = (SegmentSerial, ImagesToLookAt(written));
            }
            else if (wholeImages)
            {
                _imageCache.PublishImagesUnderFormattedWrite(address, size, computeStage);
            }
            else if (written)
            {
                _imageCache.PublishImagesUnderRawWrite(address, size);
            }
            else
            {
                _imageCache.PublishImagesUnderRawRead(address, size);
            }
        }

        private long RegionStampOf(DeviceAddressRange[] ranges)
        {
            var stamp = 0L;
            foreach (var range in ranges)
            {
                stamp += _bufferCache.RegionStamp(range.Base, range.Size);
            }

            return stamp;
        }

        // The cache buffer each descriptor's range lives in; a null descriptor has none.
        private void FindBuffers(PreparedStageBindings prepared)
        {
            var program = prepared.Program;
            var snapshot = prepared.Stage.Resources;
            var count = prepared.Resources.Info.Buffers.Count;
            var sources = !prepared.SharedSources && prepared.BufferSources.Length == count && count != 0 ? prepared.BufferSources : Scratch.Sources.Rent(count);
            prepared.SharedSources = false;
            prepared.BufferSources = sources;
            var memos = BufferSourceMemosOf(program, sources.Length);
            var spans = GuestGpuMemoryHook.Current?.SpanVersion ?? 0;
            for (var index = 0; index < sources.Length; index++)
            {
                var words = snapshot.Buffers[index];
                if (words.Length < 4)
                {
                    throw SubmissionScheduler.Fatal($"A buffer descriptor is too short: buffer={index} words={words.Length} hash=0x{program.Hash:X16}.");
                }

                var descriptor = BufferDescriptorWords.From(words);
                var requested = descriptor.Reach(prepared.Resources.Info.Buffers[index]) ?? throw SubmissionScheduler.Fatal(
                    $"A storage buffer descriptor footprint overflows: buffer={index} stride={descriptor.Stride} records={descriptor.RecordCount} hash=0x{program.Hash:X16}.");
                ref var memo = ref memos[index];
                var remembered = memo.Address == descriptor.Address && memo.Requested == requested && memo.Spans == spans;
                if (_worker && remembered && HoldsUse(descriptor.Address, memo.Size, prepared.Resources.Info.Buffers[index]))
                {
                    sources[index] = (descriptor, memo.Buffer, memo.Size);
                    continue;
                }

                // A remembered sparse range keeps its marker: its size runs over unmapped pages.
                var sparse = remembered && memo.Buffer == GuestBufferCache.SparseBindingId;
                var size = 0UL;
                if (descriptor.Address != 0 && requested != 0)
                {
                    // A remembered range was readable, and any unmap since would have changed the span version.
                    // A worker can lose the mapping between its start probe and the full range check.
                    if (remembered) size = memo.Size;
                    else
                    {
                        // The memory behind the records need not be mapped. Without it the range is not one mapped in pieces.
                        var footprint = descriptor.Footprint()!.Value;
                        var reach = footprint == requested || _guestMemory.CanRead(descriptor.Address, requested) ? requested : footprint;
                        if (!_worker || _guestMemory.CanRead(descriptor.Address, 1))
                            size = ClampMappedSize(descriptor.Address, reach, prepared, index, out sparse, allowUnmappedStart: !_worker);
                        else if (reach > GuestBufferCache.CachingPageSize && IsSparseCandidate(prepared.Resources.Info.Buffers[index]) &&
                                 _guestBacking.MayHoldBackedBytes(descriptor.Address, reach))
                        {
                            _ = KnownSparseBinding(descriptor.Address, reach);
                            (size, sparse) = (reach, true);
                        }
                    }

                    if (size == 0)
                    {
                        NoteUnmappedBufferStart(prepared, index, descriptor.Address);
                        NoteUnreadableBinding();
                    }
                }
                if (size == 0)
                {
                    sources[index] = (descriptor, default, 0);
                    continue;
                }

                PublishImagesUnderAccess(prepared.Resources.Info.Buffers[index], descriptor.Address, size, program.Stage == ShaderStageKind.Compute);
                if (remembered && memo.RegionStamp == _bufferCache.RegionStamp(descriptor.Address, requested))
                {
                    sources[index] = (descriptor, memo.Buffer, memo.Size);
                    continue;
                }

                // A sparse range has no single cache buffer until it is bound (ObtainStorageBuffer).
                var buffer = sparse ? GuestBufferCache.SparseBindingId : FindBuffer(descriptor.Address, size);
                sources[index] = (descriptor, buffer, size);
                memo = new BufferSourceMemo(descriptor.Address, requested, _bufferCache.RegionStamp(descriptor.Address, requested), spans, buffer, size);
            }

            prepared.BufferSources = sources;
        }

        // Uploads every mapped range into the cache before a device-address draw; the fault pass follows.
        public void PrepareDeviceAddresses()
        {
            var preparation = RequirePreparation();
            preparation.WritesDeviceAddresses = preparation.Stages.Exists(static stage => stage.Program.WritesDeviceAddresses);
            preparation.StoresForBindings = preparation.Stages.Exists(static stage => stage.Program.StoresForBindings);
            ulong vertexProgramHash = 0, pixelProgramHash = 0, computeProgramHash = 0;
            if (BufferUploadProfile.Enabled)
            {
                foreach (var stage in preparation.Stages)
                {
                    if (!stage.Program.UsesDeviceAddresses) continue;
                    switch (stage.Program.Stage)
                    {
                        case ShaderStageKind.Vertex: vertexProgramHash = stage.Program.Hash; break;
                        case ShaderStageKind.Pixel: pixelProgramHash = stage.Program.Hash; break;
                        case ShaderStageKind.Compute: computeProgramHash = stage.Program.Hash; break;
                    }
                }
            }
            using var profileScope = BufferUploadProfile.BeginSweep(vertexProgramHash, pixelProgramHash, computeProgramHash);
            var memory = GuestGpuMemoryHook.Current ?? throw SubmissionScheduler.Fatal("A device-address program needs the guest GPU memory registry.");
            var spans = DeviceAddressSpans(memory);
            var traceAddress = GuestGpuMemoryHook.TraceAddress;
            if (traceAddress != 0)
            {
                foreach (var stage in preparation.Stages)
                {
                    if (!stage.Program.UsesDeviceAddresses) continue;
                    GuestGpuMemoryHook.Trace(traceAddress, 1,
                        $"device-address-program submission_tick={_scheduler.CurrentTick} stage={stage.Program.Stage} hash=0x{stage.Program.Hash:X16} shader=0x{stage.Stage.ShaderBase:X16} ranges={stage.Stage.Resources.DeviceAddressRanges.Length}");
                    foreach (var range in stage.Stage.Resources.DeviceAddressRanges)
                        GuestGpuMemoryHook.Trace(traceAddress, 1,
                            $"device-address-range submission_tick={_scheduler.CurrentTick} hash=0x{stage.Program.Hash:X16} handle={range.Handle} base=0x{range.Base:X16} size=0x{range.Size:X} planned={range.Planned} written={range.Written}");
                }
            }
            if (traceAddress != 0 && !memory.Covers(traceAddress, 1))
                GuestGpuMemoryHook.Trace(traceAddress, 1,
                    $"device-address-mapping-check readable={_guestMemory.CanRead(traceAddress, 1)} backed={_guestBacking.IsBackedView(traceAddress)}");
            var bounded = BoundedDeviceAddressReads && ReadsOnlyBoundedRanges(preparation);
            var windowed = !bounded && ReadsOnlyWindowedRanges(preparation) && CollectWindows(preparation, _bdaWindows);
            if (_worker)
            {
                if (_segmentStores.Count != 0 &&
                    (preparation.WritesDeviceAddresses || (!bounded && DeviceAddressesReachUnbackedStores(windowed))))
                {
                    throw NextSegment("slice store bda");
                }

                if (bounded)
                {
                    Requests.NeedsBdaTouch = true;
                }
                else
                {
                    Requests.NeedsBdaSweep = true;
                    if (windowed)
                    {
                        Requests.BdaWindows.AddRange(_bdaWindows);
                        Requests.FiniteProof |= FindReadWindows(preparation, Requests.FiniteWindows);
                    }
                    else
                    {
                        Requests.BdaFullSweep = true;
                    }
                }

                AddNewWriters(preparation, Requests.NewWriters);
                Requests.BdaSpans = spans;
                Requests.BdaMapping = _bdaSpanMapping;
                return;
            }

            if (preparation.WritesDeviceAddresses)
            {
                AddNewWriters(preparation, _newWriters);
                _bufferCache.ExpectDeviceAddressWriter(StoresFirst(_newWriters));
            }

            if (RenderPhaseProfile.Enabled)
            {
                foreach (var stage in preparation.Stages)
                {
                    if (!stage.Program.UsesDeviceAddresses) continue;
                    foreach (var range in stage.Stage.Resources.DeviceAddressRanges)
                    {
                        _bufferCache.NoteDeviceAddressWindow(range.Base);
                    }
                }
            }

            if (bounded)
            {
                _bufferCache.PrepareBoundedBda(spans, _bdaSpanMapping);
                return;
            }

            if (windowed)
            {
                GuestBufferCache.ClipSpansToWindows(spans, _bdaWindows, _bdaWindowSpans);
                _finiteWindows.Clear();
                PrepareWindows(_bdaWindowSpans, _bdaSpanMapping, _finiteWindows, FindReadWindows(preparation, _finiteWindows));
                return;
            }

            _bufferCache.PrepareBda(spans, _bdaSpanMapping);
        }

        private readonly List<ShaderProgramInfo> _newWriters = [];

        private static void AddNewWriters(RenderPreparation preparation, List<ShaderProgramInfo> writers)
        {
            foreach (var stage in preparation.Stages)
                if (stage.Program is { WritesDeviceAddresses: true, HasStored: false }) writers.Add(stage.Program);
        }

        internal static bool StoresFirst(List<ShaderProgramInfo> writers)
        {
            var any = writers.Count != 0;
            foreach (var program in writers) program.HasStored = true;
            writers.Clear();
            return any;
        }

        private bool DeviceAddressesReachUnbackedStores(bool windowed)
        {
            if (!windowed)
            {
                return OverlapsSegmentStore(0, ulong.MaxValue, unbackedOnly: true);
            }

            foreach (var (start, end) in _bdaWindows)
            {
                if (OverlapsSegmentStore(start, end - start, unbackedOnly: true))
                {
                    return true;
                }
            }

            return false;
        }

        private readonly List<(ulong Start, ulong End)> _finiteWindows = [];
        private readonly List<GuestSpan> _finiteMapped = [];

        // Adds what the stages can read. A stage whose pointers are not known for sure proves nothing for its whole slice.
        private WindowProof FindReadWindows(RenderPreparation preparation, List<(ulong Start, ulong End)> windows)
        {
            var first = windows.Count;
            var proof = CollectFiniteWindows(preparation, windows);
            var whole = windows.Count;
            if (proof == WindowProof.Narrowed || !BoundedDeviceAddressReads || preparation.WritesDeviceAddresses ||
                preparation.Stages.Count != 1 || preparation.Stages[0] is not { CallRecordRanges.Length: 0 } stage ||
                stage.Stage.Resources.DeviceAddressRanges is not { Length: 2 } ranges ||
                !ActiveAddressWindows.TryAppend(stage.Program, ranges, stage.Stage.Resources.FlattenedResourceTable, windows, out var narrower, mixed: true))
                return proof;
            // Its windows take the place of the whole ones, unless they are no better.
            windows.RemoveRange(narrower ? first : whole, narrower ? whole - first : windows.Count - whole);
            return narrower ? WindowProof.Narrowed : proof;
        }

        private static WindowProof CollectFiniteWindows(RenderPreparation preparation, List<(ulong Start, ulong End)> windows)
        {
            if (!BoundedDeviceAddressReads || preparation.WritesDeviceAddresses) return WindowProof.Unknown;
            var proof = WindowProof.None;
            foreach (var stage in preparation.Stages)
            {
                var program = stage.Program;
                if (!program.UsesDeviceAddresses) continue;
                var ranges = stage.Stage.Resources.DeviceAddressRanges;
                if (stage.CallRecordRanges.Length != 0 || program.Plan is not { } plan || ranges.Length != plan.DeviceAddressRanges.Count)
                    return WindowProof.Unknown;
                for (var index = 0; index < ranges.Length; index++)
                {
                    var range = ranges[index];
                    var known = range.Handle == index && SnapshotAddressWindows.MatchesBase(program, range, stage.ShaderData, stage.Stage.Resources.FlattenedResourceTable);
                    if (known && (!program.DeviceAddressReadsWindowed || range.Size < DeviceAddressRangePlanner.MaxRangeBytes))
                    {
                        if (range.Size != 0) windows.Add((range.Base, range.Base + range.Size));
                        continue;
                    }
                    if (known && FiniteAddressWindows.ForHandle(program.Plan, range.Handle) is { } bands &&
                        plan.DeviceAddressWindowBytes == program.DeviceAddressWindowBytes)
                    {
                        foreach (var band in bands) windows.Add((range.Base + band.Address, range.Base + band.End));
                        proof |= WindowProof.Narrowed;
                    }
                    else if (known && SnapshotAddressWindows.TryAppend(program, range.Handle,
                        range.Base, stage.ShaderData, stage.Stage.Resources.FlattenedResourceTable, windows))
                        proof |= WindowProof.Narrowed;
                    else if (index == 0 && program.Stage == ShaderStageKind.Compute &&
                        ActiveAddressWindows.TryAppend(program, ranges, stage.Stage.Resources.FlattenedResourceTable, windows, out var narrowed))
                    {
                        if (narrowed) proof |= WindowProof.Narrowed;
                        break;
                    }
                    else if (!known) return WindowProof.Unknown;
                    else windows.Add((range.Base, range.Base + program.DeviceAddressWindowBytes));
                }
            }
            return proof;
        }

        internal void PrepareWindows(List<GuestSpan> wide, ulong mapping, List<(ulong Start, ulong End)> windows, WindowProof proof)
        {
            var key = GuestBufferCache.MappingKey(wide);
            if (proof == WindowProof.Narrowed && GuestGpuMemoryHook.TraceAddress == 0)
            {
                GuestBufferCache.ClipSpansToWindows(wide, windows, _finiteMapped);
                if (!CollectionsMarshal.AsSpan(wide).SequenceEqual(CollectionsMarshal.AsSpan(_finiteMapped)))
                {
                    _bufferCache.PrepareFiniteWindowedBda(wide, key, mapping, _finiteMapped);
                    return;
                }
            }
            _bufferCache.PrepareWindowedBda(wide, key, mapping);
        }

        // Every device-address stage is bounded, with ranges that pass the bounded checks, or windowed, with planned read-only
        // ranges, and at least one is windowed.
        private bool ReadsOnlyWindowedRanges(RenderPreparation preparation)
        {
            var any = false;
            foreach (var stage in preparation.Stages)
            {
                if (!stage.Program.UsesDeviceAddresses)
                {
                    continue;
                }

                var windowedStage = stage.Program.DeviceAddressReadsWindowed;
                if (!windowedStage && !stage.Program.DeviceAddressReadsBounded)
                {
                    return false;
                }

                foreach (var range in stage.DeviceAddressRanges)
                {
                    if (!range.Planned || range.Written || (!windowedStage && range.Size > ShaderCompiler.Resources.DeviceAddressRangePlanner.MaxRangeBytes))
                    {
                        return false;
                    }
                }

                any |= windowedStage;
            }

            return any;
        }

        // The windows of the windowed stages' ranges that are not bounded exactly (an unbounded range evaluates to MaxRangeBytes):
        // from each range base for the program's window bytes. False when one would wrap the 48-bit device address space.
        private const ulong DeviceAddressSpaceEnd = 1UL << 48;
        private readonly List<(ulong Start, ulong End)> _bdaWindows = [];
        private readonly List<GuestSpan> _bdaWindowSpans = [];

        private bool CollectWindows(RenderPreparation preparation, List<(ulong Start, ulong End)> windows)
        {
            windows.Clear();
            foreach (var stage in preparation.Stages)
            {
                if (!stage.Program.UsesDeviceAddresses || !stage.Program.DeviceAddressReadsWindowed)
                {
                    continue;
                }

                var bytes = stage.Program.DeviceAddressWindowBytes;
                foreach (var range in stage.DeviceAddressRanges)
                {
                    if (range.Size < ShaderCompiler.Resources.DeviceAddressRangePlanner.MaxRangeBytes)
                    {
                        continue;
                    }

                    // The program reads from the pointer it was handed, whatever guest memory held when the range was planned.
                    var handed = SnapshotAddressWindows.TryGetBase(stage.Program, range, stage.ShaderData, stage.Stage.Resources.FlattenedResourceTable,
                        out var start, out _) ? start : range.Base;
                    if (bytes == 0 || Math.Max(range.Base, handed) > DeviceAddressSpaceEnd - bytes)
                    {
                        windows.Clear();
                        return false;
                    }

                    windows.Add((range.Base, range.Base + bytes));
                    if (handed != range.Base) windows.Add((handed, handed + bytes));
                }
            }

            return true;
        }

        private static readonly bool BoundedDeviceAddressReads = Environment.GetEnvironmentVariable("SHARPEMU_BOUNDED_BDA") != "0";

        private bool ReadsOnlyBoundedRanges(RenderPreparation preparation)
        {
            var any = false;
            foreach (var stage in preparation.Stages)
            {
                if (!stage.Program.UsesDeviceAddresses)
                {
                    continue;
                }

                if (!stage.Program.DeviceAddressReadsBounded)
                {
                    return false;
                }

                foreach (var range in stage.DeviceAddressRanges)
                {
                    if (!range.Planned || range.Written || range.Size > ShaderCompiler.Resources.DeviceAddressRangePlanner.MaxRangeBytes)
                    {
                        return false;
                    }

                    any = true;
                }
            }

            return any;
        }

        private List<GuestSpan>? _bdaSpans;
        private GuestGpuMemory? _bdaSpanMemory;
        private long _bdaSpanVersion = -1;
        private ulong _bdaSpanMapping;

        internal ulong DeviceAddressSpanMapping => _bdaSpanMapping;

        internal List<GuestSpan> DeviceAddressSpans(GuestGpuMemory memory)
        {
            var version = memory.SpanVersion;
            if (_bdaSpans is { } cached && ReferenceEquals(_bdaSpanMemory, memory) && _bdaSpanVersion == version)
            {
                return cached;
            }

            // Sized for the last list: a title maps tens of thousands of spans and changes them many times a second, and
            // growing from empty allocated about twice the final array each time.
            var spans = new List<GuestSpan>(Math.Max(16, _bdaSpans?.Count + 64 ?? 0));
            memory.ForEachSpan((address, size) => spans.Add(new GuestSpan(address, size)));
            _bdaSpans = spans;
            _bdaSpanMemory = memory;
            _bdaSpanVersion = version;
            _bdaSpanMapping = GuestBufferCache.MappingKey(spans);
            return spans;
        }

        public void BindResources(IPreparedBindings prepared)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DescriptorPreparation);
            var stage = (PreparedStageBindings)prepared;
            var info = stage.Resources.Info;
            using var stallProfile = DescriptorStallProfile.Measure(DescriptorStallProfile.Operation.Bind, stage.Program.Hash, info.Buffers.Count, info.Images.Count, info.Samplers.Count);
            var owners = _worker ? 0 : _bufferCache.OwnerGeneration;
            if (!_worker)
            {
                _bufferCache.BeginUploadBatch();
            }

            try
            {
                using (DescriptorStallProfile.Measure(DescriptorStallProfile.Operation.BindBuffers, stage.Program.Hash, info.Buffers.Count, info.Images.Count, info.Samplers.Count))
                    BindBuffers(stage);
                using (DescriptorStallProfile.Measure(DescriptorStallProfile.Operation.ObtainAddressRanges, stage.Program.Hash, info.Buffers.Count, info.Images.Count, info.Samplers.Count))
                    ObtainDeviceAddressRanges(stage);
            }
            finally
            {
                if (!_worker)
                {
                    _bufferCache.EndUploadBatch();
                }
            }

            if (KeepsTextureSet(stage))
            {
                stage.TexturesKept = true;
                _texturesKept.Increment();
            }
            else
            {
                using (DescriptorStallProfile.Measure(DescriptorStallProfile.Operation.BindImages, stage.Program.Hash, info.Buffers.Count, info.Images.Count, info.Samplers.Count))
                    BindImages(stage);
            }

            // Binding an image can merge an owner bound above (an image source that grows it); bind the buffers again until no
            // owner changes, so the stage never keeps a retired owner's handle. Render workers merge no owners.
            for (var attempt = 0; !_worker && _bufferCache.OwnerGeneration != owners; attempt++)
            {
                if (attempt == 8)
                {
                    throw SubmissionScheduler.Fatal($"Buffer owners kept changing while a stage was bound: hash=0x{stage.Program.Hash:X16}.");
                }

                owners = _bufferCache.OwnerGeneration;
                RebindBuffers(stage);
            }

            _preparedTextures.Add(stage.Textures);
        }

        long IRenderHost.BufferOwnerGeneration => _worker ? 0 : _bufferCache.OwnerGeneration;

        public void RebindBuffers(IPreparedBindings prepared)
        {
            var stage = (PreparedStageBindings)prepared;
            if (!_worker)
            {
                _bufferCache.BeginUploadBatch();
            }

            try
            {
                BindBuffers(stage);
                ObtainDeviceAddressRanges(stage);
            }
            finally
            {
                if (!_worker)
                {
                    _bufferCache.EndUploadBatch();
                }
            }
        }

        // Textures bound for the draw being prepared; cleared when its preparation closes.
        private readonly List<TextureResource[]> _preparedTextures = new();

        private BufferView NullStorageBuffer() =>
            _presenter._nullDescriptorEnabled ? new(default, 0, Vk.WholeSize) : new(NullBufferHandle, 0, NullStorageBufferBytes);

        // A storage buffer view on the cache buffer, aligned down with the adjustment carried in the memory offsets.
        private BufferView BindStorageBuffer(
            in BufferDescriptorWords descriptor,
            BufferResource resource,
            ShaderProgramInfo program,
            int slot,
            ResourceSlotIdentifier bufferIdentifier,
            ulong size,
            out uint memoryOffset)
        {
            memoryOffset = 0;
            var address = descriptor.Address;
            if (address == 0 || size == 0)
            {
                return NullStorageBuffer();
            }

            if (bufferIdentifier != GuestBufferCache.SparseBindingId && !(_worker && HoldsUse(address, size, resource)) && !_guestMemory.CanRead(address, 1))
            {
                _ = IsUnresidentPrtPage(address);
                NoteUnreadableBinding();
                return NullStorageBuffer();
            }

            if (MeshDrawTrace.Active) MeshDrawTrace.Write("buffer-binding", $"stage={program.Stage} hash=0x{program.Hash:X16} slot={slot} address=0x{address:X16} requested=0x{descriptor.Footprint() ?? 0:X} size=0x{size:X} written={resource.Written} formatted={resource.Formatted}");
            var alignment = _presenter._minStorageBufferOffsetAlignment;
            var maxRange = _deviceInfo.MaxStorageBufferRange;
            if (alignment == 0 || size > maxRange)
            {
                throw SubmissionScheduler.Fatal($"A storage buffer range or the device alignment is unsupported: buffer={slot} size=0x{size:X} alignment={alignment} hash=0x{program.Hash:X16}.");
            }

            var (buffer, offset, available) = ObtainStorageBuffer(address, ref size, resource, bufferIdentifier, program.Hash);
            var bufferHandle = buffer.Handle;
            _presenter.TraceBufferParameter(program.Hash, slot, address, size, bufferHandle.Handle, offset, resource.Written);
            var alignedOffset = offset - offset % alignment;
            // The shader adds the adjustment to its byte address, so a base that is only two byte aligned
            // keeps the byte phase the guest's 16 bit accesses expect.
            var adjustment = offset - alignedOffset;
            if (adjustment >= MaxMemoryOffsetAdjustment || size > maxRange - adjustment)
            {
                throw SubmissionScheduler.Fatal($"A storage buffer offset adjustment is unsupported: buffer={slot} adjustment={adjustment} hash=0x{program.Hash:X16}.");
            }

            memoryOffset = (uint)adjustment;
            return new BufferView(bufferHandle, alignedOffset,
                StorageBufferViewRange(size + adjustment, available + adjustment, maxRange));
        }

        private GuestBufferCache.SparseBinding KnownSparseBinding(ulong address, ulong size) =>
            _bufferCache.RememberedSparseBinding(new GuestSpan(address, size)) ?? throw Serial("partly mapped buffer range", resumable: true);

        // The arena that holds a range mapped in pieces. Without one size shrinks to the mapped prefix, or to 0 without a mapped start.
        private (GpuBuffer Buffer, ulong Offset, ulong Available)? ObtainSparseBinding(ulong address, ref ulong size, bool isTexelBuffer)
        {
            var range = new GuestSpan(address, size);
            if (!_worker)
            {
                if (_bufferCache.ObtainSparseBinding(address, size, isTexelBuffer) is { } sparse) return sparse;
                size = _guestMemory.CanRead(address, 1) ? MappedPrefix(address, size) : 0;
                if (size != 0) _bufferCache.RememberMappedPrefix(range, size);
                return null;
            }

            var known = KnownSparseBinding(address, size);
            Requests.SparseBindings.Add((range, known));
            if (known.Runs.Length == 0)
            {
                size = known.Prefix;
                return null;
            }

            GpuBuffer? owner = null;
            foreach (var run in known.Runs)
            {
                var (buffer, _, _) = ObtainBufferRangeForSlice(run.Address, run.Size, isWritten: false, isTexelBuffer, mayCopy: false);
                if (buffer.Arena?.Contains(address, range.End) != true || (owner is not null && !ReferenceEquals(owner.Arena, buffer.Arena)))
                    throw Serial("sparse buffer", resumable: true);
                owner = buffer;
            }

            return (owner!, owner!.Offset(address), owner.Arena!.Base + owner.Arena.Size - address);
        }

        private static int _unplacedSparseRangeLines;

        // size shrinks to the mapped prefix when a sparse range finds no arena.
        private (GpuBuffer Buffer, ulong Offset, ulong Available) ObtainStorageBuffer(ulong address, ref ulong size, BufferResource resource,
            ResourceSlotIdentifier bufferIdentifier, ulong programHash)
        {
            // Without an identifier the buffer was made ahead, maybe for an earlier item: a remembered binding is not looked up again.
            if (_worker && !bufferIdentifier.IsValid && WaitsForStores) throw Serial("buffer lookup", resumable: true);
            if (bufferIdentifier == GuestBufferCache.SparseBindingId)
            {
                var requested = size;
                if (ObtainSparseBinding(address, ref size, resource.Formatted) is { } sparse)
                {
                    if (_holdingStorage)
                    {
                        _stageStorage.Add(new HeldStorage(address, size, resource, sparse.Buffer, sparse.Offset));
                    }

                    return sparse;
                }

                if (size == 0)
                {
                    NoteUnreadableBinding();
                    if (Interlocked.Exchange(ref _unplacedSparseRangeLines, 1) == 0)
                    {
                        Console.Error.WriteLine($"[GPU][WARN] A buffer range without a mapped start found no sparse arena and reads zeros: " +
                            $"address=0x{address:X16} size=0x{requested:X} hash=0x{programHash:X16}.");
                    }

                    var zeros = _bufferCache.ZeroConstants;
                    size = Math.Min(requested, zeros.Size);
                    return (zeros, 0, zeros.Size);
                }

                bufferIdentifier = default;
            }

            var reportsPages = resource.ReportsPages && BufferResource.ReportsRange(address, size);
            var obtained = _worker
                ? ObtainBufferRangeForSlice(address, size, resource.Written, resource.Formatted, invalidateImages: resource.Formatted && resource.Written,
                    reportsPages)
                : (_bufferCache.ObtainBuffer(address, size, resource.Written, isTexelBuffer: resource.Formatted, bufferIdentifier, programHash,
                    reportsPages: reportsPages) is var found
                    ? (found.Buffer, found.Offset, found.Buffer.RangeEndOffset - found.Offset) : default);
            // The images a raw write covers in part, and all images under a formatted write, were published
            // when the stage was prepared (FindBuffers).
            var (writtenAddress, writtenSize) = (address, size);
            if (!_worker && resource.Written && _imageCache.ClipBoundedWrite(ref writtenAddress, ref writtenSize, publishing: false))
            {
                if (resource.Formatted)
                {
                    _imageCache.InvalidateMemoryFromGpuAfterPublish(writtenAddress, writtenSize);
                }
                else
                {
                    _imageCache.InvalidateMemoryCopiesFromGpu(writtenAddress, writtenSize);
                }
            }

            if (!_worker && resource.Written)
                _preparation?.WritableBuffers.Add((obtained.Buffer!, address, size, reportsPages));

            if (_holdingStorage && obtained.Buffer is not null)
            {
                _stageStorage.Add(new HeldStorage(address, size, resource, obtained.Buffer, obtained.Offset));
            }

            return obtained;
        }

        private uint[] _tableBlockWords = new uint[64];
        // Render workers count these too: one shared word per count bounced between the cores.
        private static readonly ThreadCounter _tableBlocks = new();
        private static readonly ThreadCounter _constantsExtended = new();
        private static readonly ThreadCounter _descriptorsShadowed = new();
        private static readonly ThreadCounter _foundSetsHit = new();
        private static readonly ThreadCounter _sliceUseHits = new();
        private static readonly ThreadCounter _sliceUseMisses = new();
        private static readonly ThreadCounter _sliceUseStale = new();

        internal static string TakeTableReport() =>
            "replay_host_miss=" + TakeReplayHostMisses() + " dispatch_host_miss=" + TakeDispatchHostMisses() + " " +
            FormattableString.Invariant($"table_blocks={_tableBlocks.Take()} constants_extended={_constantsExtended.Take()} descriptors_shadowed={_descriptorsShadowed.Take()} ") +
            FormattableString.Invariant($"vsharp_cache=hit:{_sliceUseHits.Take()},miss:{_sliceUseMisses.Take()},stale:{_sliceUseStale.Take()} found_sets_hit={_foundSetsHit.Take()} ");

        private ulong NullBufferAddress => _nullBufferAddress != 0 ? _nullBufferAddress : _nullBufferAddress = _bufferCache.ZeroConstants.DeviceAddress;

        private ulong _nullBufferAddress;

        private void WriteTableBlock(PreparedStageBindings prepared, uint[] shaderData)
        {
            var program = prepared.Program;
            var layout = prepared.Layout;
            var info = prepared.Resources.Info;
            var flattened = layout.UsesFlattenedTable ? prepared.Stage.Resources.FlattenedResourceTable : [];
            var length = (int)layout.TableFlattenedDword + flattened.Length;
            if (_tableBlockWords.Length < length)
            {
                _tableBlockWords = new uint[Math.Max(length, _tableBlockWords.Length * 2)];
            }

            var words = _tableBlockWords.AsSpan(0, length);
            BindingLayout.WriteTableHeader(words, (uint)flattened.Length);
            for (var index = 0; index < info.Buffers.Count; index++)
            {
                var (descriptor, bufferIdentifier, size) = prepared.BufferSources[index];
                var record = (int)(BindingLayout.TableBlockHeaderDwords + (uint)index * BindingLayout.TableBufferDwords);
                var address = NullBufferAddress;
                var dwords = 0u;
                var bias = 0u;
                if (descriptor.Address != 0 && size != 0)
                {
                    var (buffer, offset, available) = ObtainStorageBuffer(descriptor.Address, ref size, info.Buffers[index], bufferIdentifier, program.Hash);
                    _presenter.TraceBufferParameter(program.Hash, index, descriptor.Address, size, buffer.Handle.Handle, offset, info.Buffers[index].Written);
                    var exact = buffer.DeviceAddress + offset;
                    bias = (uint)(exact % sizeof(uint));
                    address = exact - bias;
                    var bytes = StorageBufferViewRange(size + bias, available + bias, ulong.MaxValue);
                    if (bytes >> 2 > uint.MaxValue)
                    {
                        throw SubmissionScheduler.Fatal($"A table buffer size is unsupported: buffer={index} address=0x{exact:X} size=0x{size:X} hash=0x{program.Hash:X16}.");
                    }

                    dwords = (uint)(bytes >> 2);
                    if (dwords < program.Buffers[index].ConstantReach)
                        address = ExtendConstants(buffer, offset - bias, descriptor.Address - bias, dwords * sizeof(uint), program.Buffers[index].ConstantReach, program);
                }

                words[record] = (uint)address;
                words[record + 1] = (uint)(address >> 32);
                words[record + 2] = dwords;
                words[record + 3] = bias;
            }

            flattened.CopyTo(words[(int)layout.TableFlattenedDword..]);
            _tableBlocks.Increment();
            var block = UploadTableBlock(System.Runtime.InteropServices.MemoryMarshal.AsBytes(words), program);
            shaderData[layout.TableBlockDword] = (uint)block;
            shaderData[layout.TableBlockDword + 1] = (uint)(block >> 32);
        }

        private byte[] _extendedConstants = [];

        private ulong ExtendConstants(GpuBuffer buffer, ulong offset, ulong address, uint size, uint reach, ShaderProgramInfo program)
        {
            if (size == 0) return NullBufferAddress;
            if (_worker) throw Serial("constants past their buffer", resumable: true);
            _constantsExtended.Increment();
            _preparationStreamCopied = true;
            var length = (int)reach * sizeof(uint);
            if (_extendedConstants.Length < length) _extendedConstants = new byte[length];
            var bytes = _extendedConstants.AsSpan(0, length);
            bytes.Clear();
            if (GuestHoldsConstants(address, size) && _guestMemory.TryRead(address, bytes[..(int)size])) return UploadTableBlock(bytes, program);
            bytes.Clear();
            var extended = UploadHostBufferAddress(bytes, "extended constant buffer", BufferUsageFlags.TransferDstBit, out var target);
            buffer.CopyToHostBuffer(_scheduler.Current, offset, target, size);
            return extended;
        }

        private bool GuestHoldsConstants(ulong address, ulong size) =>
            _bufferCache.GuestHoldsBytes(address, size) && !(_bufferCache.MayHaveImageBytes(address, size) && _imageCache.QueryRegion(address, size).GpuImageBytes) &&
            !_presenter.HasOverlappingPublications(address, size, includeLabels: true);

        private ulong UploadTableBlock(ReadOnlySpan<byte> bytes, ShaderProgramInfo program)
        {
            if (_worker)
            {
                if (!_arena!.TryUploadTable(bytes, TableBlockAlignment, out var reservation))
                {
                    throw Serial("arena", resumable: true);
                }

                return reservation.Chunk.Buffer.DeviceAddress + reservation.Offset;
            }

            if (_contentUploads is { } arena && arena.TryUploadAddress(bytes, TableBlockAlignment, out var address))
            {
                return address;
            }

            var stream = _bufferCache.GetTransferRing(GpuBufferUsage.Stream, (ulong)bytes.Length);
            if (stream.TryMap((ulong)bytes.Length, out var offset, TableBlockAlignment))
            {
                bytes.CopyTo(stream.Mapped[(int)offset..]);
                stream.Commit();
                return stream.DeviceAddress + offset;
            }

            // The ring cannot wrap over the open preparation's own uploads; a host buffer of the draw then takes the block,
            // as it takes other transient uploads.
            return UploadHostBufferAddress(bytes, $"table block buffer of program 0x{program.Hash:X16}");
        }

        private const uint TableBlockAlignment = 16;

        private BufferView UploadDwords(uint[] data, string label, ShaderProgramInfo program, bool byIdentity, bool writable = false)
        {
            if (data.Length == 0)
            {
                throw SubmissionScheduler.Fatal($"The {label} upload is empty: hash=0x{program.Hash:X16}.");
            }

            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes<uint>(data);
            var alignment = Math.Max(TransientDataAlignment, (uint)_presenter._minStorageBufferOffsetAlignment);
            if (!writable && !_worker && _contentUploads is { } arena &&
                (byIdentity ? arena.TryUpload(data, alignment, out var arenaBuffer, out var arenaOffset) : arena.TryUpload(bytes, alignment, out arenaBuffer, out arenaOffset)))
            {
                return new BufferView(arenaBuffer, arenaOffset, (ulong)bytes.Length);
            }

            var binding = UploadTransient(bytes, alignment);
            return new BufferView(new VkBuffer(binding.Handle), binding.Offset, (ulong)bytes.Length);
        }

        private void BindBuffers(PreparedStageBindings prepared)
        {
            var program = prepared.Program;
            var layout = prepared.Layout;
            var info = prepared.Resources.Info;
            var snapshot = prepared.Stage.Resources;
            var shaderData = prepared.ShaderData;
            if (prepared.BufferSources.Length != info.Buffers.Count || shaderData.Length != layout.ShaderDataDwordCount)
            {
                throw SubmissionScheduler.Fatal($"The prepared bindings are stale: hash=0x{program.Hash:X16}.");
            }

            _holdingStorage = DispatchReplayCapture && program.Stage == ShaderStageKind.Compute;
            _stageStorage.Clear();
            if (layout.UsesTableBlock)
            {
                WriteTableBlock(prepared, shaderData);
            }
            else
            {
                BindBufferViews(prepared, shaderData);
            }

            WriteBufferStrides(prepared, shaderData);
            if (prepared.Stage.TessellationBuffers is { } tessellation)
                BindTessellationBuffers(prepared, tessellation);
            // Each written image's store channel map, from its bound T# (RuntimeImageSwizzle).
            RuntimeImageSwizzle.WriteStoreMaps(shaderData, layout, info.Images, snapshot.Images);
            RuntimeDepthCompare.Write(shaderData, layout, info.Images, snapshot.Images, snapshot.Samplers);
            layout.WriteBufferFormats(shaderData, info.Buffers, snapshot.Buffers);
            if (layout.MipStatisticsCount != 0)
            {
                if (_worker && _presenter._lodStatistics is null)
                {
                    throw Serial("lod statistics", resumable: true);
                }

                _presenter.LodStatistics().EnsureInitialized();
                _presenter.WriteMipStatisticsFields(shaderData, layout, info, snapshot.Images, snapshot.MipStatistics);
            }

            if (layout.UsesTableAddress)
            {
                var table = snapshot.FlattenedResourceTable;
                if (table.Length == 0) throw SubmissionScheduler.Fatal($"Empty flattened table for program 0x{program.Hash:X16}.");
                var address = UploadTableBlock(System.Runtime.InteropServices.MemoryMarshal.AsBytes<uint>(table), program);
                shaderData[layout.TableAddressDword] = (uint)address;
                shaderData[layout.TableAddressDword + 1] = (uint)(address >> 32);
                shaderData[layout.TableAddressDword + 2] = (uint)table.Length;
            }
            else if (layout.Find(DescriptorBindingKind.FlattenedResourceTable) is not null)
            {
                prepared.Descriptors.FlattenedTable = UploadDwords(snapshot.FlattenedResourceTable, "flattened resource table", program, byIdentity: true);
            }

            if (layout.Find(DescriptorBindingKind.ShaderData) is not null)
            {
                prepared.Descriptors.ShaderData = UploadDwords(shaderData, "shader data", program, byIdentity: false, writable: prepared.Stage.GpuThreadLimits);
            }

            if (layout.Find(DescriptorBindingKind.CallRecords) is not null)
            {
                prepared.Descriptors.CallRecords = UploadDwords(prepared.CallRecordWords, "call records", program, byIdentity: false);
            }
        }

        // Hull and domain bind independently. Resolve their guest ranges again whenever an owner changes.
        private void BindTessellationBuffers(PreparedStageBindings stage, TessellationBufferRanges ranges)
        {
            var hull = stage.Program.Stage == ShaderStageKind.Compute;
            WriteAddress(Gen5TessellationData.FactorAddress, ranges.Factors, hull);
            if (hull && ranges.Indices.Size != 0)
                WriteAddress(Gen5TessellationData.IndexAddress, ranges.Indices, false);
            if (ranges.LocalData.Size != 0)
                WriteAddress(Gen5TessellationData.LocalDataRingAddress, ranges.LocalData, true);

            void WriteAddress(uint word, GuestSpan range, bool written)
            {
                var address = ObtainBufferDeviceAddress(range.Address, range.Size, written);
                var index = stage.Layout.TessellationDataDword + word;
                stage.ShaderData[index] = (uint)address;
                stage.ShaderData[index + 1] = (uint)(address >> 32);
            }
        }

        // The stride indexed accesses of each binding multiply their index by, two to a dword.
        private static void WriteBufferStrides(PreparedStageBindings prepared, uint[] shaderData)
        {
            var layout = prepared.Layout;
            if (layout.BufferStrideCount == 0)
            {
                return;
            }

            Array.Clear(shaderData, (int)layout.BufferStridesDword, (int)((layout.BufferStrideCount + 1) / 2));
            for (var index = 0; index < layout.BufferStrideCount; index++)
            {
                shaderData[layout.BufferStridesDword + (uint)index / 2] |= prepared.BufferSources[index].Descriptor.Stride << (index % 2 * 16);
            }
        }

        private void BindBufferViews(PreparedStageBindings prepared, uint[] shaderData)
        {
            var program = prepared.Program;
            var layout = prepared.Layout;
            var info = prepared.Resources.Info;
            // Reset only packed buffer offsets; dispatch limits follow them in shader data.
            Array.Clear(shaderData, (int)layout.MemoryOffsetDword, (int)((layout.MemoryOffsetCount + 3) / 4));
            var views = prepared.Descriptors.Buffers;
            if (views.Length != info.Buffers.Count)
            {
                Scratch.Buffers.Return(views);
                views = Scratch.Buffers.Rent(info.Buffers.Count);
                prepared.Descriptors.Buffers = views;
            }
            for (var index = 0; index < views.Length; index++)
            {
                var (descriptor, bufferIdentifier, mappedSize) = prepared.BufferSources[index];
                views[index] = BindStorageBuffer(in descriptor, info.Buffers[index], program, index, bufferIdentifier, mappedSize, out var memoryOffset);
                var dword = layout.MemoryOffsetDword + (uint)index / 4;
                var shift = ((uint)index % 4) * 8;
                shaderData[dword] |= memoryOffset << (int)shift;
                if (layout.UsesBufferLengths)
                    shaderData[layout.BufferLengthsDword + (uint)index] =
                        views[index].Buffer.Handle == NullStorageBuffer().Buffer.Handle
                            ? 0
                            : checked((uint)(views[index].Range / sizeof(uint)));
            }

            prepared.Descriptors.Buffers = views;
        }

        // Device-address reads need persistent page-table entries before the shader runs.
        private void ObtainDeviceAddressRanges(PreparedStageBindings prepared)
        {
            var program = prepared.Program;
            foreach (var range in prepared.DeviceAddressRanges)
            {
                if (!range.Planned)
                {
                    if (!range.Written) continue;
                    throw SubmissionScheduler.Fatal($"A written device-address range cannot be planned: handle={range.Handle} hash=0x{program.Hash:X16}.");
                }

                if (range.Size == 0)
                {
                    continue;
                }

                // A dispatch of counts only the GPU knows may run no group (the indirect guard zeroes counts past the device's),
                // so a range that starts unmapped binds nothing, written or not, instead of failing the dispatch before the GPU
                // decides whether it runs. The page table drops the loads and stores a running shader makes there.
                if (_preparation is { GpuCountedDispatch: true } && !CanReadDeviceAddressRange(range.Base))
                {
                    continue;
                }

                if (range.Base >= PageOwnerTable.AddressSpaceSize || range.Size > PageOwnerTable.AddressSpaceSize - range.Base)
                {
                    throw SubmissionScheduler.Fatal($"A device-address range is outside the cache: handle={range.Handle} base=0x{range.Base:X16} size=0x{range.Size:X} hash=0x{program.Hash:X16}.");
                }

                // Unmapped read-only pointers resolve to zero through the page table.
                if (!range.Written && !CanReadDeviceAddressRange(range.Base))
                {
                    continue;
                }

                var size = ClampMappedSize(range.Base, range.Size);
                if (range.Written)
                {
                    if (_worker)
                    {
                        _ = ObtainBufferForSlice(range.Base, size, isWritten: true, isTexelBuffer: false);
                    }
                    else
                    {
                        var (buffer, _) = _bufferCache.ObtainBuffer(range.Base, size, isWritten: true, traceShaderHash: program.Hash);
                        _preparation?.WritableBuffers.Add((buffer, range.Base, size, false));
                        _imageCache.InvalidateMemoryCopiesFromGpu(range.Base, size);
                    }
                }
                else
                {
                    // The time of a clock lands before the shader reads the range.
                    if (_presenter.NoteTimeRead(range.Base, size)) CompleteOverlappingPublications(range.Base, size, includeLabels: false);
                    // Behind the segment that ends in front of it, everything has its place.
                    if (_worker && _presenter.LandsWithinSegment(range.Base, size, _segmentFirstSequence, _itemSequence))
                        throw new SerialRequiredException("addressed publication", resumable: true, beginsSegment: _segment is not { Count: 0, Draws: 0 });
                    // Stream buffers do not populate the device-address page table.
                    _ = FindBuffer(range.Base, size);
                    if (_worker)
                    {
                        Requests.SyncRanges.Add((range.Base, size));
                    }
                    else
                    {
                        _presenter.SynchronizeAddressedRange(range.Base, size);
                    }
                }
            }
        }

        private const int MaxRebindPasses = 3;
        private static readonly uint[] NullImageWords = new uint[8];
        private static int _nullRebindReports;

        // Finding an image again can replace another image of the same dispatch: two bindings over
        // the same memory with layouts one cached image cannot hold at once, where the guest reads
        // two views of one memory. The stale bindings are found again until none is left; one still
        // losing its image after MaxRebindPasses reads as a null image. Returns how many did.
        internal static int RefindStaleBindings(int count, Func<int, bool> isStale, Action<int, bool> findAgain)
        {
            var nulled = 0;
            for (var pass = 0; ; pass++)
            {
                var refound = false;
                for (var index = 0; index < count; index++)
                {
                    if (!isStale(index))
                    {
                        continue;
                    }

                    if (pass > MaxRebindPasses)
                    {
                        throw SubmissionScheduler.Fatal($"An image binding is stale after it was bound as a null image: image={index}.");
                    }

                    nulled += pass == MaxRebindPasses ? 1 : 0;
                    findAgain(index, pass == MaxRebindPasses);
                    refound = true;
                }

                if (!refound)
                {
                    return nulled;
                }
            }
        }

        private bool NeedsImageRebind(TextureResource binding) => !binding.IsHostMovie &&
            (IsStaleImage(binding.ImageIdentifier, out _) || HoldsMovedStencilPlane(binding));

        // A repeated slot holds its earlier slot's image, so the earlier slot answers for it.
        private bool DistinctImageBindingsAreCurrent(TextureResource[] images, int[]? repeats)
        {
            for (var index = 0; index < images.Length; index++)
                if ((repeats is null || repeats[index] < 0) && NeedsImageRebind(images[index])) return false;
            return true;
        }

        private int RefindStageImages(PreparedStageBindings prepared)
        {
            var program = prepared.Program;
            var info = prepared.Resources.Info;
            var snapshot = prepared.Stage.Resources;
            var images = prepared.Descriptors.Images;
            return RefindStaleBindings(images.Length, index => NeedsImageRebind(images[index]),
                (index, asNull) =>
                {
                    if (_imageCache.TryGetImage(images[index].ImageIdentifier, out var stale))
                    {
                        BindingOf(stale) = default;
                    }

                    images[index] = ResolveImageBinding(info.Images[index], asNull ? NullImageWords : snapshot.Images[index], program, index,
                        snapshot.Samplers);
                    prepared.Memo?.Invalidate();
                });
        }

        // Views for every image after the targets are bound; a stale image is found again first.
        private void BindImages(PreparedStageBindings prepared)
        {
            var program = prepared.Program;
            var info = prepared.Resources.Info;
            var images = prepared.Descriptors.Images;
            var current = DistinctImageBindingsAreCurrent(images, prepared.Repeats);
            if (!current)
            {
                // A slot found again may bind another image than the slot it repeated: every slot is acquired on its own.
                prepared.Repeats = null;
            }

            var nulled = current ? 0 : RefindStageImages(prepared);
            if (nulled != 0 && Interlocked.Increment(ref _nullRebindReports) <= 32)
            {
                Console.Error.WriteLine($"[GPU][WARN] {nulled} image binding(s) of 0x{program.Hash:X16} kept losing their image to another binding over the same memory; they read as null images");
            }

            BindReadWriteAliasesToOneImage(images);
            var repeats = prepared.Repeats;
            for (var index = 0; index < images.Length; index++)
            {
                var binding = images[index];
                if (binding.IsHostMovie)
                {
                    continue;
                }

                if (repeats is not null && repeats[index] is var first and >= 0)
                {
                    // The earlier slot was acquired above with the same image and request.
                    var source = images[first];
                    binding.View = source.View;
                    binding.MipViews = source.MipViews;
                    binding.CachedImage = source.CachedImage;
                    binding.Image = source.Image;
                    continue;
                }

                var resource = info.Images[index];
                var view = binding.Request.View;
                var noted = binding.NotedIn == SegmentSerial;
                if (prepared.Memoized && (noted || !binding.IsStorage) && binding.View.Handle != 0 && binding.CachedImage is { } acquired &&
                    (binding.IsStorage
                        ? binding.Image.Handle == acquired.Backing.Handle.Handle
                        : _worker
                        ? _imageCache.CanReuseAcquiredForSlice(binding.ImageIdentifier, binding.Image.Handle, binding.Request.MetadataAddress)
                        : _imageCache.TryReuseAcquired(binding.ImageIdentifier, binding.Image.Handle, binding.Request.MetadataAddress)))
                {
                    if (_worker)
                    {
                        StopBeforePendingMetadataWrite(binding.Request, acquired, binding.ImageIdentifier);
                        if (!noted || binding.NotedWrites != _mark.ImageWrites) NoteImageUse(binding.ImageIdentifier, acquired, binding.Request);
                        (binding.NotedIn, binding.NotedWrites) = (SegmentSerial, _mark.ImageWrites);
                    }

                    if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref _stageMemoAcquireReuses);
                    continue;
                }

                var image = Image(binding.ImageIdentifier);
                // As in the bindless heap (AcquireHeapImage), the T# of a texture the guest has unloaded is no image until its memory is
                // mapped again: the GPU reads a T# only when a shader samples it.
                if (!binding.IsStorage && _imageCache.AwaitsUnmappedTexels(image))
                {
                    NoteUnreadableBinding();
                    ReportSkippedTexture(program, index, prepared.Stage.Resources.Images[index], "its memory is not mapped");
                    images[index] = binding = ResolveImageBinding(resource, NullImageWords, program, index, prepared.Stage.Resources.Samplers);
                    view = binding.Request.View;
                    image = Image(binding.ImageIdentifier);
                }

                if (binding.IsStorage && image.Description.HasStencil && ViewFormatRules.IsStencilViewFormat(view.Format))
                {
                    image = AcquireStencilStorage(binding, image);
                    binding.Preparation?.Invalidate();
                    binding.ReplaceRequest(binding.Request with { View = view with { LevelCount = 1 } });
                    binding.View = image.GetOrCreateView(binding.Request.View with { Aspect = ImageAspectFlags.ColorBit });
                    binding.MipViews = [];
                }
                else if (binding.IsStorage && image.Description.IsDepth)
                {
                    image = AcquireDepthStorage(binding, image);
                    binding.Preparation?.Invalidate();
                    binding.ReplaceRequest(binding.Request with { View = view with { LevelCount = 1 } });
                    binding.View = image.GetOrCreateView(binding.Request.View);
                    binding.MipViews = resource.MipMode == ImageMipMode.DynamicStorage ? [binding.View] : [];
                }
                else if (resource.MipMode == ImageMipMode.DynamicStorage)
                {
                    if (resource.MipCount == 0 || resource.MipCount != view.LevelCount)
                    {
                        throw SubmissionScheduler.Fatal(
                            $"A storage image's mip count does not match its view: image={index} mips={resource.MipCount} levels={view.LevelCount} hash=0x{program.Hash:X16}.");
                    }

                    var mipViews = new ImageView[resource.MipCount];
                    for (var mip = 0u; mip < resource.MipCount; mip++)
                    {
                        var mipRequest = binding.Request with { View = view with { BaseLevel = view.BaseLevel + mip, LevelCount = 1 } };
                        mipViews[mip] = _worker ? AcquireTextureViewForSlice(binding.ImageIdentifier, in mipRequest) : _imageCache.AcquireTextureView(binding.ImageIdentifier, mipRequest);
                    }

                    binding.MipViews = mipViews;
                    binding.View = mipViews[0];
                }
                else
                {
                    if (binding.IsStorage && view.LevelCount != 1)
                    {
                        binding.ReplaceRequest(binding.Request with { View = view with { LevelCount = 1 } });
                    }

                    binding.View = _worker ? AcquireTextureViewForSlice(binding.ImageIdentifier, in binding.Request) : _imageCache.AcquireTextureView(binding.ImageIdentifier, binding.Request);
                    binding.MipViews = [];
                }

                image.Uses.Storage |= binding.IsStorage;
                image.Uses.Texture |= !binding.IsStorage;
                binding.CachedImage = image;
                binding.Image = image.Backing.Handle;
                if (_worker) (binding.NotedIn, binding.NotedWrites) = (SegmentSerial, _mark.ImageWrites);
            }
        }

        private void DestroyStageBindings(PreparedStageBindings stage)
        {
            foreach (var texture in stage.Textures)
            {
                if (texture is { StagingBuffer.Handle: not 0 })
                {
                    _presenter.RecycleHostBuffer(texture.StagingBuffer, texture.StagingMemory);
                }
            }
        }

        private readonly Stack<PreparedStageBindings> _spareStages = new();

        private PreparedStageBindings RentStage(ShaderStageResources stage, ShaderProgramInfo program)
        {
            var prepared = _spareStages.Count != 0 ? _spareStages.Pop() : new PreparedStageBindings();
            prepared.Reset(stage, program);
            return prepared;
        }

        private void ReturnStageScratch(PreparedStageBindings stage)
        {
            // GPU work references the views and the staging buffers CommitBindings kept, not these CPU descriptions.
            // A preparation that failed halfway leaves empty slots.
            foreach (var texture in stage.Descriptors.Images)
            {
                if (texture is { Pooled: true }) ReturnTextureResource(texture);
            }

            Scratch.Images.Return(stage.Descriptors.Images);
            if (!stage.SharesMemoInputs)
                Scratch.Samplers.Return(stage.Descriptors.Samplers);
            Scratch.Buffers.Return(stage.Descriptors.Buffers);
            if (!stage.SharedSources)
                Scratch.Sources.Return(stage.BufferSources);
            Scratch.ShaderData.Return(stage.ShaderData);
            stage.Descriptors.Images = [];
            stage.Descriptors.Samplers = [];
            stage.Descriptors.Buffers = [];
            stage.BufferSources = [];
            stage.ShaderData = [];
            stage.Reset(default, null!);
            if (_spareStages.Count < 8)
            {
                _spareStages.Push(stage);
            }
        }

        // Pushes one set's descriptors, or writes them to a set from the heap and binds it; nothing when the same layout and
        // descriptors are already bound there.
        private void CommitDescriptorSet(CommandBuffer command, PipelineBindPoint bindPoint, RenderPipelineEntry entry, uint setIndex,
            DescriptorSetLayout setLayout, in DescriptorSetDemand demand, bool push, Span<WriteDescriptorSet> writes)
        {
            if (writes.Length == 0)
            {
                return;
            }

            var layout = entry.Layout;
            if (DescriptorsAlreadyBound(command, bindPoint, layout, writes, setIndex))
            {
                _descriptorsShadowed.Increment();
                return;
            }

            fixed (WriteDescriptorSet* writePointer = writes)
            {
                if (push)
                {
                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                    {
                        _presenter._pushDescriptorApi.CmdPushDescriptorSet(command, bindPoint, layout, setIndex, (uint)writes.Length, writePointer);
                    }

                    ShaderCacheCounters.CountPushSet();
                    return;
                }

                var cache = NativeStateReuse ? _allocatedSets ??= new() : null;
                ReadOnlySpan<ulong> key = _descriptorKeyScratch.AsSpan(0, cache is null ? 0 : _descriptorKeyLength);
                if (cache is not null && cache.TryGet(setLayout.Handle, key, out var previous))
                {
                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                        _vk.CmdBindDescriptorSets(command, bindPoint, layout, setIndex, 1, &previous, 0, null);
                    return;
                }

                DescriptorSet set;
                if (_worker)
                {
                    if (cache is null) key = DescriptorWriter.DescriptorKey(writes, ref _descriptorKeyScratch);
                    set = _sliceDescriptors!.Commit(entry.Id, setLayout, in demand, key, writes);
                }
                else
                {
                    set = _descriptorHeap.Commit(setLayout, in demand);
                    DescriptorHeap.WriteSet(_deviceInfo, set, writes);
                }

                cache?.Remember(setLayout.Handle, key, set);
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdBindDescriptorSets(command, bindPoint, layout, setIndex, 1, &set, 0, null);
                }

                ShaderCacheCounters.CountHeapSet();
            }
        }

        private static DescriptorImageInfo ImageInfo(TextureResource texture, uint element, ShaderProgramInfo program, int index)
        {
            var view = texture.MipViews.Length == 0
                ? (element == 0 ? texture.View : default)
                : (element < (uint)texture.MipViews.Length ? texture.MipViews[element] : default);
            if (view.Handle == 0)
            {
                throw SubmissionScheduler.Fatal($"An image binding has no view for its element: image={index} element={element} hash=0x{program.Hash:X16}.");
            }

            return new DescriptorImageInfo { ImageView = view, ImageLayout = ImageLayout.General };
        }

        // Joins every stage's writes, records the image work and binds the set by push or from the heap.
        public void CommitBindings(PipelineBindPoint bindPoint, in PipelineHandle pipeline, ReadOnlySpan<IPreparedBindings> stages)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DescriptorCommit);
            var preparation = RequirePreparation();
            var entry = RequirePipelineEntry(in pipeline);
            // What a bindless heap read reaches is unknown: an open packed scope ends before it.
            if (_packAfterDraw && entry.UsesBindlessHeap)
            {
                EndRendering();
            }

            var command = BeginBatchedGuestStateCommands();
            _commandBuffer = command;
            var writeCount = 0;
            var bufferCount = 0;
            var imageCount = 0;
            var stagingCount = 0;
            var maxStageImages = 0;
            foreach (var prepared in stages)
            {
                var stage = (PreparedStageBindings)prepared;
                var stageFlag = DescriptorWriter.ShaderStageFlag(StageOf(stage.Program));
                if ((bindPoint == PipelineBindPoint.Graphics && (stageFlag & (ShaderStageFlags.VertexBit | ShaderStageFlags.MeshBitExt | ShaderStageFlags.FragmentBit | ShaderStageFlags.TessellationEvaluationBit)) == 0) ||
                    (bindPoint == PipelineBindPoint.Compute && stageFlag != ShaderStageFlags.ComputeBit))
                {
                    throw SubmissionScheduler.Fatal($"A stage does not belong to the bind point: stage={stage.Program.Stage} bindPoint={bindPoint}.");
                }

                // Indexed loops over the layout's lists: a foreach on IReadOnlyList allocates an enumerator per draw.
                var countedBindings = stage.Layout.Descriptors;
                for (var bindingIndex = 0; bindingIndex < countedBindings.Count; bindingIndex++)
                {
                    var binding = countedBindings[bindingIndex];
                    writeCount++;
                    var count = (int)DescriptorWriter.DescriptorCount(binding);
                    if (ImageDescriptorBinding.ResourceClass(binding.Kind) != ShaderCompiler.Resources.ImageResourceClass.None || binding.Kind == DescriptorBindingKind.Samplers)
                    {
                        imageCount += count;
                    }
                    else
                    {
                        bufferCount += count;
                    }
                }

                maxStageImages = Math.Max(maxStageImages, stage.Textures.Length);
            }

            // All stages that read the same stencil bytes share the shader's working image.
            if (preparation.StencilStorageImages is { } stencilImages)
            {
                foreach (var prepared in stages)
                {
                    foreach (var texture in ((PreparedStageBindings)prepared).Textures)
                    {
                        if (texture.CachedImage is { } attachment && ViewFormatRules.IsStencilViewFormat(texture.Request.View.Format) &&
                            stencilImages.TryGetValue(attachment, out var storage))
                        {
                            texture.Preparation?.Invalidate();
                            texture.CachedImage = storage;
                            texture.Image = storage.Backing.Handle;
                            texture.View = storage.GetOrCreateView(texture.Request.View with { Aspect = ImageAspectFlags.ColorBit });
                            texture.MipViews = [];
                        }
                    }
                }
            }

            // Vulkan consumes these host-side descriptions during the call.
            // Only the resources themselves remain alive until GPU completion.
            // Bound stack use for unusually large descriptor layouts.
            const int StackDescriptorLimit = 128;
            Span<DescriptorBufferInfo> bufferInfos = bufferCount <= StackDescriptorLimit
                ? stackalloc DescriptorBufferInfo[bufferCount] : new DescriptorBufferInfo[bufferCount];
            Span<DescriptorImageInfo> imageInfos = imageCount <= StackDescriptorLimit
                ? stackalloc DescriptorImageInfo[imageCount] : new DescriptorImageInfo[imageCount];
            Span<WriteDescriptorSet> writes = writeCount <= StackDescriptorLimit
                ? stackalloc WriteDescriptorSet[writeCount] : new WriteDescriptorSet[writeCount];
            Span<uint> occurrenceScratch = maxStageImages <= StackDescriptorLimit
                ? stackalloc uint[maxStageImages] : new uint[maxStageImages];
            var pushData = stackalloc uint[(int)PushData.DwordCount];
            var hasPushData = false;
            var bufferIndex = 0;
            var imageIndex = 0;
            var writeIndex = 0;
            var pixelWriteStart = -1;
            var uploadStage = bindPoint == PipelineBindPoint.Compute ? PipelineStageFlags.ComputeShaderBit : PipelineStageFlags.FragmentShaderBit;
            var pack = preparation.FeedbackSnapshots is not { Count: > 0 } && preparation.OverflowBuffers.Count == 0;
            fixed (DescriptorBufferInfo* bufferInfoPointer = bufferInfos)
            fixed (DescriptorImageInfo* imageInfoPointer = imageInfos)
            {
                foreach (var prepared in stages)
                {
                    var stage = (PreparedStageBindings)prepared;
                    var program = stage.Program;
                    var descriptors = stage.Descriptors;
                    var shaderStage = StageOf(program);
                    var stageFlag = DescriptorWriter.ShaderStageFlag(shaderStage);
                    if (descriptors.GlobalDataShare.Buffer.Handle != 0)
                    {
                        // The host and every earlier queue write to the data share complete before the shader reads it.
                        EndRendering(ScopeBreak.GlobalDataShare);
                        command = BeginBatchedGuestCommands();
                        var barrier = GlobalDataShareBarrier.Make(descriptors.GlobalDataShare.Buffer);
                        VulkanSynchronization.PipelineBarrier(_vk,command, GlobalDataShareBarrier.SourceStages, DescriptorWriter.PipelineStageFlag(stageFlag), 0, 0, null, 1, &barrier, 0, null, BarrierSource.GlobalDataShare);
                    }

                    EndPackedScopeBeforeReading(stage.Textures);
                    if (!stage.TexturesKept || !KeepsTextureSet(stage))
                    {
                        TransitionStageTextures(stage.Textures, stage.Repeats);
                    }

                    if (TextureSetSlot(program) is var textureSlot and >= 0)
                    {
                        _committedTextureSets[textureSlot] = stage.Memoized && stage.Memo is { Valid: true } committedMemo ? committedMemo : null;
                    }

                    // Only host movie uploads have staging buffers. Count them while checking for transfers.
                    var beforeUploads = stagingCount;
                    foreach (var texture in stage.Textures)
                    {
                        if (texture.StagingBuffer.Handle != 0) stagingCount++;
                    }

                    if (stagingCount != beforeUploads) EndRendering();

                    if (!_worker)
                    {
                        _presenter.RecordHostMovieUploads(stage.Textures, uploadStage);
                    }

                    if (shaderStage == ShaderStage.Pixel)
                    {
                        pixelWriteStart = writeIndex;
                    }

                    var occurrences = occurrenceScratch[..descriptors.Images.Length];
                    occurrences.Clear();
                    var bindings = stage.Layout.Descriptors;
                    for (var bindingIndex = 0; bindingIndex < bindings.Count; bindingIndex++)
                    {
                        var binding = bindings[bindingIndex];
                        var resources = binding.Resources;
                        var write = new WriteDescriptorSet
                        {
                            SType = StructureType.WriteDescriptorSet,
                            DstBinding = BindingLayout.NativeBindingIndex(shaderStage, binding.Kind),
                            DescriptorType = DescriptorWriter.DescriptorType(binding),
                            DescriptorCount = DescriptorWriter.DescriptorCount(binding),
                        };
                        var bufferStart = bufferIndex;
                        var imageStart = imageIndex;
                        if (ImageDescriptorBinding.ResourceClass(binding.Kind) != ShaderCompiler.Resources.ImageResourceClass.None)
                        {
                            for (var resourceIndex = 0; resourceIndex < resources.Count; resourceIndex++)
                            {
                                var resource = resources[resourceIndex];
                                imageInfos[imageIndex++] = ImageInfo(descriptors.Images[(int)resource], occurrences[(int)resource]++, program, (int)resource);
                            }
                        }
                        else
                        {
                            switch (binding.Kind)
                            {
                                case DescriptorBindingKind.Buffers:
                                    for (var resourceIndex = 0; resourceIndex < resources.Count; resourceIndex++)
                                    {
                                        var resource = resources[resourceIndex];
                                        var view = descriptors.Buffers[(int)resource];
                                        if (view.Buffer.Handle == 0 && (view.Range != Vk.WholeSize || !_presenter._nullDescriptorEnabled))
                                        {
                                            throw SubmissionScheduler.Fatal($"A storage buffer binding has no buffer: buffer={resource} hash=0x{program.Hash:X16}.");
                                        }

                                        bufferInfos[bufferIndex++] = new DescriptorBufferInfo { Buffer = view.Buffer, Offset = view.Offset, Range = view.Range };
                                    }

                                    break;
                                case DescriptorBindingKind.ImageAtomicLocks:
                                case DescriptorBindingKind.StoredPages:
                                {
                                    var fixedBuffer = binding.Kind == DescriptorBindingKind.StoredPages ? _bufferCache.StoredPages : _bufferCache.ImageAtomicLocks;
                                    bufferInfos[bufferIndex++] = new DescriptorBufferInfo(fixedBuffer.Handle, 0, fixedBuffer.Size);
                                    break;
                                }
                                case DescriptorBindingKind.MipStatistics:
                                    bufferInfos[bufferIndex++] = _presenter.MipStatisticsDescriptor();
                                    break;
                                case DescriptorBindingKind.CallMarks:
                                    bufferInfos[bufferIndex++] = _presenter.CallMarksDescriptor();
                                    break;
                                case DescriptorBindingKind.DeviceAddressFallback:
                                {
                                    var fallback = _worker && !_bufferCache.HasDeviceAddressFallback
                                        ? throw Serial("device address fallback", resumable: true)
                                        : _bufferCache.DeviceAddressFallbackBuffer;
                                    bufferInfos[bufferIndex++] = new DescriptorBufferInfo { Buffer = fallback.Handle, Offset = 0, Range = fallback.Size };
                                    break;
                                }
                                case DescriptorBindingKind.LocalDataShareSpill:
                                {
                                    // Reserved for this dispatch before its bindings (ReserveLocalDataShareSpill).
                                    var slots = _bufferCache.LocalDataShareSpill ??
                                        throw SubmissionScheduler.Fatal($"The LDS slots were not reserved: hash=0x{program.Hash:X16}.");
                                    bufferInfos[bufferIndex++] = new DescriptorBufferInfo { Buffer = slots.Handle, Offset = 0, Range = slots.Size };
                                    break;
                                }
                                case DescriptorBindingKind.DeviceAddressPageTable:
                                case DescriptorBindingKind.FaultBuffer:
                                {
                                    var shared = binding.Kind == DescriptorBindingKind.DeviceAddressPageTable ? _bufferCache.BdaPageTableBuffer : _bufferCache.FaultBuffer;
                                    bufferInfos[bufferIndex++] = new DescriptorBufferInfo { Buffer = shared.Handle, Offset = 0, Range = shared.Size };
                                    break;
                                }

                                case DescriptorBindingKind.FlattenedResourceTable:
                                case DescriptorBindingKind.ShaderData:
                                case DescriptorBindingKind.GlobalDataShare:
                                case DescriptorBindingKind.CallRecords:
                                {
                                    var view = binding.Kind switch
                                    {
                                        DescriptorBindingKind.FlattenedResourceTable => descriptors.FlattenedTable,
                                        DescriptorBindingKind.ShaderData => descriptors.ShaderData,
                                        DescriptorBindingKind.CallRecords => descriptors.CallRecords,
                                        _ => descriptors.GlobalDataShare,
                                    };
                                    if (view.Buffer.Handle == 0)
                                    {
                                        throw SubmissionScheduler.Fatal($"A shared buffer binding has no buffer: kind={binding.Kind} hash=0x{program.Hash:X16}.");
                                    }

                                    bufferInfos[bufferIndex++] = new DescriptorBufferInfo { Buffer = view.Buffer, Offset = view.Offset, Range = view.Range };
                                    break;
                                }

                                case DescriptorBindingKind.Samplers:
                                    for (var resourceIndex = 0; resourceIndex < resources.Count; resourceIndex++)
                                    {
                                        var resource = resources[resourceIndex];
                                        var sampler = descriptors.Samplers[(int)resource];
                                        if (sampler.Handle == 0)
                                        {
                                            throw SubmissionScheduler.Fatal($"A sampler binding has no sampler: sampler={resource} hash=0x{program.Hash:X16}.");
                                        }

                                        imageInfos[imageIndex++] = new DescriptorImageInfo { Sampler = sampler, ImageLayout = ImageLayout.Undefined };
                                    }

                                    break;
                                default:
                                    throw SubmissionScheduler.Fatal($"The descriptor binding kind is invalid: kind={binding.Kind}.");
                            }
                        }

                        if (bufferIndex != bufferStart)
                        {
                            write.PBufferInfo = bufferInfoPointer + bufferStart;
                        }

                        if (imageIndex != imageStart)
                        {
                            write.PImageInfo = imageInfoPointer + imageStart;
                        }

                        writes[writeIndex++] = write;
                    }

                    for (var index = 0; index < descriptors.Images.Length; index++)
                    {
                        var resources = stage.Resources.Info;
                        var canonical = resources.GetCanonicalImageBinding((uint)index);
                        if (canonical >= descriptors.Images.Length || resources.GetCanonicalImageBinding(canonical) != canonical)
                        {
                            throw SubmissionScheduler.Fatal($"An image alias has no canonical binding: image={index} canonical={canonical} hash=0x{program.Hash:X16}.");
                        }

                        var expected = canonical == index
                            ? Math.Max(1u, (uint)descriptors.Images[index].MipViews.Length)
                            : 0u;
                        if (occurrences[index] != expected)
                        {
                            throw SubmissionScheduler.Fatal($"An image is bound a different number of times than its views: image={index} occurrences={occurrences[index]} views={expected} hash=0x{program.Hash:X16}.");
                        }
                    }

                    if (stage.ShaderData.Length != stage.Layout.ShaderDataDwordCount)
                    {
                        throw SubmissionScheduler.Fatal($"The shader data does not match the layout: dwords={stage.ShaderData.Length} layout={stage.Layout.ShaderDataDwordCount} hash=0x{program.Hash:X16}.");
                    }

                    if (stage.Layout.UsesPushData)
                    {
                        for (var index = 0; index < stage.ShaderData.Length; index++)
                        {
                            pushData[stage.Layout.PushDataStartDword + index] = stage.ShaderData[index];
                        }

                        hasPushData = true;
                    }
                }

                var replayPushStages = default(ShaderStageFlags);
                if (hasPushData)
                {
                    var pushStages = bindPoint != PipelineBindPoint.Graphics
                        ? ShaderStageFlags.ComputeBit
                        : entry.LinkedFromLibraries
                            ? _presenter.LibraryPushStages
                            : (entry.Description?.VertexStage.Stage == ShaderStageKind.Mesh
                                ? ShaderStageFlags.MeshBitExt : ShaderStageFlags.VertexBit) |
                              ShaderStageFlags.FragmentBit |
                              (entry.Description?.Tessellation is null
                                  ? 0 : ShaderStageFlags.TessellationControlBit | ShaderStageFlags.TessellationEvaluationBit);
                    PushConstantsShadowed(command, entry.Layout, pushStages, pushData);
                    replayPushStages = pushStages;
                }

                CaptureDrawReplay(bindPoint, entry, stages, pushData, hasPushData, replayPushStages);
                CaptureDispatchReplay(bindPoint, entry, stages, pushData, hasPushData);

                // A pipeline linked from libraries binds set 0 (vertex), the heap (set 1), then set 2 (pixel): binding a set
                // with another layout disturbs the sets above it.
                var vertexWrites = entry.LinkedFromLibraries && pixelWriteStart >= 0 ? pixelWriteStart : writeIndex;
                CommitDescriptorSet(command, bindPoint, entry, 0, entry.SetLayout, in entry.Demand, entry.UsesPushDescriptors,
                    writes[..vertexWrites]);
                if (entry.UsesBindlessHeap)
                {
                    NoteSetBinding(command, bindPoint, entry.Layout);
                    _presenter.BindBindlessHeap(command, bindPoint, entry.Layout);
                }

                if (vertexWrites != writeIndex)
                {
                    CommitDescriptorSet(command, bindPoint, entry, Presenter.PixelDescriptorSet, entry.PixelSetLayout, in entry.PixelDemand,
                        push: false, writes[vertexWrites..writeIndex]);
                }

                if (_directCapture is not null && bindPoint == PipelineBindPoint.Graphics && preparation.DepthStorageImages is null)
                {
                    CaptureDirectRecipe(entry, stages, writes[..writeIndex], vertexWrites, pushData, hasPushData, replayPushStages);
                }
            }

            var spare = _worker ? null : _presenter._spareSubmissionResources ??= new Stack<SubmissionUploadResources>();
            var batch = _worker ? Requests.Resources : _presenter._batchResources;
            var uploads = SubmissionUploadResources.BeginPacket(batch, spare,
                bindPoint == PipelineBindPoint.Compute ? "SharpEmu dispatch" : "SharpEmu draw", stagingCount, pack, _worker);
            if (uploads.Packed)
            {
                // Recording the stage textures above can add depth feedback snapshots and overflow buffers after `pack`
                // was decided; they retire with the packet like an unpacked draw's, or each snapshot image leaks.
                if (preparation.FeedbackSnapshots is { Count: > 0 } snapshots)
                {
                    uploads.FeedbackSnapshots = [.. uploads.FeedbackSnapshots, .. snapshots];
                }

                if (preparation.OverflowBuffers.Count > 0)
                {
                    uploads.OverflowBuffers = [.. uploads.OverflowBuffers ?? [], .. preparation.OverflowBuffers];
                }
            }
            else
            {
                uploads.Textures = stagingCount == 0 ? [] : System.Buffers.ArrayPool<TextureResource>.Shared.Rent(stagingCount);
                uploads.FeedbackSnapshots = preparation.FeedbackSnapshots?.ToArray() ?? [];
                uploads.OverflowBuffers = preparation.OverflowBuffers.Count == 0 ? null : preparation.OverflowBuffers.ToArray();
            }

            if (stagingCount != 0)
            {
                foreach (var prepared in stages) uploads.Retire(((PreparedStageBindings)prepared).Textures);
            }

            preparation.OverflowBuffers.Clear();
            preparation.Committed = true;
            if (RenderTrace.Enabled && RenderTrace.Pipeline())
            {
                RenderTrace.Write($"Bindings committed bindPoint={bindPoint} pipeline={pipeline.Pipeline} writes={writeIndex} push={entry.UsesPushDescriptors} pushData={hasPushData}");
            }
        }
    }
}
