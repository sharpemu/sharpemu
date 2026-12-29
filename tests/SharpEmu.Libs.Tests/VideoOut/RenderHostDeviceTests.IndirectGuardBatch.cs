// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Silk.NET.Vulkan;
using Xunit;
using VkBuffer = Silk.NET.Vulkan.Buffer;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

// The draw guard batch: the guarded draws of one rendering scope share the pass recorded before it, so only the
// first ends the scope; every record keeps its clamp. A scope that ended (a transfer, dispatch or barrier between) takes no
// more jobs, nor does one whose draw stores once the guest waited: the next guarded draw runs its own pass after that write.
public sealed unsafe partial class RenderHostDeviceTests
{
    private const uint BatchBoundIndexRange = 100;

    // Indexed records, 5 words each: count past the bound | instances past the cap | valid | valid.
    private static readonly uint[] BatchRecords =
    [
        0x81818181u, 3u, 10u, 0u, 0u,
        50u, 0x81818181u, 5u, 0u, 0u,
        7u, 2u, 1u, 4u, 0u,
        9u, 1u, 2u, 3u, 0u,
    ];

    [Fact]
    public void GuardedDrawsOfOneScopeShareOneBatchPassAndKeepTheirClamps()
    {
        if (RunBatchScenario(writingDrawBeforeThird: false, endScopeBeforeFourth: false, rewriteFourth: null) is not { } run) return;
        var (slots, activeAfter) = run;
        Assert.False(activeAfter[0]);
        Assert.Equal([true, true, true], activeAfter[1..]);
        Assert.Equal([90u, 3u, 10u, 0u, 0u], slots[0]);
        Assert.Equal([50u, 0u, 5u, 0u, 0u], slots[1]);
        Assert.Equal([7u, 2u, 1u, 4u, 0u], slots[2]);
        Assert.Equal([9u, 1u, 2u, 3u, 0u], slots[3]);
    }

    [Fact]
    public void DrawsShareThePassOfAPermutedDispatch()
    {
        if (RunBatchScenario(false, false, null, dispatchFirst: true) is not { } run) return;
        Assert.Equal([1u, 2u, 9u], run.Slots[0][..3]);
        Assert.Equal([true, true, true], run.ActiveAfter[1..]);
        Assert.Equal([7u, 2u, 1u, 4u, 0u], run.Slots[2]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStoringDrawEndsTheBatchBehindTheNextGuestWait(bool waits)
    {
        if (RunBatchScenario(writingDrawBeforeThird: true, endScopeBeforeFourth: false, rewriteFourth: null, waits: waits) is not { } run) return;
        var (slots, activeAfter) = run;
        Assert.True(activeAfter[1]);
        Assert.Equal(!waits, activeAfter[2]);
        Assert.Equal([7u, 2u, 1u, 4u, 0u], slots[2]);
        Assert.Equal([9u, 1u, 2u, 3u, 0u], slots[3]);
    }

    // The arguments the GPU writes between the batch pass and a later guarded draw reach that draw's clamp.
    [Fact]
    public void ArgumentsTheGpuWritesAfterTheBatchPassReachTheNextGuardedDraw()
    {
        if (RunBatchScenario(writingDrawBeforeThird: false, endScopeBeforeFourth: true,
            rewriteFourth: [0x81818181u, 6u, 99u, 1u, 0u]) is not { } run) return;
        var (slots, activeAfter) = run;
        Assert.True(activeAfter[2]);
        Assert.False(activeAfter[3]);
        Assert.Equal([1u, 6u, 99u, 1u, 0u], slots[3]);
    }

    // A record that is not dword aligned is rejected as before; the batch never reads it from the rounded-down word.
    [Fact]
    public void AnUnalignedGuardedDrawIsStillRejected()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(GuestBufferCache.CachingPageSize, ReadWrite);
        harness.Write(address, MemoryMarshal.AsBytes(BatchRecords.AsSpan()).ToArray());
        presenter.Run(() =>
        {
            var host = presenter.RenderHost;
            using var preparation = host.BeginPreparation();
            var arguments = host.ObtainBuffer(address, (ulong)BatchRecords.Length * sizeof(uint), isWritten: false);
            Assert.Throws<SchedulerFatalException>(() =>
                host.GuardIndirectIndexedDraw(arguments with { Offset = arguments.Offset + 2 }, BatchBoundIndexRange, []));
        });
        Assert.Contains(fatal.Messages, message => message.Contains("not dword aligned"));
        harness.Shutdown();
    }

    private (uint[][] Slots, bool[] ActiveAfter)? RunBatchScenario(bool writingDrawBeforeThird, bool endScopeBeforeFourth, uint[]? rewriteFourth, bool dispatchFirst = false, bool waits = false)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return null;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        Assert.True(presenter.RenderHost.GuardsIndirectArguments);
        var harness = presenter.Harness;
        var address = harness.MapBacked(GuestBufferCache.CachingPageSize, ReadWrite);
        harness.Write(address, MemoryMarshal.AsBytes(BatchRecords.AsSpan()).ToArray());
        var state = new RenderingState { Width = 1, Height = 1, Layers = 1, Samples = 1 };
        var activeAfter = new bool[4];
        using var download = presenter.Run(() =>
            new GpuBuffer(_vulkan!.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, 4 * 32));
        presenter.Run(() =>
        {
            var host = presenter.RenderHost;
            var guarded = new BufferBinding[4];
            using (host.BeginPreparation())
            {
                var arguments = host.ObtainBuffer(address, (ulong)BatchRecords.Length * sizeof(uint), isWritten: false);
                host.BeginRendering(in state);
                for (var draw = 0; draw < 4; draw++)
                {
                    if (draw == 2 && writingDrawBeforeThird)
                    {
                        host.PrepareMemoryWritingDraw();
                        host.BeginRendering(in state);
                        if (waits) presenter.InvokeMethod("NoteGuestSyncs", 1L);
                    }

                    if (draw == 3 && endScopeBeforeFourth)
                    {
                        // A transfer between the scopes: the guest rewrites the fourth record on the GPU.
                        host.EndRendering();
                        if (rewriteFourth is not null)
                        {
                            fixed (uint* words = rewriteFourth)
                            {
                                _vulkan!.Vk.CmdUpdateBuffer(presenter.Command, new VkBuffer(arguments.Handle),
                                    arguments.Offset + 3 * 20, (ulong)rewriteFourth.Length * sizeof(uint), words);
                            }
                        }

                        host.BeginRendering(in state);
                    }

                    guarded[draw] = dispatchFirst && draw == 0
                        ? host.GuardIndirectDispatch(null, address + 60, [2, 0, 1])
                        : host.GuardIndirectIndexedDraw(arguments with { Offset = arguments.Offset + (ulong)draw * 20 }, BatchBoundIndexRange,
                            draw == 0 ? new uint[64] : []);
                    activeAfter[draw] = presenter.GetField<bool>("_renderingActive");
                    host.BeginRendering(in state);
                }
            }

            host.EndRendering();
            var command = presenter.Command;
            var toTransfer = new MemoryBarrier
            {
                SType = StructureType.MemoryBarrier,
                SrcAccessMask = AccessFlags.ShaderWriteBit,
                DstAccessMask = AccessFlags.TransferReadBit,
            };
            _vulkan!.Vk.CmdPipelineBarrier(command, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit, 0, 1,
                &toTransfer, 0, null, 0, null);
            for (var draw = 0; draw < 4; draw++)
            {
                var copy = new BufferCopy(guarded[draw].Offset, (ulong)draw * 32, 20);
                _vulkan.Vk.CmdCopyBuffer(command, new VkBuffer(guarded[draw].Handle), download.Handle, 1, &copy);
            }

            var toHost = new MemoryBarrier
            {
                SType = StructureType.MemoryBarrier,
                SrcAccessMask = AccessFlags.TransferWriteBit,
                DstAccessMask = AccessFlags.HostReadBit,
            };
            _vulkan.Vk.CmdPipelineBarrier(command, PipelineStageFlags.TransferBit, PipelineStageFlags.HostBit, 0, 1,
                &toHost, 0, null, 0, null);
        });
        harness.Finish();
        download.Invalidate(0, 4 * 32);
        var result = MemoryMarshal.Cast<byte, uint>(download.Mapped[..(4 * 32)]).ToArray();
        var slots = Enumerable.Range(0, 4).Select(draw => result.AsSpan(draw * 8, 5).ToArray()).ToArray();
        harness.Shutdown();
        _vulkan!.AssertNoValidationMessages();
        return (slots, activeAfter);
    }
}
