// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed partial class ShortSliceTests
{
    // Two equal dispatches in a row: the second runs with the bindings of the first. Only what the first leaves is known, a page of zeros.
    [Fact]
    public void ARepeatedDispatchOfAWorkerWritesOverWhatTheFirstOneFilled()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        var page = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        harness.Write(page, ImageCacheTestSupport.Bytes(uint.MaxValue - 1));
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        presenter.Run(() =>
        {
            // Each adds one to the first word.
            var stage = MakeAtomicAddStage(presenter, page, out var module, null, 0x1000);
            var input = new ComputeInputInfo { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 };
            var workType = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDispatchWork", BindingFlags.NonPublic)!;
            AgcExports.DeferredWork Add(long sequence, KnownGpuWrite? known) => (AgcExports.DeferredWork)Activator.CreateInstance(workType,
                new ResolvedDispatch
                {
                    Sequence = sequence, GroupsX = 1, GroupsY = 1, GroupsZ = 1, HasStorageWrites = true,
                    Program = new ComputeProgram { Program = module, Input = input, KnownWrite = known },
                })!;
            translation.RunDeferred(Add(1, null));
            harness.Cache.RefreshSnapshot();
            var inline = 0;
            using var cutter = new Cutter(presenter, record: work =>
            {
                if (work is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                else { inline++; translation.RunDeferred(work); }
            });
            cutter.BindToPresenter();
            try
            {
                _ = RenderRecorder.TakeDispatchReplayReport();
                cutter.Call(() => { });
                cutter.Add(Add(2, new KnownGpuWrite(page, new uint[0x400], 0x400) { Dense = true }));
                cutter.Add(Add(3, null));
                for (var i = 0; i < 6; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.Call(() => { });
                Assert.True(Assert.Single(cutter.Cut()).Done.Wait(TimeSpan.FromSeconds(10)));
                cutter.Run();
                Assert.Equal(0, inline);
                Assert.StartsWith("dispatch_replays=1 ", RenderRecorder.TakeDispatchReplayReport());
                harness.Cache.ReadMemory(page, 0x1000);
                Assert.Equal(1u, BitConverter.ToUInt32(harness.ReadBacking(page, 4)));
            }
            finally { presenter.SetField("_commandThread", null!); }
        });
        harness.Shutdown();
    }
}
