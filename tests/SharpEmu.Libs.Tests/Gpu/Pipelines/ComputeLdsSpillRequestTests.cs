// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// A wave32 compute program whose LDS lives in device memory exchanges lane values with only s_waitcnt lgkmcnt(0) between
// its LDS store and load. On a host that does not run its waves on pinned 32-lane subgroups the program cache's request
// compiles, and the wait emits no barrier, as for LDS in shared memory.
[Collection(TranslationDiskCacheCollection.Name)]
public sealed class ComputeLdsSpillRequestTests
{
    private const ulong CodeAddress = PipelineTestGuest.MemoryBase + 0x1_0000;
    private const ulong HeaderAddress = PipelineTestGuest.MemoryBase + 0x8000;
    private const uint DeviceBytes = 48 * 1024;
    private const uint OpMemoryBarrier = 225, OpControlBarrier = 224;

    // ds_write_b32 v0, v0; s_waitcnt lgkmcnt(0); ds_read_b32 v1, v0; s_endpgm.
    private static readonly uint[] WaveLocalExchange = [0xD8340000, 0x00000000, 0xBF8CC07F, 0xD8D80000, 0x01000000, 0xBF810000];

    [Fact]
    public void ASpilledWave32CompilesWithNoBarrierAtItsLdsWaitWithoutPinned32LaneSubgroups()
    {
        TranslationDiskCache.UseGameFolder(null, null);
        var guest = new PipelineTestGuest();
        guest.Host.MaxComputeSharedMemoryBytes = DeviceBytes;
        guest.RegisterProgram(CodeAddress, HeaderAddress, WaveLocalExchange);
        var options = new StageCompileOptions
        {
            ComputeInfo = new ComputeInputInfo
            {
                ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1, WaveSize = 32, GroupIdX = true, ThreadIdCount = 1,
                LocalDataShareDwords = 16256,
            },
        };
        var cursor = 0u;
        guest.Programs.GetOrCompile(guest.Source(CodeAddress, ShaderStage.Compute, []), options, ref cursor, out _);

        var request = Assert.Single(guest.Compiler.Requests);
        Assert.NotNull(request.Bindings.Find(DescriptorBindingKind.LocalDataShareSpill));
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.Equal(0, Barriers(shader.Spirv));
    }

    // Control and memory barriers.
    private static int Barriers(byte[] spirv)
    {
        var words = new uint[spirv.Length / sizeof(uint)];
        Buffer.BlockCopy(spirv, 0, words, 0, words.Length * sizeof(uint));
        var barriers = 0;
        for (var index = 5; index < words.Length;)
        {
            var (opcode, count) = (words[index] & 0xFFFF, (int)(words[index] >> 16));
            if (opcode is OpControlBarrier or OpMemoryBarrier)
            {
                barriers++;
            }

            index += Math.Max(count, 1);
        }

        return barriers;
    }
}
