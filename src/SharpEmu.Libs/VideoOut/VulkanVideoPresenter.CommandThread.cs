// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;

internal static partial class VulkanVideoPresenter
{
    // The command stream is interpreted on its own thread, which hands its work to the render thread
    // in stream order. Draws, dispatches, barriers, completions and the interpreter's own stores are
    // queued; a callback that returns a result waits for the render thread to run everything before it.
    private sealed class CommandThread : AgcExports.IDeferredWorkSink
    {
        // The thread runs this far ahead of the render thread at most: 4,096 items, or a larger configured depth, so it keeps
        // interpreting while the render side records and joins slices. Operand reads only drain the queue when a queued write
        // targets them, so the depth mostly costs memory; too shallow and the two threads take turns waiting on each other
        // (128 did, with draws resolving on the pool).
        private static readonly int MaxOutstanding =
            int.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_COMMAND_QUEUE_DEPTH"), out var depth) && depth > 4096 ? depth : 4096;

        // A producer waiting for room resumes once the queue is an eighth below its cap rather than half empty, so it
        // keeps overlapping the render side instead of waiting for it to drain.
        private static readonly int ResumeBelow = MaxOutstanding - MaxOutstanding / 8;

        private static readonly int SlicesAheadPerWorker =
            int.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_SLICES_AHEAD"), out var ahead) && ahead >= 1 ? ahead : 2;

        internal static string DescribeQueue() =>
            FormattableString.Invariant($"command queue depth={MaxOutstanding} slices ahead per worker={SlicesAheadPerWorker}");
        private const int ShadowSweepCount = 64;
        private const int StorePageShift = 12;

        internal enum Kind : byte
        {
            Deferred,
            Call,
            Write,
            Direct,
        }

        internal enum RangeKind : byte
        {
            None,
            Fill,
            Copy,
            Lod,
        }

        internal sealed class Item
        {
            public volatile bool EndsBurst;
            public Kind Kind;
            public bool IsDraw;
            public bool Graphics;
            public AgcExports.DeferredWork? Work;
            public Action? Action;
            // Takes its place among the occlusion queries when the segment around the call joins. The time of a clock is recorded in the segment.
            public PendingGuestPublications.Entry? Dump;
            public ulong Address;
            public byte[]? Data;
            // The store's length; a pooled Data can be longer.
            public int Length;
            public bool Kernel;
            public bool WordCopy;
            public bool Joined;
            public bool RecordedOnGpu;
            // A store over more than PendingStorePages.LargePages pages, kept as one range in the page index.
            public bool Large;
            // Data came from StoreBufferPool.Shared and returns there once the store lands.
            public bool Pooled;
            // The guest range a queued fill or copy writes; zero for other items.
            public ulong RangeSize;
            public RangeKind Range;
            public uint? FillWord;
            public long Sequence;
            // The item relies on what the guest stored before this time (NoteOrderPoint).
            public long OrderPoint;
            // The waits and completion releases the guest passed in front of the draw or dispatch.
            public long GuestSyncs;
            public bool Sync;
            public bool CarryableCall;
            public bool InSlice;
            public string? Label;
            public volatile bool Done;
            public Exception? Failure;
        }

        internal enum ShadowSource : byte
        {
            Dispatch,
            Fill,
            Copy,
            DeviceCopy,
        }

        private sealed class Shadow
        {
            public ulong Address;
            public int Length;
            public long Sequence;
            public KnownGpuWrite? Known;
            public ulong CopySource;
            public ShadowSource Source;
        }

        private sealed class Unit
        {
            public Item? Item;
            public RenderSlice? Slice;
        }

        private const int SliceItems = 96;
        internal const int MinimumSliceItems = 8;
        private const int RestInlineItems = 8;
        internal const int RestChunkItems = 32;
        // The fewest draws of a long batch that are cut off for a slice.
        private const int MinimumPartDraws = 16;
        internal const ulong SmallTransferBytes = 64;

        private readonly Presenter _presenter;
        private readonly CommandStreamQueue _queue;
        private readonly ICpuMemory _memory;
        private readonly List<Unit> _units = new();
        private int _unitHead;
        private string? _lastCutLabel;
        private int _recentHeadMisses, _partnerSize;
        private long _headJoinCost;
        private RenderSlice? _cutting;
        private readonly Action<AgcExports.DeferredWork> _runDeferred;
        private readonly Func<SliceResult> _runSlice;
        private readonly Thread _thread;
        // Times (GuestClock): of the newest point of the guest the stream passed, and of the render thread's last observation.
        private long _orderPoints;
        private long _observedOrderPoints;
        private readonly object _lock = new();
        private readonly CommandHandoff<Item> _handoff = new();
        private readonly List<Item> _draining = new();
        private int _drainIndex;
        private long _drainedSequence;
        private int _queuedSlices;
        private Item? _landingStore;
        private int _landingThread, _landingWaiters;
        private long _enqueued;
        private long _dispatchGeneration, _orderedThrough;

        internal void OrderDispatches() => _orderedThrough = _enqueued;

        // The native argument window ends on waits, releases, acquires and parser synchronizations.
        internal long OrderedThrough => _pendingContext is null && _orderedThrough < _enqueued &&
            _presenter._translation.IndirectArguments?.Generation == _dispatchGeneration ? _orderedThrough : long.MaxValue;
        private long _executed;
        private long _waitingForSequence = long.MaxValue;
        // What the producer sleeps on: room in the queue, or its synchronous item.
        private volatile bool _waitingForSpace;
        private volatile bool _waitingForSync;
        private volatile bool _consumerIdle;
        private volatile bool _stopping;
        private volatile Exception? _failure;

        // The interpreter's stores the render thread has not applied yet, oldest first; reads on
        // this thread see them over guest memory.
        private readonly object _writeLock = new();
        private readonly PublishedQueue<Item> _pendingWrites = new();
        private readonly PendingStorePages _storePages = new();
        private readonly ConcurrentDictionary<ulong, PublishedQueue<Item>> _storesByPage = new();
        private int _storePageQueues;
        private int _storePageSweepAt = StorePageSweepCount;
        private volatile int _pendingWriteCount;
        private long _storeVersion;
        private const int StorePageSweepCount = 4096;
        private const int LockFreeReadAttempts = 6;

        // The destinations of queued fills and copies; a read on this thread that overlaps one waits
        // for the render thread to run it.
        private readonly List<Item> _pendingRanges = new();
        private volatile int _pendingRangeCount;

        private readonly List<Shadow> _shadows = new();
        private volatile Shadow[] _shadowSnapshot = [];
        // The newest sequence and the address bounds of the snapshot, published with it: a shadow test returns at once
        // when no shadow can match.
        private volatile ShadowBounds _shadowBounds = ShadowBounds.Empty;

        private sealed record ShadowBounds(long Newest, ulong Low, ulong High)
        {
            public static readonly ShadowBounds Empty = new(long.MinValue, ulong.MaxValue, 0);
        }

        private static ShadowBounds BoundsOf(List<Shadow> shadows)
        {
            if (shadows.Count == 0)
            {
                return ShadowBounds.Empty;
            }

            var newest = long.MinValue;
            var low = ulong.MaxValue;
            var high = 0UL;
            foreach (var shadow in shadows)
            {
                newest = Math.Max(newest, shadow.Sequence);
                low = Math.Min(low, shadow.Address);
                high = Math.Max(high, shadow.Address + (ulong)shadow.Length);
            }

            return new ShadowBounds(newest, low, high);
        }
        private volatile Item[] _pendingRangeSnapshot = [];
        private long _shadowGeneration;

        private static readonly long RetryTicks = CommandStreamQueue.AllBlockedRetryMilliseconds * Stopwatch.Frequency / 1000L;

        public CommandThread(Presenter presenter, CommandStreamQueue queue, ICpuMemory memory, Action<AgcExports.DeferredWork> runDeferred, Func<SliceResult> runSlice)
        {
            _presenter = presenter;
            _queue = queue;
            _memory = memory;
            _runDeferred = runDeferred;
            _runSlice = runSlice;
            _thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu command stream" };
        }

        public void Start() => _thread.Start();

        public bool IsProducerThread => Environment.CurrentManagedThreadId == _thread.ManagedThreadId;

        private long Outstanding => Volatile.Read(ref _enqueued) - Volatile.Read(ref _executed);

        public bool HasWork => Outstanding != 0 || _failure is not null;

        // The sequence the next enqueued item gets: a pending submission context is enqueued in front of it.
        public long NextSequence => Volatile.Read(ref _enqueued) + (_pendingContext is null ? 1 : 2);

        public long Executed => Volatile.Read(ref _executed);

        public long ShadowGeneration => Volatile.Read(ref _shadowGeneration);

        // Whether a queued store of the stream lands on a page of the range.
        public bool HasPendingStores(ulong address, ulong size) => _pendingWriteCount != 0 && _storePages.Overlaps(address, size);

        // A large store has no page queues: a single-page overlay read it overlaps scans the ordered store queue instead.
        private void NotePendingStorePages(Item item, int delta)
        {
            var address = item.Address;
            var length = (ulong)item.Length;
            if (delta > 0)
            {
                _storePages.Add(address, length, item.Large);
            }
            else
            {
                _storePages.Remove(address, length, item.Large);
            }

            if (item.Large)
            {
                return;
            }

            var last = (address + length - 1) >> StorePageShift;
            for (var page = address >> StorePageShift; page <= last; page++)
            {
                if (delta > 0)
                {
                    if (_storesByPage.TryGetValue(page, out var queued))
                    {
                        queued.Enqueue(item);
                        continue;
                    }

                    queued = new PublishedQueue<Item>();
                    queued.Enqueue(item);
                    _storesByPage.TryAdd(page, queued);
                    if (++_storePageQueues >= _storePageSweepAt)
                    {
                        SweepStorePageQueues();
                    }
                }
                else if (_storesByPage.TryGetValue(page, out var queued))
                {
                    if (!ReferenceEquals(queued.Dequeue(), item))
                    {
                        throw SubmissionScheduler.Fatal("The command stream store index ran out of order.");
                    }
                }
            }
        }

        private void SweepStorePageQueues()
        {
            foreach (var entry in _storesByPage)
            {
                if (entry.Value.Count == 0 && _storesByPage.TryRemove(entry))
                {
                    _storePageQueues--;
                }
            }

            _storePageSweepAt = Math.Max(StorePageSweepCount, _storePageQueues * 2);
        }

        // Read by the render loop before it waits, so a queued item wakes it.
        public bool ConsumerIdle
        {
            set => _consumerIdle = value;
        }

        public bool IsAlive => _thread.IsAlive;

        // The producer side, on the command stream thread.

        public long EnqueueDeferred(AgcExports.DeferredWork work, bool isDraw)
        {
            var item = NewDeferred(work, isDraw);
            Enqueue(item);
            return item.Sequence;
        }

        private Item?[]? _drawItems;
        private int _drawSlot;
        private long _drawReusableThrough;

        private Item NewDeferred(AgcExports.DeferredWork work, bool isDraw)
        {
            Item item;
            if (isDraw && work is AgcExports.DeferredDraw)
            {
                // The producer can wrap before the recyclers drain, even with a 4096-item outstanding limit.
                const int capacity = 8192;
                var slots = _drawItems ??= new Item?[capacity];
                ref var slot = ref slots[unchecked(_drawSlot++) & (capacity - 1)];
                if (slot is null) item = slot = new Item();
                else if (slot.Sequence != 0 && slot.Sequence <= Volatile.Read(ref _drawReusableThrough)) item = slot;
                else item = new Item();
            }
            else item = new Item();

            item.Kind = work is Gpu.Direct.DirectBatch ? Kind.Direct : Kind.Deferred;
            item.IsDraw = isDraw;
            item.Graphics = _presenter._translation?.PostingGraphics == true;
            item.Work = work;
            item.OrderPoint = Volatile.Read(ref _orderPoints);
            item.GuestSyncs = _presenter._translation?.GuestSyncs ?? 0;
            return item;
        }

        private int FinishBatch(int ran)
        {
            // All joined workers have signalled completion here. Recyclers may still hold the items.
            if (_drawItems is not null && Backlog == 0) Volatile.Write(ref _drawReusableThrough, Executed);
            return ran;
        }

        public void Post(Action action, [CallerMemberName] string caller = "")
        {
            Presenter.NotePost(caller);
            Enqueue(new Item { Kind = Kind.Call, Action = action, Label = caller });
        }

        public void PostHeldWrite(PendingGuestPublications.Entry entry, Action action, [CallerMemberName] string caller = "")
        {
            Presenter.NotePost(caller);
            Enqueue(new Item
            {
                Kind = Kind.Write, Address = entry.Address, Length = (int)entry.Size, Action = action, Label = caller,
                Graphics = _presenter._translation?.PostingGraphics == true,
                OrderPoint = Volatile.Read(ref _orderPoints),
            });
        }

        // Only the producer touches this slot. A submission that blocks before posting
        // any work must not interrupt rendering for the preceding queue.
        private Item? _pendingContext;

        public void PostSubmissionContext(Action action, [CallerMemberName] string caller = "")
        {
            EnsureProducerThread();
            _pendingContext = new Item { Kind = Kind.Call, Action = action, CarryableCall = true, Label = caller };
        }

        // An asynchronous call eligible for storage beside the preceding slice. It still cuts recording.
        public void PostBetweenSegments(Action action, [CallerMemberName] string caller = "")
        {
            Presenter.NotePost(caller);
            Enqueue(new Item { Kind = Kind.Call, Action = action, CarryableCall = true, Label = caller });
        }

        private static readonly bool SliceLabels = Environment.GetEnvironmentVariable("SHARPEMU_SLICE_LABELS") != "0";

        // The render thread runs the call when it joins the segment around it, in order with the segment's stores.
        public void PostInSlice(Action action, PendingGuestPublications.Entry? dump = null, [CallerMemberName] string caller = "")
        {
            Presenter.NotePost(caller);
            Enqueue(new Item
            {
                Kind = Kind.Call, Action = action, Dump = dump, CarryableCall = true, InSlice = SliceLabels, Label = caller,
                Graphics = _presenter._translation?.PostingGraphics == true,
                OrderPoint = Volatile.Read(ref _orderPoints),
            });
        }

        public void Run(Action action, [CallerMemberName] string caller = "")
        {
            var started = Stopwatch.GetTimestamp();
            var item = new Item { Kind = Kind.Call, Action = action, Sync = true, Label = caller };
            Enqueue(item);
            var previous = _producerState;
            _producerState = ProducerRunWait;
            // The frame waits for everything queued before the call, as it waits for a pipeline compile: a scene that
            // creates and uploads thousands of images keeps it for many seconds.
            using (HostCompileStall.Shared.BeginCatchUp())
            {
                WaitFor(item);
            }

            _producerState = previous;
            var elapsed = Stopwatch.GetTimestamp() - started;
            Diagnostics.PacketHandlerTally.WaitedTicks += elapsed;
            Presenter.NoteRoundTrip(caller, elapsed);
        }

        public T Run<T>(Func<T> function, [CallerMemberName] string caller = "")
        {
            T result = default!;
            Run(() => { result = function(); }, caller);
            return result;
        }

        internal const int ProducerBusy = 0;
        internal const int ProducerIdle = 1;
        internal const int ProducerBlocked = 2;
        internal const int ProducerSpaceWait = 3;
        internal const int ProducerRunWait = 4;
        private volatile int _producerState;

        // Interpreting, or waiting on the render thread for space or a round trip: the stream is still producing its frame.
        internal bool Producing => _producerState is ProducerBusy or ProducerSpaceWait or ProducerRunWait;

        // Every queue waits on a label.
        internal bool Blocked => _producerState == ProducerBlocked;

        public void PostWrite(ulong address, ReadOnlySpan<byte> data, bool kernel = false) => PostOwnedWrite(address, data.ToArray(), kernel);

        public void PostOwnedWrite(ulong address, byte[] data, bool kernel) => PostStore(address, data, data.Length, kernel, pooled: false);

        public void PostWordCopy(ulong address, byte[] data, int length, bool pooled) =>
            PostStore(address, data, length, kernel: true, pooled: pooled, wordCopy: true);

        private readonly Item?[] _lastLabels = new Item?[CommandStreamQueue.QueueCount];
        private ulong _labelQueues;

        // A label that already retired simply misses the hint. The consumer alone
        // decides whether to submit and always publishes the store in stream order.
        private void MarkBurstEnds()
        {
            while (_labelQueues != 0)
            {
                var queue = System.Numerics.BitOperations.TrailingZeroCount(_labelQueues);
                _labelQueues &= _labelQueues - 1;
                _lastLabels[queue]!.EndsBurst = true;
                _lastLabels[queue] = null;
            }
        }

        private void PostStore(ulong address, byte[] data, int length, bool kernel, bool pooled, bool wordCopy = false)
        {
            EnsureProducerThread();
            var item = new Item
            {
                Kind = Kind.Write, Address = address, Data = data, Length = length, Kernel = kernel, Pooled = pooled, WordCopy = wordCopy,
                Large = PendingStorePages.IsLarge(address, (ulong)length),
                Label = wordCopy ? "WordCopy" : kernel ? "KernelStore" : "Store",
                Graphics = _presenter._translation?.PostingGraphics == true,
                OrderPoint = Volatile.Read(ref _orderPoints),
            };
            var queue = GpuCommandInterpreter.PostingLabelQueue - 1;
            if ((uint)queue < CommandStreamQueue.QueueCount && !kernel && !wordCopy)
            {
                _lastLabels[queue] = item;
                _labelQueues |= 1UL << queue;
            }
            lock (_writeLock)
            {
                _pendingWrites.Enqueue(item);
                NotePendingStorePages(item, 1);
                _pendingWriteCount = _pendingWrites.Count;
            }

            Gpu.Direct.GuestChangeStamps.Note(address, (ulong)length);
            EnqueueOwned(item);
        }

        // A fill or copy the render thread runs in order; reads of its destination wait for it.
        public long PostRange(Action action, ulong address, ulong size, RangeKind kind, uint? fillWord = null)
        {
            EnsureProducerThread();
            var item = new Item
            {
                Kind = Kind.Call, Action = action, Address = address, RangeSize = size, Range = kind, FillWord = fillWord,
                Label = kind switch { RangeKind.Fill => "RangeFill", RangeKind.Copy => "RangeCopy", RangeKind.Lod => "RangeLod", _ => "Range" },
            };
            if (size != 0)
            {
                lock (_writeLock)
                {
                    _pendingRanges.Add(item);
                    _pendingRangeCount = _pendingRanges.Count;
                    _pendingRangeSnapshot = _pendingRanges.ToArray();
                }

                Gpu.Direct.GuestChangeStamps.Note(address, size);
            }

            EnqueueOwned(item);
            if (kind is RangeKind.Fill or RangeKind.Copy)
            {
                NoteMetadataWrite(item.Sequence, address, size);
            }

            return item.Sequence;
        }

        internal readonly record struct MetadataWrite(long Sequence, ulong Address, ulong End, uint? Fill);

        private const int MetadataWriteCapacity = 256;
        private readonly MetadataWrite[] _metadataWrites = new MetadataWrite[MetadataWriteCapacity];
        private long _metadataWriteCount;

        public void NoteMetadataWrite(long sequence, ulong address, ulong size, uint? fill = null)
        {
            if (address == 0 || size == 0 || size > ulong.MaxValue - address)
            {
                return;
            }

            var count = _metadataWriteCount;
            _metadataWrites[count & (MetadataWriteCapacity - 1)] = new MetadataWrite(sequence, address, address + size, fill);
            Volatile.Write(ref _metadataWriteCount, count + 1);
        }

        // Without one its sequence is zero.
        public MetadataWrite LatestPendingMetadataWrite(ulong address, ulong size, long after, long before)
        {
            var count = Volatile.Read(ref _metadataWriteCount);
            var end = address + Math.Max(size, 1UL);
            for (var index = count - 1; index >= 0 && count - index < MetadataWriteCapacity; index--)
            {
                var write = _metadataWrites[index & (MetadataWriteCapacity - 1)];
                Volatile.ReadBarrier();
                if (Volatile.Read(ref _metadataWriteCount) - index >= MetadataWriteCapacity)
                {
                    return default;
                }

                if (write.Sequence <= after)
                {
                    return default;
                }

                if (write.Sequence < before && write.Address < end && address < write.End)
                {
                    return write;
                }
            }

            return default;
        }

        // Runs every queued item when one of them is a fill or copy into this range.
        public void WaitForPendingRange(ulong address, ulong size)
        {
            if (_pendingRangeCount == 0 || !TryFindPendingRange(address, size, out var pending))
            {
                return;
            }

            var started = Diagnostics.CommandThreadTally.Enabled ? Stopwatch.GetTimestamp() : 0;
            Run(static () => { });
            if (started != 0)
            {
                Diagnostics.CommandThreadTally.NoteRangeWait(Stopwatch.GetTimestamp() - started, RangeBucket(pending));
            }
        }

        public bool HasPendingRange(ulong address, ulong size) => _pendingRangeCount != 0 && TryFindPendingRange(address, size, out _);

        public bool HasPendingRangeAfter(ulong address, ulong size, long afterSequence) => HasPendingRangeBetween(address, size, afterSequence, long.MaxValue);

        public bool HasPendingRangeBetween(ulong address, ulong size, long afterSequence, long beforeSequence)
        {
            if (_pendingRangeCount == 0)
            {
                return false;
            }

            lock (_writeLock)
            {
                foreach (var pending in _pendingRanges)
                {
                    if (pending.Sequence > afterSequence && pending.Sequence < beforeSequence &&
                        address < pending.Address + pending.RangeSize && pending.Address < address + size)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        public bool TryReadPendingFill(ulong address, Span<byte> destination, out long sequence)
        {
            sequence = 0;
            if (_pendingRangeCount == 0 || HasShadow(address, (ulong)destination.Length))
            {
                return false;
            }

            var end = address + (ulong)destination.Length;
            lock (_writeLock)
            {
                Item? newest = null;
                foreach (var pending in _pendingRanges)
                {
                    if (address < pending.Address + pending.RangeSize && pending.Address < end && (newest is null || pending.Sequence > newest.Sequence))
                    {
                        newest = pending;
                    }
                }

                if (newest is not { FillWord: { } word } || address < newest.Address || end > newest.Address + newest.RangeSize)
                {
                    return false;
                }

                for (var index = 0; index < destination.Length; index++)
                {
                    destination[index] = (byte)(word >> (int)((address + (ulong)index & 3) * 8));
                }

                sequence = newest.Sequence;
                ApplyPendingStoresLocked(address, destination, sequence);
                return true;
            }
        }

        private static int RangeBucket(Item pending) => pending.Range switch
        {
            RangeKind.Fill => pending.RangeSize <= SmallTransferBytes ? 0 : 1,
            RangeKind.Copy => pending.RangeSize <= SmallTransferBytes ? 2 : 3,
            _ => 4,
        };

        private bool TryFindPendingRange(ulong address, ulong size, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Item? found)
        {
            foreach (var pending in _pendingRangeSnapshot)
            {
                if (!pending.Done && address < pending.Address + pending.RangeSize && pending.Address < address + size)
                {
                    found = pending;
                    return true;
                }
            }

            found = null;
            return false;
        }

        public void NoteKnownWrite(KnownGpuWrite known, long sequence) => NoteKnownWrite(known, sequence, ShadowSource.Dispatch);

        public void NoteKnownWrite(KnownGpuWrite known, long sequence, ShadowSource source) =>
            AddShadow(new Shadow { Address = known.Address, Length = known.ByteCount, Sequence = sequence, Known = known, Source = source });

        public void NoteDeviceCopy(ulong destination, ulong source, ulong bytes, long sequence)
        {
            if (ForwardDeviceCopies && !SharpEmu.HLE.Diagnostics.LiveComparison.IsActive(SharpEmu.HLE.Diagnostics.LiveComparison.NoCopyMirror) && bytes is not 0 and <= int.MaxValue)
            {
                AddShadow(new Shadow { Address = destination, Length = (int)bytes, Sequence = sequence, CopySource = source, Source = ShadowSource.DeviceCopy });
            }
        }

        private static readonly bool ForwardDeviceCopies = Environment.GetEnvironmentVariable("SHARPEMU_FORWARD_DEVICE_COPIES") != "0";

        private void AddShadow(Shadow shadow)
        {
            lock (_writeLock)
            {
                if (_shadows.Count >= ShadowSweepCount)
                {
                    SweepShadows();
                }

                _shadows.Add(shadow);
                _shadowSnapshot = _shadows.ToArray();
                _shadowBounds = BoundsOf(_shadows);
            }

            Interlocked.Increment(ref _shadowGeneration);
            Gpu.Direct.GuestChangeStamps.Note(shadow.Address, (ulong)shadow.Length);
        }

        private bool TryReadDeviceCopy(Shadow shadow, ulong address, Span<byte> destination)
        {
            var source = shadow.CopySource + (address - shadow.Address);
            var size = (ulong)destination.Length;
            if (HasPendingStores(source, size) || HasPendingRange(source, size) || HasShadowBefore(source, size, shadow.Sequence) ||
                !_presenter.TryReadDeviceCopySource(source, destination))
            {
                return false;
            }

            lock (_writeLock)
            {
                if (Volatile.Read(ref _executed) >= shadow.Sequence)
                {
                    return false;
                }

                ApplyPendingStoresLocked(address, destination, shadow.Sequence);
                return true;
            }
        }

        // What a copy of the stream brought there (GuestBufferCache.TryReadCopiedBytes), with the stores applied that are queued in front of the reader. A store that lands
        // meanwhile is still queued, or has taken its bytes out.
        public bool TryReadCopied(ulong address, Span<byte> destination, long beforeSequence = long.MaxValue)
        {
            lock (_writeLock)
            {
                if (!_presenter._bufferCache.TryReadCopiedBytes(address, destination, _presenter._translation.PendingWrites is { HasUnplaced: true })) return false;
                ApplyPendingStoresLocked(address, destination, 0, beforeSequence);
                return true;
            }
        }

        private void SweepShadows()
        {
            var executed = Volatile.Read(ref _executed);
            var kept = 0;
            for (var index = 0; index < _shadows.Count; index++)
            {
                var shadow = _shadows[index];
                if (shadow.Sequence <= executed)
                {
                    continue;
                }

                _shadows[kept++] = shadow;
            }

            _shadows.RemoveRange(kept, _shadows.Count - kept);
            _shadowSnapshot = _shadows.ToArray();
            _shadowBounds = BoundsOf(_shadows);
        }

        public bool HasShadow(ulong address, ulong size) => HasShadowBefore(address, size, long.MaxValue);

        // A known write of a dispatch between the executed position and this stream position.
        public bool HasShadowBefore(ulong address, ulong size, long sequence)
        {
            var executed = Volatile.Read(ref _executed);
            var end = address + size;
            var bounds = _shadowBounds;
            if (bounds.Newest <= executed || end <= bounds.Low || bounds.High <= address)
            {
                return false;
            }

            foreach (var shadow in _shadowSnapshot)
            {
                if (shadow.Sequence > executed && shadow.Sequence < sequence && address < shadow.Address + (ulong)shadow.Length && shadow.Address < end)
                {
                    return true;
                }
            }

            return false;
        }

        // Whether the item has run: a joined segment releases its writes before the executed position moves past them. Asked after the look for newer
        // writes, because one that was released in between has replaced the known value of an earlier item.
        public bool HasRun(long sequence) =>
            Volatile.Read(ref _executed) >= sequence || _presenter._translation?.PendingWrites is { } pending && pending.Released >= sequence;

        public bool TryReadShadow(ulong address, Span<byte> destination, out long sequence, out ShadowSource source) =>
            TryReadShadowBefore(address, destination, long.MaxValue, out sequence, out source);

        // The newest known write before the stream position that covers the range, with the stores
        // between the two applied.
        public bool TryReadShadowBefore(ulong address, Span<byte> destination, long beforeSequence, out long sequence, out ShadowSource source)
        {
            sequence = 0;
            source = ShadowSource.Dispatch;
            if (!HasShadowBefore(address, (ulong)destination.Length, beforeSequence))
            {
                return false;
            }

            var end = address + (ulong)destination.Length;
            Shadow? copy = null;
            lock (_writeLock)
            {
                var executed = Volatile.Read(ref _executed);
                for (var index = _shadows.Count - 1; index >= 0; index--)
                {
                    var shadow = _shadows[index];
                    var shadowEnd = shadow.Address + (ulong)shadow.Length;
                    if (shadow.Sequence <= executed || shadow.Sequence >= beforeSequence || address >= shadowEnd || end <= shadow.Address)
                    {
                        continue;
                    }

                    if (address < shadow.Address || end > shadowEnd)
                    {
                        return false;
                    }

                    if (shadow.Known is not { } known)
                    {
                        copy = shadow;
                        break;
                    }

                    if (!known.TryCopyWords((int)(address - shadow.Address), destination))
                    {
                        return false;
                    }

                    known.NoteRead();
                    sequence = shadow.Sequence;
                    source = shadow.Source;
                    ApplyPendingStoresLocked(address, destination, shadow.Sequence, beforeSequence);
                    return true;
                }
            }

            if (copy is null || !IsProducerThread || !TryReadDeviceCopy(copy, address, destination))
            {
                return false;
            }

            sequence = copy.Sequence;
            source = copy.Source;
            return true;
        }

        // Guest memory as the stream sees it: with its own stores applied, queued or not.
        public bool ReadOverlay(ulong address, Span<byte> destination)
        {
            WaitForPendingRange(address, (ulong)destination.Length);
            if (!HasPendingStores(address, (ulong)destination.Length))
            {
                return _memory.TryRead(address, destination);
            }

            return ReadWithPendingStores(address, destination, long.MaxValue);
        }

        // Tests: ReadOverlay into a new array.
        internal byte[] ReadOverlayForTest(ulong address, int length)
        {
            var bytes = new byte[length];
            return ReadOverlay(address, bytes) ? bytes : throw new InvalidOperationException("The overlay read failed.");
        }

        internal byte[] ReadOverlayBeforeForTest(ulong address, int length, long sequence)
        {
            var bytes = new byte[length];
            return ReadOverlayBefore(address, bytes, sequence) ? bytes : throw new InvalidOperationException("The overlay read failed.");
        }

        // Guest memory as a draw at this stream position sees it: the queued stores before it applied,
        // none of the later ones. A queued fill or copy before it into the range cannot be read ahead.
        public bool ReadOverlayBefore(ulong address, Span<byte> destination, long sequence)
        {
            var size = (ulong)destination.Length;
            ThrowIfPendingRangeBefore(address, size, sequence);
            return HasPendingStores(address, size) ? ReadWithPendingStores(address, destination, sequence) : _memory.TryRead(address, destination);
        }

        private void ThrowIfPendingRangeBefore(ulong address, ulong size, long sequence)
        {
            if (_pendingRangeCount == 0)
            {
                return;
            }

            foreach (var pending in _pendingRangeSnapshot)
            {
                if (pending.Sequence != 0 && pending.Sequence < sequence && address < pending.Address + pending.RangeSize && pending.Address < address + size)
                {
                    throw new SerialResolveRequiredException("pending range read");
                }
            }
        }

        private bool ReadWithPendingStores(ulong address, Span<byte> destination, long beforeSequence)
        {
            if (TryReadWithPendingStoresLockFree(address, destination, beforeSequence, out var read))
            {
                return read;
            }

            lock (_writeLock)
            {
                AwaitLanding(address, destination.Length);
                if (!_memory.TryRead(address, destination))
                {
                    return false;
                }

                ApplyPendingStoresLocked(address, destination, 0, beforeSequence);
                return true;
            }
        }

        // A covering store replaces all older bytes. Later partial stores still apply in stream order.
        public bool TryReadQueuedStore(ulong address, Span<byte> destination)
        {
            var size = (ulong)destination.Length;
            if (!HasPendingStores(address, size)) return false;
            lock (_writeLock)
            {
                var sequence = 0L;
                foreach (var write in !_storePages.HasLarge && _storesByPage.TryGetValue(address >> StorePageShift, out var queued) ? queued : _pendingWrites)
                    if (write.Address <= address && address + size <= write.Address + (ulong)write.Length) sequence = write.Sequence;
                if (sequence == 0 || HasPendingRangeAfter(address, size, sequence) || (_presenter._translation.PendingWrites is { } pending &&
                    (pending.HasUnplaced || pending.HasPendingBetween(address, size, sequence, long.MaxValue)))) return false;
                ApplyPendingStoresLocked(address, destination, 0);
                return true;
            }
        }

        private bool TryReadWithPendingStoresLockFree(ulong address, Span<byte> destination, long beforeSequence, out bool read)
        {
            for (var attempt = 0; attempt < LockFreeReadAttempts; attempt++)
            {
                var version = Volatile.Read(ref _storeVersion);
                if ((version & 1) == 0)
                {
                    read = _memory.TryRead(address, destination);
                    if (!read || TryApplyPendingStoresLockFree(address, destination, beforeSequence))
                    {
                        Interlocked.MemoryBarrier();
                        if (Volatile.Read(ref _storeVersion) == version)
                        {
                            return true;
                        }
                    }
                }

                Thread.SpinWait(4 << attempt);
            }

            read = false;
            return false;
        }

        private bool TryApplyPendingStoresLockFree(ulong address, Span<byte> destination, long beforeSequence)
        {
            var end = address + (ulong)destination.Length;
            var page = address >> StorePageShift;
            PublishedQueue<Item>? queued;
            if (page == (end - 1) >> StorePageShift && !_storePages.OverlapsLargeAnyThread(address, end))
            {
                if (!_storesByPage.TryGetValue(page, out queued))
                {
                    return true;
                }
            }
            else
            {
                queued = _pendingWrites;
            }

            var view = queued.Read();
            if (!view.Consistent)
            {
                return false;
            }

            for (var position = view.Head; position < view.Tail; position++)
            {
                if (view.At(position) is not { } write || Volatile.Read(ref write.Data) is not { } data)
                {
                    return false;
                }

                ApplyPendingStore(write, data, address, end, destination, 0, beforeSequence);
            }

            return true;
        }

        private void ApplyPendingStoresLocked(ulong address, Span<byte> destination, long afterSequence, long beforeSequence = long.MaxValue)
        {
            var end = address + (ulong)destination.Length;
            var page = address >> StorePageShift;
            if (page == (end - 1) >> StorePageShift && (!_storePages.HasLarge || !_storePages.OverlapsLarge(address, end)))
            {
                if (_storesByPage.TryGetValue(page, out var queued))
                {
                    foreach (var write in queued)
                    {
                        ApplyPendingStore(write, write.Data!, address, end, destination, afterSequence, beforeSequence);
                    }
                }

                return;
            }

            foreach (var write in _pendingWrites)
            {
                ApplyPendingStore(write, write.Data!, address, end, destination, afterSequence, beforeSequence);
            }
        }

        private static void ApplyPendingStore(Item write, byte[] data, ulong address, ulong end, Span<byte> destination, long afterSequence, long beforeSequence)
        {
            var writeEnd = write.Address + (ulong)write.Length;
            if (write.Sequence <= afterSequence || write.Address >= end || writeEnd <= address ||
                (beforeSequence != long.MaxValue && (write.Sequence == 0 || write.Sequence >= beforeSequence)))
            {
                return;
            }

            var start = Math.Max(address, write.Address);
            var stop = Math.Min(end, writeEnd);
            data.AsSpan((int)(start - write.Address), (int)(stop - start))
                .CopyTo(destination[(int)(start - address)..]);
        }

        private void EnsureProducerThread()
        {
            if (!IsProducerThread)
            {
                throw new InvalidOperationException("Only the command stream thread can publish render work.");
            }
        }

        private void Enqueue(Item item)
        {
            EnsureProducerThread();
            EnqueueOwned(item);
        }

        private void EnqueueOwned(Item item)
        {
            FlushPendingContext();
            EnqueueOne(item);
        }

        private void FlushPendingContext()
        {
            if (_pendingContext is { } context)
            {
                _pendingContext = null;
                Presenter.NotePost(context.Label!);
                EnqueueOne(context);
            }
        }

        private Gpu.Direct.DirectBatch? _openBatch;
        private long _openSequence;

        private void EnqueueOne(Item item)
        {
            ThrowIfFailed();
            if (_openBatch is { } open)
            {
                _openBatch = null;
                if (open.Sequence == _openSequence && open.Close(_presenter.RecordsDirectStrands) is { } strand) _presenter.DispatchDirectStrand(strand);
            }

            if (item.Kind == Kind.Direct)
            {
                _openBatch = (Gpu.Direct.DirectBatch)item.Work!;
                _openSequence = _openBatch.Sequence;
            }

            if (Outstanding >= MaxOutstanding)
            {
                WaitForSpace();
            }

            // Only the interpreter posts. Publish the initialized slot before testing the render thread's idle flag.
            item.Sequence = _enqueued + 1;
            if (item.Dump is { } dump) Volatile.Write(ref dump.Sequence, item.Sequence);
            if (item.Work is not { IsDispatch: true }) _orderedThrough = item.Sequence;
            else if (_presenter._translation?.IndirectArguments is { } window && window.Generation != _dispatchGeneration)
            {
                OrderDispatches();
                _dispatchGeneration = window.Generation;
            }
            _handoff.Add(item);
            Interlocked.Exchange(ref _enqueued, item.Sequence);
            if (_consumerIdle || item.Sync)
            {
                Presenter.WakeRenderThread();
            }
        }

        private void WaitForSpace()
        {
            var previous = _producerState;
            _producerState = ProducerSpaceWait;
            var started = Stopwatch.GetTimestamp();
            try
            {
                // The frame waits for the render thread to catch up, as it waits in Run.
                using var stall = HostCompileStall.Shared.BeginCatchUp();
                WaitForSpaceTimed();
            }
            finally
            {
                _producerState = previous;
                Diagnostics.PacketHandlerTally.WaitedTicks += Stopwatch.GetTimestamp() - started;
            }
        }

        private void WaitForSpaceTimed()
        {
            var started = Diagnostics.CommandThreadTally.Enabled ? Stopwatch.GetTimestamp() : 0;
            try
            {
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandSpaceWait))
                {
                    WaitForSpaceCore();
                }
            }
            finally
            {
                if (started != 0)
                {
                    Diagnostics.CommandThreadTally.NoteSpaceWait(Stopwatch.GetTimestamp() - started);
                }
            }
        }

        private void WaitForSpaceCore()
        {
            lock (_lock)
            {
                // The flag is set before the check: the render thread reads it after it changes what is checked.
                for (;;)
                {
                    _waitingForSpace = true;
                    Interlocked.MemoryBarrier();
                    if (Outstanding < ResumeBelow || _failure is not null)
                    {
                        break;
                    }

                    Monitor.Wait(_lock, 10);
                }

                _waitingForSpace = false;
            }

            ThrowIfFailed();
        }

        public void WaitPending(long sequence)
        {
            if (Volatile.Read(ref _executed) >= sequence)
            {
                return;
            }

            var started = Diagnostics.CommandThreadTally.Enabled ? Stopwatch.GetTimestamp() : 0;
            var spinner = new SpinWait();
            for (var spin = 0; spin < 100 && Volatile.Read(ref _executed) < sequence; spin++)
            {
                spinner.SpinOnce(sleep1Threshold: -1);
            }

            if (Volatile.Read(ref _executed) < sequence)
            {
                lock (_lock)
                {
                    for (;;)
                    {
                        Volatile.Write(ref _waitingForSequence, sequence);
                        Interlocked.MemoryBarrier();
                        if (Volatile.Read(ref _executed) >= sequence || _failure is not null)
                        {
                            break;
                        }

                        Monitor.Wait(_lock, 10);
                    }

                    Volatile.Write(ref _waitingForSequence, long.MaxValue);
                }
            }

            if (started != 0)
            {
                Diagnostics.CommandThreadTally.NotePendingWait(Stopwatch.GetTimestamp() - started);
            }

            ThrowIfFailed();
        }

        private void WaitFor(Item item)
        {
            var spinner = new SpinWait();
            for (var spin = 0; spin < 100 && !item.Done; spin++)
            {
                spinner.SpinOnce(sleep1Threshold: -1);
            }

            if (!item.Done)
            {
                lock (_lock)
                {
                    for (;;)
                    {
                        _waitingForSync = true;
                        Interlocked.MemoryBarrier();
                        if (item.Done || _failure is not null)
                        {
                            break;
                        }

                        Monitor.Wait(_lock, 10);
                    }

                    _waitingForSync = false;
                }
            }

            if (item.Failure is { } failure)
            {
                throw new InvalidOperationException("A command stream callback failed on the render thread.", failure);
            }

            if (!item.Done)
            {
                ThrowIfFailed();
            }
        }

        // A continuous stream can refill the queue before the consumer reaches the empty-queue clear, which would keep
        // completed slices and stores reachable. Release the consumed prefix between units; no worker sees this list,
        // and moving at most one remaining entry per retired entry bounds the copy.
        private void TrimConsumedUnits()
        {
            _units.RemoveRange(0, _unitHead);
            _unitHead = 0;
        }

        // The consumer side, on the render thread. Draws and dispatches are cut into slices that the
        // render workers record ahead; everything is completed in stream order, slices by joining
        // them, other items by running them here. Runs until the deadline or until nothing is left;
        // returns how many items completed.
        public int RunBatch(long deadline, int maxItems, Action betweenItems)
        {
            var ran = 0;
            for (;;)
            {
                if (_unitHead >= 64 && _unitHead >= _units.Count - _unitHead)
                    TrimConsumedUnits();

                FillUnits();
                PromoteRests();
                if (_unitHead == _units.Count)
                {
                    _units.Clear();
                    _unitHead = 0;
                    if (_cutting is null)
                    {
                        _partnerSize = 0;
                        ThrowIfFailed();
                        return FinishBatch(ran);
                    }

                    var unfinished = TakeUnfinishedGroup(_cutting);
                    if (_presenter.SlicesEnabled && _cutting.Deferred >= 2 * RestChunkItems)
                    {
                        SplitTail();
                        Presenter.NoteTail(_producerState);
                    }
                    else if (FlushCutting() is { } tail)
                    {
                        tail.Origin = 1;
                        Presenter.NoteTail(_producerState);
                    }

                    _cutting = unfinished;
                    continue;
                }

                var unit = _units[_unitHead];
                if (unit.Slice is { } slice)
                {
                    _queuedSlices--;
                    // Leave the trailer at the head. Stolen or refused suffixes insert before
                    // it, and the ordinary budget still applies between the slice and its trailer.
                    if (unit.Item is null) _unitHead++;
                    else unit.Slice = null;
                    ran += JoinSlice(slice, betweenItems);
                }
                else
                {
                    _unitHead++;
                    var item = unit.Item!;
                    RecordHullsAhead(item);
                    var started = RenderPhaseProfile.Enabled ? Stopwatch.GetTimestamp() : 0;
                    Execute(item);
                    CompleteItem(item);
                    NoteItemCost(item, Diagnostics.ItemCostTally.Inline, started);
                    betweenItems();
                    CutAhead();
                    ran++;
                }

                if (ran >= maxItems || ((ran & 31) == 0 && ran != 0 && Stopwatch.GetTimestamp() >= deadline))
                {
                    return FinishBatch(ran);
                }
            }
        }

        public bool CutDuringWait()
        {
            var before = _units.Count;
            CutAhead();
            return _units.Count != before;
        }

        // The command thread queues items while one runs here: the workers get them at once. The tail goes along when none of them has
        // a slice in front of this thread, or when the command thread waits for this one, because then nothing joins the tail any more.
        private void CutAhead()
        {
            FillUnits();
            var waited = _waitingForSync || Volatile.Read(ref _waitingForSequence) != long.MaxValue;
            if (_cutting is not { Cost: >= MinimumSliceItems } tail || (!waited && _queuedSlices != 0)) return;
            var unfinished = TakeUnfinishedGroup(tail);
            if (tail.Deferred >= 2 * RestChunkItems) SplitTail();
            else CloseSlice();
            _cutting = unfinished;
        }

        // A fill cuts slices up to the look-ahead limit rather than a fixed number of items, so the render workers keep
        // recording while the render thread joins and the command thread runs ahead.
        private void FillUnits()
        {
            // The last refill took every item through this sequence. A new post will be seen by the next fill.
            if (_drainIndex == _draining.Count && Volatile.Read(ref _enqueued) == _drainedSequence)
            {
                return;
            }

            var slicing = _presenter.SlicesEnabled;
            var slicesAhead = _queuedSlices;

            var workers = slicing ? _presenter.WorkerCount : 0;
            var limit = SlicesAheadPerWorker * workers;
            var waveSize = workers > 1 ? Math.Max(RestChunkItems, SliceItems / workers) : SliceItems;
            while (slicesAhead <= limit)
            {
                if (_drainIndex == _draining.Count &&
                    (Volatile.Read(ref _enqueued) == _drainedSequence || !RefillDraining()))
                {
                    break;
                }

                var item = _draining[_drainIndex];
                // A worker records a batch without strands while this thread has work in front of it. The command thread may close it until then.
                // The kind tells a batch: the work of every other item would come from the cache of the command thread, only to be asked for its type.
                var batch = item.Kind == Kind.Direct && slicing && (_cutting is not null || _unitHead < _units.Count) ? (Gpu.Direct.DirectBatch)item.Work! : null;
                // Asked first, because the kind of a closed batch is settled.
                var open = batch is { Open: true };
                // A batch that is too short for a strand goes into a slice, too, if this thread has a full slice for every worker in front of it. Nearer to the end of
                // the queue it would only wait for the worker, so there it records the draws at once, while the command thread still adds to them.
                if (batch is { InSlice: false } && (batch.Published >= Gpu.Direct.DirectStrand.MinimumDraws || ItemsInFront(item) < SliceItems * workers)) batch = null;
                if (batch is not null && open) break;
                if (batch is { HasRecipes: false }) batch = null;
                // Of a long batch each slice takes what makes it a full one.
                var room = Math.Max(MinimumPartDraws, SliceItems - (_cutting?.Cost ?? 0));
                if (batch?.Left >= room + MinimumPartDraws)
                {
                    item = PartOf(item, batch, batch.First, batch.First + room);
                    batch.First += room;
                    batch = (Gpu.Direct.DirectBatch)item.Work!;
                }
                else _draining[_drainIndex++] = null!;
                if (slicing && (item.Kind == Kind.Deferred || batch is not null || JoinsSlice(item)))
                {
                    var cutting = _cutting ??= new RenderSlice();
                    cutting.Items.Add(item);
                    if (batch is not null) cutting.BatchDraws += batch.Left - 1;
                    if (item.Work is null && ++cutting.Attached < SliceItems)
                    {
                        continue;
                    }

                    var deferred = cutting.Cost;
                    // Give the first wave to separate workers. Once each lane has a slice, use full
                    // slices again to amortize validation, prologue recording and submission.
                    var target = _partnerSize != 0 ? _partnerSize : slicesAhead < workers ? waveSize : SliceItems;
                    // With no older worker slice, a long run close to the execution cursor can
                    // occupy one lane while the renderer waits for its entire first segment.
                    // Observe comparable heads, then give the two halves to independent lanes.
                    var half = target / 2;
                    var split = false;
                    if (deferred == half && slicesAhead == 0 && workers > 1 &&
                        _partnerSize == 0 &&
                        cutting.Items[0].Sequence - _executed - 1 < half)
                    {
                        cutting.WatchHead = true;
                        split = _recentHeadMisses != 0;
                    }
                    if (split || deferred >= target || cutting.Attached >= SliceItems)
                    {
                        if (deferred == 0)
                        {
                            FlushCutting();
                            continue;
                        }

                        var unfinished = TakeUnfinishedGroup(cutting);
                        CloseSlice();
                        _cutting = unfinished;
                        if (split)
                        {
                            _partnerSize = target - half + (unfinished?.Deferred ?? 0);
                        }
                        slicesAhead++;
                    }

                    continue;
                }

                _partnerSize = 0;
                var label = item.Label ?? (item.Kind == Kind.Write ? "Write" : "Call");
                if (_cutting is not null && FlushCutting(slicesAhead, limit, label) is not null)
                {
                    slicesAhead++;
                    // Decide admission from the pure deferred prefix, exactly as for an ordinary
                    // cut. The observation never reaches a worker or promotes a short run.
                    if ((item.Kind == Kind.Write || item.CarryableCall) && _units[^1].Slice is not null)
                    {
                        _units[^1].Item = item;
                        _lastCutLabel = label;
                        continue;
                    }
                }

                _units.Add(new Unit { Item = item });
                _lastCutLabel = label;
            }

            // The producer has temporarily run dry. Give an already substantial tail to
            // a free lane while the render thread consumes older units. Keep larger tails
            // eligible for the balanced split in RunBatch.
            if (slicesAhead < workers && _unitHead < _units.Count && _cutting is { Cost: >= RestChunkItems, Deferred: < 2 * RestChunkItems })
            {
                var unfinished = TakeUnfinishedGroup(_cutting);
                CloseSlice();
                _cutting = unfinished;
            }
        }

        // What this thread has to run before it comes to the slice that the item would go to.
        private long ItemsInFront(Item item) => (_cutting?.Items[0] ?? item).Sequence - _executed - 1;

        // End a recording at a guest flush without moving a store or leaving a short prefix.
        private static RenderSlice? TakeUnfinishedGroup(RenderSlice slice)
        {
            var items = slice.Items;
            var distance = Math.Min(MinimumSliceItems, slice.Deferred - MinimumSliceItems);
            if (distance <= 0) return null;
            var last = items.FindLastIndex(items.Count - 1, distance + 1, static item => item.Kind == Kind.Write || item.Work is AgcExports.GlobalBarrierWork);
            if (last < 0 || last == items.Count - 1 || items[last].Work is null) return null;

            var tail = new RenderSlice();
            for (var i = last + 1; i < items.Count; i++)
            {
                tail.Items.Add(items[i]);
                if (items[i].Work is null) tail.Attached++;
                if (items[i].Work is Gpu.Direct.DirectBatch batch) tail.BatchDraws += batch.Left - 1;
            }

            items.RemoveRange(last + 1, tail.Items.Count);
            slice.Attached -= tail.Attached;
            slice.BatchDraws -= tail.BatchDraws;
            return tail;
        }

        private bool RefillDraining()
        {
            _draining.Clear();
            _drainIndex = 0;
            var published = Volatile.Read(ref _enqueued);
            _handoff.Drain(_draining, (int)(published - _drainedSequence));
            _drainedSequence = published;
            return _draining.Count != 0;
        }

        private const int MaxSliceStoreBytes = 65536;

        private static readonly bool SliceStores = Environment.GetEnvironmentVariable("SHARPEMU_SLICE_STORES") != "0";

        private static bool JoinsSlice(Item item) =>
            item.InSlice || SliceStores && !SharpEmu.HLE.Diagnostics.LiveComparison.IsActive(SharpEmu.HLE.Diagnostics.LiveComparison.NoSliceStores) && item.Kind == Kind.Write && !item.Large && !item.Pooled && item.Length is > 0 and <= MaxSliceStoreBytes;

        private RenderSlice? FlushCutting(int slicesAhead = 0, int limit = 0, string endLabel = "Tail")
        {
            var slice = _cutting!;
            if (slice.Cost >= MinimumSliceItems)
            {
                return CloseSlice();
            }

            // Only start a short one within the look-ahead and with earlier work to overlap. FIFO keeps older slices first.
            if (slicesAhead < limit && _unitHead < _units.Count && WorthRecordingShortGroup(slice))
            {
                return CloseSlice();
            }

            _cutting = null;
            foreach (var item in slice.Items)
            {
                _units.Add(new Unit { Item = item });
            }

            if (RenderPhaseProfile.Enabled)
            {
                Presenter.NoteInlineGroup(_lastCutLabel ?? "Start", endLabel, slice.Items);
            }

            return null;
        }

        private static bool WorthRecordingShortGroup(RenderSlice slice)
        {
            // Amortize the extra cut, validation, prologue and submit. Recording a draw inline
            // costs at least two dispatches; a barrier alone costs very little.
            var weight = 0;
            foreach (var item in slice.Items)
            {
                if (item.Work is null or AgcExports.GlobalBarrierWork) continue;
                weight += item.Work.IsDispatch ? 1 : 2;
                if (weight >= 4) return true;
            }
            return false;
        }

        private void SplitTail()
        {
            _partnerSize = 0;
            var tail = _cutting!;
            _cutting = null;
            QueueChunks(tail.Items, 0, _units.Count, origin: 1);
        }

        // The smallest balanced chunk has 16 items. Moving either end by four still leaves a full worker group.
        private static int CutNearFlush(List<Item> items, int target)
        {
            var distance = Math.Min(RestInlineItems / 2, items.Count - target - MinimumSliceItems);
            for (var step = 0; step <= distance; step++)
            {
                if (items[target - step - 1].Work is AgcExports.GlobalBarrierWork) return target - step;
                if (items[target + step - 1].Work is AgcExports.GlobalBarrierWork) return target + step;
            }
            return target;
        }

        private RenderSlice CloseSlice()
        {
            _partnerSize = 0;
            var slice = _cutting!;
            _cutting = null;
            _units.Add(new Unit { Slice = slice });
            var items = slice.Items;
            var kept = items.Count;
            while (items[kept - 1].Work is null)
            {
                kept--;
            }

            for (var position = kept; position < items.Count; position++)
            {
                _units.Add(new Unit { Item = items[position] });
            }

            items.RemoveRange(kept, items.Count - kept);
            _queuedSlices++;
            _presenter.DispatchSlice(slice);
            return slice;
        }

        private readonly record struct Finished(List<Item> Items, int First, int End);
        private readonly ConcurrentQueue<Finished> _finished = new();
        private int _backlog;
        public int Backlog => Volatile.Read(ref _backlog);

        private void FinishJoined(RenderSlice slice, SliceSegment segment, int end)
        {
            if (segment.Count == 0) return;
            var translation = _presenter._translation;
            // When a store lands, the writes in front of it have run and those behind it still count as pending: a read that comes now waits for them
            // instead of laying the store over their bytes.
            if (segment.Attached != 0)
            {
                var landed = 0;
                var release = 0L;
                for (var i = segment.First; i < end; i++)
                {
                    if (slice.Items[i].Work is { } work)
                    {
                        release = Math.Max(release, AgcExports.CommandStreamTranslation.ReleaseSequence(work));
                        continue;
                    }

                    translation.ReleaseJoined(release);
                    // A producer that waits for one of the items in front goes on while this one runs.
                    if (i != segment.First && Volatile.Read(ref _waitingForSequence) != long.MaxValue) CompleteItem(slice.Items[i - 1]);
                    RunAttached(slice.Items[i], segment, ref landed);
                }
            }

            // Pending writes retire monotonically. Publish the last item only after releasing the whole prefix.
            translation.ReleaseJoined(segment.ReleaseTo);
            var last = slice.Items[end - 1];
            Volatile.Write(ref _executed, last.Sequence);
            var backlog = Interlocked.Add(ref _backlog, segment.Count);
            NotifyCompletion(last);
            if (RenderPhaseProfile.Enabled)
            {
                for (var i = segment.First; i < end; i++)
                {
                    if (slice.Items[i].Work is { } work) Diagnostics.ItemCostTally.Note(work.CostKind, Diagnostics.ItemCostTally.Joined, 0);
                }
            }

            // Only unordered record returns remain. Bound the queue even if every worker stays busy.
            _finished.Enqueue(new Finished(slice.Items, segment.First, end));
            if (backlog > 1024)
            {
                for (var left = segment.Count; left > 0;)
                {
                    var done = RecycleFinished(null, left);
                    if (done == 0) break;
                    left -= done;
                }
            }
        }

        private void RunAttached(Item item, SliceSegment segment, ref int landed)
        {
            if (item.Kind == Kind.Write)
            {
                LandSliceStore(item, segment.Requests.Stores[landed++]);
                return;
            }

            var started = RenderPhaseProfile.Enabled ? Stopwatch.GetTimestamp() : 0;
            if (item.Dump is { Clock: true } clock) clock.Stamped = true;
            Execute(item);
            NoteItemCost(item, Diagnostics.ItemCostTally.Joined, started);
        }

        private void LandSliceStore(Item store, in SliceStore recorded)
        {
            var started = RenderPhaseProfile.Enabled ? Stopwatch.GetTimestamp() : 0;
            store.Joined = true;
            store.RecordedOnGpu = recorded.Buffer is not null;
            Execute(store);
            NoteItemCost(store, Diagnostics.ItemCostTally.Joined, started);
        }

        public int RecycleFinished(SemaphoreSlim? available, int limit)
        {
            if (!_finished.TryDequeue(out var batch)) return 0;
            var position = batch.First;
            try
            {
                while (position < batch.End && position - batch.First < limit)
                {
                    if (batch.Items[position++].Work is { } work) _presenter._translation.RecycleJoined(work);
                    if (available is not null && available.CurrentCount != 0) break;
                }
            }
            finally
            {
                if (position < batch.End) _finished.Enqueue(batch with { First = position });
                Interlocked.Add(ref _backlog, batch.First - position);
            }
            return position - batch.First;
        }

        private int JoinSlice(RenderSlice slice, Action betweenItems)
        {
            var ran = 0;
            var suffixQueued = false;
            if (!slice.Dispatched)
            {
                _presenter.DispatchSlice(slice);
            }

            if (slice.TryClaim())
            {
                if (slice.WatchHead && slice.Origin == 0) NoteHeadWait(false);
                var stolenInline = slice.Items.Count;
                if (SplitStolenSlices && _presenter.SlicesEnabled && !slice.Again && stolenInline >= RestInlineItems + MinimumSliceItems)
                {
                    stolenInline = CutNearFlush(slice.Items, RestInlineItems);
                    QueueRestChunks(slice, stolenInline);
                }

                Presenter.NoteStolen(slice, stolenInline);
                slice.Done.Set();
                try
                {
                    for (var position = 0; position < stolenInline; position++)
                    {
                        RunInline(slice.Items[position], betweenItems);
                        ran++;
                    }
                }
                finally
                {
                    _presenter.FinishSlice(slice);
                }

                return ran;
            }

            try
            {
                var watchHead = slice.WatchHead && slice.Origin == 0;
                while (true)
                {
                    if (_presenter.NextSegment(slice, betweenItems) is not { } segment)
                    {
                        if (watchHead) NoteHeadWait(false);
                        break;
                    }
                    var end = segment.First + segment.Count;
                    if (segment.YieldedPrefix)
                    {
                        QueueRestChunks(slice, end);
                        suffixQueued = true;
                    }

                    if (segment is not { Count: 0, Draws: 0 })
                    {
                        ObserveOrderPoint(slice.Items[segment.Draws != 0 ? end : end - 1].OrderPoint);
                    }

                    var timeJoin = watchHead || RenderPhaseProfile.Enabled;
                    var joinStarted = timeJoin ? Stopwatch.GetTimestamp() : 0;
                    var joined = _presenter.JoinSegment(slice, segment);
                    var joinTicks = timeJoin ? Presenter.NoteJoin(joinStarted) : 0;
                    if (watchHead)
                    {
                        NoteHeadWait(joined && slice.HeadWaitTicks > _headJoinCost);
                        if (joined && !segment.RecordsNothing) _headJoinCost = joinTicks;
                        slice.WatchHead = watchHead = false;
                    }
                    if (joined)
                    {
                        FinishJoined(slice, segment, end);
                        if (segment.Draws != 0) ((Gpu.Direct.DirectBatch)slice.Items[end].Work!).First = segment.Draws;
                        ran += segment.Count;
                        betweenItems();
                        CutAhead();
                    }
                    else if (segment.Count >= RestInlineItems + MinimumSliceItems && _presenter.SlicesEnabled && !slice.Again)
                    {
                        ran += RecordAgain(slice, segment.First, end, betweenItems);
                    }
                    else
                    {
                        for (var position = segment.First; position < end; position++)
                        {
                            RunInline(slice.Items[position], betweenItems);
                            ran++;
                        }
                    }

                    if (!joined && segment is { Draws: not 0, SerialReason: null })
                    {
                        // The next segment holds the draws of the batch behind these.
                        var batch = (Gpu.Direct.DirectBatch)slice.Items[end].Work!;
                        RunInline(PartOf(slice.Items[end], batch, batch.First, segment.Draws), betweenItems);
                        batch.First = segment.Draws;
                    }

                    if (segment.SerialReason is not null)
                    {
                        // The worker published its final segment and will never touch the suffix.
                        var suffix = end + 1;
                        var queueSuffix = segment.StopsRecording && _presenter.SlicesEnabled && !slice.Again &&
                            slice.Items.Count - suffix >= MinimumSliceItems;
                        if (queueSuffix && slice.RestQueued)
                        {
                            suffixQueued = true;
                        }
                        else if (queueSuffix && !RestAfterStoppingItem)
                        {
                            QueueRestChunks(slice, suffix);
                            suffixQueued = true;
                        }
                        RunInline(slice.Items[end], betweenItems);
                        ran++;
                        if (queueSuffix && !suffixQueued)
                        {
                            QueueRestChunks(slice, suffix);
                            suffixQueued = true;
                        }
                    }

                    if (segment.InlineAfter != 0)
                    {
                        var started = Stopwatch.GetTimestamp();
                        for (var position = end; position < end + segment.InlineAfter; position++)
                        {
                            RunInline(slice.Items[position], betweenItems);
                            ran++;
                        }

                        var elapsed = Math.Max(1, (Stopwatch.GetTimestamp() - started) / segment.InlineAfter);
                        var average = _inlineTicksPerItem;
                        Volatile.Write(ref _inlineTicksPerItem, average == 0 ? elapsed : average + (elapsed - average) / 8);
                    }

                    _presenter.ReturnSliceRequests(segment.Requests);
                }
            }
            finally
            {
                _presenter.FinishSlice(slice);
            }

            var remaining = slice.Items.Count - slice.Resume;
            if (remaining == 0 || suffixQueued || slice.RestQueued)
            {
                return ran;
            }

            var inline = slice.Items.Count;
            if (_presenter.SlicesEnabled && !slice.Again && remaining >= RestInlineItems + MinimumSliceItems)
            {
                inline = CutNearFlush(slice.Items, slice.Resume + RestInlineItems);
                QueueRestChunks(slice, inline);
            }

            for (var position = slice.Resume; position < inline; position++)
            {
                RunInline(slice.Items[position], betweenItems);
                ran++;
            }

            return ran;
        }

        // The workers record the items of a refused segment once more, from the state it was refused for, while the first ones run here.
        private int RecordAgain(RenderSlice slice, int first, int end, Action betweenItems)
        {
            var inline = first + RestInlineItems;
            var parts = new RenderSlice[(end - inline + RestChunkItems - 1) / RestChunkItems];
            for (var index = 0; index < parts.Length; index++)
            {
                var start = inline + (end - inline) * index / parts.Length;
                parts[index] = new RenderSlice { Origin = 2, Again = true };
                parts[index].Items.AddRange(CollectionsMarshal.AsSpan(slice.Items)[start..(inline + (end - inline) * (index + 1) / parts.Length)]);
                _presenter.DispatchSlice(parts[index], urgent: true);
            }

            for (var position = first; position < inline; position++) RunInline(slice.Items[position], betweenItems);
            return RestInlineItems + parts.Sum(part => JoinSlice(part, betweenItems));
        }

        // It completes nothing: the item of the batch does.
        private static Item PartOf(Item item, Gpu.Direct.DirectBatch batch, int first, int end) => new()
        {
            Kind = Kind.Direct, Work = batch.Part(first, end), Sequence = batch.Sequence - 1, Graphics = item.Graphics,
            OrderPoint = item.OrderPoint, GuestSyncs = item.GuestSyncs,
        };

        private static readonly bool SplitStolenSlices = Environment.GetEnvironmentVariable("SHARPEMU_SPLIT_STOLEN_SLICES") != "0";

        private static readonly bool RestAfterStoppingItem = Environment.GetEnvironmentVariable("SHARPEMU_REST_AFTER_STOP") != "0";

        // Two ready heads age out a miss, restoring the normal wave size.
        private void NoteHeadWait(bool missed) =>
            _recentHeadMisses = ((_recentHeadMisses << 1) | (missed ? 1 : 0)) & 3;

        private readonly ConcurrentQueue<(RenderSlice Slice, long After)> _restAfter = new();
        private readonly List<(RenderSlice Slice, long After)> _waitingRests = new();

        public void NoteRestAfter(RenderSlice slice, long after) => _restAfter.Enqueue((slice, after));

        private void PromoteRests()
        {
            var previousCount = _waitingRests.Count;
            while (_restAfter.TryDequeue(out var entry))
            {
                _waitingRests.Add(entry);
            }

            if (_waitingRests.Count == 0)
            {
                return;
            }

            if (_waitingRests.Count > 1 && _waitingRests.Count != previousCount)
            {
                _waitingRests.Sort(static (a, b) => b.Slice.Items[0].Sequence.CompareTo(a.Slice.Items[0].Sequence));
            }

            var executed = Volatile.Read(ref _executed);
            for (var index = _waitingRests.Count - 1; index >= 0; index--)
            {
                var (slice, after) = _waitingRests[index];
                if (!slice.RestQueued && after > executed)
                {
                    continue;
                }

                _waitingRests.RemoveAt(index);
                if (slice.RestQueued || !_presenter.SlicesEnabled || slice.Items.Count - slice.Resume < MinimumSliceItems)
                {
                    continue;
                }

                for (var unit = _unitHead; unit < _units.Count; unit++)
                {
                    if (ReferenceEquals(_units[unit].Slice, slice))
                    {
                        QueueRestChunksAfter(slice, unit);
                        _restsPromoted.Increment();
                        break;
                    }
                }
            }
        }

        private void QueueRestChunksAfter(RenderSlice slice, int unit)
        {
            if (_units[unit].Item is { } trailer)
            {
                _units[unit].Item = null;
                _units.Insert(unit + 1, new Unit { Item = trailer });
            }
            QueueRestChunks(slice, slice.Resume, unit + 1);
        }

        private void QueueRestChunks(RenderSlice slice, int first, int? position = null)
        {
            slice.RestQueued = true;
            QueueChunks(slice.Items, first, position ?? _unitHead, origin: 2);
        }

        private void QueueChunks(List<Item> items, int first, int position, int origin)
        {
            var length = items.Count - first;
            var width = origin == 2 ? 2 * RestChunkItems : RestChunkItems;
            var chunks = (length + width - 1) / width;
            var start = first;
            for (var chunk = 0; chunk < chunks; chunk++)
            {
                var end = chunk + 1 == chunks ? items.Count : CutNearFlush(items, first + length * (chunk + 1) / chunks);
                var part = new RenderSlice { Origin = origin };
                part.Items.AddRange(CollectionsMarshal.AsSpan(items)[start..end]);
                _units.Insert(position + chunk, new Unit { Slice = part });
                _queuedSlices++;
                _presenter.DispatchSlice(part, urgent: true);
                if (origin == 2) Presenter.NoteRestChunk(part.Items.Count);
                start = end;
            }
        }

        private static void NoteItemCost(Item item, int stage, long started)
        {
            if (RenderPhaseProfile.Enabled)
                Diagnostics.ItemCostTally.Note(item.Work?.CostKind ?? Diagnostics.ItemCostTally.Other, stage, Stopwatch.GetTimestamp() - started);
        }

        // Records the hulls of the tessellated draws that start at the item together, before the first of the draws. A draw behind an order point or a
        // wait of the guest must read what was written before it, so either ends the batch.
        private void RecordHullsAhead(Item first)
        {
            var translation = _presenter._translation;
            if (translation is null || !translation.TryAddHull(first.Work)) return;
            for (var next = _unitHead; next < _units.Count && _units[next] is { Slice: null, Item: { } item } && item.OrderPoint == first.OrderPoint &&
                item.GuestSyncs == first.GuestSyncs && translation.TryAddHull(item.Work); next++)
            {
            }

            ObserveOrderPoint(first.OrderPoint);
            translation.RecordHullRun();
        }

        private void RunInline(Item item, Action betweenItems)
        {
            var started = RenderPhaseProfile.Enabled ? Stopwatch.GetTimestamp() : 0;
            Execute(item);
            CompleteItem(item);
            NoteItemCost(item, Diagnostics.ItemCostTally.Inline, started);
            betweenItems();
            if (RenderPhaseProfile.Enabled)
            {
                _serialItems.Increment();
                _inlineTicks.Add(Stopwatch.GetTimestamp() - started);
            }

            CutAhead();
        }

        private void CompleteItem(Item item)
        {
            // Pair the completion with the producer's check after registering a waiter.
            Interlocked.Exchange(ref _executed, item.Sequence);
            NotifyCompletion(item);
        }

        private void NotifyCompletion(Item item)
        {
            // One pulse per wait: the producer sets its flag again if it keeps waiting.
            var wakeForSync = item.Sync && _waitingForSync;
            var wakeForSpace = _waitingForSpace && Outstanding < ResumeBelow;
            var wakeForSequence = item.Sequence >= Volatile.Read(ref _waitingForSequence);
            if (wakeForSync || wakeForSpace || wakeForSequence)
            {
                if (wakeForSync)
                {
                    _waitingForSync = false;
                }

                if (wakeForSpace)
                {
                    _waitingForSpace = false;
                }

                if (wakeForSequence)
                {
                    Volatile.Write(ref _waitingForSequence, long.MaxValue);
                }

                lock (_lock)
                {
                    Monitor.PulseAll(_lock);
                }
            }
        }

        // A point the guest got to at this time: the deferred items queued after it observe guest memory before they run, or before
        // the prologue of the segment that records them, unless the render thread has done so since.
        public void NoteOrderPoint(long guestTime)
        {
            OrderDispatches();
            Volatile.Write(ref _orderPoints, Math.Max(_orderPoints, guestTime));
        }

        internal long OrderPoints => Volatile.Read(ref _orderPoints);

        private void ObserveOrderPoint(long orderPoint)
        {
            if (orderPoint > _observedOrderPoints)
            {
                _observedOrderPoints = GuestClock.Now;
                _presenter.ObserveGuestStores(_observedOrderPoints);
            }
        }

        private void Execute(Item item)
        {
            ObserveOrderPoint(item.OrderPoint);
            if (item.Work is not null) _presenter._recording?.NoteGuestSyncs(item.GuestSyncs);
            if (item.IsDraw)
            {
                _runDeferred(item.Work!);
                return;
            }

            try
            {
                switch (item.Kind)
                {
                    case Kind.Deferred:
                    case Kind.Direct:
                        _runDeferred(item.Work!);
                        break;
                    case Kind.Write when item.Action is not null:
                    case Kind.Call:
                        _presenter.NoteObservation();
                        item.Action!();
                        // A fill or copy (PostRange) may rewrite heap records that later draws compare.
                        _presenter.NoteStreamWrite(item.Address, item.RangeSize);
                        break;
                    case Kind.Write:
                        _presenter.NoteObservation();
                        // The store can be an end-of-pipe label that tells the guest earlier GPU writes are done. Their
                        // pages must block CPU reads before it lands, not only at the next submission.
                        _presenter._bufferCache.ApplyPendingGpuProtections();
                        if (item.EndsBurst) _presenter.SubmitBurst();
                        ApplyWrite(item);
                        // Earlier stream items may have registered keys since the copy was posted.
                        if (item.WordCopy) _presenter._imageCache.NoteMetadataCopy(item.Address, (ulong)item.Length);
                        _presenter.NoteStreamWrite(item.Address, (ulong)item.Length);
                        break;
                }
            }
            catch (Exception exception) when (item.Sync)
            {
                item.Failure = exception;
            }
            catch (Exception exception)
            {
                _failure ??= exception;
                throw;
            }
            finally
            {
                if (item.RangeSize != 0)
                {
                    lock (_writeLock)
                    {
                        _pendingRanges.Remove(item);
                        _pendingRangeCount = _pendingRanges.Count;
                        _pendingRangeSnapshot = _pendingRanges.ToArray();
                    }
                }

                if (item.Sync)
                {
                    item.Done = true;
                }
            }
        }

        internal static readonly bool LandsKernelStoresUnlocked = Environment.GetEnvironmentVariable("SHARPEMU_KERNEL_STORE_LANDING") != "0";

        private void ApplyWrite(Item item)
        {
            var overGpuWhileLanding = false;
            lock (_writeLock)
            {
                Interlocked.Increment(ref _storeVersion);
                var landing = false;
                try
                {
                    var data = item.Data.AsSpan(0, item.Length);
                    var disjoint = _memory is IGuestBackedSpace { SupportsDisjointPageOffsetAccess: true };
                    // A kernel store and a store of a segment were checked for metadata when they were posted and joined.
                    var overGpu = item.Kernel || item.Joined || _presenter.LandsOverGpuBytes(item.Address, (ulong)item.Length);
                    if (item.RecordedOnGpu && _presenter._bufferCache.TryLandRecordedStore(item.Address, data))
                    {
                        RetireStoreLocked(item, true);
                        return;
                    }
                    overGpuWhileLanding = overGpu && disjoint && LandsKernelStoresUnlocked;
                    if (overGpu && !overGpuWhileLanding && _presenter.TryApplyKernelWriteOverGpuBytes(item.Address, data))
                    {
                        RetireStoreLocked(item, true);
                        return;
                    }
                    if (!disjoint)
                    {
                        RetireStoreLocked(item, _presenter.TryLandChangedStoreBytes(item.Address, data) || _memory.TryWrite(item.Address, data));
                        return;
                    }
                    _landingStore = item;
                    _landingThread = Environment.CurrentManagedThreadId;
                    landing = true;
                }
                finally
                {
                    if (!landing) Interlocked.Increment(ref _storeVersion);
                }
            }

            bool? written = null;
            try
            {
                var data = item.Data.AsSpan(0, item.Length);
                written = (overGpuWhileLanding && _presenter.TryApplyKernelWriteOverGpuBytes(item.Address, data)) ||
                    _presenter.TryLandChangedStoreBytes(item.Address, data) || _memory.TryWrite(item.Address, data);
            }
            finally
            {
                lock (_writeLock)
                {
                    try
                    {
                        _landingStore = null;
                        if (_landingWaiters != 0) Monitor.PulseAll(_writeLock);
                        if (written.HasValue) RetireStoreLocked(item, written.Value);
                    }
                    finally
                    {
                        Interlocked.Increment(ref _storeVersion);
                    }
                }
            }
        }

        private void AwaitLanding(ulong address, int length)
        {
            while (_landingStore is { } store && _landingThread != Environment.CurrentManagedThreadId)
            {
                if (CommandStoreLanding.DisjointOffsets(address, length, store.Address, store.Length))
                {
                    break;
                }
                _landingWaiters++;
                try { Monitor.Wait(_writeLock); }
                finally { _landingWaiters--; }
            }
        }

        private void RetireStoreLocked(Item item, bool written)
        {
            if (!ReferenceEquals(_pendingWrites.Peek(), item))
            {
                throw SubmissionScheduler.Fatal("The command stream stores ran out of order.");
            }

            _pendingWrites.Dequeue();
            NotePendingStorePages(item, -1);
            _pendingWriteCount = _pendingWrites.Count;
            if (!written)
            {
                throw SubmissionScheduler.Fatal(
                    $"The command stream cannot write guest memory: address=0x{item.Address:X16} size={item.Length}.");
            }

            if (item.Pooled)
            {
                StoreBufferPool.Shared.Return(item.Data!);
                item.Data = null;
            }
        }

        public void ReportFailure(Exception exception) => Interlocked.CompareExchange(ref _failure, exception, null);

        public void ThrowIfFailed()
        {
            if (_failure is { } failure)
            {
                throw new InvalidOperationException("The command stream thread failed.", failure);
            }
        }

        // Ends the thread after its current slice; the render thread keeps running its items
        // meanwhile, since the slice may wait for one.
        public void Stop(Action runItems)
        {
            _stopping = true;
            _queue.Wake();
            var deadline = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency;
            while (_thread.IsAlive && Stopwatch.GetTimestamp() < deadline)
            {
                runItems();
                _thread.Join(1);
            }

            runItems();
            while (RecycleFinished(null, int.MaxValue) != 0)
            {
            }
        }

        private void Run()
        {
            SharpEmu.HLE.Host.HostLaneReservation.ApplyToFrontEndThread();
            RenderPhaseProfile.AttachResolveWorker();
            try
            {
                var lastProgress = Stopwatch.GetTimestamp();
                var tally = Diagnostics.CommandThreadTally.Enabled;
                while (!_stopping)
                {
                    var started = tally ? Stopwatch.GetTimestamp() : 0;
                    var allocated = tally ? GC.GetAllocatedBytesForCurrentThread() : 0;
                    _producerState = ProducerBusy;
                    var result = _runSlice();
                    if (tally)
                    {
                        var now = Stopwatch.GetTimestamp();
                        Diagnostics.CommandThreadTally.NoteSlice(now - started);
                        Diagnostics.CommandThreadTally.NoteAllocated(GC.GetAllocatedBytesForCurrentThread() - allocated);
                        DcbParseProfile.RecordParse(0, now - started, false);
                        started = now;
                    }

                    switch (result)
                    {
                        case SliceResult.NoWork:
                            _producerState = ProducerIdle;
                            MarkBurstEnds();
                            _ = _queue.WaitForWork(8);
                            if (tally)
                            {
                                Diagnostics.CommandThreadTally.NoteIdle(Stopwatch.GetTimestamp() - started);
                            }

                            break;
                        case SliceResult.AllBlocked:
                            _producerState = ProducerBlocked;
                            WaitBlocked(ref lastProgress);
                            if (tally)
                            {
                                Diagnostics.CommandThreadTally.NoteBlocked(Stopwatch.GetTimestamp() - started);
                            }

                            break;
                        case SliceResult.BlockedWithoutProgress:
                            if (!_queue.HasUnblockedPending)
                            {
                                _producerState = ProducerBlocked;
                                WaitBlocked(ref lastProgress);
                                if (tally)
                                {
                                    Diagnostics.CommandThreadTally.NoteBlocked(Stopwatch.GetTimestamp() - started);
                                }
                            }

                            break;
                        default:
                            lastProgress = Stopwatch.GetTimestamp();
                            break;
                    }
                }
            }
            catch (Exception exception)
            {
                _failure ??= exception;
                Presenter.WakeRenderThread();
            }
        }

        // Blocked heads retry when a GPU completion or a presentation unblocks them, or every
        // retry interval without progress.
        private void WaitBlocked(ref long lastProgress)
        {
            MarkBurstEnds();
            var remaining = RetryTicks - (Stopwatch.GetTimestamp() - lastProgress);
            if (remaining <= 0)
            {
                _queue.RetryBlocked();
                lastProgress = Stopwatch.GetTimestamp();
                return;
            }

            _ = _queue.WaitForRetryInterval((int)Math.Max(1, remaining * 1000 / Stopwatch.Frequency));
        }
    }
}
