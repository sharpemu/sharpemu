// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;
using Xunit;
using VkBuffer = Silk.NET.Vulkan.Buffer;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    [Fact]
    public void IndirectGuardPipeline_ClampsDispatchDrawIndexedAndDrawAutoOnGpu()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        Assert.True(_vulkan!.Vk.TryGetDeviceExtension(_vulkan.Instance, _vulkan.Device, out KhrPushDescriptor pushDescriptors));
        using var worker = new CacheWorker(_vulkan);
        worker.Run(() =>
        {
            var scheduler = worker.Scheduler;
            scheduler.Begin(new SubmissionContext { QueueName = "indirect-guard.test", SubmissionId = 1 });
            using var src = new GpuBuffer(_vulkan.DeviceInfo, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, 512);
            using var download = new GpuBuffer(_vulkan.DeviceInfo, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, 512);
            using var pipeline = new IndirectGuardPipeline(_vulkan.DeviceInfo, scheduler, pushDescriptors, drawIndirectFirstInstance: true);
            try
            {
                var command = new CommandBuffer(scheduler.Current.Handle);
                var overDispatchLimit = checked(_vulkan.DeviceInfo.MaxComputeWorkGroupCount.Z + 1);
                const uint vertexLimit = 1u << 25;
                const uint instanceLimit = 1u << 20;

                uint[] input =
                [
                    0xDEAD0000u, 10u, 20u, 3u, 0u, // Word 1: valid permuted dispatch
                    overDispatchLimit, 1u, 1u, 0u, 0u, // Word 5: logical X exceeds physical Z limit
                    23576u, instanceLimit, 1000u, unchecked((uint)-7), 2u, // Word 10: at index and instance limits
                    0x81818181u, 3u, 4000u, 11u, 5u, // Word 15: index count exceeds remaining capacity
                    500u, 0x3F800000u, 30000u, 0u, 0u, // Word 20: first index past end and too many instances
                    100u, 1u, 24576u, 6u, 3u, // Word 25: first index equal to bound
                    vertexLimit, instanceLimit, 12u, 1u, 0u, // Word 30: auto draw at both limits
                    vertexLimit + 1, 4u, 9u, 2u, 0u, // Word 35: auto draw over vertex limit only
                    120u, instanceLimit + 1, 10u, 20u, // Word 40: auto draw over instance limit only
                ];

                fixed (uint* ptr = input)
                {
                    _vulkan.Vk.CmdUpdateBuffer(command, src.Handle, 0, (ulong)(input.Length * sizeof(uint)), ptr);
                }

                BufferBinding Source(uint word) => new(src.Handle.Handle, word * sizeof(uint));

                var outDispatchValid = pipeline.RecordDispatch(command, Source(1), [2, 0, 1]);
                var outDispatchOverLimit = pipeline.RecordDispatch(command, Source(5), [2, 0, 1]);
                var outIndexedRun = pipeline.RecordDrawIndexed(command, Source(10), 24576u, [0u, 20u, 40u, 60u]);
                var outAutoValid = pipeline.RecordDrawAuto(command, Source(30));
                var outAutoOverVertexLimit = pipeline.RecordDrawAuto(command, Source(35));
                var outAutoOverInstanceLimit = pipeline.RecordDrawAuto(command, Source(40));

                var toTransfer = new MemoryBarrier
                {
                    SType = StructureType.MemoryBarrier,
                    SrcAccessMask = AccessFlags.ShaderWriteBit,
                    DstAccessMask = AccessFlags.TransferReadBit,
                };
                _vulkan.Vk.CmdPipelineBarrier(command, PipelineStageFlags.ComputeShaderBit,
                    PipelineStageFlags.TransferBit, 0, 1, &toTransfer, 0, null, 0, null);

                var copies = stackalloc BufferCopy[9];
                copies[0] = new BufferCopy(outDispatchValid.Offset, 0, 12);
                copies[1] = new BufferCopy(outDispatchOverLimit.Offset, 32, 12);
                copies[2] = new BufferCopy(outIndexedRun.Offset, 64, 20);
                copies[3] = new BufferCopy(outIndexedRun.Offset + IndirectArgumentGuard.SlotBytes, 96, 20);
                copies[4] = new BufferCopy(outIndexedRun.Offset + 2 * IndirectArgumentGuard.SlotBytes, 128, 20);
                copies[5] = new BufferCopy(outIndexedRun.Offset + 3 * IndirectArgumentGuard.SlotBytes, 160, 20);
                copies[6] = new BufferCopy(outAutoValid.Offset, 192, 16);
                copies[7] = new BufferCopy(outAutoOverVertexLimit.Offset, 224, 16);
                copies[8] = new BufferCopy(outAutoOverInstanceLimit.Offset, 256, 16);
                _vulkan.Vk.CmdCopyBuffer(command, new VkBuffer(outDispatchValid.Handle), download.Handle, 9, copies);

                var toHost = new MemoryBarrier
                {
                    SType = StructureType.MemoryBarrier,
                    SrcAccessMask = AccessFlags.TransferWriteBit,
                    DstAccessMask = AccessFlags.HostReadBit,
                };
                _vulkan.Vk.CmdPipelineBarrier(command, PipelineStageFlags.TransferBit,
                    PipelineStageFlags.HostBit, 0, 1, &toHost, 0, null, 0, null);

                scheduler.Finish();
                download.Invalidate(0, 288);
                var result = MemoryMarshal.Cast<byte, uint>(download.Mapped[..288]);

                Assert.Equal([20u, 3u, 10u], result.Slice(0, 3).ToArray());
                Assert.Equal([0u, 0u, 0u], result.Slice(8, 3).ToArray());
                Assert.Equal([23576u, instanceLimit, 1000u, unchecked((uint)-7), 2u], result.Slice(16, 5).ToArray());
                Assert.Equal([20576u, 3u, 4000u, 11u, 5u], result.Slice(24, 5).ToArray());
                Assert.Equal([0u, 0u, 0u, 0u, 0u], result.Slice(32, 5).ToArray());
                Assert.Equal([0u, 1u, 0u, 6u, 3u], result.Slice(40, 5).ToArray());
                Assert.Equal([vertexLimit, instanceLimit, 12u, 1u], result.Slice(48, 4).ToArray());
                Assert.Equal([0u, 4u, 9u, 2u], result.Slice(56, 4).ToArray());
                Assert.Equal([120u, 0u, 10u, 20u], result.Slice(64, 4).ToArray());
            }
            finally
            {
                scheduler.Finish();
            }
        });
        _vulkan.AssertNoValidationMessages();
    }

    // On a device without drawIndirectFirstInstance an indirect draw's firstInstance must be 0 (review4 #5). The guard
    // writes 0 there, and a record that starts at a nonzero instance draws no instance instead of the wrong ones; with the
    // feature the records keep their first instance.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndirectGuardPipeline_KeepsANonzeroFirstInstanceOnlyWithTheFeature(bool feature)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        Assert.True(_vulkan!.Vk.TryGetDeviceExtension(_vulkan.Instance, _vulkan.Device, out KhrPushDescriptor pushDescriptors));
        using var worker = new CacheWorker(_vulkan);
        worker.Run(() =>
        {
            var scheduler = worker.Scheduler;
            scheduler.Begin(new SubmissionContext { QueueName = "indirect-guard-first-instance.test", SubmissionId = 1 });
            using var src = new GpuBuffer(_vulkan.DeviceInfo, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, 256);
            using var download = new GpuBuffer(_vulkan.DeviceInfo, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, 256);
            using var pipeline = new IndirectGuardPipeline(_vulkan.DeviceInfo, scheduler, pushDescriptors, feature);
            try
            {
                var command = new CommandBuffer(scheduler.Current.Handle);
                uint[] input =
                [
                    36u, 2u, 0u, 0u, 5u, // indexed, first instance 5
                    36u, 2u, 0u, 0u, 0u, // indexed, first instance 0
                    3u, 4u, 0u, 7u, // auto, first instance 7
                    3u, 4u, 0u, 0u, // auto, first instance 0
                ];
                fixed (uint* ptr = input)
                {
                    _vulkan.Vk.CmdUpdateBuffer(command, src.Handle, 0, (ulong)(input.Length * sizeof(uint)), ptr);
                }

                BufferBinding Source(uint word) => new(src.Handle.Handle, word * sizeof(uint));
                var indexed = pipeline.RecordDrawIndexed(command, Source(0), 1024u, [0u, 20u]);
                var autoFirst = pipeline.RecordDrawAuto(command, Source(10));
                var autoZero = pipeline.RecordDrawAuto(command, Source(14));

                var toTransfer = new MemoryBarrier
                {
                    SType = StructureType.MemoryBarrier,
                    SrcAccessMask = AccessFlags.ShaderWriteBit,
                    DstAccessMask = AccessFlags.TransferReadBit,
                };
                _vulkan.Vk.CmdPipelineBarrier(command, PipelineStageFlags.ComputeShaderBit,
                    PipelineStageFlags.TransferBit, 0, 1, &toTransfer, 0, null, 0, null);
                var copies = stackalloc BufferCopy[4];
                copies[0] = new BufferCopy(indexed.Offset, 0, 20);
                copies[1] = new BufferCopy(indexed.Offset + IndirectArgumentGuard.SlotBytes, 32, 20);
                copies[2] = new BufferCopy(autoFirst.Offset, 64, 16);
                copies[3] = new BufferCopy(autoZero.Offset, 96, 16);
                _vulkan.Vk.CmdCopyBuffer(command, new VkBuffer(indexed.Handle), download.Handle, 4, copies);
                var toHost = new MemoryBarrier
                {
                    SType = StructureType.MemoryBarrier,
                    SrcAccessMask = AccessFlags.TransferWriteBit,
                    DstAccessMask = AccessFlags.HostReadBit,
                };
                _vulkan.Vk.CmdPipelineBarrier(command, PipelineStageFlags.TransferBit,
                    PipelineStageFlags.HostBit, 0, 1, &toHost, 0, null, 0, null);

                scheduler.Finish();
                download.Invalidate(0, 128);
                var result = MemoryMarshal.Cast<byte, uint>(download.Mapped[..128]);
                Assert.Equal(feature ? [36u, 2u, 0u, 0u, 5u] : [36u, 0u, 0u, 0u, 0u], result.Slice(0, 5).ToArray());
                Assert.Equal([36u, 2u, 0u, 0u, 0u], result.Slice(8, 5).ToArray());
                Assert.Equal(feature ? [3u, 4u, 0u, 7u] : [3u, 0u, 0u, 0u], result.Slice(16, 4).ToArray());
                Assert.Equal([3u, 4u, 0u, 0u], result.Slice(24, 4).ToArray());
            }
            finally
            {
                scheduler.Finish();
            }
        });
        _vulkan.AssertNoValidationMessages();
    }

    // Review5 #1: the guard counts the dispatches it runs nothing for (counts past the device's group count) in a
    // host-visible buffer. The CPU reads the count when it records the next guard pass, without waiting for the GPU, and
    // reports it when it grew; a dispatch that runs is not counted.
    [Fact]
    public void IndirectGuardPipeline_CountsTheDispatchesItZeroesAndReportsThemAtTheNextPass()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        Assert.True(_vulkan!.Vk.TryGetDeviceExtension(_vulkan.Instance, _vulkan.Device, out KhrPushDescriptor pushDescriptors));
        using var worker = new CacheWorker(_vulkan);
        worker.Run(() =>
        {
            var scheduler = worker.Scheduler;
            scheduler.Begin(new SubmissionContext { QueueName = "indirect-guard-dispatch-count.test", SubmissionId = 1 });
            using var src = new GpuBuffer(_vulkan.DeviceInfo, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, 256);
            using var pipeline = new IndirectGuardPipeline(_vulkan.DeviceInfo, scheduler, pushDescriptors, drawIndirectFirstInstance: true);
            try
            {
                var command = new CommandBuffer(scheduler.Current.Handle);
                var overDispatchLimit = checked(_vulkan.DeviceInfo.MaxComputeWorkGroupCount.Z + 1);
                uint[] input =
                [
                    overDispatchLimit, 1u, 1u, // logical X past the physical Z limit
                    1u, 1u, 1u, // valid
                ];
                fixed (uint* ptr = input)
                {
                    _vulkan.Vk.CmdUpdateBuffer(command, src.Handle, 0, (ulong)(input.Length * sizeof(uint)), ptr);
                }

                BufferBinding Source(uint word) => new(src.Handle.Handle, word * sizeof(uint));
                pipeline.RecordDispatch(command, Source(0), [2, 0, 1]);
                pipeline.RecordDispatch(command, Source(3), [2, 0, 1]);
                pipeline.RecordDispatch(command, Source(0), [2, 0, 1]);
                scheduler.Finish();

                Assert.Equal(2u, pipeline.ReadRejections().Dispatches);
                Assert.Equal(0, pipeline.RejectionReports);

                // The next pass reads what the completed passes counted and reports it.
                pipeline.RecordDispatch(new CommandBuffer(scheduler.Current.Handle), Source(3), [2, 0, 1]);
                Assert.Equal(1, pipeline.RejectionReports);
            }
            finally
            {
                scheduler.Finish();
            }
        });
        _vulkan.AssertNoValidationMessages();
    }

    // Review5 #6: without drawIndirectFirstInstance the guard counts the draws it drops for a nonzero first instance (not
    // one that draws no instance anyway), and the next guard pass reports them; with the feature nothing is dropped.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndirectGuardPipeline_CountsTheDrawsItDropsForANonzeroFirstInstance(bool feature)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        Assert.True(_vulkan!.Vk.TryGetDeviceExtension(_vulkan.Instance, _vulkan.Device, out KhrPushDescriptor pushDescriptors));
        using var worker = new CacheWorker(_vulkan);
        worker.Run(() =>
        {
            var scheduler = worker.Scheduler;
            scheduler.Begin(new SubmissionContext { QueueName = "indirect-guard-first-instance-count.test", SubmissionId = 1 });
            using var src = new GpuBuffer(_vulkan.DeviceInfo, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, 256);
            using var pipeline = new IndirectGuardPipeline(_vulkan.DeviceInfo, scheduler, pushDescriptors, feature);
            try
            {
                var command = new CommandBuffer(scheduler.Current.Handle);
                uint[] input =
                [
                    36u, 2u, 0u, 0u, 5u, // indexed, first instance 5
                    36u, 0u, 0u, 0u, 5u, // indexed, first instance 5, no instance
                    36u, 2u, 0u, 0u, 0u, // indexed, first instance 0
                    3u, 4u, 0u, 7u, // auto, first instance 7
                ];
                fixed (uint* ptr = input)
                {
                    _vulkan.Vk.CmdUpdateBuffer(command, src.Handle, 0, (ulong)(input.Length * sizeof(uint)), ptr);
                }

                BufferBinding Source(uint word) => new(src.Handle.Handle, word * sizeof(uint));
                pipeline.RecordDrawIndexed(command, Source(0), 1024u, [0u, 20u, 40u]);
                pipeline.RecordDrawAuto(command, Source(15));
                scheduler.Finish();

                Assert.Equal((0u, feature ? 0u : 2u), pipeline.ReadRejections());
                Assert.Equal(0, pipeline.RejectionReports);

                pipeline.RecordDrawAuto(new CommandBuffer(scheduler.Current.Handle), Source(15));
                Assert.Equal(feature ? 0 : 1, pipeline.RejectionReports);
            }
            finally
            {
                scheduler.Finish();
            }
        });
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void IndirectDispatch_Poison0x81818181_IsGuardedToZeroAndLaterValidDispatchRuns()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.LoadRenderingCommands();
        Assert.True(presenter.RenderHost.GuardsIndirectArguments);

        var harness = presenter.Harness;
        var page = GuestBufferCache.CachingPageSize;
        var address = harness.MapBacked(2 * page, ReadWrite);
        var poisonArgs = address + 64;
        var validArgs = address + 96;
        harness.Write(address, new byte[(int)page]);
        uint[] poison = [0x81818181u, 0x81818181u, 0x81818181u];
        uint[] valid = [1u, 1u, 1u];
        harness.Write(poisonArgs, MemoryMarshal.AsBytes(poison.AsSpan()).ToArray());
        harness.Write(validArgs, MemoryMarshal.AsBytes(valid.AsSpan()).ToArray());

        var decoded = Program(MoveVector(0, 4, 1), BufferAtomicAdd(8, 0), EndProgram(16));
        var plan = Extract(decoded, userDataCount: 4);
        uint[] userData = [(uint)address, (uint)(address >> 32), sizeof(uint), 0];
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(userData), ref snapshot, ref specialization));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, [0, 1, 2, 3], false, false, false, 32);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 1, LocalSizeY = 1, LocalSizeZ = 1 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var stageInfo = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute,
            Hash = 0x1234ul,
            UserDataCount = 4,
            Resources = resources,
            Bindings = layout,
            Buffers = resources.Info.Buffers.Select(buffer => new BufferResourceInfo(
                buffer.Read, buffer.Written, buffer.Atomic, buffer.Formatted, buffer.Scalar,
                buffer.MaxByteExtent)).ToArray(),
        };

        var (executor, banks, ownerAfterPoison) = presenter.Run(() =>
        {
            var pipelineHost = (IShaderPipelineHost)presenter.Instance;
            var program = new ShaderProgram(1, pipelineHost.CreateShaderModule(
                new VulkanCompiledGuestShader(shader.Spirv), ShaderStage.Compute, stageInfo.Hash, 1));
            var provider = new FixedProgramProvider(pipelineHost, 0)
            {
                Compute = new ComputeProgram
                {
                    Program = program,
                    Input = new ComputeInputInfo
                    {
                        ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1,
                        Stage = new ShaderStageResources(stageInfo, snapshot),
                    },
                },
            };
            var testBanks = RenderExecutorFixtures.Banks();
            testBanks.Shader.Compute.ThreadsX = 1;
            testBanks.Shader.Compute.ThreadsY = 1;
            testBanks.Shader.Compute.ThreadsZ = 1;
            var testExecutor = new RenderExecutor(presenter.RenderHost, provider);

            // Poison 0x81818181 x3 must be clamped to 0,0,0 -> atomic counter stays 0 and no TDR / validation error.
            testExecutor.Dispatch(1, testBanks, 0, 0, 0, 0x01u, poisonArgs);
            var owner = harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, sizeof(uint)));
            return (testExecutor, testBanks, owner);
        });

        // ReadBack runs on CacheWorker, so it must be invoked outside presenter.Run.
        var afterPoison = BitConverter.ToUInt32(harness.ReadBack(ownerAfterPoison, ownerAfterPoison.Offset(address), 4));
        Assert.Equal(0u, afterPoison);

        var ownerAfterValid = presenter.Run(() =>
        {
            // Subsequent valid 1,1,1 indirect dispatch executes cleanly -> atomic counter becomes 1.
            executor.Dispatch(2, banks, 0, 0, 0, 0x01u, validArgs);
            return harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, sizeof(uint)));
        });

        var afterValid = BitConverter.ToUInt32(harness.ReadBack(ownerAfterValid, ownerAfterValid.Offset(address), 4));
        Assert.Equal(1u, afterValid);
        harness.Shutdown();
    }

    // Review6 #2: a dispatch of counts only the GPU knows can run no group (the guard zeroes 0x81818181), so preparing it
    // must not fail, own or invalidate anything for a written device-address range that starts unmapped: the range binds
    // nothing, and the guard runs the dispatch with no group. A dispatch whose counts the CPU knows still fails there.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADispatchOfGpuReadCountsBindsNothingForAWrittenDeviceAddressRangeThatStartsUnmapped(bool gpuCounts)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.LoadRenderingCommands();
        Assert.True(presenter.RenderHost.GuardsIndirectArguments);

        var harness = presenter.Harness;
        var arguments = harness.MapBacked(GuestBufferCache.CachingPageSize, ReadWrite);
        uint[] poison = [0x81818181u, 0x81818181u, 0x81818181u];
        harness.Write(arguments, MemoryMarshal.AsBytes(poison.AsSpan()).ToArray());
        var size = harness.Granularity;
        Assert.True(harness.Memory.TryHoldRangeAtOrAbove(0x2_0300_0000UL, size, size, out var unmapped));
        Assert.False(harness.Memory.CanRead(unmapped, 1));
        var previous = SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Current;
        SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var (failure, zeroed, registered, dirty) = presenter.Run(() =>
            {
                // One store of 37 through a pointer to the unmapped range: a planned, written device-address range there.
                var writer = Program(MoveVector(0, 4, 37), GlobalMemory(4, "GlobalStoreDword", 0, 0, 1, 4), EndProgram(12));
                var stage = ShortSliceTests.MakeAtomicAddStage(presenter, unmapped, out var module, writer);
                Assert.Contains(stage.Resources.DeviceAddressRanges, range => range.Planned && range.Written && range.Base == unmapped);
                var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, 0)
                {
                    Compute = new ComputeProgram
                    {
                        Program = module,
                        Input = new ComputeInputInfo { ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1, Stage = stage },
                    },
                };
                var banks = RenderExecutorFixtures.Banks();
                banks.Shader.Compute.ThreadsX = 1;
                banks.Shader.Compute.ThreadsY = 1;
                banks.Shader.Compute.ThreadsZ = 1;
                var executor = new RenderExecutor(presenter.RenderHost, provider);
                var failure = Xunit.Record.Exception(() =>
                {
                    if (gpuCounts)
                        executor.Dispatch(1, banks, 0, 0, 0, 0x01u, arguments);
                    else
                        executor.Dispatch(1, banks, 1, 1, 1, 0x01u);
                });
                harness.Scheduler.Finish();
                var guard = presenter.GetField<IndirectGuardPipeline?>("_indirectGuardPipeline");
                return (failure, guard?.ReadRejections().Dispatches ?? 0u,
                    harness.Cache.IsRegionRegistered(unmapped, sizeof(uint)), harness.Cache.HasGpuDirtyBytes(unmapped, sizeof(uint)));
            });

            if (gpuCounts)
            {
                Assert.Null(failure);
                Assert.Empty(fatal.Messages);
                Assert.Equal(1u, zeroed);
                Assert.False(registered);
                Assert.False(dirty);
            }
            else
            {
                Assert.IsType<SchedulerFatalException>(failure);
                Assert.Contains("starts in unmapped memory", failure.Message);
            }
        }
        finally
        {
            SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Attach(previous);
        }

        harness.Shutdown();
        if (gpuCounts)
            _vulkan.AssertNoValidationMessages();
    }
}
