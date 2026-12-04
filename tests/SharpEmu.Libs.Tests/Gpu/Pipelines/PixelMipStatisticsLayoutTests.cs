// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

[CollectionDefinition("PixelMipStatisticsLayout", DisableParallelization = true)]
public sealed class PixelMipStatisticsLayoutCollection;

[Collection("PixelMipStatisticsLayout")]
public sealed class PixelMipStatisticsLayoutTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FlippingTheEnableBitMatchesAColdPixelBindingLayout(bool startsEnabled)
    {
        const ulong code = PipelineTestGuest.MemoryBase + 0x1000;
        const ulong data = PipelineTestGuest.MemoryBase + 0x40000;
        var previous = ResourceMaterializer.RecordMipStatistics;
        try
        {
            ResourceMaterializer.RecordMipStatistics = true;
            var guest = new PipelineTestGuest();
            uint[] sample = [0xF4080600, 0xFA000020, 0xF40C0400, 0xFA000000, 0xF09C0F08, 0x00C40400, 0xBF810000];
            guest.RegisterProgram(code, PipelineTestGuest.MemoryBase + 0x8000, sample);
            var source = guest.Source(code, ShaderStage.Pixel, [unchecked((uint)data), (uint)(data >> 32), 0]);
            var options = new StageCompileOptions { PixelInfo = new() };
            uint[] words = [0x20, 71u << 20, 3u | (3u << 14), 0x90000FAC, 0,
                startsEnabled ? ResourceSnapshot.MipStatisticsEnableWordMask : 0, 4, 0, 0, 0, 0, 0];

            uint BindingCount(ShaderProgramCache cache)
            {
                uint cursor = 0;
                cache.GetOrCompile(source, options, ref cursor, out var stage);
                return stage.Program!.Bindings!.MipStatisticsCount;
            }

            guest.WriteWords(data, words);
            Assert.Equal(startsEnabled ? 1u : 0u, BindingCount(guest.Programs));
            words[5] ^= ResourceSnapshot.MipStatisticsEnableWordMask;
            guest.WriteWords(data, words);
            var cached = BindingCount(guest.Programs);
            var fresh = BindingCount(new ShaderProgramCache(guest.Context, guest.Compiler, guest.Host));
            Assert.Equal(startsEnabled ? 0u : 1u, fresh);
            Assert.Equal(fresh, cached);
        }
        finally
        {
            ResourceMaterializer.RecordMipStatistics = previous;
        }
    }
}
