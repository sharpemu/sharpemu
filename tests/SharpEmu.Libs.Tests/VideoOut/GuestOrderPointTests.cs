// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

// The render thread prepared the device addresses of a dispatch, the APR then landed an asset and its label, and the
// stream passed a wait the label meets or a rewind the CPU made valid. No item of the stream observed guest memory in
// between, yet the dispatch behind that point reads the asset's new bytes through a device address.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestOrderPointTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const BindingFlags Members = PresenterUnderTest.InstanceMembers;
    private static readonly Type CommandThreadType = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADispatchBehindAnOrderPointReadsTheStreamedBytesThroughADeviceAddress(bool rewind)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var p = new PresenterUnderTest(fixture.Vulkan!);
        var h = p.Harness;
        GuestGpuMemoryHook.Attach(h.Gpu);
        try
        {
            const int size = 0x8000;
            var data = h.MapBacked(0x10000, ReadWrite);
            var before = ImageTestHarness.Pattern(size, 1);
            var streamed = ImageTestHarness.Pattern(size, 2);
            Assert.True(h.Memory.TryWrite(data, before));

            var (dispatch, _, _) = RunStream(p, data, size);
            Assert.Equal(before, dispatch());

            // The APR lands the asset and then its label.
            Assert.True(h.Memory.TryWrite(data, streamed));
            var runner = new StreamRunner();
            runner.Host.WriteDword(StreamRunner.LabelAddress, 1);
            runner.Host.OrderPointRuns = ((ICommandStreamHost)p.Instance).NoteGuestOrderPoint;
            var orderPoint = rewind
                ? StreamRunner.Packet(PacketOpcode.Rewind, 0x8000_0000u)
                : StreamRunner.Packet(PacketOpcode.WaitRegisterMemory, 3u | 0x10u, StreamRunner.Low(StreamRunner.LabelAddress),
                    StreamRunner.High(StreamRunner.LabelAddress), 1, 0xFFFF_FFFF, 0);
            Assert.Equal(SubmissionProgress.Complete, runner.Run(orderPoint));
            Assert.Equal(1, runner.Host.OrderPoints);

            Assert.Equal(streamed, dispatch());
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
            h.Shutdown();
        }
    }

    // What the stream stores itself reaches the dispatch by its address. All of guest memory is looked at again only for stores the
    // guest handed over after the last look.
    [Fact]
    public void ASweepIsTakenOncePerHandOverOfTheGuest()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var p = new PresenterUnderTest(fixture.Vulkan!);
        var h = p.Harness;
        GuestGpuMemoryHook.Attach(h.Gpu);
        try
        {
            const int size = 0x8000;
            var data = h.MapBacked(0x10000, ReadWrite);
            var expected = ImageTestHarness.Pattern(size, 1);
            Assert.True(h.Memory.TryWrite(data, expected));
            var (dispatch, store, queue) = RunStream(p, data, size);
            var stream = (ICommandStreamHost)p.Instance;
            var early = queue();
            stream.NoteGuestOrderPoint(GuestClock.Step());
            var first = queue();
            Assert.Equal(expected, early());
            // The second hand-over comes before the render thread has looked for the first one.
            expected = ImageTestHarness.Pattern(size, 3);
            Assert.True(h.Memory.TryWrite(data, expected));
            stream.NoteGuestOrderPoint(GuestClock.Step());
            var second = queue();
            _ = first();
            Assert.Equal(expected, second());

            var sweeps = Interlocked.Read(ref GuestBufferCache.BdaSweeps);
            foreach (var offset in new[] { 0x1234, 0x7FF0 })
            {
                byte[] word = [1, 2, 3, (byte)offset];
                store(data + (ulong)offset, word);
                word.CopyTo(expected, offset);
                Assert.Equal(expected, dispatch());
            }

            var earlier = GuestClock.Step();
            expected = ImageTestHarness.Pattern(size, 2);
            Assert.True(h.Memory.TryWrite(data, expected));
            Assert.Equal(sweeps, Interlocked.Read(ref GuestBufferCache.BdaSweeps));
            stream.NoteGuestOrderPoint(GuestClock.Step());
            Assert.Equal(expected, dispatch());
            Assert.True(h.Memory.TryWrite(data, expected.AsSpan(0, 1)));
            stream.NoteGuestOrderPoint(earlier);
            Assert.Equal(expected, dispatch());
            Assert.Equal(sweeps + 1, Interlocked.Read(ref GuestBufferCache.BdaSweeps));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
            h.Shutdown();
        }
    }

    // The render thread's part of a dispatch whose device addresses reach the data, and of a store, as items of the stream.
    private static (Func<byte[]> Dispatch, Action<ulong, byte[]> Store, Func<Func<byte[]>> Queue) RunStream(PresenterUnderTest p, ulong data, int size)
    {
        var h = p.Harness;
        GpuBuffer? device = null;
        Action<AgcExports.DeferredWork> prepare = _ =>
        {
            device = h.Cache.GetBuffer(h.Cache.FindBuffer(data, (ulong)size));
            h.Cache.PrepareBda([new GuestSpan(data, (ulong)size)]);
        };
        var thread = Activator.CreateInstance(CommandThreadType, Members, null, [p.Instance, null, h.Memory, prepare, null], null)!;
        p.SetField("_commandThread", thread);
        h.Cache.ObservationGated = true;
        object? Call(string method, params object[] arguments) => CommandThreadType.GetMethod(method, Members)!.Invoke(thread, arguments);
        Func<byte[]> Queue()
        {
            var item = Call("NewDeferred", AgcExports.GlobalBarrierWork.Instance, false)!;
            return () =>
            {
                p.Run(() => Call("Execute", item));
                return h.ReadBack(device!, device!.Offset(data), (ulong)size);
            };
        }

        return (() => Queue()(), (address, bytes) =>
        {
            PresenterUnderTest.AsCommandProducer(thread, () => Call("PostOwnedWrite", address, bytes, false));
            p.Run(() => Call("RunBatch", long.MaxValue, 16, (Action)(() => { })));
        }, Queue);
    }
}
