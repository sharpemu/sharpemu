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
            using var pipeline = new IndirectGuardPipeline(_vulkan.DeviceInfo, scheduler, pushDescriptors);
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
}
