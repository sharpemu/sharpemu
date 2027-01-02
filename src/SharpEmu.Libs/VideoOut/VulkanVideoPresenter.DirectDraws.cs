// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;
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
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    internal static string TakeDirectReport() => "[PERF][DIRECT] " + DirectDrawTally.TakeReport() + RecordingHost.TakeDirectMisses();

    private sealed partial class RecordingHost
    {
        private sealed class DirectRecipeStage(DirectStage stage, PreparedStageBindings prepared)
        {
            internal readonly DirectStage Source = stage;
            internal readonly BindingLayout Layout = prepared.Layout;
            internal int Buffers = -1, Flattened = -1, ShaderData = -1;
            internal bool BindsBuffers => Buffers >= 0 || Flattened >= 0;
            internal bool Patched => BindsBuffers || ShaderData >= 0;
            internal readonly ShaderProgramInfo Program = prepared.Program;
            internal readonly TextureResource[] Textures = DirectRecipe.CopyTextures(prepared.Textures);
            internal readonly int[]? Repeats = prepared.Repeats?.AsSpan(0, prepared.Textures.Length).ToArray();
            internal readonly bool[] Formatted = Array.ConvertAll(prepared.Program.Buffers, static buffer => buffer.Formatted);
            internal readonly uint[] ConstantReach = Array.ConvertAll(prepared.Program.Buffers, static buffer => buffer.ConstantReach);
            internal readonly int WordOffset = stage.WordOffset;
            internal readonly int BufferCount = stage.Table.BufferCount;
            internal readonly int TableDword = prepared.Layout.UsesTableBlock ? (int)prepared.Layout.TableBlockDword : -1;
            internal readonly int FlattenedSource = stage.WordOffset + stage.Table.DescriptorWords;
            internal readonly int FlattenedTarget = (int)prepared.Layout.TableFlattenedDword;
            internal readonly int FlattenedWords = prepared.Layout.UsesFlattenedTable ? stage.Table.TableWords : 0;
            internal readonly (int Data, int Word)[] UserData = MapUserData(stage, prepared);
            internal readonly uint[] Data = prepared.Layout.UsesPushData ? [] : prepared.ShaderData.AsSpan(0, (int)prepared.Layout.ShaderDataDwordCount).ToArray();

            internal uint DataBytes => (uint)Data.Length * sizeof(uint);
            internal uint BlockBytes => (uint)(FlattenedTarget + FlattenedWords) * sizeof(uint);

            internal void MapWrites(int first)
            {
                foreach (var binding in Layout.Descriptors)
                {
                    if (binding.Kind == DescriptorBindingKind.Buffers) Buffers = first;
                    if (binding.Kind == DescriptorBindingKind.FlattenedResourceTable) Flattened = first;
                    if (binding.Kind == DescriptorBindingKind.ShaderData) ShaderData = first;
                    first++;
                }
            }

            private static (int, int)[] MapUserData(DirectStage stage, PreparedStageBindings prepared)
            {
                var registers = prepared.Layout.UserDataRegisters;
                var map = new (int, int)[registers.Count + stage.ClipPlaneWords + (stage.QuadCoverageWord < 0 ? 0 : 1)];
                for (var index = 0; index < registers.Count; index++)
                {
                    map[index] = (index, stage.UserDataOffset + (int)(registers[index] - prepared.Program.UserDataBase));
                }

                for (var index = 0; index < stage.ClipPlaneWords; index++)
                    map[registers.Count + index] = ((int)prepared.Layout.PositionClipPlanesDword + index, stage.ClipPlaneOffset + index);

                if (stage.QuadCoverageWord >= 0) map[^1] = ((int)prepared.Layout.QuadCoverageDword, stage.QuadCoverageWord);
                return map;
            }
        }

        // Workers inherit formats and sample counts. Only the primary command buffer supplies views.
        // Recipes that follow one another share a scope, so it does not change once it is made.
        private sealed class DirectScope
        {
            internal int Id;
            internal RenderingState Rendering;
        }

        private sealed class DirectRecipe
        {
            internal static readonly DirectRecipe Refused = new();

            internal readonly uint[] Push = new uint[PushData.DwordCount];
            internal RenderPipelineEntry Entry = null!;
            internal ShaderStageFlags PushStages;
            internal bool HasPush;
            internal bool Stores;
            internal bool Indexed;
            internal IndirectMeshDrawRequest? Mesh;
            internal bool ReadsAddresses;
            internal ResolvedDraw? ColorMetadata;
            internal int TextureCount;
            internal DirectScope? Replacement;
            internal int CurrentTargets => Replacement?.Id ?? Targets;
            internal ref readonly RenderingState CurrentRendering => ref (Replacement is { } scope ? ref scope.Rendering : ref Rendering);
            internal Pipeline Pipeline => Entry.RectangleList ? Entry.RectangleVariant : Entry.Pipeline;
            internal IndexType IndexType;
            internal int VertexStreams;
            internal int StreamWords;
            internal DirectRecipeStage Vertex = null!;
            internal DirectRecipeStage? Pixel;
            internal byte[] Descriptors = [];
            internal WriteDescriptorSet* Writes;
            internal int VertexWrites;
            internal int PixelWrites;
            internal int VertexSet;
            internal int PixelSet;
            private int VertexData => Vertex.ShaderData;
            private int PixelData => Pixel?.ShaderData ?? -1;
            internal bool VertexSetHasData;
            internal bool PixelSetHasData;
            internal GuestImageCache.RememberedTexture[] Remembered = [];
            internal ulong Generation;
            internal bool SharesMemory;
            internal CachedImage? Written;
            internal CachedImage[] ColorImages = [];
            internal bool Plain = true;
            internal CachedImage[] Images = [];
            internal int[] ImageBackings = [];
            internal bool[] ImageStores = [];
            internal (ResourceSlotIdentifier Image, ImageRequest Request)[] ColorClears = [];
            internal bool VertexImagesOnly;
            internal bool PixelImagesOnly;
            internal long ImageWrites;
            internal ImageAspectFlags SampledDepth;
            internal long DepthWrites;
            internal CachedImage? DepthImage;
            internal DepthTargetUse DepthUse;
            internal ImageAspectFlags DepthWritten => DepthUse.Writes;
            internal DepthAttachmentState Depth;
            internal RenderingState Rendering;
            internal DynamicDrawState DynamicState;
            internal int Targets;
            // RenderRecorder.TargetNames: they stay when the cache makes the images of the targets anew.
            internal DirectKey[] TargetNames = [];
            internal int Dynamic;
            internal long ImageEpoch;
            internal KeptDescriptorSet? VertexKept;
            internal KeptDescriptorSet? PixelKept;
            internal StrandHole Unstrandable;
            internal StencilCopy? StencilCopy;
            internal uint StencilReadBits;
            internal uint StencilWriteBits;
            internal IShaderFrontend? Frontend;
            internal uint[][] PreparedTextures = [];

            internal bool HasData => VertexSetHasData || PixelSetHasData;
            internal bool KeepsVertexSet => VertexWrites != 0 && !VertexSetHasData && !Entry.UsesPushDescriptors;
            internal bool KeepsPixelSet => PixelWrites != 0 && !PixelSetHasData;

            internal bool Samples(CachedImage[] images)
            {
                foreach (var image in images)
                    if (Array.IndexOf(Images, image) >= 0) return true;
                return false;
            }

            // Whether a texture of the draw is this target or lies in its memory.
            internal bool ReadsTarget(CachedImage target)
            {
                var data = target.Description.Data;
                foreach (var image in Images)
                    if (ReferenceEquals(image, target) || (image.Description.Data.Size != 0 && image.Overlaps(data.Address, data.Size))) return true;
                return false;
            }

            internal static TextureResource[] CopyTextures(TextureResource[] source)
            {
                var copies = new TextureResource[source.Length];
                for (var index = 0; index < copies.Length; index++)
                {
                    var texture = source[index];
                    copies[index] = new TextureResource();
                    copies[index].CopyBindingFrom(texture);
                    copies[index].CachedImage = texture.CachedImage;
                    copies[index].Image = texture.Image;
                    copies[index].View = texture.View;
                    copies[index].MipViews = texture.MipViews;
                    copies[index].StencilCopy = texture.StencilCopy;
                }

                return copies;
            }

            internal void CopyWrites(ReadOnlySpan<WriteDescriptorSet> writes, int vertexWrites)
            {
                var buffers = 0;
                var images = 0;
                foreach (ref readonly var write in writes)
                {
                    if (write.PBufferInfo != null) buffers += (int)write.DescriptorCount;
                    if (write.PImageInfo != null) images += (int)write.DescriptorCount;
                }

                var writeBytes = writes.Length * sizeof(WriteDescriptorSet);
                Descriptors = GC.AllocateArray<byte>(writeBytes + buffers * sizeof(DescriptorBufferInfo) + images * sizeof(DescriptorImageInfo) + 64, pinned: true);
                Writes = (WriteDescriptorSet*)(((ulong)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(Descriptors)) + 15) & ~15ul);
                writes.CopyTo(new Span<WriteDescriptorSet>(Writes, writes.Length));
                var bufferInfo = (DescriptorBufferInfo*)((byte*)Writes + writeBytes);
                var imageInfo = (DescriptorImageInfo*)(bufferInfo + buffers);
                for (var index = 0; index < writes.Length; index++)
                {
                    ref var write = ref Writes[index];
                    if (write.PBufferInfo != null)
                    {
                        new ReadOnlySpan<DescriptorBufferInfo>(write.PBufferInfo, (int)write.DescriptorCount).CopyTo(new Span<DescriptorBufferInfo>(bufferInfo, (int)write.DescriptorCount));
                        write.PBufferInfo = bufferInfo;
                        bufferInfo += write.DescriptorCount;
                    }

                    if (write.PImageInfo != null)
                    {
                        new ReadOnlySpan<DescriptorImageInfo>(write.PImageInfo, (int)write.DescriptorCount).CopyTo(new Span<DescriptorImageInfo>(imageInfo, (int)write.DescriptorCount));
                        write.PImageInfo = imageInfo;
                        imageInfo += write.DescriptorCount;
                    }
                }

                VertexWrites = vertexWrites;
                PixelWrites = writes.Length - vertexWrites;
                Vertex.MapWrites(0);
                Pixel?.MapWrites(Vertex.Layout.Descriptors.Count);
                VertexSetHasData = (uint)VertexData < (uint)vertexWrites || (uint)PixelData < (uint)vertexWrites;
                PixelSetHasData = VertexData >= vertexWrites || PixelData >= vertexWrites;
            }

            internal int CopySet(bool pixel, WriteDescriptorSet* writes, DescriptorBufferInfo* data)
            {
                var first = pixel ? VertexWrites : 0;
                var count = pixel ? PixelWrites : VertexWrites;
                new ReadOnlySpan<WriteDescriptorSet>(Writes + first, count).CopyTo(new Span<WriteDescriptorSet>(writes, count));
                if ((uint)(VertexData - first) < (uint)count) writes[VertexData - first].PBufferInfo = data;
                if ((uint)(PixelData - first) < (uint)count) writes[PixelData - first].PBufferInfo = data + 1;
                return count;
            }
        }
    }

    private sealed partial class Presenter
    {
        public int RecordDirect(DirectBatch batch, int index, int end, RenderRecorder recorder) => Recording.RecordDirect(batch, index, end, recorder);

        public void BeginDirectCapture(DirectVariant variant) => Recording.BeginDirectCapture(variant);

        public void EndDirectCapture() => Recording.EndDirectCapture();
    }

    private sealed partial class RecordingHost
    {
        private const int DirectBufferBits = 16;
        private const int DirectBlockBits = 12;
        private const int DirectIndexBits = 15;
        private const int DirectRangeShift = 22;
        private const uint DirectChunkBytes = 64 * 1024;
        private const int DirectAttempts = 8;
        private const int DirectCaptures = 256;
        private const int DirectArgumentRecords = 64;
        private const int DirectGranuleShift = 16;
        private const int DirectGranuleBits = 12;

        // DirectBuffer.Held of a range with images over it, by how its shader reads it (HoldsUnderImages).
        private const uint HeldUnderImages = 2;
        private const uint HeldFormattedUnderImages = 3;

        [StructLayout(LayoutKind.Sequential, Size = 64)]
        private struct DirectBuffer
        {
            public Vector128<uint> Key;
            public Vector128<uint> Record;
            public ulong Address;
            public ulong Size;
            public long Epoch;
            public uint Held;
        }

        private struct DirectData
        {
            public uint* Words;
            public DescriptorBufferInfo Info;
        }

        private struct DirectProof
        {
            public long Stamp;
            public long CpuEpoch;
            public long Spans;
            public ulong Tick;
            public ResourceSlotIdentifier Owner;
        }

        private struct DirectRange
        {
            public ulong Begin;
            public ulong End;
            public long Epoch;
            public GpuBuffer? Buffer;
            public DirectProof Proof;
        }

        // The part of a buffer in one granule of guest memory, or none if something in it has to be done before a read. It holds for one buffer epoch.
        private struct DirectGranule
        {
            public ulong Index;
            public long Epoch;
            public ulong Begin;
            public ulong End;
            public GpuBuffer? Buffer;
        }

        private struct DirectEpochs
        {
            public long Observations;
            public ulong Tick;
            public long Registrations;
            public long Publications;
            public long Spans;
            public ulong Lookups;
            public long Metadata;
            public long Writes;
        }

        private enum DirectMiss
        {
            Recipe,
            Refused,
            Targets,
            Images,
            Views,
            Unreadable,
            Sparse,
            Footprint,
            Table,
            Constants,
            Arguments,
            Unstable,
            Pipeline,
            Mode,
            Count,
        }

        private static readonly ThreadCounter[] _directMisses = NewThreadCounters((int)DirectMiss.Count);
        private readonly Dictionary<RenderingState, int> _directTargetIds = new();
        private readonly Dictionary<long, bool> _directCoverage = new();
        private readonly Dictionary<DynamicDrawState, int> _directDynamicIds = new();
        private readonly Dictionary<DirectKey, int> _directSetIds = new();
        private int _directNextId;
        private DirectBuffer* _directBuffers;
        private DirectProof[] _directProofs = [];
        private DirectRange[] _directBlocks = [];
        private DirectRange[] _directIndices = [];
        private DirectGranule[] _directGranules = [];
        private uint* _directPush;
        private DirectEpochs _directEpochs;
        private long _directEpochSerial = 2;
        private long _directBufferEpoch = 1;
        private long _directTransientEpoch = 2;
        private readonly PlacedStores _directStores = new();
        // Changes with every direct group, target acquisition and image validation.
        private ulong _directImageUses;
        private long _directImageEpoch = 1;
        private long _depthAspectWrites;
        private long _stencilAspectWrites;
        private KeptDescriptorSets? _directSets;
        private RenderRecorder? _directRecorder;
        private RenderingState _directRendering;
        private bool _directCommandValid;
        private ulong _directPipeline;
        private DrawScopeToken _directScope;
        private long _directImageMarks;
        private long _directImageState;
        private long _directPreparedVersion;
        private IShaderFrontend? _directFrontend;
        private bool _directSlow;
        private bool _directUploads;
        private long _directTargetsScope = -1;
        private int _directTargets;
        // The last recipe whose targets were those of an open scope.
        private DirectRecipe? _directTargetsRecipe;
        // What the draws of the open scope do to its depth target. It was acquired for that much.
        private DepthTargetUse _scopeDepthUse;
        private DirectVariant? _directCapture;
        private DirectVariant? _directCaptured;
        private DirectRecipe? _directCapturing;
        private DirectRecipe? _directBound;
        private DirectRecipe? _directLast;
        private CommandBuffer _directCommand;
        private PipelineLayout _directLayout;
        private int _directVertexSet;
        private int _directPixelSet;
        private int _directDynamic;
        private GpuRingBuffer? _directRing;
        private byte* _directChunk;
        private ulong _directChunkAddress;
        private uint _directChunkUsed;
        private uint _directChunkSize;
        private ulong _directChunkTick;
        private uint* _directArguments;
        private readonly BufferBinding[] _directStreams = new BufferBinding[DirectVertexInput.MaximumAttributes];

        internal void DisposeDirect()
        {
            _directSets?.Dispose();
            _directSets = null;
            DirectDraws.Forget();
            NativeMemory.AlignedFree(_directBuffers);
            NativeMemory.AlignedFree(_directPush);
            NativeMemory.AlignedFree(_directArguments);
            _directBuffers = null;
            _directPush = null;
            _directArguments = null;
        }

        private KeptDescriptorSet FindDirectSet(DirectRecipe recipe, bool pixel)
        {
            var sets = _directSets ??= new KeptDescriptorSets(_deviceInfo, _scheduler);
            var entry = recipe.Entry;
            if (pixel)
            {
                var found = sets.Find(recipe.PixelSet, recipe.PixelImagesOnly, entry.PixelSetLayout, in entry.PixelDemand, recipe.Writes + recipe.VertexWrites, recipe.PixelWrites);
                Volatile.Write(ref recipe.PixelKept, found);
                return found;
            }

            var vertex = sets.Find(recipe.VertexSet, recipe.VertexImagesOnly, entry.SetLayout, in entry.Demand, recipe.Writes, recipe.VertexWrites);
            Volatile.Write(ref recipe.VertexKept, vertex);
            return vertex;
        }

        internal static string TakeDirectMisses() =>
            " misses=" + TakeReasons(Enum.GetNames<DirectMiss>(), _directMisses) + " strand_holes=" + TakeReasons(Enum.GetNames<StrandHole>(), _strandHoles) +
            " strand_misses=" + TakeReasons(Enum.GetNames<StrandMiss>(), _strandMisses);

        private static string TakeReasons(string[] names, ThreadCounter[] counters)
        {
            var reasons = new List<string>();
            for (var index = 0; index < counters.Length; index++)
            {
                if (counters[index].Take() is var count && count != 0) reasons.Add(FormattableString.Invariant($"{names[index]}:{count}"));
            }

            return string.Join(",", reasons);
        }

        private bool MissDirect(DirectMiss reason)
        {
            _directMisses[(int)reason].Increment();
            return false;
        }

        private int DirectId<T>(Dictionary<T, int> ids, T key) where T : notnull
        {
            if (ids.Count > 1 << 16) ids.Clear();
            ref var id = ref CollectionsMarshal.GetValueRefOrAddDefault(ids, key, out var known);
            if (!known) id = ++_directNextId;
            return id;
        }

        private static RenderingState WithoutClears(in RenderingState state, bool keepWords)
        {
            var kept = state;
            for (var index = 0; index < kept.ColorAttachmentCount; index++)
            {
                kept.ColorAttachments[index] = WithoutClear(kept.ColorAttachments[index], keepWords);
            }

            kept.DepthStencilAttachment = WithoutClear(kept.DepthStencilAttachment, keepWords);
            return kept;
        }

        private static RenderingAttachment WithoutClear(in RenderingAttachment attachment, bool keepWords)
        {
            var kept = attachment with { IsClear = false, DepthClear = false, StencilClear = false };
            return keepWords ? kept : kept with { ClearWord0 = 0, ClearWord1 = 0, ClearWord2 = 0, ClearWord3 = 0 };
        }

        private int OpenDirectTargets()
        {
            if (_directTargetsScope != _renderingScopesBegun)
            {
                _directTargets = DirectId(_directTargetIds, WithoutClears(in _renderingState, keepWords: false));
                _directTargetsScope = _renderingScopesBegun;
            }

            return _directTargets;
        }

        internal void NoteDirectStore(ulong address, ulong size)
        {
            if (size == 0) return;
            _directStores.EnterFrame(_presenter.FlipsRecorded);
            var fresh = _directStores.Note(address, size);
            if (DirectImagesOver(address, size)) _directImageEpoch++;
            else if (!fresh) return;
            RenewDirectEpochs();
        }

        private void RenewDirectEpochs()
        {
            _directBufferEpoch = ++_directEpochSerial;
            _directTransientEpoch = ++_directEpochSerial;
        }

        private long DirectEpochOver(ulong address, ulong size, long epoch) => _directStores.Reach(address, size) ? 0 : epoch;

        private void RefreshDirectEpochs()
        {
            _directSlow = false;
            _directStores.EnterFrame(_presenter.FlipsRecorded);
            var now = new DirectEpochs
            {
                Observations = _presenter.UnplacedObservations,
                Tick = _scheduler.CurrentTick,
                Registrations = _bufferCache.RegistrationSerial,
                Publications = _presenter.UnplacedPublicationOrdinal,
                Spans = GuestGpuMemoryHook.Current?.SpanVersion ?? 0,
                Lookups = _imageCache.LookupGeneration,
                Metadata = _imageCache.MetadataGeneration,
                Writes = _bufferCache.WrittenRangeMarks,
            };
            var scope = DrawScope;
            var marks = CachedImage.BufferModificationMarks;
            var state = _imageCache.StateEpoch;
            var prepared = _directFrontend?.PreparedTextureVersion ?? 0;
            ref var last = ref _directEpochs;
            if (scope != _directScope || now.Observations != last.Observations || now.Lookups != last.Lookups || marks != _directImageMarks || state != _directImageState ||
                prepared != _directPreparedVersion || (_directFrontend is not null && now.Writes != last.Writes))
            {
                _directPreparedVersion = prepared;
                _directScope = scope;
                _directImageMarks = marks;
                _directImageState = state;
                _directImageEpoch++;
            }

            if (now.Observations != last.Observations || now.Tick != last.Tick || now.Registrations != last.Registrations || now.Publications != last.Publications ||
                now.Spans != last.Spans || now.Lookups != last.Lookups || now.Metadata != last.Metadata)
            {
                last = now;
                RenewDirectEpochs();
            }
            else if (now.Writes != last.Writes)
            {
                last.Writes = now.Writes;
                _directTransientEpoch = ++_directEpochSerial;
            }
        }

        internal void BeginDirectCapture(DirectVariant variant)
        {
            _directCaptured = null;
            _directCapturing = null;
            _directCapture = variant.Recipe is null ? variant : null;
        }

        private void RefuseDirect(DirectVariant variant, string reason, bool always)
        {
            DirectDrawTally.NoteRefusal("recipe_" + reason);
            if (!always && ++variant.FailedCaptures < DirectCaptures) return;
            variant.Recipe = DirectRecipe.Refused;
            variant.Refused = true;
        }

        private void CaptureDirectRecipe(RenderPipelineEntry entry, ReadOnlySpan<IPreparedBindings> stages, ReadOnlySpan<WriteDescriptorSet> writes, int vertexWrites,
            uint* pushData, bool hasPushData, ShaderStageFlags pushStages)
        {
            var variant = _directCapture!;
            _directCapture = null;
            var template = variant.Template;
            var state = variant.State;
            if ((template.Emission.IndirectArgumentsAddress != 0 && template.State.Programs.MeshInput is { Geometry.TaskLaunched: false } launch &&
                (!GuardsIndirectArguments || launch.Geometry.InputPrimitiveCountPerWorkgroup is 0 or > IndirectMeshDrawRequest.MaximumIndexCapacity)) ||
                (entry.RectangleList && !CanDrawNativeRectangles) || entry.Description is { Tessellation: not null } ||
                template.WriteStages != PipelineStageFlags.None || template.PrimitiveType == GuestPrimitiveType.QuadListLegacy ||
                (template.PrimitiveType == GuestPrimitiveType.RectangleListLegacy && (!entry.RectangleList || template.Emission.Indexed)))
            {
                RefuseDirect(variant, "pipeline", always: true);
                return;
            }

            if (_preparation is not { StencilStorageImages: null } preparation || preparation.FeedbackSnapshots is { Count: > 0 } || preparation.OverflowBuffers.Count != 0 ||
                _preparationBoundUnreadable || _depthClearRecordedSeparately || stages.Length != (state.Pixel is null ? 1 : 2))
            {
                RefuseDirect(variant, "preparation", always: false);
                return;
            }

            if (_hasBoundDepth && (_boundDepth.Target.State.DepthClearEnabled || _boundDepth.Target.State.StencilClearEnabled))
            {
                RefuseDirect(variant, "depth_clear", always: true);
                return;
            }

            var depthImage = _hasBoundDepth ? Image(_boundDepth.Image) : null;
            var recipe = new DirectRecipe
            {
                Entry = entry,
                HasPush = hasPushData,
                PushStages = pushStages,
                Stores = template.WritesGuestMemory,
                Indexed = template.Emission.Indexed,
                IndexType = template.Index.Type,
                VertexStreams = variant.VertexStreams,
                StreamWords = state.VertexInput?.StreamOffset ?? 0,
                Generation = _imageCache.LookupGeneration,
            };
            if (template.State.Programs.MeshInput is { } mesh)
            {
                recipe.Mesh = IndirectMeshDrawRequest.ForAutomaticDraw(0, template.Topology == PrimitiveTopology.PointList,
                    mesh.Geometry.InputPrimitiveCountPerWorkgroup, mesh.Execution) with
                {
                    TaskLaunched = mesh.Geometry.TaskLaunched,
                    PackInstances = MeshInstancePacking.Enabled && template.Topology is PrimitiveTopology.PointList or PrimitiveTopology.TriangleList,
                };
            }

            var remembered = new List<GuestImageCache.RememberedTexture>();
            var images = new List<CachedImage>();
            var stores = new HashSet<CachedImage>();
            var clears = new List<(ResourceSlotIdentifier, ImageRequest)>();
            var preparedTextures = new List<uint[]>();
            foreach (var prepared in stages)
            {
                var stage = (PreparedStageBindings)prepared;
                if (stage.Program.Frontend is { RequiresOrderedImagePreparation: true } frontend)
                {
                    var resources = StageOf(stage.Program) == ShaderStage.Pixel ? template.State.Programs.PixelInput.Stage.Resources : template.State.Programs.VertexInput.Stage.Resources;
                    foreach (var words in resources.Images)
                    {
                        if (!words.AsSpan().ContainsAnyExcept(0u)) continue;
                        if (!frontend.IsTexturePrepared(words, ordered: true, out _, out var sourceBytes))
                        {
                            RefuseDirect(variant, "texture_preparation", always: false);
                            return;
                        }

                        if (sourceBytes != 0) preparedTextures.Add(words);
                    }

                    recipe.Frontend = _directFrontend = frontend;
                }

                if (stage.Descriptors.GlobalDataShare.Buffer.Handle != 0)
                {
                    RefuseDirect(variant, "data_share", always: true);
                    return;
                }

                for (var index = 0; index < stage.Textures.Length; index++)
                {
                    var texture = stage.Textures[index];
                    if (texture.IsHostMovie || texture.IsFeedbackSnapshot || texture.CachedImage is not { } image)
                    {
                        RefuseDirect(variant, "texture", always: false);
                        return;
                    }

                    if (texture.StencilCopy is { } copy)
                    {
                        if (!ReferenceEquals(recipe.StencilCopy ?? copy, copy))
                        {
                            RefuseDirect(variant, "stencil_copies", always: true);
                            return;
                        }

                        recipe.StencilCopy = copy;
                        recipe.StencilReadBits |= ~texture.UnreadTexelBits;
                    }

                    if (ReferenceEquals(image, depthImage))
                    {
                        recipe.SampledDepth |= ViewFormatRules.IsStencilViewFormat(texture.Request.View.Format) ? ImageAspectFlags.StencilBit : ImageAspectFlags.DepthBit;
                        recipe.Plain &= !texture.IsStorage && ViewsOverlap(texture.Request.View, _boundDepth.Target.Target.Request.View);
                    }
                    else if (BindingOf(image).IsTarget)
                    {
                        RefuseDirect(variant, "samples_target", always: true);
                        return;
                    }

                    if (texture.IsStorage && image.Description.HasStencil)
                    {
                        RefuseDirect(variant, "stencil_storage", always: true);
                        return;
                    }

                    var metadata = image.Description.Metadata;
                    var clearable = texture.Request.Description.Metadata.NativeColorClear;
                    recipe.Plain &= metadata.Kind != MetadataKind.Dcc || metadata.Range.Size != 0 || metadata.NativeColorClear;
                    if (texture.IsStorage) stores.Add(image);
                    if (stage.Repeats is { } repeats && repeats[index] >= 0) continue;
                    if (clearable) clears.Add((texture.ImageIdentifier, texture.Request));
                    if (!images.Contains(image)) images.Add(image);
                    recipe.SharesMemory |= _imageCache.SharesMemory(texture.ImageIdentifier);
                    var range = _imageCache.RememberedRange(texture.ImageIdentifier, texture.Request);
                    remembered.Add(new GuestImageCache.RememberedTexture(texture.ImageIdentifier, !ImageDescription.IsEmptyRange(texture.Request.Description.Data), range.Address, range.End));
                }

                if (StageOf(stage.Program) == ShaderStage.Pixel) recipe.Pixel = new DirectRecipeStage(state.Pixel!, stage);
                else recipe.Vertex = new DirectRecipeStage(state.Vertex!, stage);
            }

            if (recipe.Vertex is null || (state.Pixel is not null && recipe.Pixel is null))
            {
                RefuseDirect(variant, "stages", always: true);
                return;
            }

            foreach (ref readonly var color in DrawState.BoundColors(ref template.State))
                if (color.Resolution.Request.Description.Metadata.Kind != MetadataKind.None) recipe.ColorMetadata = template;
            recipe.ReadsAddresses = recipe.Vertex.Program.UsesDeviceAddresses || recipe.Pixel is { Program.UsesDeviceAddresses: true };
            recipe.TextureCount = remembered.Count;
            var colorImages = new List<CachedImage>();
            foreach (var identifier in _trackedImageBindings)
            {
                if (!_imageCache.TryGetImage(identifier, out var target) || !target.Binding.IsTarget) continue;
                var data = target.Description.Data;
                remembered.Add(new GuestImageCache.RememberedTexture(identifier, true, data.Address, data.End));
                if (!ReferenceEquals(target, depthImage)) colorImages.Add(target);
            }

            recipe.ColorImages = [.. colorImages];
            recipe.Remembered = [.. remembered];
            recipe.Images = [.. images];
            recipe.ImageBackings = [.. images.Select(static image => image.BackingGeneration)];
            recipe.ImageStores = [.. images.Select(stores.Contains)];
            recipe.ColorClears = [.. clears];
            recipe.PreparedTextures = [.. preparedTextures];
            if (depthImage is not null)
            {
                recipe.Depth = _boundDepth;
                recipe.Depth.MetadataClear = recipe.Depth.StencilMetadataClear = false;
                recipe.DepthImage = depthImage;
                recipe.StencilWriteBits = recipe.Depth.Target.State.StencilWriteBits;
                recipe.DepthUse = DepthUseOf(in recipe.Depth);
                recipe.Plain &= (recipe.SampledDepth & recipe.DepthWritten) == 0;
            }

            recipe.Written = SoleWrittenImage(recipe, depthImage);
            recipe.CopyWrites(writes, vertexWrites);
            recipe.VertexSet = DirectSetId(entry.Layout, writes[..vertexWrites], recipe.Vertex.Textures, out recipe.VertexImagesOnly);
            recipe.PixelSet = DirectSetId(entry.Layout, writes[vertexWrites..], recipe.Pixel?.Textures ?? [], out recipe.PixelImagesOnly);
            // Sets whose buffer views come from the draw cannot be kept by recipe id.
            var patchPixel = recipe.Pixel is { Patched: true };
            if (recipe.Vertex.Patched || (patchPixel && !entry.LinkedFromLibraries)) recipe.VertexSet = 0;
            if (patchPixel && entry.LinkedFromLibraries) recipe.PixelSet = 0;
            new ReadOnlySpan<uint>(pushData, recipe.Push.Length).CopyTo(recipe.Push);
            _directCapturing = recipe;
            _directCaptured = variant;
        }

        private static CachedImage? SoleWrittenImage(DirectRecipe recipe, CachedImage? depthImage)
        {
            CachedImage? written = null;
            foreach (var stage in new[] { recipe.Vertex, recipe.Pixel })
            {
                if (stage is null) continue;
                foreach (var texture in stage.Textures)
                {
                    if (!texture.IsStorage || ReferenceEquals(texture.CachedImage, written) || ImageDescription.IsEmptyRange(texture.CachedImage!.Description.Data)) continue;
                    if (written is not null) return null;
                    written = texture.CachedImage;
                }
            }

            if (written is null) return null;
            var data = written.Description.Data;
            foreach (var image in recipe.Images)
                if (!ReferenceEquals(image, written) && !ImageDescription.IsEmptyRange(image.Description.Data) && image.Overlaps(data.Address, data.Size)) return null;
            return depthImage is not null && !ReferenceEquals(depthImage, written) && depthImage.Overlaps(data.Address, data.Size) ? null : written;
        }

        // The buffer is bound anew for each draw, or lives as long as the buffer cache.
        private static bool IsLasting(DescriptorBindingKind kind) => kind is DescriptorBindingKind.ShaderData or DescriptorBindingKind.DeviceAddressPageTable or
            DescriptorBindingKind.FaultBuffer or DescriptorBindingKind.DeviceAddressFallback;

        private int DirectSetId(PipelineLayout layout, ReadOnlySpan<WriteDescriptorSet> writes, TextureResource[] textures, out bool imagesOnly)
        {
            imagesOnly = true;
            foreach (ref readonly var write in writes)
                imagesOnly &= write.PBufferInfo == null || IsLasting((DescriptorBindingKind)(write.DstBinding % (uint)DescriptorBindingKind.Count));
            var digest = new DirectDigest(new DirectKey(layout.Handle, (ulong)writes.Length));
            var key = DescriptorWriter.DescriptorKey(writes, ref _descriptorKeyScratch);
            fixed (ulong* words = key) digest.Add((byte*)words, key.Length * sizeof(ulong));
            foreach (var texture in textures) digest.Add((ulong)texture.CachedImage!.Identity, (ulong)texture.CachedImage.BackingGeneration);
            return DirectId(_directSetIds, digest.Key);
        }

        internal void EndDirectCapture()
        {
            _directCapture = null;
            var variant = _directCaptured;
            var recipe = _directCapturing;
            _directCaptured = null;
            _directCapturing = null;
            if (variant is null || recipe is null) return;
            if (recipe.Pipeline.Handle == 0 || recipe.Targets == 0 || !_renderingActive || _packAfterDraw || _mixedScope is not null || _renderingState.SubstitutedColorSamples != 0)
            {
                RefuseDirect(variant, "scope", always: false);
                return;
            }

            recipe.TargetNames = RenderRecorder.TargetNames(variant.Template, in recipe.Rendering);
            recipe.DynamicState = _lastDynamicState with { DepthMinBounds = 0f, DepthMaxBounds = 0f };
            recipe.Dynamic = DirectId(_directDynamicIds, recipe.DynamicState);
            if (recipe.Mesh is not null || recipe.Vertex.BindsBuffers || recipe.Pixel is { BindsBuffers: true }) recipe.Unstrandable = StrandHole.Sets;
            else if ((recipe.SampledDepth & recipe.DepthWritten) != 0 || recipe.StencilCopy is not null) recipe.Unstrandable = StrandHole.Depth;
            else if (recipe.Rendering.ColorSamples != 0) recipe.Unstrandable = StrandHole.Samples;
            else if (recipe.Entry.UsesPushDescriptors && recipe.VertexWrites != 0 && !recipe.VertexImagesOnly) recipe.Unstrandable = StrandHole.PushSet;
            RefreshDirectEpochs();
            NoteDirectImages(recipe);
            variant.Unstrandable = recipe.Unstrandable != StrandHole.None;
            variant.Recipe = recipe;
        }

        private void NoteDepthAspectWrites(ImageAspectFlags written)
        {
            if ((written & ImageAspectFlags.DepthBit) != 0) _depthAspectWrites++;
            if ((written & ImageAspectFlags.StencilBit) != 0) _stencilAspectWrites++;
        }

        private long DirectDepthWrites(ImageAspectFlags aspects) =>
            ((aspects & ImageAspectFlags.DepthBit) != 0 ? _depthAspectWrites : 0) + ((aspects & ImageAspectFlags.StencilBit) != 0 ? _stencilAspectWrites : 0);

        private void NoteDirectImages(DirectRecipe recipe)
        {
            recipe.ImageEpoch = _directImageEpoch;
            recipe.ImageWrites = CachedImage.CurrentGpuWriteSequence;
            recipe.DepthWrites = DirectDepthWrites(recipe.SampledDepth);
        }

        private static bool DirectAliasesHold(DirectRecipe recipe) =>
            !recipe.SharesMemory || recipe.ImageWrites == CachedImage.CurrentGpuWriteSequence || recipe.Written?.IsOnlyWriterSince(recipe.ImageWrites) == true;

        private static bool StencilCopyHolds(DirectRecipe recipe) => recipe.StencilCopy is not { } copy || copy.Holds(recipe.StencilReadBits);

        private bool DirectImagesHold(DirectRecipe recipe) =>
            recipe.ImageEpoch == _directImageEpoch && DirectAliasesHold(recipe) && StencilCopyHolds(recipe) &&
            (recipe.SampledDepth == 0 || recipe.DepthWrites == DirectDepthWrites(recipe.SampledDepth));

        private bool DirectImagesReady(DirectRecipe recipe)
        {
            if (!recipe.Plain || !DirectAliasesHold(recipe) || !StencilCopyHolds(recipe) ||
                (recipe.Generation != _directEpochs.Lookups && !_imageCache.TryTouchRememberedSet(recipe.Remembered, ref recipe.Generation)))
            {
                return false;
            }

            foreach (var words in recipe.PreparedTextures)
            {
                if (!recipe.Frontend!.IsTexturePrepared(words, ordered: true, out _, out _)) return false;
            }

            foreach (ref readonly var clear in recipe.ColorClears.AsSpan())
            {
                var range = clear.Request.Description.Metadata.Range;
                if (_bufferCache.HasGpuDirtyBytes(range.Address, range.Size) || !_imageCache.NativeColorClearSettled(clear.Image, clear.Request)) return false;
            }

            var pending = _presenter.HasPendingDumps;
            var frame = _imageCache.CollectionTick;
            var images = recipe.Images;
            var backings = recipe.ImageBackings;
            var stores = recipe.ImageStores;
            for (var index = 0; index < images.Length; index++)
            {
                var image = images[index];
                var ready = stores[index] ? image.IsReadyToStore(backings[index], _directEpochs.Tick)
                    : recipe.SampledDepth != 0 && ReferenceEquals(image, recipe.DepthImage) ? image.IsReadyToSampleAttached(backings[index], recipe.SampledDepth, recipe.DepthWritten)
                    : image.IsReadyToSample(backings[index]);
                if (!ready ||
                    (pending && _presenter.HasOverlappingPublications(image.Description.Data.Address, image.Description.Data.Size, includeLabels: false)))
                {
                    return false;
                }

                if (image.DirectUseFrame != frame) _imageCache.NoteDirectUse(image);
            }

            recipe.ImageEpoch = _directImageEpoch;
            if (recipe.SampledDepth != 0) recipe.DepthWrites = DirectDepthWrites(recipe.SampledDepth);
            return true;
        }

        private bool DirectTargetsOpen(DirectRecipe recipe)
        {
            if (!_renderingActive || !_scopeDepthUse.Covers(recipe.DepthUse)) return false;
            var open = OpenDirectTargets();
            if (open == recipe.CurrentTargets) _directTargetsRecipe = recipe;
            else if (!(_presenter._supportsUnusedAttachments &&
                CoversTargets(_directCoverage, open, in _renderingState, recipe.CurrentTargets, in recipe.CurrentRendering)) &&
                !(_directTargetsRecipe is { } acquired && acquired.CurrentTargets == open && TryFollowDirectTargets(recipe, acquired))) return false;
            if (recipe.ColorMetadata is { } template && !DirectColorsSettled(template)) return false;
            ref readonly var depth = ref recipe.Depth;
            ref readonly var target = ref depth.Target.Target;
            if (!target.HasHtile) return true;
            var view = target.Request.View;
            var pending = _imageCache.PendingHtileClears(target.HtileAddress, view.BaseLayer, view.LayerCount);
            return (LoadsHtileStencil(in depth) ? pending : pending & ImageAspectFlags.DepthBit) == 0;
        }

        private bool DirectColorsSettled(ResolvedDraw template)
        {
            for (var index = 0; index < template.State.ColorCount; index++)
            {
                ref readonly var color = ref template.State.Colors[index];
                var request = color.Resolution.Request;
                if (request.Description.Metadata.Kind == MetadataKind.None) continue;
                if (!_directRecorder!.HoldsDirectColor(in color, index, out var image)) return false;
                var range = ColorMetadataRange(request.Description);
                if (!range.IsValid || _presenter.HasOverlappingPublications(range.Address, range.Size, includeLabels: true) ||
                    _bufferCache.HasGpuDirtyBytes(range.Address, range.Size)) return false;
                if (request.Description.Metadata.NativeColorClear)
                {
                    if (!_imageCache.NativeColorClearSettled(image, request)) return false;
                }
                else if (!_imageCache.TryGetImage(image, out var target) ||
                    !_imageCache.PendingColorMetadataLookupIsNoop(new ImageSliceUse(image, target, request), target.Description.Metadata) ||
                    PendingColorTargetDccClear(_imageCache, request) is not null) return false;
            }
            return true;
        }

        // The targets of a recipe can have changed since a worker planned the scope.
        private bool CoversTargets(DirectRecipe scope, DirectRecipe recipe) => scope.CurrentTargets == recipe.CurrentTargets ||
            (_presenter._supportsUnusedAttachments && !recipe.Samples(scope.ColorImages) &&
                CoversTargets(_directCoverage, scope.CurrentTargets, in scope.CurrentRendering, recipe.CurrentTargets, in recipe.CurrentRendering));

        private static bool CoversTargets(Dictionary<long, bool> known, int scopeTargets, in RenderingState scope, int targets, in RenderingState draw)
        {
            if (known.Count > 1 << 16) known.Clear();
            ref var covers = ref CollectionsMarshal.GetValueRefOrAddDefault(known, (long)scopeTargets << 32 | (uint)targets, out var decided);
            if (!decided) covers = SameTargets(in scope, in draw, fewer: true);
            return covers;
        }

        // CoversTargets by the names of the targets, which hold while the render thread moves the recipes to new images.
        private bool CoversTargetNames(DirectRecipe scope, DirectRecipe recipe) => scope.TargetNames.AsSpan().StartsWith(recipe.TargetNames.AsSpan()) &&
            (scope.TargetNames.Length == recipe.TargetNames.Length || (_presenter._supportsUnusedAttachments && !recipe.Samples(scope.ColorImages)));

        private static bool SameTargets(in RenderingState left, in RenderingState right, bool fewer = false)
        {
            if (left.Width != right.Width || left.Height != right.Height || left.Layers != right.Layers || (fewer ? left.ColorAttachmentCount <= right.ColorAttachmentCount : left.ColorAttachmentCount != right.ColorAttachmentCount) ||
                left.Samples != right.Samples || left.ColorSamples != right.ColorSamples || left.SubstitutedColorSamples != right.SubstitutedColorSamples)
            {
                return false;
            }

            if (fewer && (right.DepthStencilAttachment.DepthClear || right.DepthStencilAttachment.StencilClear)) return false;
            for (var index = 0; index < right.ColorAttachmentCount; index++)
            {
                if (fewer && right.ColorAttachments[index].IsClear) return false;
                if (WithoutClear(left.ColorAttachments[index], keepWords: false) != WithoutClear(right.ColorAttachments[index], keepWords: false)) return false;
            }

            return WithoutClear(left.DepthStencilAttachment, keepWords: false) == WithoutClear(right.DepthStencilAttachment, keepWords: false);
        }

        private bool TryChangeDirectTargets(DirectRecipe recipe)
        {
            ref readonly var next = ref _directRendering;
            ref readonly var old = ref recipe.Rendering;
            if (next.Width != old.Width || next.Height != old.Height || next.Layers != old.Layers ||
                next.ColorAttachmentCount != old.ColorAttachmentCount || next.Samples != old.Samples ||
                next.ColorSamples != old.ColorSamples || next.SubstitutedColorSamples != 0 ||
                next.DepthFormat != old.DepthFormat || next.StencilFormat != old.StencilFormat ||
                recipe.SampledDepth != 0 || _packAfterDraw || _mixedScope is not null || _depthClearRecordedSeparately)
                return false;
            for (var i = 0; i < next.ColorAttachmentCount; i++)
            {
                ref readonly var a = ref old.ColorAttachments[i];
                ref readonly var b = ref next.ColorAttachments[i];
                if (a.Format != b.Format || (a.View.Handle == 0) != (b.View.Handle == 0) || a.Packed is not null || b.Packed is not null) return false;
            }

            if ((recipe.DepthImage is not null) != _hasBoundDepth || (_hasBoundDepth &&
                (_boundDepth.Target.State.DepthClearEnabled || _boundDepth.Target.State.StencilClearEnabled || recipe.DepthUse != DepthUseOf(in _boundDepth)))) return false;

            // Target lookup was fresh. Check the textures against their previous generation.
            var textures = recipe.Remembered.AsSpan(0, recipe.TextureCount);
            var generation = _imageCache.LookupGeneration;
            if (recipe.Generation != generation && !_imageCache.TryTouchRememberedSet(textures, ref recipe.Generation)) return false;
            var targets = new List<GuestImageCache.RememberedTexture>();
            var colors = new List<CachedImage>();
            var depthImage = _hasBoundDepth ? Image(_boundDepth.Image) : null;
            foreach (var id in _trackedImageBindings)
            {
                if (!_imageCache.TryGetImage(id, out var target) || !target.Binding.IsTarget) continue;
                if (recipe.ReadsTarget(target)) return false;
                var data = target.Description.Data;
                targets.Add(new GuestImageCache.RememberedTexture(id, true, data.Address, data.End));
                if (!ReferenceEquals(target, depthImage)) colors.Add(target);
            }

            if (_hasBoundDepth)
            {
                // The pass of this draw loads the clear that waited in the metadata, as with the former image.
                recipe.Depth = _boundDepth;
                recipe.Depth.MetadataClear = recipe.Depth.StencilMetadataClear = false;
            }

            TakeDirectTargets(recipe, CollectionsMarshal.AsSpan(targets), [.. colors], depthImage,
                new DirectScope { Id = DirectId(_directTargetIds, WithoutClears(in next, keepWords: false)), Rendering = WithoutClears(in next, keepWords: true) });
            return true;
        }

        // The recipe of an earlier draw has the images of the open scope or of the piece. One that names the same targets, or its depth target and the first of
        // its colors, takes them over without another acquisition. Its own Depth stays: only a draw that samples its depth target needs the image there.
        private bool TryFollowDirectTargets(DirectRecipe recipe, DirectRecipe acquired)
        {
            if (recipe.SampledDepth != 0 || !CoversTargetNames(acquired, recipe)) return false;
            var targets = acquired.Remembered.AsSpan(acquired.TextureCount);
            foreach (ref readonly var target in targets)
                if (!_imageCache.TryGetImage(target.Image, out var image) || recipe.ReadsTarget(image)) return false;
            var generation = acquired.Generation;
            if (!_imageCache.TryTouchRememberedSet(targets, ref generation) ||
                !_imageCache.TryTouchRememberedSet(recipe.Remembered.AsSpan(0, recipe.TextureCount), ref recipe.Generation)) return false;
            var scope = acquired.Replacement ??= new DirectScope { Id = acquired.Targets, Rendering = acquired.Rendering };
            if (scope.Rendering.ColorAttachmentCount != recipe.Rendering.ColorAttachmentCount)
            {
                var rendering = scope.Rendering;
                rendering.ColorAttachmentCount = recipe.Rendering.ColorAttachmentCount;
                scope = new DirectScope { Id = DirectId(_directTargetIds, WithoutClears(in rendering, keepWords: false)), Rendering = rendering };
            }

            TakeDirectTargets(recipe, targets, acquired.ColorImages, acquired.DepthImage, scope);
            return true;
        }

        private void TakeDirectTargets(DirectRecipe recipe, ReadOnlySpan<GuestImageCache.RememberedTexture> targets, CachedImage[] colors, CachedImage? depth, DirectScope scope)
        {
            if (recipe.Remembered.Length == recipe.TextureCount + targets.Length) targets.CopyTo(recipe.Remembered.AsSpan(recipe.TextureCount));
            else recipe.Remembered = [.. recipe.Remembered.AsSpan(0, recipe.TextureCount), .. targets];
            recipe.ColorImages = colors;
            recipe.DepthImage = depth;
            recipe.Written = SoleWrittenImage(recipe, depth);
            recipe.Generation = _imageCache.LookupGeneration;
            recipe.ImageEpoch = -1;
            recipe.Replacement = scope;
        }

        // Whether a pass has to be opened for the draw. Its targets are bound then, and TryAcquireDirectTargets is due.
        private bool FindDirectTargets(DirectRecipe recipe, DirectVariant variant)
        {
            if (DirectTargetsOpen(recipe)) return false;
            _directCommandValid = false;
            if (recipe.ColorMetadata is { } template)
            {
                foreach (ref readonly var color in DrawState.BoundColors(ref template.State))
                {
                    var range = ColorMetadataRange(color.Resolution.Request.Description);
                    if (range.IsValid && range.Size != 0) CompleteDirectPublications(range.Address, range.Size);
                }
            }
            _directRecorder!.FindDirectTargets(variant.Template);
            return true;
        }

        private bool TryAcquireDirectTargets(DirectRecipe recipe, DirectVariant variant)
        {
            _directImageUses++;
            _directRecorder!.AcquireDirectTargets(out _directRendering);
            RefreshDirectEpochs();
            if (SameTargets(in _directRendering, in recipe.CurrentRendering) || TryChangeDirectTargets(recipe)) return true;
            variant.Recipe = null;
            AbandonDirect(variant, opening: true);
            return MissDirect(DirectMiss.Targets);
        }

        private int AbandonDirect(DirectVariant variant, bool opening)
        {
            if (opening)
            {
                _directCommandValid = false;
                BeginRendering(in _directRendering);
                _directRecorder!.KeepDirectTargets(variant.Template);
            }

            ResetBindings();
            return -1;
        }

        internal int RecordDirect(DirectBatch batch, int index, int end, RenderRecorder recorder)
        {
            if (_presenter._hostMovieFramePixels is not null || _packAfterDraw || _mixedScope is not null || _gpuCommandProfile is { PerCommandMarkers: true } || GpuHangReport.Enabled ||
                ImageClearTrace.Enabled || MeshDrawTrace.Active || _snapshotPixelHash != 0 || _presenter._commandThread is null)
            {
                MissDirect(DirectMiss.Mode);
                return 0;
            }

            if (batch.Draws[index].Variant.Recipe is not DirectRecipe first)
            {
                MissDirect(DirectMiss.Recipe);
                return 0;
            }

            if (ReferenceEquals(first, DirectRecipe.Refused))
            {
                MissDirect(DirectMiss.Refused);
                return 0;
            }

            _directRecorder = recorder;
            if (_directBuffers == null) CreateDirectTables();
            var start = index;
            var records = 0;
            var preparation = (RenderPreparation)BeginPreparation();
            _directImageUses++;
            try
            {
                _directBound = null;
                _directLast = null;
                _directCommandValid = false;
                _directDynamic = 0;
                RefreshDirectEpochs();
                var strand = FindStrand(batch, index);
                for (; index < end; index++)
                {
                    while (strand is not null && index < end && TrySpliceNext(batch, strand, ref index, ref records))
                    {
                    }

                    if (index >= end) break;
                    ref readonly var draw = ref batch.Draws[index];
                    if (draw.Variant.Recipe is not DirectRecipe recipe)
                    {
                        MissDirect(DirectMiss.Recipe);
                        break;
                    }

                    if (ReferenceEquals(recipe, DirectRecipe.Refused))
                    {
                        MissDirect(DirectMiss.Refused);
                        break;
                    }

                    var words = batch.Words + draw.Words;
                    var recorded = TryRecordDirect(recipe, in draw, words);
                    if (recorded < 0) break;
                    NoteDirectTextures(draw.Variant.State, words);
                    records += recorded;
                }
            }
            finally
            {
                preparation.Committed = true;
                preparation.CommandsRecorded = true;
                preparation.Dispose();
                FinishDirectGroup();
            }

            if (index == start) return 0;
            DirectDrawTally.Recorded.Add(index - start);
            _perfDrawCount.Add(records);
            PerfOverlay.RecordDraws(records);
            if (_presenter._batchDrawCount == 0) _presenter._batchOpenedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _presenter._batchDrawCount += records;
            return index - start;
        }

        private static void NoteDirectTextures(DirectState state, uint* words)
        {
            state.Vertex!.NoteSampledTextures(words, MipStatistics.Shared);
            state.Pixel?.NoteSampledTextures(words, MipStatistics.Shared);
        }

        private void CreateDirectTables()
        {
            _directBuffers = (DirectBuffer*)NativeMemory.AlignedAlloc((nuint)sizeof(DirectBuffer) << DirectBufferBits, 64);
            NativeMemory.Clear(_directBuffers, (nuint)sizeof(DirectBuffer) << DirectBufferBits);
            _directPush = (uint*)NativeMemory.AlignedAlloc(PushData.ByteSize, 64);
            _directArguments = (uint*)NativeMemory.AlignedAlloc(DirectArgumentRecords * IndirectArgumentGuard.SlotWords * sizeof(uint), 64);
            _directViews = new DirectView[1 << DirectBufferBits];
            _directProofs = new DirectProof[1 << DirectBufferBits];
            _directBlocks = new DirectRange[1 << DirectBlockBits];
            _directIndices = new DirectRange[1 << DirectIndexBits];
            _directGranules = new DirectGranule[1 << DirectGranuleBits];
        }

        private void FinishDirectGroup()
        {
            ForgetTextureSets();
            _replaySealed = false;
            _shadowPushLayout = default;
            if (_graphicsDescriptorShadow is { } vertex) vertex.Valid = false;
            if (_graphicsPixelDescriptorShadow is { } pixel) pixel.Valid = false;
            _directBound = null;
            _directLast = null;
        }

        private int TryRecordDirect(DirectRecipe recipe, in DirectDraw draw, uint* words)
        {
            if (!TryBeginDirectData(recipe, in draw)) return -1;
            var opening = FindDirectTargets(recipe, draw.Variant);
            var tick = _scheduler.CurrentTick;
            if (recipe.Entry.UsesBindlessHeap && FindDrawHeaps(recipe, words) is var heaps && (opening || !HoldsDirectHeaps(heaps)))
            {
                PrepareDirectHeap(recipe, heaps, opening);
                // Filling an image of the heap ends the pass.
                opening = opening || FindDirectTargets(recipe, draw.Variant);
            }

            if (opening && !TryAcquireDirectTargets(recipe, draw.Variant)) return -1;
            var validated = false;
            ulong vertexTable;
            ulong pixelTable = 0;
            VkBuffer indexBuffer = default;
            var firstIndex = 0u;
            var records = 1;
            var counted = default(BufferBinding);
            for (var attempt = 0; ; attempt++)
            {
                if (attempt == DirectAttempts)
                {
                    MissDirect(DirectMiss.Unstable);
                    return AbandonDirect(draw.Variant, opening);
                }

                var epoch = _directTransientEpoch;
                if (draw.Arguments != 0 && recipe.Mesh is { } mesh && !TryDirectLaunch(mesh with { ArgumentsAddress = draw.Arguments })) return AbandonDirect(draw.Variant, opening);
                var found = TryWriteDirectStage(recipe.Vertex, words, out vertexTable) && (recipe.Pixel is not { } pixel || TryWriteDirectStage(pixel, words, out pixelTable));
                found = found && (!recipe.Indexed || TryFindDirectIndices(recipe, in draw, out indexBuffer, out firstIndex));
                if (found && recipe.VertexStreams != 0) FindDirectStreams(recipe, words);
                found = found && TryBindDirectStage(recipe.Vertex, words, vertexTable, recipe.Writes) &&
                    (recipe.Pixel is not { } bound || TryBindDirectStage(bound, words, pixelTable, recipe.Writes));
                if (_directUploads)
                {
                    _directUploads = false;
                    _bufferCache.EndUploadBatch();
                }

                if (found && recipe.ReadsAddresses) PrepareDirectAddresses(recipe, draw.Variant.Template.State.Programs, words);
                if (!found || (draw.Arguments != 0 && recipe.Mesh is null && !TryReadDirectArguments(recipe, in draw, ((IRenderHost)this).CurrentItemSequence, out records))) return AbandonDirect(draw.Variant, opening);
                if (records < 0) counted = ObtainDirectArguments(recipe, in draw);
                if (_directSlow)
                {
                    RefreshDirectEpochs();
                    if (_directTransientEpoch != epoch) continue;
                }

                if (opening == validated && (DirectImagesHold(recipe) || (!opening && DirectImagesReady(recipe)))) break;
                if (!ValidateDirectImages(recipe, draw.Variant, opening)) return AbandonDirect(draw.Variant, opening);
                validated = opening;
                RefreshDirectEpochs();
                NoteDirectImages(recipe);
                if (_directTransientEpoch == epoch) break;
            }

            // The elements of the heap views are kept for the submission that was open when they were written.
            if (recipe.Entry.UsesBindlessHeap && tick != _scheduler.CurrentTick) return AbandonDirect(draw.Variant, opening);
            var guarded = default(BufferBinding);
            if (records < 0)
            {
                records = -records;
                _directCommandValid = false;
                guarded = recipe.Indexed ? GuardIndirectIndexedDraw(counted, draw.Count, draw.Offsets) : GuardIndirectDraw(counted);
            }

            if (recipe.Stores && _globalBarrierAfterRendering) EndRendering(ScopeBreak.DeferredFlush);
            if (recipe.Dynamic != _directDynamic || MovesDepthBounds(recipe, in draw, in _lastDynamicState))
            {
                SetDirectDynamicState(recipe, in draw);
                _directDynamic = recipe.Dynamic;
            }

            if (opening || !_renderingActive)
            {
                _nextDrawWritesMemory = recipe.Stores;
                if (opening)
                {
                    BeginRendering(in _directRendering);
                    _directRecorder!.KeepDirectTargets(draw.Variant.Template);
                    ResetBindings();
                }
                else
                {
                    var depthUse = recipe.SampledDepth != 0 ? recipe.DepthUse : _scopeDepthUse.With(recipe.DepthUse);
                    BeginRendering(in recipe.CurrentRendering);
                    _scopeDepthUse = depthUse;
                }

                SetDirectDynamicState(recipe, in draw);
                if (OpenDirectTargets() == recipe.CurrentTargets) _directTargetsRecipe = recipe;
                _directCommandValid = false;
                RefreshDirectEpochs();
                NoteDirectImages(recipe);
            }

            if (!ReferenceEquals(recipe, _directLast)) NoteDirectDepthWrites(recipe, recipe.DepthWritten);
            NoteStencilWrites(recipe.DepthImage, recipe.StencilWriteBits);

            if (recipe.Stores)
            {
                _renderingWritesMemory = true;
                NoteShaderMayWriteMappedMemory();
            }

            if (!_directCommandValid) RefreshDirectCommand();
            if (!ReferenceEquals(recipe, _directBound) || recipe.VertexSet == 0 || recipe.PixelSet == 0) BindDirectRecipe(recipe);
            var command = _directCommand;
            if (recipe.HasPush) PushDirectData(command, recipe);
            if (recipe.VertexStreams != 0) BindDirectStreams(command, recipe.VertexStreams);
            CountSamples(command);
            _directLast = recipe;
            if (recipe.Mesh is not null)
            {
                LaunchDirectMesh(command, recipe.Entry.Layout, in draw);
                return 1;
            }

            if (!recipe.Indexed)
            {
                if (draw.Arguments == 0)
                {
                    _vk.CmdDraw(command, draw.Count, draw.Instances, draw.FirstVertex, draw.FirstInstance);
                    return 1;
                }

                if (guarded.Handle != 0)
                {
                    _vk.CmdDrawIndirect(command, new VkBuffer(guarded.Handle), guarded.Offset, 1, IndirectArgumentGuard.SlotBytes);
                    return 1;
                }

                _vk.CmdDraw(command, _directArguments[0], _directArguments[1], _directArguments[2], _directArguments[3]);
                return 1;
            }

            var indexOffset = guarded.Handle != 0 ? (ulong)firstIndex << (recipe.IndexType == IndexType.Uint16 ? 1 : 2) : 0ul;
            if (!_shadowIndexValid || _shadowIndexBuffer.Handle != indexBuffer.Handle || _shadowIndexOffset != indexOffset || _shadowIndexType != recipe.IndexType)
            {
                _vk.CmdBindIndexBuffer(command, indexBuffer, indexOffset, recipe.IndexType);
                _shadowIndexBuffer = indexBuffer;
                _shadowIndexOffset = indexOffset;
                _shadowIndexType = recipe.IndexType;
                _shadowIndexValid = true;
            }

            if (draw.Arguments == 0)
            {
                _vk.CmdDrawIndexed(command, draw.Count, draw.Instances, firstIndex, draw.VertexOffset, draw.FirstInstance);
                return 1;
            }

            if (guarded.Handle != 0)
            {
                for (var index = 0; index < records; index++)
                    _vk.CmdDrawIndexedIndirect(command, new VkBuffer(guarded.Handle), guarded.Offset + (ulong)index * IndirectArgumentGuard.SlotBytes, 1, IndirectArgumentGuard.SlotBytes);
                return records;
            }

            var slot = _directArguments;
            for (var index = 0; index < records; index++, slot += IndirectArgumentGuard.SlotWords)
            {
                if (slot[0] != 0 && slot[1] != 0) _vk.CmdDrawIndexed(command, slot[0], slot[1], firstIndex + slot[2], (int)slot[3], slot[4]);
            }

            return records;
        }

        private static bool MovesDepthBounds(DirectRecipe recipe, in DirectDraw draw, in DynamicDrawState last) =>
            recipe.DynamicState.DepthBoundsTestEnabled && (last.DepthMinBounds != draw.DepthBoundsMin || last.DepthMaxBounds != draw.DepthBoundsMax);

        private static DynamicDrawState DynamicStateOf(DirectRecipe recipe, in DirectDraw draw) =>
            recipe.DynamicState with { DepthMinBounds = draw.DepthBoundsMin, DepthMaxBounds = draw.DepthBoundsMax };

        private void SetDirectDynamicState(DirectRecipe recipe, in DirectDraw draw)
        {
            if (!recipe.DynamicState.DepthBoundsTestEnabled)
            {
                SetDynamicState(in recipe.DynamicState);
                return;
            }

            var state = DynamicStateOf(recipe, in draw);
            SetDynamicState(in state);
        }

        private bool TryBeginDirectData(DirectRecipe recipe, in DirectDraw draw)
        {
            if (recipe.Mesh is not null && draw.Arguments == 0)
            {
                var mesh = draw.Variant.Template.State.Programs.MeshInput!;
                if (!RenderRecorder.TryCountMeshGroups(mesh, draw.Count, draw.Instances, 0, out _directArguments[3], out _directArguments[4])) return false;
                (_directArguments[0], _directArguments[1], _directArguments[2]) = (draw.Count, draw.FirstVertex, draw.FirstInstance);
                // Fewer groups than instances: each group takes several of them.
                _directArguments[5] = _directArguments[4] != draw.Instances ? draw.Instances : 0;
            }
            _directObjectId = draw.ObjectId;
            if (recipe.HasPush)
                fixed (uint* template = recipe.Push) Unsafe.CopyBlock(_directPush, template, PushData.ByteSize);
            return true;
        }

        private void PushDirectData(CommandBuffer command, DirectRecipe recipe) =>
            _vk.CmdPushConstants(command, recipe.Entry.Layout, recipe.PushStages, 0, PushData.ByteSize, _directPush);

        private void RefreshDirectCommand()
        {
            _directCommand = BeginBatchedGuestCommands();
            _directCommandValid = true;
            _directBound = null;
            _directPipeline = 0;
            _directVertexSet = 0;
            _directPixelSet = 0;
        }

        private void BindDirectRecipe(DirectRecipe recipe)
        {
            var command = _directCommand;
            var entry = recipe.Entry;
            var pipeline = recipe.Pipeline;
            if (pipeline.Handle != _directPipeline)
            {
                BindPipelineShadowed(command, PipelineBindPoint.Graphics, pipeline);
                _directPipeline = pipeline.Handle;
            }

            if (entry.Layout.Handle != _directLayout.Handle)
            {
                _directLayout = entry.Layout;
                _directVertexSet = 0;
                _directPixelSet = 0;
            }

            if (recipe.VertexWrites != 0 && (recipe.VertexSet == 0 || _directVertexSet != recipe.VertexSet))
            {
                if (entry.UsesPushDescriptors)
                    _presenter._pushDescriptorApi.CmdPushDescriptorSet(command, PipelineBindPoint.Graphics, entry.Layout, 0, (uint)recipe.VertexWrites, recipe.Writes);
                else BindDirectSet(command, recipe, 0, pixel: false);
                _directVertexSet = recipe.VertexSet;
            }

            if (entry.UsesBindlessHeap) _presenter.BindBindlessHeap(command, PipelineBindPoint.Graphics, entry.Layout);
            if (recipe.PixelWrites != 0 && (recipe.PixelSet == 0 || _directPixelSet != recipe.PixelSet))
            {
                BindDirectSet(command, recipe, Presenter.PixelDescriptorSet, pixel: true);
                _directPixelSet = recipe.PixelSet;
            }

            _directBound = recipe;
        }

        private void BindDirectSet(CommandBuffer command, DirectRecipe recipe, uint index, bool pixel)
        {
            var entry = recipe.Entry;
            if ((pixel ? recipe.PixelSet : recipe.VertexSet) == 0)
            {
                if (pixel) BindDirectData(command, entry.Layout, index, _descriptorHeap.Commit(entry.PixelSetLayout, in entry.PixelDemand), recipe.Writes + recipe.VertexWrites, recipe.PixelWrites);
                else BindDirectData(command, entry.Layout, index, _descriptorHeap.Commit(entry.SetLayout, in entry.Demand), recipe.Writes, recipe.VertexWrites);
                return;
            }

            var bound = FindDirectSet(recipe, pixel).Set;
            _vk.CmdBindDescriptorSets(command, PipelineBindPoint.Graphics, entry.Layout, index, 1, &bound, 0, null);
        }

        private void BindDirectData(CommandBuffer command, PipelineLayout layout, uint index, DescriptorSet set, WriteDescriptorSet* writes, int count)
        {
            DescriptorHeap.WriteSet(_deviceInfo, set, new Span<WriteDescriptorSet>(writes, count));
            _vk.CmdBindDescriptorSets(command, PipelineBindPoint.Graphics, layout, index, 1, &set, 0, null);
        }

        private void NoteDirectDepthWrites(DirectRecipe recipe, ImageAspectFlags written)
        {
            if (written == 0) return;
            NoteDepthAspectWrites(written);
            if (recipe.DepthImage is { Backing.SubresourceStates: null } image)
            {
                image.Backing.State = DepthAspectRule.NoteAttachmentWrites(image.Backing.State, written);
            }
        }

        private bool ValidateDirectImages(DirectRecipe recipe, DirectVariant variant, bool opening)
        {
            _directCommandValid = false;
            _directImageUses++;
            if (recipe.PreparedTextures.Length != 0) EnsureBatchedGuestCommands();
            foreach (var words in recipe.PreparedTextures)
            {
                if (recipe.Frontend!.PrepareTexture(words)) continue;
                variant.Recipe = null;
                return MissDirect(DirectMiss.Images);
            }

            if (recipe.Remembered.Length != 0 && !_imageCache.TryTouchRememberedSet(recipe.Remembered, ref recipe.Generation))
            {
                variant.Recipe = null;
                return MissDirect(DirectMiss.Images);
            }

            BindDirectImages(recipe.Vertex);
            if (recipe.Pixel is { } bound) BindDirectImages(bound);
            if (!AcquireDirectViews(recipe.Vertex) || (recipe.Pixel is { } acquired && !AcquireDirectViews(acquired)))
            {
                variant.Recipe = null;
                return MissDirect(DirectMiss.Views);
            }

            if ((recipe.SampledDepth != 0 || recipe.StencilCopy is not null) && !opening)
            {
                _hasBoundDepth = true;
                _boundDepth = recipe.Depth;
                _boundDepthLoadState = recipe.Depth.LoadState;
            }

            TransitionStageTextures(recipe.Vertex.Textures, recipe.Vertex.Repeats);
            if (recipe.Pixel is { } pixel) TransitionStageTextures(pixel.Textures, pixel.Repeats);
            if (_preparation is { FeedbackSnapshots.Count: > 0 } or { StencilStorageImages: not null } || !StencilCopyHolds(recipe))
            {
                variant.Recipe = null;
                return MissDirect(DirectMiss.Views);
            }

            if (!opening) ResetBindings();
            return true;
        }

        private void BindDirectImages(DirectRecipeStage stage)
        {
            for (var index = 0; index < stage.Textures.Length; index++)
            {
                if (stage.Repeats is { } repeats && repeats[index] >= 0) continue;
                var texture = stage.Textures[index];
                var data = texture.Request.Description.Data;
                CompleteOverlappingPublications(data.Address, data.Size, includeLabels: false);
                SynchronizeColorMetadata(texture.Request);
                ApplyNativeColorClear(texture.ImageIdentifier, texture.Request);
                BindImage(texture.ImageIdentifier, texture.IsStorage);
            }
        }

        private bool AcquireDirectViews(DirectRecipeStage stage)
        {
            for (var index = 0; index < stage.Textures.Length; index++)
            {
                if (stage.Repeats is { } repeats && repeats[index] >= 0) continue;
                var texture = stage.Textures[index];
                if (texture.StencilCopy is not null) continue;
                if (!texture.IsStorage && _imageCache.TryReuseAcquired(texture.ImageIdentifier, texture.Image.Handle, texture.Request.MetadataAddress)) continue;
                if (texture.MipViews.Length == 0)
                {
                    if (_imageCache.AcquireTextureView(texture.ImageIdentifier, texture.Request).Handle != texture.View.Handle) return false;
                }
                else
                {
                    var view = texture.Request.View;
                    for (var mip = 0u; mip < texture.MipViews.Length; mip++)
                    {
                        var request = texture.Request with { View = view with { BaseLevel = view.BaseLevel + mip, LevelCount = 1 } };
                        if (_imageCache.AcquireTextureView(texture.ImageIdentifier, request).Handle != texture.MipViews[mip].Handle) return false;
                    }
                }

                var image = texture.CachedImage!;
                if (image.Backing.Handle.Handle != texture.Image.Handle) return false;
                image.Uses.Storage |= texture.IsStorage;
                image.Uses.Texture |= !texture.IsStorage;
            }

            return true;
        }

        private byte* ReserveDirectTable(uint bytes, out ulong address, uint alignment = TableBlockAlignment)
        {
            bytes = (bytes + TableBlockAlignment - 1) & ~(TableBlockAlignment - 1);
            var used = (_directChunkUsed + alignment - 1) & ~(alignment - 1);
            if (_directChunkTick != _directEpochs.Tick || used + bytes > _directChunkSize)
            {
                var size = Math.Max(DirectChunkBytes, bytes);
                var ring = _bufferCache.GetTransferRing(GpuBufferUsage.Stream, size);
                if (!ring.IsCoherent || !ring.TryMap(size, out var offset, 256, allowWait: false))
                {
                    address = 0;
                    return null;
                }

                ring.Commit();
                ring.TouchResidency();
                _directRing = ring;
                _directChunk = (byte*)Unsafe.AsPointer(ref ring.Mapped[(int)offset]);
                _directChunkAddress = ring.DeviceAddress + offset;
                _directChunkSize = size;
                _directChunkTick = _scheduler.CurrentTick;
                used = 0;
            }

            _directChunkUsed = used + bytes;
            address = _directChunkAddress + used;
            return _directChunk + used;
        }

        private bool TryWriteDirectStage(DirectRecipeStage stage, uint* words, out ulong address)
        {
            address = 0;
            if (stage.TableDword < 0) return true;
            var block = (uint*)ReserveDirectTable(stage.BlockBytes, out address);
            if (block == null) return MissDirect(DirectMiss.Table);
            BindingLayout.WriteTableHeader(new Span<uint>(block, (int)BindingLayout.TableBlockHeaderDwords), (uint)stage.FlattenedWords);
            var target = block + BindingLayout.TableBlockHeaderDwords;
            var descriptor = words + stage.WordOffset;
            var buffers = _directBuffers;
            var epoch = _directBufferEpoch;
            var transient = _directTransientEpoch;
            for (var index = 0; index < stage.BufferCount; index++, descriptor += 4, target += BindingLayout.TableBufferDwords)
            {
                var key = Vector128.Load(descriptor);
                var slot = DirectSlot(descriptor);
                var entry = buffers + slot;
                Vector128<uint> record;
                if ((entry->Epoch == epoch || entry->Epoch == transient) && entry->Key == key) record = entry->Record;
                else if (!TryResolveDirectBuffer(entry, slot, key, descriptor, stage, index, out record)) return false;
                if (EndsBeforeConstants(record, stage.ConstantReach[index]) && !TryExtendDirectConstants(descriptor, stage.ConstantReach[index], ref record)) return false;
                record.Store(target);
            }

            Unsafe.CopyBlock(block + stage.FlattenedTarget, words + stage.FlattenedSource, (uint)stage.FlattenedWords * sizeof(uint));
            return true;
        }

        private bool EndsBeforeConstants(Vector128<uint> record, uint reach) => record.GetElement(2) < reach && record.AsUInt64().GetElement(0) != NullBufferAddress;

        private bool TryExtendDirectConstants(uint* words, uint reach, ref Vector128<uint> record)
        {
            var address = BufferDescriptorWords.From(new ReadOnlySpan<uint>(words, 4)).Address - record.GetElement(3);
            var size = record.GetElement(2) * sizeof(uint);
            if (size == 0)
            {
                record = NullDirectRecord();
                return true;
            }

            if (!GuestHoldsConstants(address, size)) return MissDirect(DirectMiss.Constants);
            var copy = ReserveDirectTable(reach * sizeof(uint), out var extended);
            if (copy == null || !_guestMemory.TryRead(address, new Span<byte>(copy, (int)size))) return MissDirect(DirectMiss.Constants);
            new Span<byte>(copy + size, (int)(reach * sizeof(uint) - size)).Clear();
            record = record.WithElement(0, (uint)extended).WithElement(1, (uint)(extended >> 32));
            _constantsExtended.Increment();
            return true;
        }

        private bool DirectRangeHeld(ref DirectProof proof, ulong address, ulong size)
        {
            ref readonly var now = ref _directEpochs;
            if (proof.Spans != now.Spans || proof.Stamp != _bufferCache.RegionStamp(address, size) || _presenter.HasOverlappingPublications(address, size, includeLabels: true)) return false;
            var epoch = _bufferCache.CpuModificationEpoch(address, size);
            if (epoch == 0 || epoch != proof.CpuEpoch)
            {
                if (_bufferCache.MayHaveCpuDirtyPages(address, size)) return false;
                proof.CpuEpoch = epoch;
            }

            if (proof.Tick != now.Tick)
            {
                _bufferCache.TouchHeldBuffer(proof.Owner);
                proof.Tick = now.Tick;
            }

            return true;
        }

        private bool TryHoldDirectRange(GpuBuffer buffer, ulong address, ulong size, out DirectProof proof)
        {
            if (buffer is GpuRingBuffer || !buffer.CacheIdentifier.IsValid)
            {
                proof = default;
                return false;
            }

            proof = new DirectProof
            {
                Spans = GuestGpuMemoryHook.Current?.SpanVersion ?? 0,
                Stamp = _bufferCache.RegionStamp(address, size),
                CpuEpoch = _bufferCache.CpuModificationEpoch(address, size),
                Tick = _scheduler.CurrentTick,
                Owner = buffer.CacheIdentifier,
            };
            return !_bufferCache.MayHaveCpuDirtyPages(address, size);
        }

        // Images over a range publish into its buffer before a read. Nothing is left to publish while no image was written,
        // acquired, transitioned or looked up anew, so such a range is resolved once for the draws between two of those.
        private bool HoldsUnderImages(in DirectProof proof) =>
            proof.Stamp == _directImageEpoch && proof.Spans == _directTransientEpoch && proof.Tick == _directImageUses &&
            proof.CpuEpoch == CachedImage.CurrentGpuWriteSequence;

        private void HoldUnderImages(DirectBuffer* entry, out DirectProof proof, bool formatted)
        {
            proof = new DirectProof
            {
                Stamp = _directImageEpoch,
                Spans = _directTransientEpoch,
                Tick = _directImageUses,
                CpuEpoch = CachedImage.CurrentGpuWriteSequence,
            };
            entry->Held = formatted ? HeldFormattedUnderImages : HeldUnderImages;
        }

        // The buffer that holds the range with nothing to upload, publish or complete first. Registered buffers never overlap, so ObtainBuffer would return
        // the same one as it is.
        private bool TryFindCleanBuffer(ulong address, ulong size, [NotNullWhen(true)] out GpuBuffer? buffer, out DirectProof proof)
        {
            proof = default;
            buffer = _presenter.HasOverlappingPublications(address, size, includeLabels: true) ? null : _bufferCache.FindRegistered(address, size);
            if (buffer is null || !TryHoldDirectRange(buffer, address, size, out proof)) return false;
            _bufferCache.TouchHeldBuffer(proof.Owner);
            return true;
        }

        // Draws name many small ranges side by side, others each frame. One look at the memory around them answers for all of them.
        private bool TryFindInGranule(ulong address, ulong size, [NotNullWhen(true)] out GpuBuffer? buffer)
        {
            buffer = null;
            var index = address >> DirectGranuleShift;
            if (_directStores.Reach(index << DirectGranuleShift, 1UL << DirectGranuleShift)) return false;
            ref var granule = ref _directGranules[index & ((1 << DirectGranuleBits) - 1)];
            if (granule.Epoch != _directBufferEpoch || granule.Index != index)
            {
                granule = new DirectGranule { Index = index, Epoch = _directBufferEpoch };
                if (_bufferCache.FindRegistered(address, size) is { } over)
                {
                    var begin = Math.Max(over.RangeBegin, index << DirectGranuleShift);
                    var end = Math.Min(over.RangeEnd, (index + 1) << DirectGranuleShift);
                    if (_guestMemory.CanRead(begin, end - begin) && !DirectImagesOver(begin, end - begin) && TryFindCleanBuffer(begin, end - begin, out var found, out _))
                        (granule.Begin, granule.End, granule.Buffer) = (begin, end, found);
                }
            }

            buffer = granule.Buffer;
            return buffer is not null && address >= granule.Begin && address + size <= granule.End;
        }

        private bool DirectImagesOver(ulong address, ulong size) => _imageCache.MayHaveImageBytes(address, size) || _imageCache.OverlapsRegisteredHtile(address, size);

        private bool TryWriteDirectBuffer(DirectBuffer* entry, int slot, GpuBuffer buffer, ulong offset, ulong size, out Vector128<uint> record)
        {
            _directViews[slot] = DirectViewOf(buffer, offset, size);
            entry->Record = record = DirectRecordOf(buffer, offset, size, out var bytes);
            return bytes >> 2 <= uint.MaxValue || MissDirect(DirectMiss.Footprint);
        }

        private static Vector128<uint> DirectRecordOf(GpuBuffer buffer, ulong offset, ulong size, out ulong bytes)
        {
            var exact = buffer.DeviceAddress + offset;
            var bias = (uint)(exact % sizeof(uint));
            bytes = StorageBufferViewRange(size + bias, buffer.RangeEndOffset - offset + bias, ulong.MaxValue);
            exact -= bias;
            return Vector128.Create((uint)exact, (uint)(exact >> 32), (uint)(bytes >> 2), bias);
        }

        private Vector128<uint> NullDirectRecord() => Vector128.Create((uint)NullBufferAddress, (uint)(NullBufferAddress >> 32), 0u, 0u);

        // The memory a buffer descriptor names, of no bytes for one that reads zero; false when its size overflows.
        private static bool TryFindDirectRange(uint* words, out ulong address, out ulong size)
        {
            var descriptor = BufferDescriptorWords.From(new ReadOnlySpan<uint>(words, 4));
            address = descriptor.Address;
            size = 0;
            if (words[3] >> 30 != 0 || address == 0) return true;
            if (descriptor.Footprint() is not { } footprint) return false;
            size = footprint;
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryResolveDirectBuffer(DirectBuffer* entry, int slot, Vector128<uint> key, uint* words, DirectRecipeStage stage, int index, out Vector128<uint> record)
        {
            ref var proof = ref _directProofs[slot];
            if (entry->Held >= HeldUnderImages)
            {
                if (entry->Key == key && HoldsUnderImages(in proof) && !_directStores.Reach(entry->Address, entry->Size) && entry->Held == (stage.Formatted[index] ? HeldFormattedUnderImages : HeldUnderImages))
                {
                    record = entry->Record;
                    return true;
                }
            }
            else if (entry->Held != 0 && entry->Key == key &&
                (entry->Size == 0 || (!DirectImagesOver(entry->Address, entry->Size) && DirectRangeHeld(ref proof, entry->Address, entry->Size))))
            {
                entry->Epoch = DirectEpochOver(entry->Address, entry->Size, _directBufferEpoch);
                record = entry->Record;
                return true;
            }

            entry->Epoch = 0;
            entry->Held = 0;
            entry->Key = key;
            record = NullDirectRecord();
            if (!TryFindDirectRange(words, out var address, out var size)) return MissDirect(DirectMiss.Footprint);
            if (size == 0)
            {
                _directViews[slot] = new DirectView(NullStorageBuffer(), 0);
                entry->Record = record;
                entry->Size = 0;
                entry->Held = 1;
                entry->Epoch = _directBufferEpoch;
                return true;
            }

            if (TryFindInGranule(address, size, out var around))
            {
                if (!TryWriteDirectBuffer(entry, slot, around, around.Offset(address), size, out record)) return false;
                entry->Epoch = _directBufferEpoch;
                return true;
            }

            var formatted = stage.Formatted[index];
            var readable = _guestMemory.ReadableBytes(address, size);
            if (readable != size)
            {
                if (readable == 0) return MissDirect(DirectMiss.Unreadable);
                if (_guestBacking.MayHoldBackedBytes(address + readable, size - readable) && _bufferCache.SparseBindingSize(address, size) != 0)
                    return MissDirect(DirectMiss.Sparse);
                size = readable;
            }

            GpuBuffer buffer;
            ulong offset;
            var clean = false;
            if (!DirectImagesOver(address, size) && TryFindCleanBuffer(address, size, out var found, out proof))
            {
                clean = true;
                (buffer, offset) = (found, found.Offset(address));
            }
            else
            {
                _directSlow = true;
                _directCommandValid = false;
                if (!_directUploads)
                {
                    _directUploads = true;
                    _bufferCache.BeginUploadBatch();
                }

                PublishImagesUnderAccess(formatted, written: false, address, size);
                (buffer, offset) = _bufferCache.ObtainBuffer(address, size, isWritten: false, isTexelBuffer: formatted, default, stage.Program.Hash);
            }

            if (!TryWriteDirectBuffer(entry, slot, buffer, offset, size, out record)) return false;
            entry->Address = address;
            entry->Size = size;
            if (!clean && DirectImagesOver(address, size))
            {
                HoldUnderImages(entry, out proof, formatted);
                return true;
            }

            if (clean || TryHoldDirectRange(buffer, address, size, out proof))
            {
                entry->Held = 1;
                entry->Epoch = DirectEpochOver(address, size, _directBufferEpoch);
                return true;
            }

            entry->Epoch = DirectEpochOver(address, size, _directTransientEpoch);
            return true;
        }

        private bool TryFindDirectIndices(DirectRecipe recipe, in DirectDraw draw, out VkBuffer buffer, out uint firstIndex)
        {
            var shift = recipe.IndexType == IndexType.Uint16 ? 1 : 2;
            var (found, offset) = ObtainDirectIndices(draw.IndexAddress, (ulong)draw.Count << shift);
            buffer = found.Handle;
            firstIndex = (uint)(offset >> shift);
            return ((offset & ((1ul << shift) - 1)) == 0 && offset >> shift <= uint.MaxValue) || MissDirect(DirectMiss.Table);
        }

        private void FindDirectStreams(DirectRecipe recipe, uint* words)
        {
            words += recipe.StreamWords;
            for (var index = 0; index < recipe.VertexStreams; index++)
            {
                var size = DirectVertexInput.StreamSize(words, index);
                if (size == 0)
                {
                    _directStreams[index] = ((IRenderHost)this).NullBuffer;
                    continue;
                }

                var (buffer, offset) = ObtainDirectIndices(DirectVertexInput.StreamAddress(words, index), size);
                _directStreams[index] = new BufferBinding(buffer.Handle.Handle, offset);
            }
        }

        private void BindDirectStreams(CommandBuffer command, int count)
        {
            var streams = _directStreams.AsSpan(0, count);
            if (VertexBuffersAlreadyBound(command, streams)) return;
            var buffers = stackalloc VkBuffer[count];
            var offsets = stackalloc ulong[count];
            for (var index = 0; index < count; index++) (buffers[index], offsets[index]) = (new VkBuffer(streams[index].Handle), streams[index].Offset);
            _vk.CmdBindVertexBuffers(command, 0, (uint)count, buffers, offsets);
        }

        private (GpuBuffer Buffer, ulong Offset) ObtainDirectIndices(ulong address, ulong size, bool allowStream = true)
        {
            ref var block = ref _directBlocks[(address >> DirectRangeShift) & ((1 << DirectBlockBits) - 1)];
            if (HoldsDirectIndices(ref block, address, size)) return (block.Buffer!, block.Buffer!.Offset(address));
            ref var exact = ref _directIndices[(address >> 1) * 0x9E37_79B9_7F4A_7C15ul >> (64 - DirectIndexBits)];
            if (HoldsDirectIndices(ref exact, address, size)) return (exact.Buffer!, exact.Buffer!.Offset(address));
            var clean = TryFindCleanBuffer(address, size, out var found, out var proof);
            var offset = clean ? found!.Offset(address) : 0;
            if (!clean)
            {
                _directSlow = true;
                _directCommandValid = false;
                (found, offset) = _bufferCache.ObtainBuffer(address, size, isWritten: false, allowStream: allowStream);
                if (found is GpuRingBuffer) return (found, offset);
            }

            var region = address & ~((1ul << DirectRangeShift) - 1);
            var begin = Math.Max(found!.RangeBegin, region);
            var end = Math.Min(found.RangeEnd, region + (1ul << DirectRangeShift));
            // Of two buffers in one block the larger keeps its entry: replacing it on every turn would obtain both again each time.
            if (address >= begin && address + size <= end && (block.Buffer is null || end - begin >= block.End - block.Begin) && !_directStores.Reach(begin, end - begin) && !_presenter.HasOverlappingPublications(begin, end - begin, includeLabels: true) &&
                TryHoldDirectRange(found, begin, end - begin, out var blockProof))
            {
                block = new DirectRange { Begin = begin, End = end, Epoch = _directBufferEpoch, Buffer = found, Proof = blockProof };
            }
            else if (clean || TryHoldDirectRange(found, address, size, out proof))
            {
                exact = new DirectRange { Begin = address, End = address + size, Epoch = DirectEpochOver(address, size, _directBufferEpoch), Buffer = found, Proof = proof };
            }

            return (found, offset);
        }

        private bool HoldsDirectIndices(ref DirectRange range, ulong address, ulong size)
        {
            if (range.Buffer is null || address < range.Begin || address + size > range.End) return false;
            if (range.Epoch == _directBufferEpoch) return true;
            if (!DirectRangeHeld(ref range.Proof, range.Begin, range.End - range.Begin))
            {
                range.Buffer = null;
                return false;
            }

            range.Epoch = DirectEpochOver(range.Begin, range.End - range.Begin, _directBufferEpoch);
            return true;
        }

        private BufferBinding ObtainDirectArguments(DirectRecipe recipe, in DirectDraw draw)
        {
            _directSlow = true;
            _directCommandValid = false;
            var (buffer, offset) = _bufferCache.ObtainBuffer(draw.Arguments, DrawArgumentBytes(recipe.Indexed, draw.Offsets), isWritten: false);
            _lastObtainedBuffer = buffer;
            return new BufferBinding(buffer.Handle.Handle, offset);
        }

        private bool TryReadDirectArguments(DirectRecipe recipe, in DirectDraw draw, long sequence, out int records)
        {
            ReadOnlySpan<uint> offsets = draw.Offsets;
            records = offsets.IsEmpty ? 1 : offsets.Length;
            var address = draw.Arguments;
            var indexed = recipe.Indexed;
            var bytes = DrawArgumentBytes(indexed, offsets);
            if ((address & 3) != 0 || records > DirectArgumentRecords) return MissDirect(DirectMiss.Arguments);
            foreach (var offset in offsets)
                if ((offset & 3) != 0) return MissDirect(DirectMiss.Arguments);
            if (MayHoldGpuWrites(address, bytes))
            {
                records = -records;
                return GuardsIndirectArguments || MissDirect(DirectMiss.Arguments);
            }

            var thread = _presenter._commandThread!;
            var allowed = _presenter.DrawIndirectFirstInstance;
            Span<uint> words = stackalloc uint[indexed ? 5 : 4];
            const int slotWords = (int)IndirectArgumentGuard.SlotWords;
            try
            {
                for (var index = 0; index < records; index++)
                {
                    var offset = offsets.IsEmpty ? 0u : offsets[index];
                    if (!thread.ReadOverlayBefore(address + offset, MemoryMarshal.AsBytes(words), sequence)) return MissDirect(DirectMiss.Arguments);
                    IndirectArgumentGuard.GuardDrawRecord(words, new Span<uint>(_directArguments + index * slotWords, slotWords), indexed, draw.Count, allowed);
                }
            }
            catch (SerialResolveRequiredException)
            {
                return MissDirect(DirectMiss.Arguments);
            }

            return true;
        }
    }
}
