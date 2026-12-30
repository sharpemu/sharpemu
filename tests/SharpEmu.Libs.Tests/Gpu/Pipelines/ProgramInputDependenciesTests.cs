// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Rendering.RenderExecutorFixtures;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// Cross-draw reuse must prove more than a shader's addresses or its code identity.
[Collection(SchedulingStateCollection.Name)]
public sealed class ProgramInputDependenciesTests : IDisposable
{
    private const ulong MemoryBase = 0x1_0000_0000;
    private const ulong Code = MemoryBase + 0x100;
    private const ulong Semantics = MemoryBase + 0x200;
    private const ulong UserBlock = MemoryBase + 0x300;
    private const ulong DirectOffsets = MemoryBase + 0x400;
    private readonly FatalScope _fatal = new();
    private readonly FakeCpuMemory _memory = new(MemoryBase, 0x1000);
    private readonly CpuContext _context;

    public ProgramInputDependenciesTests() => _context = new CpuContext(_memory, Generation.Gen5);
    public void Dispose() => _fatal.Dispose();

    private static RegisteredShader Shader() => new(Code, MemoryBase, 16, 0, 1, 0, 0) { InputSemantics = [0] };

    private PixelInputInfo ResolvePixel(RegisterBanks banks, RegisteredShader shader, CpuContext? context = null)
    {
        var mappings = new ColorComponentMap[PixelInputInfo.TargetCount];
        Array.Fill(mappings, ColorComponentMap.Identity);
        return PixelStageInputResolver.Resolve(context ?? _context, shader, banks.Context.ShaderInterface,
            new byte[PixelInputInfo.TargetCount], mappings, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FragmentStencilOutputRequiresAnActiveStencilTarget(bool stencilBound)
    {
        var banks = Banks();
        banks.ShaderInterfaceForWrite.DepthShaderControl = DepthShaderControlRegisters.Decode(2);
        var info = PixelStageInputResolver.Resolve(_context, Shader(), banks.Context.ShaderInterface,
            new byte[PixelInputInfo.TargetCount], new ColorComponentMap[PixelInputInfo.TargetCount], 1, stencilBound: stencilBound);
        Assert.Equal(stencilBound, info.StencilRefExportEnable);
    }

    [Fact]
    public void ReusedGraphicsReadersSeeLiveWordsAndAReplacementUserArray()
    {
        var guest = new PipelineTestGuest();
        var code = PipelineTestGuest.MemoryBase + 0x1000;
        guest.RegisterProgram(code, PipelineTestGuest.MemoryBase + 0x8000, PipelineTestGuest.FormatLoadProgram);
        var data = PipelineTestGuest.MemoryBase + 0x40000;
        var words = PipelineTestGuest.BufferDescriptor(data, 16, 4, 75);
        var source = guest.Source(code, SharpEmu.ShaderCompiler.Resources.ShaderStage.Pixel, words);
        var options = new StageCompileOptions { PixelInfo = new() };
        ShaderStageResources Read(ShaderSource shader)
        {
            uint cursor = 0;
            guest.Programs.GetOrCompile(shader, options, ref cursor, out var stage);
            return stage;
        }
        var first = Read(source);
        words[0] += 256;
        var second = Read(source);
        var replacement = (uint[])words.Clone();
        replacement[2] = 9;
        var third = Read(source with { UserData = replacement });
        Assert.Equal((uint)data, first.Resources.Buffers[0][0]);
        Assert.Equal(words[0], second.Resources.Buffers[0][0]);
        Assert.Equal(4u, second.Resources.Buffers[0][2]);
        Assert.Equal(9u, third.Resources.Buffers[0][2]);
    }

    [Fact]
    public void SourceReuseTracksTheExactUserArrayAndProgramIdentity()
    {
        var header = new ShaderHeaderEntry(Shader(), 1);
        uint[] words = [7, 11];
        var stage = SharpEmu.ShaderCompiler.Resources.ShaderStage.Pixel;
        ShaderSource Read(ulong hash, uint[] data, uint first) =>
            ShaderPipelineCache.SourceOf(header, hash, stage, data, first, 0);
        var first = Read(7, words, 0);
        Assert.Same(first, Read(7, words, 0));
        Assert.NotSame(first, Read(7, [7, 11], 0));
        Assert.Equal(8UL, Read(8, words, 0).Hash);
        Assert.Equal(3u, Read(8, words, 3).UserDataBase);
        Assert.Equal(0u, first.UserDataBase);
    }

    [Fact]
    public void ResolvingPixelInputsOwnsTheInterpolatorsAndTargetArrays()
    {
        var banks = Banks();
        var registers = banks.Context.ShaderInterface;
        registers.TargetOutputModes[0] = 5;
        registers.PixelInterpolatorWritten = 1;
        registers.PixelInterpolatorSettings[0] = 3;
        byte[] modes = [1, 0, 0, 0, 0, 0, 0, 0];
        var maps = Enumerable.Repeat(ColorComponentMap.Identity, 8).ToArray();
        // Bind the original public signature, including both optional parameters.
        Func<CpuContext, RegisteredShader, ShaderInterfaceRegisters, ReadOnlySpan<byte>, ReadOnlySpan<ColorComponentMap>,
            uint, uint[]?, bool, PixelInputInfo> resolve = PixelStageInputResolver.Resolve;
        Assert.True(resolve.Method.IsPublic);
        var info = resolve(_context, Shader(), registers, modes, maps, 2, [0], true);
        registers.PixelInterpolatorSettings[0] = 9;
        registers.TargetOutputModes[0] = modes[0] = 0;
        maps[0] = default;
        Assert.Equal(3u, info.InterpolatorSettings[0]);
        Assert.Equal(1u, info.InterpolatorSettings[1]);
        Assert.Equal((byte)1, info.TargetOutputModes[0]);
        Assert.Equal((byte)5, info.TargetExportFormats[0]);
        Assert.Equal(ColorComponentMap.Identity, info.TargetExportMappings[0]);
    }

    [Fact]
    public void RepeatedPixelTemplateChecksEffectiveControlsAndAllTargetArrays()
    {
        var registers = Banks().Context.ShaderInterface;
        registers.PixelInputEnable = registers.PixelInputAddress = 0x1000;
        registers.DepthShaderControl.DepthExportOrder = 1;
        byte[] modes = [1, 0, 0, 0, 0, 0, 0, 0];
        var maps = Enumerable.Repeat(ColorComponentMap.Identity, 8).ToArray();
        var prior = PixelStageInputResolver.Resolve(_context, Shader(), registers, modes, maps, 2, [0]);
        PixelInputInfo Read() => PixelStageInputResolver.ResolveWithPrior(_context, Shader(), registers, modes, maps, 2, [0], true, prior);
        Assert.True(prior.EarlyDepth);
        Assert.Same(prior, Read());
        registers.PixelInterpolatorWritten = 2;
        registers.PixelInterpolatorSettings[1] = 1;
        Assert.Same(prior, Read());
        registers.PixelInterpolatorSettings[1] = 9;
        Assert.NotSame(prior, Read());
        registers.PixelInterpolatorWritten = 0;
        registers.BarycentricControl = 1u << 24;
        Assert.True(Read().FrontFaceAllBits);
        registers.BarycentricControl = 0;
        registers.AlphaToMaskEnable = true;
        Assert.False(Read().EarlyDepth);
        registers.AlphaToMaskEnable = false;
        registers.DepthShaderControl.ExecuteOnNoop = true;
        Assert.True(Read().ExecuteOnNoop);
        registers.DepthShaderControl.ExecuteOnNoop = false;
        maps[0] = new ColorComponentMap((byte)(maps[0].Packed ^ 1));
        Assert.NotSame(prior, Read());
        maps[0] = ColorComponentMap.Identity;
        modes[0] = 2;
        Assert.NotSame(prior, Read());
        modes[0] = 1;
        registers.TargetOutputModes[4] = 1;
        Assert.NotSame(prior, Read());
        registers.TargetOutputModes[4] = 0;
        Assert.Same(prior, Read());
        Assert.Equal(1u, prior.InterpolatorSettings[1]);

        // Moving a reserved sample slot keeps the register count but moves the center's register.
        registers.PixelInputEnable = 0x1002;
        registers.PixelInputAddress = 0x1003;
        prior = PixelStageInputResolver.Resolve(_context, Shader(), registers, modes, maps, 2, [0]);
        Assert.Same(prior, Read());
        registers.PixelInputAddress = 0x1012;
        var moved = Read();
        Assert.NotSame(prior, moved);
        Assert.Equal(prior.SystemInputBase, moved.SystemInputBase);
        Assert.Equal(2u, prior.PerspectiveCenterRegister);
        Assert.Equal(0u, moved.PerspectiveCenterRegister);
    }

    [Fact]
    public void ResolvingPixelInputsChecksTheInterpolatorCountBeforeSystemRegisters()
    {
        var registers = Banks().Context.ShaderInterface;
        registers.PixelInputEnable = 1;
        registers.PixelInputAddress = 0;
        Assert.Throws<IndexOutOfRangeException>(() =>
            PixelStageInputResolver.Resolve(_context, Shader(), registers, [], [], PixelInputInfo.InterpolatorCount + 1, [0]));
    }

    [Theory]
    [InlineData(0x1f02u, 0x9f02u, 2u, 0u)]
    [InlineData(0x0002u, 0x0003u, 4u, 2u)]
    [InlineData(0x0000u, 0x0002u, 2u, PixelInputInfo.NoPerspectiveCenterRegister)]
    public void ResolvingPixelInputsPreservesSlotsReservedByTheAddressMask(uint enable, uint address, uint systemBase, uint center)
    {
        var banks = Banks();
        banks.Context.ShaderInterface.PixelInputEnable = enable;
        banks.Context.ShaderInterface.PixelInputAddress = address;

        var info = ResolvePixel(banks, Shader());

        Assert.Equal(systemBase, info.SystemInputBase);
        Assert.Equal(center, info.PerspectiveCenterRegister);
        Assert.False(info.SampleShading);
    }

    [Theory]
    [InlineData(0x2u, 0u, false)]
    [InlineData(0x302u, 0x300u, true)]
    public void GcnDummyPerspectiveCenterDoesNotAllocateRegisters(uint enable, uint address, bool position)
    {
        var banks = Banks();
        banks.Context.ShaderInterface.PixelInputEnable = enable;
        banks.Context.ShaderInterface.PixelInputAddress = address;
        var shader = Shader() with { Frontend = new GcnShaderFrontend() };
        var info = ResolvePixel(banks, shader, new CpuContext(_memory, Generation.Gen4));
        Assert.Equal(0u, info.SystemInputBase);
        Assert.Equal(PixelInputInfo.NoPerspectiveCenterRegister, info.PerspectiveCenterRegister);
        Assert.Equal(position, info.PositionX);
        Assert.Equal(position, info.PositionY);
    }

    [Theory]
    [InlineData(0x2u, 0x1u)]
    [InlineData(0x302u, 0u)]
    public void GcnRejectsOtherUnaddressedInputs(uint enable, uint address)
    {
        var banks = Banks();
        banks.Context.ShaderInterface.PixelInputEnable = enable;
        banks.Context.ShaderInterface.PixelInputAddress = address;
        var shader = Shader() with { Frontend = new GcnShaderFrontend() };
        Assert.Throws<SchedulerFatalException>(() => ResolvePixel(banks, shader, new CpuContext(_memory, Generation.Gen4)));
    }

    [Theory]
    [InlineData(0x0002u, 0x0000u)]
    [InlineData(0x0302u, 0x0300u)]
    [InlineData(0x0001u, 0x0000u)]
    [InlineData(0x0000u, 0x10000u)]
    [InlineData(0x10000u, 0x10000u)]
    public void ResolvingPixelInputsRejectsInvalidMasks(uint enable, uint address)
    {
        var banks = Banks();
        banks.Context.ShaderInterface.PixelInputEnable = enable;
        banks.Context.ShaderInterface.PixelInputAddress = address;

        Assert.Throws<SchedulerFatalException>(() => ResolvePixel(banks, Shader()));
    }

    private static uint[] StaticKey(PixelInputInfo info)
    {
        var key = new List<uint>();
        StageStaticKey.Build(info, key);
        return key.ToArray();
    }

    private void Write32(ulong address, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        Assert.True(_memory.TryWrite(address, bytes));
    }

    private void Write16(ulong address, ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        Assert.True(_memory.TryWrite(address, bytes));
    }

    private ulong CodeIdentity(RegisteredShader shader) =>
        ShaderIdentity.Compute(_memory, shader.CodeAddress, shader.CodeRanges, "test");

    [Theory]
    [InlineData("interpolator")]
    [InlineData("system-inputs")]
    [InlineData("export-format")]
    public void EqualShaderAddressesDoNotProveEqualPixelStaticKeys(string changedField)
    {
        var live = Banks();
        var before = live.Snapshot();
        var changed = live.ShaderInterfaceForWrite;
        switch (changedField)
        {
            case "interpolator":
                changed.PixelInterpolatorWritten = 1;
                changed.PixelInterpolatorSettings[0] = 7;
                break;
            case "system-inputs":
                changed.PixelInputEnable = changed.PixelInputAddress = 2;
                break;
            case "export-format":
                changed.TargetOutputModes[0] = 2;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(changedField));
        }
        var after = live.Snapshot();
        Assert.Equal(before.Shader.Vertex.ExportAddress, after.Shader.Vertex.ExportAddress);
        Assert.Equal(before.Shader.Pixel.Address, after.Shader.Pixel.Address);
        Assert.NotSame(before.Context.ShaderInterface, after.Context.ShaderInterface);

        var shader = Shader();
        var first = ResolvePixel(before, shader);
        var second = ResolvePixel(after, shader);
        Assert.False(StaticKey(first).SequenceEqual(StaticKey(second)));
    }

    [Fact]
    public void RepeatedCaptureRequiresEveryReadablePacketAndNoStaleKeys()
    {
        uint[] packet = [PacketHeader.Make(5, PacketOpcode.SetShaderRegisterIndirect),
            (uint)(UserBlock & uint.MaxValue), (uint)(UserBlock >> 32), 0, 1];
        uint[] words = [.. packet, .. packet, .. packet];
        IReadOnlyDictionary<ulong, byte[]>? Capture() => SharpEmu.Libs.Agc.AgcExports.CaptureSubmittedTables(_context, Code,
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.AsSpan()));
        Write32(UserBlock, 17);
        var all = Capture()!;
        Assert.Same(all, Capture());
        words[7] = uint.MaxValue; // Middle packet is unreadable; the first and third still match.
        var two = Capture()!;
        Assert.Equal(2, two.Count);
        Assert.False(two.ContainsKey(Code + 20));
        Assert.True(all.ContainsKey(Code + 20));
        words[7] = packet[2];
        words[6] += 8;
        Write32(UserBlock + 8, 29);
        var different = Capture()!;
        Assert.Equal(29u, BinaryPrimitives.ReadUInt32LittleEndian(different[Code + 20]));
        Assert.Equal(17u, BinaryPrimitives.ReadUInt32LittleEndian(all[Code + 20]));
        Assert.Equal(17u, BinaryPrimitives.ReadUInt32LittleEndian(different[Code + 40]));
        words = Enumerable.Repeat(packet, 17).SelectMany(part => part).ToArray();
        Assert.NotSame(Capture(), Capture());
        words = [.. packet, .. packet, .. packet, .. packet, .. packet];
        for (int i = 4; i < words.Length; i += 5) words[i] = 256;
        Assert.NotSame(Capture(), Capture()); // 10 KiB is above the retained byte limit.
        Array.Fill(words, PacketHeader.FillerHeader);
        Assert.Null(Capture());
    }

    [Fact]
    public void FusedMeshCaptureIncludesHashPointerAndEveryScalar()
    {
        var header = new ShaderHeaderEntry(Shader() with { ContinuationAddress = Code + 16, ContinuationSizeBytes = 4 }, 1);
        ShaderSource Read(ulong hash, ulong address, uint[] words) => ShaderPipelineCache.SourceOf(header, hash,
            SharpEmu.ShaderCompiler.Resources.ShaderStage.Mesh, words, 8, address);
        var first = Read(1, 2, [3, 4]);
        Assert.Same(first, Read(1, 2, [3, 4]));
        Assert.NotSame(first, Read(2, 2, [3, 4]));
        var pointer = Read(1, 0x100000002, [3, 4]);
        Assert.Equal(1u, pointer.UserData[1]);
        var changed = Read(1, 0x100000002, [3, 5]);
        Assert.Equal(5u, changed.UserData[9]);
        Assert.Equal(4u, pointer.UserData[9]);
        Assert.Equal(0u, first.UserData[1]);
    }

    [Fact]
    public void CompileOptionsFollowDrawOverridesAndDetachKeptInputs()
    {
        var keptVertex = new KeptVertexInput { Info = new VertexInputInfo() };
        var vertex = keptVertex.Info.WithoutStage();
        var first = keptVertex.OptionsFor(vertex, 3, null, borrowed: true);
        Assert.Same(first, keptVertex.OptionsFor(vertex, 3, null, borrowed: true));
        vertex.BaseVertexUserData = 5;
        Assert.Equal(5, keptVertex.OptionsFor(vertex, 3, null, borrowed: true).VertexInfo!.BaseVertexUserData);
        Assert.Equal(4, keptVertex.OptionsFor(vertex, 4, null, borrowed: true).RequiredVertexOutputCount);
        Assert.Equal(-1, first.VertexInfo!.BaseVertexUserData);

        var keptPixel = new KeptPixelInput { Info = new PixelInputInfo() };
        var pixel = keptPixel.Info.WithoutStage();
        var registers = new ShaderInterfaceRegisters();
        SharpEmu.ShaderCompiler.Gen5PixelOutputBinding[] outputs = [];
        var old = keptPixel.OptionsFor(pixel, outputs, registers, borrowed: true);
        Assert.Same(old, keptPixel.OptionsFor(pixel, outputs, registers, borrowed: true));
        registers.PixelInputEnable = 7;
        pixel.IeeeMode = true;
        var updated = keptPixel.OptionsFor(pixel, outputs, registers, borrowed: true);
        Assert.Equal(7u, updated.PixelInputEnable);
        Assert.True(updated.PixelInfo!.IeeeMode);
        Assert.False(old.PixelInfo!.IeeeMode);
    }

    [Fact]
    public void SameShaderAndCodeIdentityDoNotProveEqualPixelSemantics()
    {
        var banks = Banks();
        var shader = Shader();
        var identity = CodeIdentity(shader);
        var before = ResolvePixel(banks, shader);
        // A shader registered again with the same code but other semantics: custom full-precision interpolation.
        var changed = shader with { InputSemantics = [1u << 24] };
        var after = ResolvePixel(banks, changed);

        Assert.Equal(identity, CodeIdentity(changed));
        Assert.Equal(0u, before.CustomInterpolationMask);
        Assert.Equal(1u, after.CustomInterpolationMask);
        Assert.False(StaticKey(before).SequenceEqual(StaticKey(after)));
    }

    [Fact]
    public void SameShaderAndCodeIdentityDoNotProveEqualVertexTableRegisters()
    {
        ushort[] Offsets(ushort bufferRegister)
        {
            var offsets = Enumerable.Repeat((ushort)0xFFFF, 11).ToArray();
            offsets[8] = bufferRegister;
            offsets[10] = 8;
            return offsets;
        }

        var shader = Shader() with { HasUserData = true, DirectResourceCount = 11, DirectResourceOffsets = Offsets(10), InputSemantics = [1u << 16] };
        var changed = shader with { DirectResourceOffsets = Offsets(12) };
        var identity = CodeIdentity(shader);
        Assert.True(VertexInputResolver.TryReadTables(_context, shader, 32, out var before, out var firstError), firstError);
        Assert.True(VertexInputResolver.TryReadTables(_context, changed, 32, out var after, out var secondError), secondError);

        Assert.Equal(identity, CodeIdentity(changed));
        Assert.Equal(10, before.VertexBufferRegister);
        Assert.Equal(12, after.VertexBufferRegister);
        Assert.Equal(before.InputSemantics, after.InputSemantics);
    }
}
