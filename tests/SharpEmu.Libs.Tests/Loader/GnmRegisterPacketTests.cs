// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.GnmMode.Gpu;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Agc;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using Xunit;
using static SharpEmu.Libs.Gpu.GpuCommands.Registers.ContextRegisterOffset;
using static SharpEmu.Libs.Gpu.GpuCommands.Registers.ShaderRegisterOffset;

namespace SharpEmu.Libs.Tests.Loader;

[Collection(AgcCommandBufferChainCollection.Name)]
public sealed class GnmRegisterPacketTests
{
    private const uint Half = 0x3F000000;
    private const uint One = 0x3F800000;

    [Fact]
    public void ARepeatedContextValueIsWrittenOnceUntilTheStateIsCleared()
    {
        var runner = Runner();
        Complete(runner, Context(CbBlendRed, Half));
        Complete(runner, Context(CbBlendRed, One));
        Assert.Equal(1f, Blend(runner).Red);
        var stamp = Stamp(runner);
        Complete(runner, Context(CbBlendRed, One));
        Assert.Equal(stamp, Stamp(runner));
        Complete(runner, Context(CbBlendRed, Half));
        Assert.NotEqual(stamp, Stamp(runner));
        Assert.Equal(0.5f, Blend(runner).Red);
        Complete(runner, StreamRunner.Packet(PacketOpcode.ClearState, 0));
        Assert.Equal(0f, Blend(runner).Red);
        Complete(runner, Context(CbBlendRed, Half));
        Assert.Equal(0.5f, Blend(runner).Red);
    }

    [Fact]
    public void OnePacketForSeveralRegistersWritesTheSameAsOneForEach()
    {
        var (together, apart) = (Runner(), Runner());
        foreach (var values in new uint[][] { [One, Half, 0, One], [One, One, 0, Half], [One, One, 0, Half], [0, One, Half, Half] })
        {
            Complete(together, Context(CbBlendRed, values));
            Complete(apart, [.. values.Select(static (value, index) => Context(CbBlendRed + (uint)index, value))]);
            Assert.Equal(values.Select(BitConverter.UInt32BitsToSingle), Colors(together));
            Assert.Equal(Colors(together), Colors(apart));
        }
    }

    [Fact]
    public void UserDataOfAVertexShaderGoesToTheMergedGeometryStage()
    {
        var runner = Runner();
        Complete(runner, Shader(SpiShaderUserDataVs0 + 2, 7, 8), Shader(SpiShaderUserDataPs0 + 1, 9));
        Assert.Equal((7u, 8u), VertexUserData(runner));
        Assert.Equal(9u, runner.Interpreter.TypedRegisters.Shader.Pixel.UserScalars.Values[1]);
        Complete(runner, Shader(SpiShaderUserDataVs0 + 3, 10));
        Assert.Equal((7u, 10u), VertexUserData(runner));
    }

    [Fact]
    public void ProgramRegistersNameTheResourcesOfTheirProgramAlsoWhenRepeated()
    {
        const uint first = 0x7A_1000;
        const uint second = 0x7A_2000;
        var runner = Runner();
        Complete(runner, Shader(SpiShaderPgmLoVs, first, 0, 0x2C0040, 0x18));
        Complete(runner, Shader(SpiShaderPgmLoVs, second, 0, 0x2C0040, 0x18));
        Assert.Equal((ulong)second << 8, runner.Interpreter.TypedRegisters.Shader.Vertex.ExportAddress);
        Assert.Equal((0x2C0040u, 0x18u), Resources(first));
        Assert.Equal((0x2C0040u, 0x18u), Resources(second));
        Complete(runner, Shader(SpiShaderPgmLoVs + 2, 0x2C0080, 0x1A));
        Assert.Equal((0x2C0040u, 0x18u), Resources(first));
        Assert.Equal((0x2C0080u, 0x1Au), Resources(second));
    }

    [Fact]
    public void ANopPastTheEndOfItsBufferIsDropped()
    {
        uint[] cut = [PacketHeader.Make(8, PacketOpcode.Nop), 1, 2];
        var runner = Runner();
        Complete(runner, Context(CbBlendRed, Half));
        Complete(runner, Context(CbBlendRed, One), cut);
        Assert.Equal(1f, Blend(runner).Red);
        Assert.NotNull(new StreamRunner().RunExpectingFatal(cut));
    }

    private static StreamRunner Runner()
    {
        var runner = new StreamRunner();
        runner.Interpreter.SetPacketHandlers(GnmCommandPackets.Handlers);
        return runner;
    }

    private static void Complete(StreamRunner runner, params uint[][] packets) => Assert.Equal(SubmissionProgress.Complete, runner.Run(packets));

    private static uint[] Context(uint offset, params uint[] values) => StreamRunner.Packet(PacketOpcode.SetContextRegister, [offset, .. values]);

    private static uint[] Shader(uint offset, params uint[] values) => StreamRunner.Packet(PacketOpcode.SetShaderRegister, [offset, .. values]);

    private static (uint, uint) VertexUserData(StreamRunner runner) =>
        runner.Interpreter.TypedRegisters.Shader.Vertex.GeometryUserScalars is var user ? (user.Values[2], user.Values[3]) : default;

    private static ulong Stamp(StreamRunner runner) => runner.Interpreter.TypedRegisters.Stamp(RegisterStamp.ContextDynamic);

    private static BlendColorRegisters Blend(StreamRunner runner) => runner.Interpreter.TypedRegisters.Context.BlendColor;

    private static float[] Colors(StreamRunner runner) => Blend(runner) is var color ? [color.Red, color.Green, color.Blue, color.Alpha] : [];

    private static (uint Resource1, uint Resource2) Resources(uint program)
    {
        Assert.True(GcnStageResources.TryGet((ulong)program << 8, out var resource));
        return (resource.Resource1, resource.Resource2);
    }
}
