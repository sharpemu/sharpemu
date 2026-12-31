// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

[Collection(SchedulingStateCollection.Name)]
public sealed class GcnFillProgramTests
{
    private const ulong CodeAddress = PipelineTestGuest.MemoryBase + 0x1000;
    private const ulong DestinationAddress = PipelineTestGuest.MemoryBase + 0x30000;
    private const ulong ConstantsAddress = PipelineTestGuest.MemoryBase + 0xF0000;

    private static readonly uint[] FillKernel =
    [
        0x8F01860C, 0x4A060001, 0xC2880900, 0xBF8C007F, 0x7E080210, 0x7E0A0211, 0x7E0C0212, 0x7E0E0213, 0xE01C2000, 0x80010403, 0xBF810000,
    ];

    [Theory]
    [InlineData((10u << 3) | 0, 4u, new[] { 0x3F800000u, 0u, 0u, 0x3F800000u }, new[] { 0xFF0000FFu })]
    [InlineData((12u << 3) | 7, 8u, new[] { 0x3F800000u, 0x3F000000u, 0u, 0x3F800000u }, new[] { 0x38003C00u, 0x3C000000u })]
    [InlineData((14u << 3) | 7, 16u, new[] { 1u, 2u, 3u, 4u }, new[] { 1u, 2u, 3u, 4u })]
    public void AFillOfEveryRecord_IsKnownBeforeTheGpuRunsIt(uint format, uint stride, uint[] value, uint[] fill)
    {
        using var fatal = new FatalScope();
        var guest = Guest(value);
        var cache = Cache(guest);

        for (var dispatch = 0; dispatch < 2; dispatch++)
        {
            var result = cache.GetComputeProgram(Banks(format, stride, records: 1000), 0x8001, 16, 1, 1);

            Assert.True(result.Available);
            Assert.False(result.Consumed);
            Assert.Null(result.KnownWrite);
            var write = Assert.IsType<BoundedGpuWrite>(result.BoundedWrite);
            Assert.Equal((DestinationAddress, 1000ul * stride, true), (write.Address, write.ByteCount, write.Dense));
            Assert.Equal(fill, write.Fill);
        }
    }

    [Fact]
    public void AFillWhoseValueTheGpuOwns_KeepsOnlyItsRange()
    {
        using var fatal = new FatalScope();
        var guest = Guest([1, 2, 3, 4]);
        guest.Host.GpuOwned = (ConstantsAddress, 16);
        var cache = Cache(guest);

        var write = Assert.IsType<BoundedGpuWrite>(cache.GetComputeProgram(Banks((14 << 3) | 7, 16, records: 64), 0x8001, 1, 1, 1).BoundedWrite);

        Assert.Equal((DestinationAddress, 64ul * 16, true), (write.Address, write.ByteCount, write.Dense));
        Assert.Null(write.Fill);
    }

    private static ShaderPipelineCache Cache(PipelineTestGuest guest) =>
        new(guest.Context, guest.Host, guest.Compiler, new ShaderHeaderRegistry(guest.Context, _ => null, _ => null, new GcnShaderFrontend()));

    private static PipelineTestGuest Guest(uint[] value)
    {
        var guest = new PipelineTestGuest();
        guest.Host.ResidentReads = true;
        guest.WriteWords(ConstantsAddress, value);
        var size = 8 + FillKernel.Length * sizeof(uint);
        var info = (size + 16 + 7) & ~7;
        var binary = new byte[info + 28];
        BinaryPrimitives.WriteUInt32LittleEndian(binary, 0xBEEB03FF);
        BinaryPrimitives.WriteUInt32LittleEndian(binary.AsSpan(4), (uint)info / 8 - 1);
        for (var index = 0; index < FillKernel.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(binary.AsSpan(8 + index * sizeof(uint)), FillKernel[index]);
        }

        "OrbShdr"u8.CopyTo(binary.AsSpan(info));
        binary[info + 7] = 7;
        BinaryPrimitives.WriteUInt32LittleEndian(binary.AsSpan(info + 8), ((uint)size << 8) | 0x11);
        guest.Write(CodeAddress, binary);
        return guest;
    }

    private static RegisterBanks Banks(uint format, uint stride, uint records)
    {
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        var compute = banks.Shader.Compute;
        compute.Address = CodeAddress;
        compute.ThreadsX = 64;
        compute.ThreadsY = compute.ThreadsZ = 1;
        compute.UserScalarCount = 12;
        compute.ThreadGroupIdXEnable = true;
        compute.ThreadIdComponentCount = 1;
        uint[] words =
        [
            0, 0, 0, 0,
            unchecked((uint)DestinationAddress), (stride << 16) | (uint)(DestinationAddress >> 32), records, (format << 12) | 0xFAC,
            unchecked((uint)ConstantsAddress), (16u << 16) | (uint)(ConstantsAddress >> 32), 1, (14u << 15) | (7u << 12) | 0xFAC,
        ];
        for (var index = 0u; index < words.Length; index++)
        {
            compute.UserScalars.Set(index, words[index], default);
        }

        return banks;
    }
}
