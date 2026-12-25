// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.GpuCommands;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.GpuCommands;

public sealed class PacketWindowReuseTests
{
    private static uint[] ShaderWrite(uint offset, uint value) => StreamRunner.Packet(PacketOpcode.SetShaderRegister, offset, value);

    private static byte[] Bytes(uint[] words) => MemoryMarshal.AsBytes(words.AsSpan()).ToArray();

    [Fact]
    public void SubmittedCopy_ServesHeadersAndPayloads()
    {
        var runner = new StreamRunner();
        runner.Load(ShaderWrite(0x10, 1), ShaderWrite(0x11, 2));
        var submitted = StreamRunner.Concat(ShaderWrite(0x10, 0xAA), StreamRunner.Packet(PacketOpcode.SetShaderRegister, 0x11, 0xBB));

        var progress = runner.Interpreter.Process(new PacketCursorStack(), StreamRunner.CommandAddress, (uint)submitted.Length, Bytes(submitted));

        Assert.Equal(SubmissionProgress.Complete, progress);
        Assert.Equal(0xAAu, runner.Interpreter.Registers.Shader[0x10]);
        Assert.Equal(0xBBu, runner.Interpreter.Registers.Shader[0x11]);
    }

    [Fact]
    public void ShortSubmittedCopy_ReadsTheRestFromGuestMemory()
    {
        var runner = new StreamRunner();
        runner.Load(ShaderWrite(0x10, 1), ShaderWrite(0x11, 2));
        var submitted = ShaderWrite(0x10, 0xAA);

        runner.Interpreter.Process(new PacketCursorStack(), StreamRunner.CommandAddress, 6, Bytes(submitted));

        Assert.Equal(1u, runner.Interpreter.Registers.Shader[0x10]);
        Assert.Equal(2u, runner.Interpreter.Registers.Shader[0x11]);
    }

    [Fact]
    public void LongStream_ReadsTheSameFromTheCopyAndFromGuestMemory()
    {
        var packets = new List<uint[]>();
        for (var index = 0u; index < 600; index++)
        {
            packets.Add(ShaderWrite(0x10 + (index % 16), index * 3 + 1));
            if (index % 7 == 0)
            {
                packets.Add(StreamRunner.Packet(PacketOpcode.SetShaderRegister, 0x1A, index, index + 1));
            }
        }

        var words = StreamRunner.Concat([.. packets]);
        var fromMemory = new StreamRunner();
        fromMemory.Load(StreamRunner.CommandAddress, words);
        fromMemory.Run();

        var fromCopy = new StreamRunner();
        fromCopy.Load(StreamRunner.CommandAddress, new uint[words.Length]);
        fromCopy.Interpreter.Process(new PacketCursorStack(), StreamRunner.CommandAddress, (uint)words.Length, Bytes(words));

        for (var offset = 0x10u; offset < 0x20; offset++)
        {
            Assert.Equal(fromMemory.Interpreter.Registers.Shader[offset], fromCopy.Interpreter.Registers.Shader[offset]);
        }

        Assert.Equal(599u * 3 + 1, fromCopy.Interpreter.Registers.Shader[0x10 + (599 % 16)]);
    }
}
