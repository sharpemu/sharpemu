// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed partial class ShortSliceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private sealed record Marker(int Position, bool Dispatch = false) : AgcExports.DeferredWork
    {
        public override bool IsDispatch => Dispatch;
    }

    // Use the normal cutter and consumer. Holding the worker queue makes the steal and
    // the set of slices already dispatched at each stream position deterministic.
    internal sealed class Cutter : IDisposable
    {
        private static readonly Type Owner = typeof(VulkanVideoPresenter);
        private static readonly Type WorkerType = Owner.GetNestedType("RenderWorkerPool", BindingFlags.NonPublic)!;
        private static readonly Type ThreadType = Owner.GetNestedType("CommandThread", BindingFlags.NonPublic)!;
        private const BindingFlags Members = PresenterUnderTest.InstanceMembers;
        private readonly PresenterUnderTest _presenter;
        private readonly SemaphoreSlim? _available;
        private readonly object _thread;
        private readonly Func<AgcExports.DeferredWork, bool, long> _enqueue;
        private readonly Action<Action, string> _post;
        private readonly Func<long, int, Action, int> _run;
        internal readonly List<int> Executed = [];

        internal Cutter(PresenterUnderTest presenter, int workers = 4, Action<AgcExports.DeferredWork>? record = null)
        {
            _presenter = presenter;
            if (record is null)
            {
                var pool = Activator.CreateInstance(WorkerType, presenter.Instance, 0)!;
                WorkerType.GetField("_threads", Members)!.SetValue(pool, new Thread[workers]);
                _available = (SemaphoreSlim)WorkerType.GetField("_available", Members)!.GetValue(pool)!;
                presenter.SetField("_workers", pool);
                record = work => Executed.Add(work is Marker marker ? marker.Position : work is SharpEmu.Libs.Gpu.Direct.DirectBatch batch ? batch.Published - batch.First : -1);
            }
            else presenter.InvokeMethod("CreateRenderWorkers");
            _thread = Activator.CreateInstance(ThreadType, [presenter.Instance, null, presenter.Harness.Memory, record, null])!;
            _enqueue = ThreadType.GetMethod("EnqueueDeferred")!.CreateDelegate<Func<AgcExports.DeferredWork, bool, long>>(_thread);
            _post = ThreadType.GetMethod("Post")!.CreateDelegate<Action<Action, string>>(_thread);
            _run = ThreadType.GetMethod("RunBatch")!.CreateDelegate<Func<long, int, Action, int>>(_thread);
        }

        // Bound to the presenter until Dispose. What the workers leave to the render thread is told to left, and runs.
        internal static Cutter Bound(PresenterUnderTest presenter, AgcExports.CommandStreamTranslation translation, Action<AgcExports.DeferredWork> left)
        {
            var cutter = new Cutter(presenter, record: work =>
            {
                left(work);
                if (work is AgcExports.GlobalBarrierWork) ((ICommandStreamHost)presenter.Instance).EmitGlobalBarrier();
                else translation.RunDeferred(work);
            });
            cutter.BindToPresenter();
            return cutter;
        }

        internal void Add(int position, bool dispatch = false) => AsProducer(() => _enqueue(new Marker(position, dispatch), !dispatch));
        internal void Add(AgcExports.DeferredWork work) => AsProducer(() =>
        {
            if (work is SharpEmu.Libs.Gpu.Direct.DirectBatch batch) batch.Sequence = (long)ThreadType.GetProperty("NextSequence")!.GetValue(_thread)!;
            _enqueue(work, work is not AgcExports.GlobalBarrierWork && !work.IsDispatch);
        });
        internal void Call(Action action) => AsProducer(() => _post(action, "test"));
        private (ShaderStageResources Stage, ShaderProgram Program)? _fill;

        // A program that fills keys, which the command thread tells the workers of.
        internal void AddFill(ulong keys, ulong size, uint value)
        {
            var (stage, program) = _fill ??= (MakeAtomicAddStage(_presenter, keys, out var made), made);
            var fill = DispatchOf(stage, program, new(new((uint)keys, (uint)(keys >> 32) | 4u << 16, (uint)size / 4, 0), value, size));
            AsProducer(() => ThreadType.GetMethod("NoteMetadataWrite")!.Invoke(_thread, [_enqueue(fill, false), keys, size, value]));
        }
        internal void Fill(ulong address, ulong size, Action fill) => AsProducer(() =>
        {
            var post = ThreadType.GetMethod("PostRange")!;
            post.Invoke(_thread, [fill, address, size, Enum.Parse(post.GetParameters()[3].ParameterType, "Fill"), null]);
        });
        internal void BetweenSegments(Action action) => AsProducer(() => ThreadType.GetMethod("PostBetweenSegments")!.Invoke(_thread, [action, "test"]));
        internal void InSlice(Action action) => AsProducer(() => ThreadType.GetMethod("PostInSlice")!.Invoke(_thread, [action, null, "test"]));
        internal void BindToPresenter() => _presenter.SetField("_commandThread", _thread);
        internal bool WaitsForRenderThread => ThreadType.GetField("_producerState", Members)!.GetValue(_thread) is 4;
        internal void WaitThrough(long sequence) => ThreadType.GetField("_waitingForSequence", Members)!.SetValue(_thread, sequence);
        internal void NoteKnownWrite(KnownGpuWrite known, long sequence) =>
            ThreadType.GetMethod("NoteKnownWrite", [typeof(KnownGpuWrite), typeof(long)])!.Invoke(_thread, [known, sequence]);
        internal void AsProducer(Action emit) => PresenterUnderTest.AsCommandProducer(_thread, emit);
        internal void Write(ulong address, params byte[] data) => AsProducer(() => ThreadType.GetMethod("PostOwnedWrite")!.Invoke(_thread, [address, data, false]));
        internal int Run(int maxItems = int.MaxValue, Action? betweenItems = null) =>
            _run(long.MaxValue, maxItems, betweenItems ?? (() => { }));
        // Runs what a producer on its own thread queues until it is done.
        internal void RunUntilDone(Task producer, Action? besides = null)
        {
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Run();
                besides?.Invoke();
                return producer.IsCompleted;
            }, TimeSpan.FromSeconds(30)));
            producer.GetAwaiter().GetResult();
        }
        // The place in the stream of what a worker would take next.
        internal long Take()
        {
            var taken = new object?[2];
            Assert.True((bool)WorkerType.GetMethod("TryTake", Members)!.Invoke(_presenter.GetField<object>("_workers"), taken)!);
            return taken[1] is DirectStrand strand ? strand.Batch.Sequence : (long)taken[0]!.GetType().GetField("FirstSequence")!.GetValue(taken[0])!;
        }
        internal WeakReference CutOne() => new(Assert.Single(Cut()).Slice);
        internal List<(int Count, ManualResetEventSlim Done, object Slice)> Cut()
        {
            ThreadType.GetMethod("FillUnits", Members)!.Invoke(_thread, null);
            var units = (IList)ThreadType.GetField("_units", Members)!.GetValue(_thread)!;
            var result = new List<(int, ManualResetEventSlim, object)>();
            foreach (var unit in units)
            {
                if (unit!.GetType().GetField("Slice")!.GetValue(unit) is not { } slice) continue;
                var type = slice.GetType();
                result.Add((((IList)type.GetField("Items")!.GetValue(slice)!).Count,
                    (ManualResetEventSlim)type.GetField("Done")!.GetValue(slice)!, slice));
            }
            return result;
        }

        public void Dispose()
        {
            if (ReferenceEquals(_presenter.GetField<object?>("_commandThread"), _thread)) _presenter.SetField("_commandThread", null!);
            if (_available is null) _presenter.InvokeMethod("StopRenderWorkers");
            else
            {
                _presenter.SetField("_workers", null!);
                _available.Dispose();
            }
        }
    }

    // A run of tessellated draws goes to the workers with the draws around it.
    [Fact]
    public void ARunOfTessellatedDrawsIsCutWithTheDrawsAroundIt()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        using var cutter = new Cutter(presenter);
        for (var index = 0; index < 10; index++) cutter.Add(index);
        for (var index = 0; index < 10; index++)
            cutter.Add(Gpu.Rendering.TessellationHullBatchTests.DrawWork(new ResolvedDraw { Kind = ResolvedDrawKind.Tessellation }));
        for (var index = 0; index < 32; index++) cutter.Add(20 + index);

        cutter.Call(static () => { });
        Assert.Equal([32, 20], cutter.Cut().Select(static slice => slice.Count));
    }

    // The workers get a batch of draws that cannot be strands behind other work, once the command thread has closed it and the render thread has a recipe for each draw.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AClosedBatchBehindOtherWorkBecomesASlice(bool recipes)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter);
            for (var index = 0; index < 2; index++)
            {
                var batch = new SharpEmu.Libs.Gpu.Direct.DirectBatch(small: true);
                for (var draw = 0; draw < 8; draw++)
                {
                    batch.Draws[draw].Variant = new(null!, default) { Recipe = recipes || draw < 7 ? this : null, Unstrandable = true };
                    Assert.True(batch.TryPublish());
                }

                cutter.Add(batch);
                Assert.Empty(cutter.Cut());
            }

            cutter.Call(static () => { });
            Assert.Equal(recipes ? 1 : 0, cutter.Cut().Count);
            Assert.Equal((3, 2), (cutter.Run(), cutter.Executed.Count));
        });
    }

    // The render thread splices the strands of a batch, so the recording in front of it does not wait until the command thread has closed it. Nor for one without
    // strands, when the render thread comes to it soon.
    [Theory]
    [InlineData(DirectStrand.MinimumDraws, 1, 1)]
    [InlineData(DirectStrand.MinimumDraws, 96, 1)]
    [InlineData(1, 1, 1)]
    [InlineData(1, 4 * 96, 0)]
    public void AnOpenBatchEndsTheSliceInFrontOfIt(int draws, int inFront, int slices)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter);
            for (var call = 0; call < inFront; call++) cutter.Call(static () => { });
            for (var position = 0; position < 8; position++) cutter.Add(position);
            cutter.Add(BatchOf(draws));
            Assert.Equal(Enumerable.Repeat(8, slices), cutter.Cut().Select(static slice => slice.Count));
            Assert.Equal(inFront + 9, cutter.Run());
            Assert.Equal([.. Enumerable.Range(0, 8), draws], cutter.Executed);
        });
    }

    // A batch that has too few draws for a strand is recorded with the work around it, once the command thread has closed it. The render thread records it itself
    // when it has less than a full slice of items for each worker to run in front of that work.
    [Theory]
    [InlineData(1, 1, 96, new[] { 17 })]
    [InlineData(1, 1, 95, new[] { 8, 8 })]
    [InlineData(4, 1, 4 * 96, new[] { 17 })]
    [InlineData(4, 1, 4 * 96 - 1, new[] { 8, 8 })]
    [InlineData(4, DirectStrand.MinimumDraws - 1, 4 * 96, new[] { 17 })]
    [InlineData(4, DirectStrand.MinimumDraws, 4 * 96, new[] { 8, 8 })]
    public void ABatchWithoutAStrandStaysInTheSliceAroundIt(int workers, int draws, int inFront, int[] slices)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter, workers);
            for (var call = 0; call < inFront; call++) cutter.Call(static () => { });
            for (var position = 0; position < 8; position++) cutter.Add(position);
            cutter.Add(BatchOf(draws));
            for (var position = 8; position < 16; position++) cutter.Add(position);
            cutter.Call(static () => { });
            Assert.Equal(slices, cutter.Cut().Select(static slice => slice.Count));
            Assert.Equal(inFront + 18, cutter.Run());
            Assert.Equal([.. Enumerable.Range(0, 8), draws, .. Enumerable.Range(8, 8)], cutter.Executed);
        });
    }

    private DirectBatch BatchOf(int draws)
    {
        var batch = new DirectBatch(small: true);
        for (var draw = 0; draw < draws; draw++)
        {
            batch.Draws[draw].Variant = new(null!, default) { Recipe = this };
            Assert.True(batch.TryPublish());
        }

        return batch;
    }

    // Each slice takes of a long batch what makes it a full one. A batch stays whole for its strands when most draws can be one, whatever the first are.
    [Theory]
    [InlineData(64, true, new int[0], true)]
    [InlineData(64, false, new int[0])]
    [InlineData(64, true, new[] { 64 })]
    [InlineData(220, true, new[] { 96, 96, 28 })]
    public void ALongBatchIsCutOverSeveralSlices(int draws, bool behind, int[] slices, bool strands = false)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter);
            if (behind) cutter.Call(static () => { });
            var batch = new SharpEmu.Libs.Gpu.Direct.DirectBatch();
            for (var draw = 0; draw < draws; draw++)
            {
                batch.Draws[draw].Variant = new(null!, default) { Recipe = this, Unstrandable = strands == draw < 16 };
                Assert.True(batch.TryPublish());
            }

            cutter.Add(batch);
            cutter.Call(static () => { });
            Assert.Equal(slices, cutter.Cut().Select(static cut => (int)cut.Slice.GetType().GetProperty("Cost")!.GetValue(cut.Slice)!));
            cutter.Run();
            Assert.Equal(slices.Length == 0 ? [draws] : slices, cutter.Executed);
        });
    }

    // What the command thread queues while the render thread runs an item goes to the workers behind that item, the tail only when
    // no slice stands in front of it or when the command thread waits.
    [Theory]
    [InlineData(false, 8, new[] { 8 })]
    [InlineData(false, 52, new[] { 32 })]
    [InlineData(true, 52, new[] { 32, 20 })]
    [InlineData(true, 198, new[] { 32, 32, 32, 32, 23, 23, 24 })]
    public void WorkQueuedWhileAnItemRunsIsHandedOutBehindIt(bool waits, int items, int[] slices)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter);
            for (var i = 0; i < 2; i++) cutter.Call(() => { });
            var ran = 0;
            cutter.Run(betweenItems: () =>
            {
                if (++ran == 2) Assert.Equal(slices, cutter.Cut().Select(slice => slice.Count));
                if (ran != 1) return;
                for (var i = 0; i < items; i++) cutter.Add(i);
                if (waits) cutter.WaitThrough(items + 2);
            });
            Assert.Equal(Enumerable.Range(0, items), cutter.Executed);
        });
    }

    // The workers take first what the render thread gets to first, and their queue keeps nothing it has handed out.
    [Fact]
    public void WorkersTakeStrandsAndSlicesInTheOrderOfTheStream()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter);
            cutter.Call(() => { });
            for (var position = 0; position < 4; position++) cutter.Add(position);
            cutter.Call(() => { });
            var slice = cutter.CutOne();
            foreach (var place in new[] { 1, 9 })
                ((ICommandStreamHost)presenter.Instance).DispatchDirectStrand(new DirectStrand(new DirectBatch(small: true) { Sequence = place }, 0, 1));
            Assert.Equal([1, 2, 9], [cutter.Take(), cutter.Take(), cutter.Take()]);
            cutter.Run();
            GC.Collect();
            Assert.False(slice.IsAlive);
        });
    }

    [Theory]
    [InlineData(2, 0, 0, true, true)]
    [InlineData(1, 2, 0, true, true)]
    [InlineData(0, 4, 0, true, true)]
    [InlineData(0, 3, 4, true, false)]
    [InlineData(0, 0, 7, true, false)]
    [InlineData(2, 0, 0, false, false)]
    public void ShortGroupsNeedUsefulWorkAndAHeadStart(int draws, int dispatches, int barriers, bool earlier, bool eligible)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter);
            if (earlier) cutter.Call(() => cutter.Executed.Add(-2));
            for (var i = 0; i < draws + dispatches; i++) cutter.Add(i, dispatch: i >= draws);
            for (var i = 0; i < barriers; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            cutter.Call(() => cutter.Executed.Add(-3));
            var count = draws + dispatches + barriers;
            Assert.Equal(eligible ? new[] { count } : [], cutter.Cut().Select(slice => slice.Count));
            Assert.Equal(count + (earlier ? 2 : 1), cutter.Run());
            List<int> expected = earlier ? [-2] : [];
            expected.AddRange(Enumerable.Range(0, draws + dispatches));
            expected.AddRange(Enumerable.Repeat(-1, barriers));
            expected.Add(-3);
            Assert.Equal(expected, cutter.Executed);
        });
    }

    [Fact]
    public void AShortGroupQueuesWithinTheLookAheadAndThePartialTailKeepsItsPosition()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter, workers: 1);
            for (var i = 0; i < 8; i++) cutter.Add(i);
            cutter.Call(() => cutter.Executed.Add(8));
            cutter.Add(9);
            cutter.Add(10);
            cutter.Call(() => cutter.Executed.Add(11));
            for (var i = 12; i < 48; i++) cutter.Add(i);
            Assert.Equal(new[] { 8, 2 }, cutter.Cut().Select(slice => slice.Count));
            Assert.Equal(48, cutter.Run());
            Assert.Equal(Enumerable.Range(0, 48), cutter.Executed);

            // Trimming earlier batches must leave later slices and calls in order.
            foreach (var i in Enumerable.Range(48, 512)) cutter.Call(() => cutter.Executed.Add(i));
            for (var i = 560; i < 592; i++) cutter.Add(i);
            cutter.Call(() => cutter.Executed.Add(592));
            Assert.Equal(128, cutter.Run(128));
            Assert.Equal(256, cutter.Run(256));
            Assert.Equal(161, cutter.Run());
            Assert.Equal(Enumerable.Range(0, 593), cutter.Executed);
        });
    }

    [Theory]
    [InlineData(31, true, false)]
    [InlineData(32, true, true)]
    [InlineData(63, true, true)]
    [InlineData(32, false, false)]
    public void PartialTailCanStartWhileOlderWorkIsPending(int items, bool earlier, bool eligible)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.Run(() =>
        {
            // A single lane keeps even the 63-item case below the first wave size.
            using var cutter = new Cutter(presenter, workers: 1);
            if (earlier) cutter.Call(() => cutter.Executed.Add(-1));
            for (var i = 0; i < items; i++) cutter.Add(i);
            Assert.Equal(eligible ? new[] { items } : [], cutter.Cut().Select(slice => slice.Count));
            Assert.Equal(items + (earlier ? 1 : 0), cutter.Run());
            Assert.Equal(Enumerable.Range(earlier ? -1 : 0, items + (earlier ? 1 : 0)), cutter.Executed);
        });
    }

    [Fact]
    public void APartialTailKeepsWorkAfterTheFlushForTheNextRecording()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan);
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter, workers: 1);
            cutter.Call(() => { });
            for (var i = 0; i < 6; i++) cutter.Add(i);
            cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            for (var i = 7; i < 27; i++) cutter.Add(i);
            cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            for (var i = 28; i < 32; i++) cutter.Add(i);
            Assert.Equal(28, Assert.Single(cutter.Cut()).Count);
            for (var i = 32; i < 36; i++) cutter.Add(i);
            cutter.Call(() => { });
            Assert.Equal([28, 8], cutter.Cut().Select(slice => slice.Count));
            Assert.Equal(1, cutter.Run(1));
            Assert.Equal(7, cutter.Run(1));
            Assert.Equal(30, cutter.Run());
            Assert.Equal(Enumerable.Range(0, 36).Select(i => i is 6 or 27 ? -1 : i), cutter.Executed);
        });
    }

    // Whether or not the command thread waits for the group, its records go back to their pool behind the join.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ClaimedShortGroupJoinsBetweenTheTwoGuestStores(bool held, bool waits)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var label = presenter.Harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        presenter.Run(() =>
        {
            var inline = 0;
            using var cutter = new Cutter(presenter, record: work =>
            {
                inline++;
                if (work is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                else translation.RunDeferred(work);
            });
            cutter.BindToPresenter();
            var enabled = presenter.GetField<object?>("_workers") is not null;
            var type = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDrawWork", BindingFlags.NonPublic)!;
            if (held)
            {
                cutter.AsProducer(() =>
                {
                    Assert.True(host.TryDeferEndOfPipe(1, new(EndOfPipeWriteKind.Write32, 1, label + 16, 7, WaitForGpu: true)));
                    Assert.True(host.TryReadDeferredLabel(0, label + 16, 4, out _, out _));
                });
                cutter.Run();
            }
            cutter.Write(label, 1);
            cutter.Call(() =>
            {
                Assert.Equal(1, presenter.Harness.Read(label, 1)[0]);
                Assert.True(translation.PendingWrites!.Released < 3);
            });
            var first = new ResolvedDraw { Sequence = 3 };
            cutter.Add((AgcExports.DeferredWork)Activator.CreateInstance(type, first)!);
            cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            // This store lands with the group: the writes in front of it are released then, those behind it are still pending.
            if (held)
            {
                cutter.AsProducer(() => Assert.True(host.TryDeferOrderedWrite(0, label + 8, [3])));
                presenter.Harness.Scheduler.Finish();
                Assert.Equal(7, presenter.Harness.Read(label + 16, 1)[0]);
                Assert.Equal(0, presenter.Harness.Read(label + 8, 1)[0]);
            }
            else cutter.Write(label + 8, 3);
            var released = 0L;
            cutter.InSlice(() =>
            {
                Assert.Equal(3, presenter.Harness.Read(label + 8, 1)[0]);
                if (enabled) Assert.Equal(3, first.Sequence);
                released = translation.PendingWrites!.Released;
            });
            cutter.Add((AgcExports.DeferredWork)Activator.CreateInstance(type, new ResolvedDraw { Sequence = 7 })!);
            cutter.Call(() =>
            {
                Assert.Equal(1, presenter.Harness.Read(label, 1)[0]);
                Assert.Equal((3L, 7L), (released, translation.PendingWrites!.Released));
            });
            cutter.Write(label, 2);
            var slices = cutter.Cut();
            if (enabled)
            {
                var slice = Assert.Single(slices);
                Assert.Equal(5, slice.Count);
                Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(5)));
                Assert.Equal(0, presenter.Harness.Read(label, 1)[0]);
            }
            else Assert.Empty(slices);
            if (waits) cutter.WaitThrough(long.MaxValue - 1);
            Assert.Equal(9, cutter.Run());
            Assert.Equal(enabled ? 0 : 3, inline);
            Assert.Equal(2, presenter.Harness.Read(label, 1)[0]);
            presenter.Harness.Scheduler.Finish();
        });
    }

    // Once an item has run, a later one can have replaced the value it is known to write.
    [Fact]
    public void AKnownValueOfAnItemThatHasRunIsNotRead()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var address = presenter.Harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        presenter.Harness.Write(address, [9, 9, 9, 9]);
        using var cutter = presenter.Run(() => new Cutter(presenter));
        cutter.BindToPresenter();
        cutter.NoteKnownWrite(new KnownGpuWrite(address, [0x01010101], 1), 1);
        byte[] Read()
        {
            var bytes = new byte[4];
            cutter.AsProducer(() => Assert.True(host.TryReadGuestWaitOperand(address, bytes)));
            return bytes;
        }

        byte[] ReadAhead()
        {
            var bytes = new byte[4];
            host.BeginWorkerResolve(2, new ResolveReadLog());
            try { Assert.True(host.TryReadGuestOperand(address, bytes)); }
            finally { host.EndWorkerResolve(); }
            return bytes;
        }

        Assert.Equal([1, 1, 1, 1], Read());
        Assert.Equal([1, 1, 1, 1], ReadAhead());
        translation.PendingWrites!.Release(1);
        Assert.Equal([9, 9, 9, 9], Read());
        Assert.Throws<SerialResolveRequiredException>(() => ReadAhead());
    }

    // The card owns a counter. A queue that goes on behind another queue's label resets it, and its next program counts in it. The render thread waits for nothing.
    [Theory]
    [InlineData(4u)]
    [InlineData(256u)]
    public void AResetOfACounterTheCardOwnsWaitsForNoLabel(uint size)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        var harness = presenter.Harness;
        var label = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var counter = label + 0x8000;
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var graphics = presenter.GetField<CommandStreamQueue>("_commandStream").GetInterpreter(0);
        void Store(uint bytes, uint value)
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(counter, size, isWritten: true);
            buffer.Fill(offset, bytes, value);
        }

        presenter.Run(() =>
        {
            Store(size, 8);
            harness.Scheduler.BeginSliceCut();
            harness.Scheduler.QueueCompletionAction(() => { });
            using var cutter = new Cutter(presenter);
            cutter.BindToPresenter();
            try
            {
                cutter.AsProducer(() =>
                {
                    Assert.True(host.TryDeferEndOfPipe(33, new(EndOfPipeWriteKind.Write32, 1, label, 7, WaitForGpu: true)));
                    Assert.True(host.TryReadDeferredLabel(0, label, 4, out _, out _));
                    graphics.TransferData(0, 3, 0, counter, 2u, 0, 0, size, 0, 0, 0);
                });
                var open = harness.Scheduler.CurrentTick;
                cutter.Call(() => Store(4, 1));
                cutter.Run();
                Assert.Equal(open, harness.Scheduler.CurrentTick);
                harness.Scheduler.Finish();
                harness.Cache.TrySynchronizeCpuRead(counter, 4);
                Assert.Equal((7u, 1u), (BitConverter.ToUInt32(harness.Read(label, 4)), BitConverter.ToUInt32(harness.Read(counter, 4))));
            }
            finally
            {
                presenter.SetField("_commandThread", null!);
                harness.Scheduler.Finish();
            }
        });
        harness.Shutdown();
    }

    // The stream sees queued stores before the render thread publishes them.
    [Theory]
    [InlineData("copy by the GPU", 8u, 4u)]
    [InlineData("copy", 5u, 256u)]
    [InlineData("fill", 6u, 256u)]
    [InlineData("copy of a held store", 9u, 4u)]
    [InlineData("copy over a held store", 5u, 4u)]
    public void ATransferBehindAForeignWaitRunsBehindTheLabel(string kind, uint expected, uint size)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        var harness = presenter.Harness;
        var label = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var (source, held) = (label + 0x4000, label + 0x5000);
        var (target, store) = kind == "copy over a held store" ? (held, expected) : (label + 0x8000, 9u);
        harness.Write(source, [5, 0, 0, 0]);
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var graphics = presenter.GetField<CommandStreamQueue>("_commandStream").GetInterpreter(0);
        uint Word(ulong address) => BitConverter.ToUInt32(harness.Read(address, 4));
        uint StreamWord(ulong address)
        {
            var shader = (SharpEmu.Libs.Gpu.Pipelines.IShaderPipelineHost)host;
            var bytes = new byte[4];
            Assert.True(host.TryReadGuest(address, bytes));
            Assert.True(shader.TryReadResidentGuestBytes(address, bytes, clean: false));
            Assert.True(host.Memory.TryRead(address, bytes));
            Assert.True(shader.TryReadCleanGuestWord(address, out var word));
            Assert.Equal(word, BitConverter.ToUInt32(bytes));
            return word;
        }

        presenter.Run(() =>
        {
            var byGpu = kind == "copy by the GPU";
            if (byGpu)
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(source, 4, isWritten: true);
                buffer.Fill(offset, 4, 8);
            }

            harness.Scheduler.BeginSliceCut();
            harness.Scheduler.QueueCompletionAction(() => { });
            using var cutter = new Cutter(presenter);
            cutter.BindToPresenter();
            try
            {
                cutter.AsProducer(() =>
                {
                    Assert.True(host.TryDeferEndOfPipe(33, new(EndOfPipeWriteKind.Write32, 1, label, 7, WaitForGpu: true)));
                    Assert.True(host.TryReadDeferredLabel(0, label, 4, out var deferred, out var value));
                    Assert.Equal((true, 7UL), (deferred, value));
                    Assert.True(host.TryDeferOrderedWrite(0, held, [9, 0, 0, 0]));
                    graphics.TransferData(0, 3, 0, target, kind == "fill" ? 2u : 3u, 0, kind switch { "copy of a held store" => held, "fill" => 6, _ => source }, size, 0, 0, 0);
                    Assert.True(host.MustHoldForCrossQueueOrder(0));
                    if (!byGpu) Assert.Equal((store, expected), (StreamWord(held), StreamWord(target)));
                    // Memory beside a queued copy is not read.
                    var around = new byte[12];
                    Assert.Equal(target != held, ((SharpEmu.Libs.Gpu.Pipelines.IShaderPipelineHost)host).TryPeekResidentGuestBytes(held - 4, around));
                    if (target != held) Assert.Equal([0, 0, 0, 0, (byte)store, 0, 0, 0, 0, 0, 0, 0], around);
                    Assert.True(host.Memory.TryWrite(source, [1, 0, 0, 0]));
                    // The label of another queue that has read the stores follows them.
                    translation.GetType().GetField("_currentQueueId", PresenterUnderTest.InstanceMembers)!.SetValue(translation, 34);
                    Assert.Equal(store, StreamWord(held));
                    Assert.True(host.TryDeferEndOfPipe(34, new(EndOfPipeWriteKind.Write32, 1, label + 4, 3, WaitForGpu: false)));
                });
                (uint, uint, uint) seen = default;
                cutter.Call(() => seen = (Word(label), Word(held), Word(target)));
                Assert.Equal((0u, 0u, 0u), (Word(label), Word(held), Word(target)));
                cutter.Run();
                Assert.Equal((0u, 0u, 0u), seen);
                if (!byGpu) cutter.AsProducer(() => Assert.Equal((store, expected), (StreamWord(held), StreamWord(target))));
                harness.Scheduler.Finish();
                harness.Cache.TrySynchronizeCpuRead(target, 4);
                Assert.Equal((7u, store, expected, 3u), (Word(label), Word(held), Word(target), Word(label + 4)));
            }
            finally
            {
                presenter.SetField("_commandThread", null!);
                harness.Scheduler.Finish();
            }
        });
    }

    // The label a store was held behind has landed, the store not yet: a fill queued behind the store is what the stream reads there,
    // and neither makes the other land.
    [Fact]
    public void AReadAtAHeldStoreSeesWhatIsQueuedBehindIt()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        var harness = presenter.Harness;
        var label = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var held = label + 0x4000;
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var graphics = presenter.GetField<CommandStreamQueue>("_commandStream").GetInterpreter(0);
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter);
            cutter.BindToPresenter();
            try
            {
                cutter.AsProducer(() =>
                {
                    Assert.True(host.TryDeferEndOfPipe(33, new(EndOfPipeWriteKind.Write32, 1, label, 7, WaitForGpu: true)));
                    Assert.True(host.TryReadDeferredLabel(0, label, 4, out _, out _));
                });
                cutter.Run();
                cutter.AsProducer(() => Assert.True(host.TryDeferOrderedWrite(0, held, [9, 0, 0, 0])));
                harness.Scheduler.Finish();
                Assert.Equal((7, 0), (harness.Read(label, 1)[0], harness.Read(held, 1)[0]));

                var (read, landed) = (new byte[4], (byte)0);
                var stream = Task.Run(() => cutter.AsProducer(() =>
                {
                    graphics.TransferData(0, 3, 0, held, 2, 0, 0x05050505, 128, 0, 0, 0);
                    Assert.True(host.TryReadGuest(held, read));
                    landed = harness.Read(held, 1)[0];
                }));
                Assert.True(SpinWait.SpinUntil(() => stream.IsCompleted || cutter.WaitsForRenderThread, TimeSpan.FromSeconds(30)));
                cutter.RunUntilDone(stream);
                Assert.Equal((5, 0), (read[0], landed));
                cutter.Run();
                harness.Scheduler.Finish();
                Assert.Equal(5, harness.Read(held, 1)[0]);
            }
            finally
            {
                presenter.SetField("_commandThread", null!);
                harness.Scheduler.Finish();
            }
        });
    }

    // A store or fill held behind another queue's label lands with the label, whatever is still to complete, and what the queue stores next lands behind it.
    [Theory]
    [InlineData(0u, 0u, true)]
    [InlineData(256u, 256u, true)]
    [InlineData(0u, 0u, false)]
    [InlineData(256u, 0u, false)]
    [InlineData(256u, 4u, false)]
    [InlineData(256u, 256u, false)]
    public void WhatAQueueStoresBehindAHeldWriteLandsBehindIt(uint held, uint fill, bool recorded)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        var harness = presenter.Harness;
        var label = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var graphics = presenter.GetField<CommandStreamQueue>("_commandStream").GetInterpreter(0);
        byte[] Landed() => [harness.Read(label, 1)[0], harness.Read(label + 0x4000, 1)[0], harness.Read(label + 0x8000, 1)[0]];
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter);
            cutter.BindToPresenter();
            try
            {
                cutter.AsProducer(() =>
                {
                    Assert.True(host.TryDeferEndOfPipe(33, new(EndOfPipeWriteKind.Write32, 1, label, 7, WaitForGpu: true)));
                    Assert.True(host.TryReadDeferredLabel(0, label, 4, out _, out _));
                });
                cutter.Run();
                void Store(ulong address, uint size, uint value)
                {
                    if (size != 0) graphics.TransferData(0, 3, 0, address, 2, 0, value, size, 0, 0, 0);
                    else graphics.WriteDword(address, value);
                }

                cutter.AsProducer(() => Store(label + 0x4000, held, 5));
                var tick = harness.Scheduler.CurrentTick;
                harness.Scheduler.Flush();
                harness.Scheduler.QueueCompletionAction(() => { });
                if (recorded) cutter.Run();
                harness.Scheduler.Wait(tick);
                harness.Scheduler.RunCompletedOperations();
                Assert.Equal([7, (byte)(recorded ? 5 : 0), 0], Landed());
                cutter.AsProducer(() => Store(label + 0x8000, fill, 1));
                cutter.Run();
                Assert.Equal([7, 5, 1], Landed());
            }
            finally
            {
                presenter.SetField("_commandThread", null!);
                harness.Scheduler.Finish();
            }
        });
    }
}
