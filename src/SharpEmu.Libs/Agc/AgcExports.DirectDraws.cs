// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Agc;

public static partial class AgcExports
{
    internal static readonly bool DirectDrawsEnabled = Environment.GetEnvironmentVariable("SHARPEMU_DIRECT_DRAWS") != "0" &&
        !RenderTrace.Enabled && !IndexedDrawTrace.Enabled;

    internal sealed partial class CommandStreamTranslation
    {
        private const double DirectIdleMicroseconds = 15;
        private DirectDrawProducer? _directDraws;
        private DirectCandidate? _directCandidate;
        private long _directSubmissions;

        private bool TryDirectDraw(ulong submitId, RegisterBanks banks, bool indexed, in DrawIndexedArguments indexedArguments,
            in DrawAutoArguments autoArguments, uint[]? offsets, out DirectCandidate? candidate)
        {
            candidate = null;
            if (!DirectDrawsEnabled || !Producing || _currentQueueId != 0 || LiveComparison.IsActive(LiveComparison.NoDirectDraws)) return false;
            var producer = _directDraws ??= new DirectDrawProducer(this);
            return producer.TryDraw(submitId, banks, indexed, in indexedArguments, in autoArguments, offsets, out candidate);
        }

        private bool TryDirectRun(ulong submitId, RegisterBanks banks, SubmittedDcbState state, in DrawIndexedArguments first, ReadOnlySpan<uint> offsets,
            out DirectCandidate? candidate)
        {
            candidate = null;
            if (!DirectDrawsEnabled || _executor is null || !TryDirectDraw(submitId, banks, true, in first, default, offsets.ToArray(), out candidate)) return false;
            if (RenderPhaseProfile.Enabled) Diagnostics.DispatchRunTally.NoteDraw();
            RecordIndexedDrawState(in first);
            RecordKnownColorTargets(state, banks);
            state.FrameDrawCount += (uint)offsets.Length;
            state.SawIndexedDraw = true;
            return true;
        }

        private void CompleteDirect(ref DirectCandidate? pending, ResolvedDraw? record, RenderExecutor executor)
        {
            if (pending is not { } candidate) return;
            pending = null;
            DirectDraws.Complete(candidate, record, executor);
        }

        private unsafe void RunDirectBatch(DirectBatch batch)
        {
            var index = batch.First;
            var recorded = 0;
            do
            {
                for (var published = batch.Published; index < published;)
                {
                    Volatile.Write(ref batch.Reached, index + 1);
                    var fast = _host.RecordDirect(batch, index, Math.Min(published, (index | (DirectStrand.Draws - 1)) + 1), _recorder!);
                    if (fast > 0)
                    {
                        index += fast;
                        _host.RunBetweenDirectDraws();
                        continue;
                    }

                    if ((++recorded & 15) == 0) _host.RunBetweenDirectDraws();
                    ref readonly var draw = ref batch.Draws[index++];
                    var record = _pool!.RentDraw();
                    DirectDraws.Fill(record, in draw, batch.Words + draw.Words);
                    _host.BeginDirectCapture(draw.Variant);
                    try
                    {
                        _recorder!.Record(record);
                    }
                    finally
                    {
                        _host.EndDirectCapture();
                    }
                }
            }
            while (!FinishesDirect(batch, index));
            if (batch.IsPart) return;
            _executor!.PendingWrites.Release(batch.Sequence);
            _directDraws!.Recycle(batch, index, _host.ReleaseDirectStrands(batch));
        }

        private static bool FinishesDirect(DirectBatch batch, int consumed)
        {
            if (batch.State == consumed << 1)
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                while (batch.State == consumed << 1 && System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMicroseconds < DirectIdleMicroseconds) Thread.SpinWait(8);
            }

            return batch.TryFinish(consumed);
        }

        internal sealed unsafe class DirectDrawProducer
        {
            private const int IndexSlots = 4096;
            private const int MaximumStates = 32768;
            private const int MaximumLargeBatches = 256;
            private const int MaximumSpareBatches = 128;
            private const int MaximumSpareSmallBatches = 1024;
            private const ulong VertexOffsetInRegister = 1ul << 24;
            private const ulong FirstInstanceInRegister = 1ul << 25;

            private struct IndexRange
            {
                public ulong Address;
                public ulong Size;
                public long Version;
            }

            private readonly CommandStreamTranslation _owner;
            private readonly AgingMap<DirectKey, DirectState> _states = new(MaximumStates);
            private readonly ConcurrentQueue<DirectBatch> _spare = new();
            private readonly ConcurrentQueue<DirectBatch> _spareSmall = new();
            private readonly DirectPrograms? _programs;
            private readonly DirectDescriptors _descriptors = new();
            private int _largeBatches;
            private readonly IndexRange[] _indexRanges = new IndexRange[IndexSlots];
            private readonly ulong[] _registerWords = GC.AllocateUninitializedArray<ulong>(ushort.MaxValue + 1, pinned: true);
            private readonly ulong* _registers;
            private DirectBatch? _batch;
            private bool _enqueued;
            private RegisterStampSet _stamps;
            private long _registrations = -1;
            private DirectKey _contextKey;
            private DirectKey _programKey;
            private DirectKey _userKey;
            private uint? _depthSize;
            private bool _hasContext;
            private DirectState? _last;
            private DirectKey _lastKey;
            private ulong _lastClass;
            private ulong _lastUserData;

            internal DirectDrawProducer(CommandStreamTranslation owner)
            {
                _owner = owner;
                _registers = (ulong*)Marshal.UnsafeAddrOfPinnedArrayElement(_registerWords, 0);
                if (owner._pipelines is { Frontend: not null } pipelines) _programs = new DirectPrograms(pipelines);
            }

            internal void Recycle(DirectBatch batch, int consumed, bool reusable)
            {
                if (!batch.Small) Interlocked.Decrement(ref _largeBatches);
                if (!reusable) return;
                Array.Clear(batch.Draws, 0, consumed);
                var spare = batch.Small ? _spareSmall : _spare;
                if (spare.Count < (batch.Small ? MaximumSpareSmallBatches : MaximumSpareBatches)) spare.Enqueue(batch);
            }

            internal DirectBatch NextBatch(int words, bool continues = false)
            {
                _enqueued = false;
                var small = words <= DirectBatch.SmallWords && (!continues || Volatile.Read(ref _largeBatches) >= MaximumLargeBatches);
                if (!small) Interlocked.Increment(ref _largeBatches);
                if ((small ? _spareSmall : _spare).TryDequeue(out var spare)) spare.Reset();
                else spare = new DirectBatch(small);
                return _batch = spare;
            }

            private DirectState? FindState(RegisterBanks banks, ulong drawClass)
            {
                var changed = false;
                var registrations = ShaderHeaderRegistry.Registrations;
                if (registrations != _registrations)
                {
                    _registrations = registrations;
                    _stamps[(int)RegisterStamp.ShaderPrograms] = 0;
                }

                if (!_hasContext || banks.Stamp(RegisterStamp.ColorTargets) != _stamps[(int)RegisterStamp.ColorTargets] ||
                    banks.Stamp(RegisterStamp.DepthTargets) != _stamps[(int)RegisterStamp.DepthTargets] ||
                    banks.Stamp(RegisterStamp.ShaderInterface) != _stamps[(int)RegisterStamp.ShaderInterface] ||
                    banks.Stamp(RegisterStamp.PipelineState) != _stamps[(int)RegisterStamp.PipelineState] ||
                    banks.Stamp(RegisterStamp.ContextDynamic) != _stamps[(int)RegisterStamp.ContextDynamic] || banks.CompositeDepthSizeXy != _depthSize)
                {
                    for (var stamp = RegisterStamp.ColorTargets; stamp <= RegisterStamp.ContextDynamic; stamp++) _stamps[(int)stamp] = banks.Stamp(stamp);
                    _depthSize = banks.CompositeDepthSizeXy;
                    _contextKey = DirectDigest.OfContext(banks.Context, _depthSize);
                    _hasContext = true;
                    changed = true;
                }

                if (banks.Stamp(RegisterStamp.ShaderPrograms) != _stamps[(int)RegisterStamp.ShaderPrograms])
                {
                    _stamps[(int)RegisterStamp.ShaderPrograms] = banks.Stamp(RegisterStamp.ShaderPrograms);
                    _programKey = DirectDigest.OfPrograms(banks.Shader, ShaderHeaderRegistry.VersionOf(banks.Shader));
                    changed = true;
                }

                if (banks.Stamp(RegisterStamp.UserConfig) != _stamps[(int)RegisterStamp.UserConfig])
                {
                    _stamps[(int)RegisterStamp.UserConfig] = banks.Stamp(RegisterStamp.UserConfig);
                    _userKey = DirectDigest.OfUserConfig(banks.UserConfig);
                    changed = true;
                }

                if (_programs is { } programs)
                {
                    if (!programs.TryIdentify(banks.Shader, _owner._host.DirectOrder + _owner._directSubmissions, out var replaced))
                    {
                        _last = null;
                        return null;
                    }

                    changed |= replaced;
                }

                var userData = DirectDigest.UndeclaredUserData(banks.Shader);
                if (!changed && _lastClass == drawClass && _lastUserData == userData && _last is { } last) return last;
                var digest = new DirectDigest(_contextKey);
                digest.Add(_programKey.Low, _programKey.High);
                digest.Add(_userKey.Low, _userKey.High);
                digest.Add(drawClass, userData);
                if (_programs is not null) digest.Add(_programs.VertexHash, _programs.PixelHash);
                var key = digest.Key;
                if (!_states.TryGet(key, out var state))
                {
                    state = new DirectState(key, (drawClass & (1ul << 26)) != 0)
                    {
                        VertexProgram = _programs?.VertexHash ?? 0,
                        PixelProgram = _programs?.PixelHash ?? 0,
                    };
                    _states.Add(key, state);
                }

                _lastClass = drawClass;
                _lastUserData = userData;
                _lastKey = key;
                return _last = state;
            }

            private void NoteRefused(DirectState state)
            {
                DirectDrawTally.Refused.Increment();
                if (!state.RetriesRefusal()) return;
                _last = state.Renewed();
                _states.Replace(_lastKey, _last);
                DirectDrawTally.Retried.Increment();
            }

            private bool IndicesMapped(ulong address, ulong size)
            {
                if (address == 0) return false;
                var version = GuestGpuMemoryHook.Current?.SpanVersion ?? 0;
                ref var range = ref _indexRanges[(int)(((address >> 1) * 0x9E37_79B9_7F4A_7C15ul ^ size * 0xC2B2_AE3D_27D4_EB4Ful) >> 52)];
                if (range.Address == address && range.Size == size && range.Version == version) return true;
                if (_owner._host.RenderHost!.ClampMappedIndexSize(address, size) != size) return false;
                range = new IndexRange { Address = address, Size = size, Version = version };
                return true;
            }

            private bool StreamsMapped(DirectVertexInput input, uint* words)
            {
                var streams = words + input.StreamOffset;
                for (var index = 0; index < input.AttributeCount; index++)
                {
                    var size = DirectVertexInput.StreamSize(streams, index);
                    if (size != 0 && !IndicesMapped(DirectVertexInput.StreamAddress(streams, index), size)) return false;
                }

                return true;
            }

            private static void AddFetchOffsets(DirectVertexInput input, uint* userData, ref DirectDraw draw, ulong drawClass, bool fromArguments, uint indexOffset)
            {
                if (fromArguments ? (drawClass & VertexOffsetInRegister) != 0 : indexOffset == 0)
                {
                    var offset = input.VertexOffset(userData);
                    if ((drawClass & 1) != 0) draw.VertexOffset += (int)offset;
                    else draw.FirstVertex += offset;
                }

                if (!fromArguments || (drawClass & FirstInstanceInRegister) != 0) draw.FirstInstance += input.InstanceOffset(userData);
            }

            internal bool TryDraw(ulong submitId, RegisterBanks banks, bool indexed, in DrawIndexedArguments indexedArguments, in DrawAutoArguments autoArguments,
                uint[]? offsets, out DirectCandidate? candidate)
            {
                candidate = null;
                DirectDrawTally.Draws.Increment();
                var draw = new DirectDraw
                {
                    SubmitId = submitId,
                    Offsets = offsets,
                    ObjectId = banks.UserConfig.ObjectId,
                    DepthBoundsMin = banks.Context.DepthBoundsMin,
                    DepthBoundsMax = banks.Context.DepthBoundsMax,
                };
                DrawOffsetSource source;
                ulong drawClass;
                if (indexed)
                {
                    if (indexedArguments.IndexCount == 0 || indexedArguments.InstanceCount == 0 || indexedArguments.IndexTypeAndSize > 1) return false;
                    source = indexedArguments.OffsetSource;
                    draw.PacketAddress = indexedArguments.PacketAddress;
                    draw.IndexAddress = indexedArguments.IndexAddress;
                    draw.Arguments = indexedArguments.IndirectArgumentsAddress;
                    draw.Count = indexedArguments.IndexCount;
                    draw.Instances = indexedArguments.InstanceCount;
                    draw.VertexOffset = indexedArguments.BaseVertex;
                    draw.FirstInstance = indexedArguments.FirstInstance;
                    drawClass = 1 | (ulong)(uint)(indexedArguments.StartInstanceUserData + 1) << 8 | (ulong)(uint)(indexedArguments.BaseVertexUserData + 1) << 16 |
                        (indexedArguments.BaseVertexInRegister ? VertexOffsetInRegister : 0) | (indexedArguments.FirstInstanceInRegister ? FirstInstanceInRegister : 0) |
                        (ulong)indexedArguments.IndexTypeAndSize << 32;
                }
                else
                {
                    if (autoArguments.IndirectArgumentsAddress == 0 && (autoArguments.VertexCount == 0 || autoArguments.InstanceCount == 0)) return false;
                    source = autoArguments.OffsetSource;
                    draw.PacketAddress = autoArguments.PacketAddress;
                    draw.Arguments = autoArguments.IndirectArgumentsAddress;
                    draw.Count = autoArguments.VertexCount;
                    draw.Instances = autoArguments.InstanceCount;
                    draw.FirstVertex = autoArguments.FirstVertex;
                    draw.FirstInstance = autoArguments.FirstInstance;
                    drawClass = (ulong)(uint)(autoArguments.StartInstanceUserData + 1) << 8 | (ulong)(uint)(autoArguments.BaseVertexUserData + 1) << 16 |
                        (autoArguments.FirstVertexInRegister ? VertexOffsetInRegister : 0) | (autoArguments.FirstInstanceInRegister ? FirstInstanceInRegister : 0);
                }

                if (draw.Arguments != 0) drawClass |= 1ul << 26;
                if (source == DrawOffsetSource.IndirectArguments) drawClass |= 1ul << 27;
                else
                {
                    if (draw.FirstInstance != 0) return false;
                    if (indexed) draw.VertexOffset += (int)banks.UserConfig.IndexOffset;
                    else draw.FirstVertex += banks.UserConfig.IndexOffset;
                }

                if (draw.Arguments == 0 && draw.Count == 4 && (GuestPrimitiveType)banks.UserConfig.PrimitiveType == GuestPrimitiveType.TriangleStrip &&
                    RenderExecutor.MayProgramClearCodes(banks.Context)) return false;
                var indexBytes = (indexedArguments.IndexTypeAndSize == 0 ? 2ul : 4ul) * draw.Count;
                if (indexed ? !IndicesMapped(draw.IndexAddress, indexBytes) || (draw.Arguments != 0 && indexBytes > RenderExecutor.MaxIndirectIndexBufferBytes)
                    : draw.Arguments != 0 && ((draw.Arguments & 3) != 0 || !IndicesMapped(draw.Arguments, RenderExecutor.AutoIndirectArgumentsSize)))
                {
                    DirectDrawTally.Unmapped.Increment();
                    return false;
                }

                if (FindState(banks, drawClass) is not { } state)
                {
                    DirectDrawTally.Unidentified.Increment();
                    return false;
                }

                var phase = state.Phase;
                // The first draw of a state goes on even so: its pipeline is made for it.
                if (state.LeavesNothing(banks.Context.QuadCoverage) ||
                    (draw.Arguments != 0 && offsets is null && phase != DirectState.Unknown && _owner._executor!.DrawsNothing(draw.Arguments)))
                {
                    return true;
                }

                if (phase != DirectState.Ready)
                {
                    if (phase == DirectState.Unknown)
                    {
                        DirectDrawTally.Unlearned.Increment();
                        candidate = new DirectCandidate(state, default, null);
                    }
                    else NoteRefused(state);
                    return false;
                }

                var batch = WritableBatch(state.WordCount);
                var words = batch.Words + batch.Used;
                if (!Evaluate(state, banks, words))
                {
                    DirectDrawTally.Unreadable.Increment();
                    return false;
                }

                var digest = new DirectDigest(state.Key);
                if (state.VertexInput is { } input)
                {
                    if (!StreamsMapped(input, words))
                    {
                        DirectDrawTally.Unmapped.Increment();
                        return false;
                    }

                    input.AddLayout(words, ref digest);
                    AddFetchOffsets(input, words + state.Vertex!.UserDataOffset, ref draw, drawClass, source == DrawOffsetSource.IndirectArguments, banks.UserConfig.IndexOffset);
                }

                if (_programs is not null)
                {
                    var converted = _descriptors.TryNormalize(state.Vertex!, words, ref digest) && (state.Pixel is not { } sampled || _descriptors.TryNormalize(sampled, words, ref digest));
                    state.NoteConversion(converted);
                    if (!converted)
                    {
                        DirectDrawTally.Unconverted.Increment();
                        return false;
                    }
                }

                digest.AddDescriptors(state.Vertex!.Table, words);
                if (state.Pixel is { } pixel) digest.AddDescriptors(pixel.Table, words + pixel.WordOffset);
                var key = digest.Key;
                var variant = state.Last;
                if (variant is null || variant.Key != key)
                {
                    variant = DirectDraws.Find(key);
                    if (variant is null)
                    {
                        DirectDrawTally.Unlearned.Increment();
                        candidate = new DirectCandidate(state, key, new ReadOnlySpan<uint>(words, state.WordCount).ToArray());
                        return false;
                    }

                    state.Last = variant;
                }

                if (variant.Refused)
                {
                    DirectDrawTally.Refused.Increment();
                    if (variant.RetriesRefusal())
                    {
                        state.Last = variant.Renewed();
                        DirectDraws.Replace(state.Last);
                        DirectDrawTally.Retried.Increment();
                    }

                    return false;
                }

                if (offsets is not null && !variant.Groupable) return false;
                if (_owner.IndirectArguments is { } window)
                {
                    if (!window.BeforeTargetWrites(variant.TargetSpans, offsets is null ? 0 : draw.Arguments) && offsets is not null) return false;
                    foreach (var mark in variant.WriteMarks) window.BeforeShaderWrite(mark.Address, mark.Size);
                }

                draw.Variant = variant;
                Append(batch, ref draw, words);
                DirectDrawTally.Direct.Increment();
                return true;
            }

            private DirectBatch WritableBatch(int words)
            {
                if (_batch is not { Open: true } batch) return NextBatch(words);
                if (batch.Fits(words)) return batch;
                Close(batch);
                return NextBatch(words, continues: true);
            }

            private void Close(DirectBatch batch)
            {
                var host = _owner._host;
                if (batch.Close(host.RecordsDirectStrands) is { } strand) host.DispatchDirectStrand(strand);
            }

            private bool Evaluate(DirectState state, RegisterBanks banks, uint* words)
            {
                var vertex = state.Vertex!;
                var scalars = banks.Shader.Vertex.GeometryUserScalars.ValueSpan(vertex.UserDataWords);
                if (!_owner._host.TryEvaluateDirect(vertex.Table, scalars, vertex.ShaderBase, words, _registers, state.VertexInput)) return false;
                scalars.CopyTo(new Span<uint>(words + vertex.UserDataOffset, vertex.UserDataWords));
                if (vertex.ClipPlaneWords != 0)
                {
                    var planes = MemoryMarshal.Cast<uint, Vector4>(new Span<uint>(words + vertex.ClipPlaneOffset, vertex.ClipPlaneWords));
                    if (vertex.Frontend?.TryWritePositionClipPlanes(banks.Context, planes) != true) return false;
                }
                if (state.Pixel is not { } pixel) return true;
                scalars = banks.Shader.Pixel.UserScalars.ValueSpan(pixel.UserDataWords);
                if (!_owner._host.TryEvaluateDirect(pixel.Table, scalars, pixel.ShaderBase, words + pixel.WordOffset, _registers)) return false;
                scalars.CopyTo(new Span<uint>(words + pixel.UserDataOffset, pixel.UserDataWords));
                if (pixel.QuadCoverageWord >= 0) words[pixel.QuadCoverageWord] = banks.Context.QuadCoverage;
                return true;
            }

            private void Append(DirectBatch batch, ref DirectDraw draw, uint* words)
            {
                var count = draw.Variant.State.WordCount;
                var sink = _owner.Sink!;
                var order = _owner._host.DirectOrder + _owner.GuestSyncs;
                if (_enqueued)
                {
                    if (sink.NextSequence == batch.Sequence + 1 && order == batch.Order)
                    {
                        Mark(batch, draw.Variant);
                        draw.Words = batch.Used;
                        batch.Draws[batch.Count] = draw;
                        batch.Used += count;
                        var next = batch.Count + 1;
                        var begin = next - DirectStrand.Draws;
                        var host = _owner._host;
                        var strand = next % DirectStrand.Draws == 0 && !batch.InSlice && Volatile.Read(ref batch.Reached) <= begin && host.RecordsDirectStrands ? batch.Split(begin, next) : null;
                        if (batch.TryPublish())
                        {
                            if (strand is not null) host.DispatchDirectStrand(strand);
                            return;
                        }
                    }

                    Close(batch);
                    batch = NextBatch(count);
                    Buffer.MemoryCopy(words, batch.Words, count * sizeof(uint), count * sizeof(uint));
                }

                batch.Sequence = sink.NextSequence;
                batch.Order = order;
                Mark(batch, draw.Variant);
                draw.Words = batch.Used;
                batch.Draws[batch.Count] = draw;
                batch.Used += count;
                batch.TryPublish();
                _enqueued = true;
                DirectDrawTally.Batches.Increment();
                if (sink.EnqueueDeferred(batch, isDraw: false) != batch.Sequence) throw _owner._host.Fatal("A direct draw batch was queued out of order.");
            }

            private void Mark(DirectBatch batch, DirectVariant variant)
            {
                if (batch.Targets != variant.TargetKey)
                {
                    batch.Targets = variant.TargetKey;
                    _owner._executor!.PendingWrites.MarkBatch(variant.TargetMarks, batch.Sequence);
                }

                if (variant.WriteMarks.Length == 0 || ReferenceEquals(batch.Written, variant)) return;
                batch.Written = variant;
                _owner._executor!.PendingWrites.MarkBatch(variant.WriteMarks, batch.Sequence);
            }
        }
    }
}
