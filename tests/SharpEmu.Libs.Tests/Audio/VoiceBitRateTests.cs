// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Voice;
using Xunit;

namespace SharpEmu.Libs.Tests.Audio;

// The voice library keeps one state per process; these tests are its only users and run in sequence.
public sealed class VoiceBitRateTests
{
    private const ulong Parameter = 0x1000;
    private const ulong Output = Parameter + 32;
    private const int NotInitialized = unchecked((int)0x804E0801);
    private const int InvalidPort = unchecked((int)0x804E0804);

    // A title that never initializes voice chat still starts it without parameters, then queries and deletes
    // its unused port 0xFF. Each call reports the library as not initialized.
    [Fact]
    public void CallsBeforeInitReportTheLibraryNotInitialized()
    {
        var ctx = new CpuContext(new FakeCpuMemory(Parameter, 64), Generation.Gen5);
        var modules = new ModuleManager();
        modules.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        int Call(string nid, ulong rdi, ulong rsi)
        {
            Assert.True(modules.TryGetExport(nid, out var export));
            ctx[CpuRegister.Rdi] = rdi;
            ctx[CpuRegister.Rsi] = rsi;
            return export.Function(ctx);
        }

        Assert.Equal(NotInitialized, Call("54phPH2LZls", 0, 1));        // Start processing.
        Assert.Equal(NotInitialized, Call("cJLufzou6bc", 0xFF, Output)); // Read the port bit rate.
        Assert.Equal(NotInitialized, Call("b7kJI+nx2hg", 0xFF, 0));      // Delete the port.
    }

    [Fact]
    public void BitRateBelongsToTheLiveEncodedPort()
    {
        var ctx = new CpuContext(new FakeCpuMemory(Parameter, 64), Generation.Gen5);
        int Query(uint id)
        {
            ctx[CpuRegister.Rdi] = id;
            ctx[CpuRegister.Rsi] = Output;
            return VoiceExports.VoiceGetBitRate(ctx);
        }

        ctx[CpuRegister.Rdi] = Parameter;
        Assert.Equal(0, VoiceExports.VoiceInit(ctx));
        try
        {
            Assert.True(ctx.TryWriteUInt32(Parameter, 2)); // an encoded input port
            Assert.True(ctx.TryWriteUInt32(Parameter + 12, 7300));
            ctx[CpuRegister.Rdi] = Output;
            ctx[CpuRegister.Rsi] = Parameter;
            Assert.Equal(0, VoiceExports.VoiceCreatePort(ctx));
            Assert.True(ctx.TryReadUInt32(Output, out var port));

            Assert.Equal(0, Query(port));
            Assert.True(ctx.TryReadUInt32(Output, out var rate));
            Assert.Equal(7300u, rate);
            ctx[CpuRegister.Rdi] = port;
            Assert.Equal(0, VoiceExports.VoiceDeletePort(ctx));
            Assert.Equal(InvalidPort, VoiceExports.VoiceDeletePort(ctx));
            // A query of the deleted port fails and leaves the output word as the last good query wrote it.
            Assert.Equal(InvalidPort, Query(port));
            Assert.True(ctx.TryReadUInt32(Output, out rate));
            Assert.Equal(7300u, rate);
        }
        finally
        {
            VoiceExports.VoiceEnd(ctx);
        }

        Assert.Equal(NotInitialized, Query(1));
    }
}
