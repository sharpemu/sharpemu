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
    public void IndirectGuardPipeline_ClampsDispatchDrawIndexedAndDrawAutoOnGpuAndLogsClamps()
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
            using var pipeline = new IndirectGuardPipeline(_vulkan.DeviceInfo, scheduler, pushDescriptors, logEnabled: true);
            try
            {
                var command = new CommandBuffer(scheduler.Current.Handle);
                var max = _vulkan.DeviceInfo.MaxComputeWorkGroupCount;

                // Layout in src buffer (128 uint32 words = 512 bytes):
                // [1..3]   Dispatch valid permuted [2,0,1]: (10, 20, 3) -> phys (20, 3, 10)
                // [5..7]   Dispatch poison: (0x81818181, 0x81818181, 0x81818181) -> (0, 0, 0)
                // [10..14] DrawIndexed valid: (22536, 1, 1000, -7, 2) with bound=24576 -> unchanged
                // [15..19] DrawIndexed overflow indexCount: (0x81818181, 3, 4000, 11, 5) with bound=24576 -> idx=20576
                // [20..24] DrawIndexed past-end + bad instances: (500, 0x3F800000, 30000, 0, 0) with bound=24576 -> idx=0, inst=0, first=0
                // [30..33] DrawAuto valid: (1024, 4, 12, 1) -> unchanged
                // [35..38] DrawAuto poison: (0x81818181, 0x3F800000, 9, 2) -> vtx=0, inst=0, firstVtx=9, firstInst=2
                var input = new uint[40];
                input[0] = 0xDEAD0000u;
                input[1] = 10u; input[2] = 20u; input[3] = 3u;
                input[5] = 0x81818181u; input[6] = 0x81818181u; input[7] = 0x81818181u;
                input[10] = 22536u; input[11] = 1u; input[12] = 1000u; input[13] = unchecked((uint)-7); input[14] = 2u;
                input[15] = 0x81818181u; input[16] = 3u; input[17] = 4000u; input[18] = 11u; input[19] = 5u;
                input[20] = 500u; input[21] = 0x3F800000u; input[22] = 30000u; input[23] = 0u; input[24] = 0u;
                input[30] = 1024u; input[31] = 4u; input[32] = 12u; input[33] = 1u;
                input[35] = 0x81818181u; input[36] = 0x3F800000u; input[37] = 9u; input[38] = 2u;

                fixed (uint* ptr = input)
                {
                    _vulkan.Vk.CmdUpdateBuffer(command, src.Handle, 0, (ulong)(input.Length * sizeof(uint)), ptr);
                }

                // 1. Valid permuted dispatch at unaligned byte offset 4
                var outDispatchValid = pipeline.RecordDispatch(command, new BufferBinding(src.Handle.Handle, 4),
                    0x5000_0004ul, [2, 0, 1], 0x1111_0001ul);
                // 2. Poison 0x81818181 dispatch (Ghost of Yotei decal compute hash)
                var outDispatchPoison = pipeline.RecordDispatch(command, new BufferBinding(src.Handle.Handle, 20),
                    0x500C_E23724ul, [0, 1, 2], 0x65B99CF24AE86926ul);
                // 3. Multi-draw run of 3 indexed draws starting at byte offset 40 (offsets 0, 20, 40)
                var outIndexedRun = pipeline.RecordDrawIndexed(command, new BufferBinding(src.Handle.Handle, 40),
                    0x5010_0000ul, 24576u, [0u, 20u, 40u], 0x1806C6378F627531ul);
                // 4. Valid auto draw
                var outAutoValid = pipeline.RecordDrawAuto(command, new BufferBinding(src.Handle.Handle, 120),
                    0x5020_0000ul, 0x2222_0001ul);
                // 5. Poison auto draw
                var outAutoPoison = pipeline.RecordDrawAuto(command, new BufferBinding(src.Handle.Handle, 140),
                    0x5020_0014ul, 0x2222_0002ul);

                var toTransfer = new MemoryBarrier
                {
                    SType = StructureType.MemoryBarrier,
                    SrcAccessMask = AccessFlags.ShaderWriteBit,
                    DstAccessMask = AccessFlags.TransferReadBit,
                };
                _vulkan.Vk.CmdPipelineBarrier(command, PipelineStageFlags.ComputeShaderBit,
                    PipelineStageFlags.TransferBit, 0, 1, &toTransfer, 0, null, 0, null);

                var copies = stackalloc BufferCopy[7];
                copies[0] = new BufferCopy(outDispatchValid.Offset, 0, 12);
                copies[1] = new BufferCopy(outDispatchPoison.Offset, 32, 12);
                copies[2] = new BufferCopy(outIndexedRun.Offset, 64, 20);
                copies[3] = new BufferCopy(outIndexedRun.Offset + IndirectArgumentGuard.SlotBytes, 96, 20);
                copies[4] = new BufferCopy(outIndexedRun.Offset + 2 * IndirectArgumentGuard.SlotBytes, 128, 20);
                copies[5] = new BufferCopy(outAutoValid.Offset, 160, 16);
                copies[6] = new BufferCopy(outAutoPoison.Offset, 192, 16);
                _vulkan.Vk.CmdCopyBuffer(command, new VkBuffer(outDispatchValid.Handle), download.Handle, 7, copies);

                var toHost = new MemoryBarrier
                {
                    SType = StructureType.MemoryBarrier,
                    SrcAccessMask = AccessFlags.TransferWriteBit,
                    DstAccessMask = AccessFlags.HostReadBit,
                };
                _vulkan.Vk.CmdPipelineBarrier(command, PipelineStageFlags.TransferBit,
                    PipelineStageFlags.HostBit, 0, 1, &toHost, 0, null, 0, null);

                scheduler.Finish();
                download.Invalidate(0, 256);
                var result = MemoryMarshal.Cast<byte, uint>(download.Mapped[..256]);

                // Verify dispatch valid permuted: (10,20,3) with axes [2,0,1] -> phys (20, 3, 10)
                Assert.Equal([20u, 3u, 10u], result.Slice(0, 3).ToArray());
                // Verify dispatch poison: 0x81818181 > max -> (0, 0, 0)
                Assert.True(0x81818181u > max.Y || 0x81818181u > max.Z);
                Assert.Equal([0u, 0u, 0u], result.Slice(8, 3).ToArray());
                // Verify indexed draw 0 (valid)
                Assert.Equal([22536u, 1u, 1000u, unchecked((uint)-7), 2u], result.Slice(16, 5).ToArray());
                // Verify indexed draw 1 (clamped indexCount = 24576 - 4000 = 20576)
                Assert.Equal([20576u, 3u, 4000u, 11u, 5u], result.Slice(24, 5).ToArray());
                // Verify indexed draw 2 (past end + bad instances -> 0, 0, 0)
                Assert.Equal([0u, 0u, 0u, 0u, 0u], result.Slice(32, 5).ToArray());
                // Verify auto draw valid
                Assert.Equal([1024u, 4u, 12u, 1u], result.Slice(40, 4).ToArray());
                // Verify auto draw poison
                Assert.Equal([0u, 0u, 9u, 2u], result.Slice(48, 4).ToArray());

                // Verify diagnostic ring buffer captured ONLY the 4 clamped commands (1 dispatch + 2 indexed + 1 auto)
                var logs = new List<string>();
                var drained = pipeline.DrainLog(logs.Add);
                Assert.Equal(4, drained);
                Assert.Equal(4, logs.Count);
                Assert.Contains(logs, l => l.Contains("kind=dispatch") && l.Contains("shader=0x65B99CF24AE86926") && l.Contains("0x81818181"));
                Assert.Contains(logs, l => l.Contains("kind=draw_indexed") && l.Contains("addr=0x0000000050100014") && l.Contains("shader=0x1806C6378F627531"));
                Assert.Contains(logs, l => l.Contains("kind=draw_indexed") && l.Contains("addr=0x0000000050100028") && l.Contains("first_index_oob") && l.Contains("instance_cap"));
                Assert.Contains(logs, l => l.Contains("kind=draw_auto") && l.Contains("addr=0x0000000050200014") && l.Contains("shader=0x0000000022220002"));
                // Second drain returns 0 (nothing re-emitted)
                Assert.Equal(0, pipeline.DrainLog(logs.Add));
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
            Hash = 0x65B99CF24AE86926ul,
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
