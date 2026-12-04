// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler;
using Xunit;
using static SharpEmu.Libs.Gpu.GpuCommands.Registers.ContextRegisterOffset;
using static SharpEmu.Libs.Tests.Gpu.Rendering.RenderExecutorFixtures;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// DB_ALPHA_TO_MASK.ALPHA_TO_MASK_ENABLE (bit 0) turns MRT0's alpha into the sample coverage, which gates the color and depth
// writes; DB_SHADER_CONTROL.ALPHA_TO_MASK_DISABLE (bit 11) turns it off for the bound pixel shader. It reaches the host as
// alpha to coverage, which reads the alpha at location 0, and it keeps the depth test after the shader (an early-then-late Z
// order otherwise tests and writes depth before the shader, as early fragment tests do).
[Collection(SchedulingStateCollection.Name)]
public sealed class AlphaToMaskTests : IDisposable
{
    private const ulong MemoryBase = 0x1_0000_0000;
    private readonly FatalScope _fatal = new();
    private readonly CpuContext _context = new(new FakeCpuMemory(MemoryBase, 0x1000), Generation.Gen5);

    public void Dispose() => _fatal.Dispose();

    private static PacketContext Packet() =>
        new(PacketHeader.Make(3, PacketOpcode.SetContextRegister), 0x1_0000_1000, 0, 100, 100);

    private static void WriteAlphaToMask(RegisterBanks banks, uint value) =>
        RegisterWriteTable.WriteContextPacket(banks, Packet(), DbAlphaToMask, [value]);

    private static void WriteShaderControl(RegisterBanks banks, uint value) =>
        RegisterWriteTable.WriteContextPacket(banks, Packet(), DbShaderControl, [value]);

    [Fact]
    public void AlphaToMaskStoresTheEnableBitAndTheShaderControlCanTurnItOff()
    {
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        Assert.False(banks.Context.ShaderInterface.AlphaToMask);

        // The dither offsets (bits 8-15) and the rounding bit have no host equivalent.
        WriteAlphaToMask(banks, 0x0001_AA01);
        Assert.True(banks.Context.ShaderInterface.AlphaToMaskEnable);
        Assert.True(banks.Context.ShaderInterface.AlphaToMask);

        WriteShaderControl(banks, 0x0810);
        Assert.True(banks.Context.ShaderInterface.AlphaToMaskEnable);
        Assert.False(banks.Context.ShaderInterface.AlphaToMask);

        WriteShaderControl(banks, 0x0010);
        Assert.True(banks.Context.ShaderInterface.AlphaToMask);

        WriteAlphaToMask(banks, 0x0001_AA00);
        Assert.False(banks.Context.ShaderInterface.AlphaToMaskEnable);
        Assert.False(banks.Context.ShaderInterface.AlphaToMask);
    }

    [Fact]
    public void ARegisterTableEntryStoresTheEnableBit()
    {
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        RegisterWriteTable.WriteContextEntry(banks, DbAlphaToMask, 1, 0x1_0000_2000);
        Assert.True(banks.Context.ShaderInterface.AlphaToMask);
        RegisterWriteTable.WriteContextEntry(banks, DbAlphaToMask, 0, 0x1_0000_2000);
        Assert.False(banks.Context.ShaderInterface.AlphaToMask);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(26)]
    [InlineData((int)(RegisterBankLayout.ContextRegisterCount - DbAlphaToMask))]
    public void APacketFromAlphaToMaskMatchesIndividualRegisterWrites(int count)
    {
        var combined = Banks();
        var single = Banks();
        var packet = Packet() with { Header = PacketHeader.Make((uint)count + 2, PacketOpcode.SetContextRegister) };
        var values = Enumerable.Range(1, count).Select(index => (uint)index).ToArray();
        values[2] = 0x1F0;
        values[3] = BitConverter.SingleToUInt32Bits(0.75f);
        for (var index = 0; index < values.Length; index++)
        {
            RegisterWriteTable.WriteContextEntry(single, DbAlphaToMask + (uint)index, values[index], Packet().PacketAddress);
        }

        Assert.Equal((uint)values.Length, RegisterWriteTable.WriteContextPacket(combined, packet, DbAlphaToMask, values));
        Assert.True(combined.Context.ShaderInterface.AlphaToMaskEnable);
        Assert.Equal(single.Context.PolygonOffset, combined.Context.PolygonOffset);
        Assert.Equal(single.Context.ShaderInterface.GeometryInstanceCount, combined.Context.ShaderInterface.GeometryInstanceCount);
        Assert.Equal(single.Context.SampleLocations.CentroidPriority, combined.Context.SampleLocations.CentroidPriority);
        Assert.Equal(single.Context.ColorTargets, combined.Context.ColorTargets);
        Assert.Equal(single.Context.UnmodeledTableRegisters, combined.Context.UnmodeledTableRegisters);
    }

    [Fact]
    public void AStandalonePacketAtTheHoleAfterAlphaToMaskIsRejected()
    {
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        var error = Assert.Throws<InvalidOperationException>(() =>
            RegisterWriteTable.WriteContextPacket(banks, Packet(), DbAlphaToMask + 1, [1u]));
        Assert.Contains("unsupported=0x02DD", error.Message);
    }

    // The bit decides whether the pixel shader runs and how it compiles, which the shader interface stamp keys. A guest that
    // rewrites the same bit leaves that stamp, and the programs it keys, alone.
    [Fact]
    public void OnlyAChangedEnableBitAdvancesTheShaderInterfaceStamp()
    {
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        var initial = banks.Stamp(RegisterStamp.ShaderInterface);
        WriteAlphaToMask(banks, 0);
        Assert.Equal(initial, banks.Stamp(RegisterStamp.ShaderInterface));

        WriteAlphaToMask(banks, 1);
        var enabled = banks.Stamp(RegisterStamp.ShaderInterface);
        Assert.NotEqual(initial, enabled);

        var pipelineState = banks.Stamp(RegisterStamp.PipelineState);
        WriteAlphaToMask(banks, 0x0000_5501);
        Assert.Equal(enabled, banks.Stamp(RegisterStamp.ShaderInterface));
        Assert.NotEqual(pipelineState, banks.Stamp(RegisterStamp.PipelineState));

        WriteAlphaToMask(banks, 0);
        Assert.NotEqual(enabled, banks.Stamp(RegisterStamp.ShaderInterface));
    }

    [Theory]
    [InlineData(0x0010u, false, true)]
    [InlineData(0x0010u, true, false)]
    [InlineData(0x0810u, true, true)]
    [InlineData(0x0000u, true, false)]
    [InlineData(0x1010u, true, true)]
    public void AlphaToMaskKeepsTheDepthTestAfterTheShader(uint shaderControl, bool alphaToMask, bool earlyDepth)
    {
        var banks = Banks();
        banks.ShaderInterfaceForWrite.DepthShaderControl = DepthShaderControlRegisters.Decode(shaderControl);
        banks.ShaderInterfaceForWrite.AlphaToMaskEnable = alphaToMask;
        var mappings = new ColorComponentMap[PixelInputInfo.TargetCount];
        Array.Fill(mappings, ColorComponentMap.Identity);
        var info = PixelStageInputResolver.Resolve(_context, new RegisteredShader(MemoryBase + 0x100, MemoryBase, 16, 0, 0, 0, 0, 0, 0),
            banks.Context.ShaderInterface, new byte[PixelInputInfo.TargetCount], mappings, 1);

        Assert.Equal(earlyDepth, info.EarlyDepth);
    }

    private static (ShaderPipelineCache Cache, RegisterBanks Banks, PipelineTestGuest Guest, Func<ShaderCompileRequest> LastPixel) Pipelines()
    {
        var guest = new PipelineTestGuest();
        var vertexAddress = PipelineTestGuest.MemoryBase + 0x1000;
        var pixelAddress = PipelineTestGuest.MemoryBase + 0x2000;
        guest.RegisterProgram(vertexAddress, PipelineTestGuest.MemoryBase + 0x8000, PipelineTestGuest.EndProgram,
            userDataAddress: PipelineTestGuest.MemoryBase + 0x9000);
        guest.RegisterProgram(pixelAddress, PipelineTestGuest.MemoryBase + 0x8100, PipelineTestGuest.EndProgram);
        var banks = Banks();
        banks.Shader.Vertex.ExportAddress = vertexAddress;
        banks.Shader.Pixel.Address = pixelAddress;
        return (new ShaderPipelineCache(guest.Context, guest.Host, guest.Compiler, guest.Registry), banks, guest,
            () => guest.Compiler.Requests.Last(request => request.Stage == SharpEmu.ShaderCompiler.Resources.ShaderStage.Pixel));
    }

    // The bit reaches the pixel program through the draw's shader interface: writing it compiles another program, without
    // early tests, so the coverage gates the depth write.
    [Fact]
    public void WritingAlphaToMaskCompilesThePixelProgramWithoutEarlyTests()
    {
        var (cache, banks, _, lastPixel) = Pipelines();
        var mappings = Enumerable.Repeat(ColorComponentMap.Identity, 8).ToArray();

        WriteShaderControl(banks, 0x0010);
        Assert.True(cache.GetGraphicsPrograms(banks, mappings, pixelActive: true, depthBound: true).Available);
        Assert.True(lastPixel().PixelEarlyDepth);

        WriteAlphaToMask(banks, 1);
        Assert.True(cache.GetGraphicsPrograms(banks, mappings, pixelActive: true, depthBound: true).Available);
        Assert.False(lastPixel().PixelEarlyDepth);
    }

    // A depth-only cutout has no color target, but alpha to coverage reads MRT0's alpha at location 0: the program keeps that
    // export as an output no attachment receives.
    [Fact]
    public void ADepthOnlyCutoutKeepsMrtZeroAtLocationZero()
    {
        var (cache, banks, _, lastPixel) = Pipelines();
        var mappings = Enumerable.Repeat(ColorComponentMap.Identity, 8).ToArray();
        banks.Context.RenderTargetMask = 0;

        WriteAlphaToMask(banks, 1);
        Assert.True(cache.GetGraphicsPrograms(banks, mappings, pixelActive: true, depthBound: true).Available);
        var output = Assert.Single(lastPixel().PixelOutputs);
        Assert.Equal((0u, 0u, 0u, 0u, Gen5PixelOutputKind.Float), (output.GuestSlot, output.HostLocation, output.ExportTarget, output.Index, output.Kind));

        WriteAlphaToMask(banks, 0);
        Assert.True(cache.GetGraphicsPrograms(banks, mappings, pixelActive: true, depthBound: true).Available);
        Assert.Empty(lastPixel().PixelOutputs);
    }

    // With a color target bound, location 0 is already the first bound slot's output; under a late Z order the program does not
    // change either.
    [Fact]
    public void ABoundColorTargetKeepsItsProgram()
    {
        var (cache, banks, guest, lastPixel) = Pipelines();
        var mappings = Enumerable.Repeat(ColorComponentMap.Identity, 8).ToArray();

        Assert.True(cache.GetGraphicsPrograms(banks, mappings, pixelActive: true, depthBound: false).Available);
        var output = Assert.Single(lastPixel().PixelOutputs);
        Assert.Equal((0u, 0u), (output.GuestSlot, output.HostLocation));
        var compiled = guest.Compiler.Requests.Count;

        WriteAlphaToMask(banks, 1);
        Assert.True(cache.GetGraphicsPrograms(banks, mappings, pixelActive: true, depthBound: false).Available);
        Assert.Equal(compiled, guest.Compiler.Requests.Count);
    }
}
