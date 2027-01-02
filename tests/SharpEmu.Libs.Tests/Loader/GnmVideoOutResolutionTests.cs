// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Collections;
using System.Reflection;
using SharpEmu.GnmMode;
using SharpEmu.GnmMode.Libraries.VideoOut;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Kernel;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

[Collection(SchedulingStateCollection.Name)]
public sealed class GnmVideoOutResolutionTests : IDisposable
{
    private const ulong MemoryBase = 0x1_0000_0000;
    private const ulong Status = MemoryBase + 0x100;
    private readonly FakeCpuMemory _memory = new(MemoryBase, 0x1000);
    private readonly CpuContext _context;
    private readonly int _handle;
    private readonly FieldInfo _videoConfiguredField = typeof(HostVideoHost).GetField("_videoConfigured", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly object? _previousVideoConfigured;

    public GnmVideoOutResolutionTests()
    {
        // Capability tests have no live display. Keep video options configured by other tests
        // from starting a real SDL presenter when these exports query HDR support.
        _previousVideoConfigured = _videoConfiguredField.GetValue(null);
        _videoConfiguredField.SetValue(null, false);
        _context = new CpuContext(_memory, Generation.Gen4);
        _handle = VideoOutExports.VideoOutOpen(_context);
        Assert.True(_handle > 0);
    }

    public void Dispose()
    {
        _context[CpuRegister.Rdi] = unchecked((ulong)_handle);
        _ = VideoOutExports.VideoOutClose(_context);
        _videoConfiguredField.SetValue(null, _previousVideoConfigured);
    }

    [Fact]
    public void ResolutionExportHasSeparateGnmAndNativeHandlers()
    {
        var export = Assert.Single(GnmExportRegistry.CreateExports(), export => export.Nid == "6kPnj51T62Y");
        Assert.Equal("sceVideoOutGetResolutionStatus", export.Name);
        Assert.Equal("libSceVideoOut", export.LibraryName);
        Assert.Equal(Generation.Gen4, export.Target);
        var native = Assert.Single(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5),
            export => export.Nid == "6kPnj51T62Y");
        Assert.Equal(Generation.Gen5, native.Target);
        Assert.Equal(typeof(VideoOutExports), native.Function.Method.DeclaringType);
        Assert.Equal(nameof(VideoOutExports.VideoOutGetResolutionStatus), native.Function.Method.Name);
    }

    [Theory]
    [InlineData(1920u, 1080u, 60u, 3UL)]
    [InlineData(3840u, 2160u, 120u, 13UL)]
    public void ResolutionStatusUsesTheGen4LayoutAndCurrentOutputMode(uint width, uint height, uint rate, ulong rateCode)
    {
        var ports = (IDictionary)typeof(VideoOutExports).GetField("_ports", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var port = ports[_handle]!;
        port.GetType().GetProperty("OutputWidth")!.SetValue(port, width);
        port.GetType().GetProperty("OutputHeight")!.SetValue(port, height);
        port.GetType().GetProperty("RefreshRate")!.SetValue(port, rate);
        Assert.True(_memory.TryWrite(Status - 1, Enumerable.Repeat((byte)0xA5, 0x32).ToArray()));
        _context[CpuRegister.Rdi] = unchecked((ulong)_handle);
        _context[CpuRegister.Rsi] = Status;
        _context[CpuRegister.Rdx] = 0x1234;

        Assert.Equal(0, GnmVideoOutExports.GetResolutionStatus(_context));
        Assert.Equal(0UL, _context[CpuRegister.Rax]);
        Assert.Equal(unchecked((ulong)_handle), _context[CpuRegister.Rdi]);
        Assert.Equal(Status, _context[CpuRegister.Rsi]);
        Assert.Equal(0x1234UL, _context[CpuRegister.Rdx]);
        var bytes = new byte[0x32];
        Assert.True(_memory.TryRead(Status - 1, bytes));
        Assert.Equal(0xA5, bytes[0]);
        Assert.Equal(0xA5, bytes[^1]);
        var status = bytes.AsSpan(1, 0x30);
        Assert.Equal(width, BinaryPrimitives.ReadUInt32LittleEndian(status));
        Assert.Equal(height, BinaryPrimitives.ReadUInt32LittleEndian(status[4..]));
        Assert.Equal(width, BinaryPrimitives.ReadUInt32LittleEndian(status[8..]));
        Assert.Equal(height, BinaryPrimitives.ReadUInt32LittleEndian(status[12..]));
        Assert.Equal(rateCode, BinaryPrimitives.ReadUInt64LittleEndian(status[16..]));
        Assert.All(status[24..].ToArray(), value => Assert.Equal(0, value));
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(MemoryBase + 0x1000)]
    [InlineData(MemoryBase + 0x1000 - 0x2F)]
    public void InvalidStatusAddressesReturnTheVideoOutAddressError(ulong address)
    {
        _context[CpuRegister.Rdi] = unchecked((ulong)_handle);
        _context[CpuRegister.Rsi] = address;
        Assert.Equal(unchecked((int)0x80290002), GnmVideoOutExports.GetResolutionStatus(_context));
        Assert.Equal(unchecked((ulong)(int)0x80290002), _context[CpuRegister.Rax]);
    }

    [Fact]
    public void InvalidHandleDoesNotWriteStatus()
    {
        var marker = Enumerable.Repeat((byte)0xA5, 0x30).ToArray();
        Assert.True(_memory.TryWrite(Status, marker));
        _context[CpuRegister.Rdi] = ulong.MaxValue;
        _context[CpuRegister.Rsi] = Status;
        Assert.Equal(unchecked((int)0x8029000B), GnmVideoOutExports.GetResolutionStatus(_context));
        var bytes = new byte[0x30];
        Assert.True(_memory.TryRead(Status, bytes));
        Assert.Equal(marker, bytes);
    }

    [Fact]
    public void BufferGroupsShareTheShadowForTheSameUnalignedScanout()
    {
        const ulong mib = 1UL << 20;
        using var memory = new BackedKernelMemory();
        KernelMemoryCompatExports.ConfigureTitleMemory(memory.Memory, new TitleMemoryBudget(64 * mib, 16 * mib, 0, 32 * mib));
        var context = new CpuContext(memory.Memory, Generation.Gen4);
        const ulong source = 0x2_0000_8000;
        const uint width = 64, height = 64;
        var addresses = memory.Output;
        var attribute = addresses + 0x100;
        Assert.True(context.TryWriteUInt64(addresses, source));
        Assert.True(context.TryWriteUInt32(attribute, 0x80000000));
        Assert.True(context.TryWriteUInt32(attribute + 12, width));
        Assert.True(context.TryWriteUInt32(attribute + 16, height));
        Assert.True(context.TryWriteUInt32(attribute + 20, width));
        context[CpuRegister.Rdi] = (uint)_handle;
        context[CpuRegister.Rdx] = addresses;
        context[CpuRegister.Rcx] = 1;
        context[CpuRegister.R8] = attribute;

        try
        {
            Assert.Equal(0, GnmVideoOutExports.RegisterBuffers(context));
            Assert.True(VideoOutExports.TryGetDisplayBufferInfo(_handle, 0, out var first));
            Assert.NotEqual(source, first.Address);
            Assert.Equal(0UL, first.Address & 0xFFFF);

            context[CpuRegister.Rsi] = 2;
            Assert.Equal(1, GnmVideoOutExports.RegisterBuffers(context));
            Assert.True(VideoOutExports.TryGetDisplayBufferInfo(_handle, 2, out var second));
            Assert.Equal(first.Address, second.Address);
            Assert.True(GnmVideoOutExports.TryGetDisplayTarget(source, width, height, out _, out var target, out _));
            Assert.Equal(first.Address, target);
        }
        finally
        {
            GnmVideoOutExports.ResetDisplayTargets();
        }
    }

    [Fact]
    public void ChangingTheDisplayFormatKeepsTheRegisteredBuffer()
    {
        const ulong attribute = Status + 0x100, buffers = Status + 0x200, address = 0x2_0001_0000;
        Assert.True(_context.TryWriteUInt64(buffers, address));
        Assert.True(_context.TryWriteUInt32(attribute, 0x88000000));
        Assert.True(_context.TryWriteUInt32(attribute + 12, 1920));
        Assert.True(_context.TryWriteUInt32(attribute + 16, 1080));
        Assert.True(_context.TryWriteUInt32(attribute + 20, 1920));
        _context[CpuRegister.Rdi] = (uint)_handle;
        _context[CpuRegister.Rsi] = 0;
        _context[CpuRegister.Rdx] = buffers;
        _context[CpuRegister.Rcx] = 1;
        _context[CpuRegister.R8] = attribute;
        Assert.Equal(0, GnmVideoOutExports.RegisterBuffers(_context));

        var change = Assert.Single(GnmExportRegistry.CreateExports(), export => export.Nid == "IOdgHlCGU-k");
        Assert.True(_context.TryWriteUInt32(attribute, 0x88740000));
        _context[CpuRegister.Rdx] = attribute;
        Assert.Equal(0, change.Function(_context));
        Assert.True(VideoOutExports.TryGetDisplayBufferInfo(_handle, 0, out var buffer));
        Assert.Equal(address, buffer.Address);

        _context[CpuRegister.Rdx] = 0;
        Assert.Equal(unchecked((int)0x80290002), change.Function(_context));
    }

    [Fact]
    public void DeviceCapabilityWritesAnEightByteHdrMask()
    {
        var query = Assert.Single(GnmExportRegistry.CreateExports(), export => export.Nid == "kGVLc3htQE8");
        Assert.True(_context.TryWriteUInt64(Status, ulong.MaxValue));
        Assert.True(_context.TryWriteUInt64(Status + 8, ulong.MaxValue));
        _context[CpuRegister.Rdi] = (uint)_handle;
        _context[CpuRegister.Rsi] = Status;

        Assert.Equal(0, query.Function(_context));
        Assert.True(_context.TryReadUInt64(Status, out var capability));
        Assert.Equal(HostVideoHost.IsHdrOutputSupported ? 0x80UL : 0, capability);
        Assert.True(_context.TryReadUInt64(Status + 8, out var next));
        Assert.Equal(ulong.MaxValue, next);
    }

    [Fact]
    public void DefaultOutputModeUsesThePs4LayoutAndCanBeApplied()
    {
        var exports = GnmExportRegistry.CreateExports();
        var initialize = Assert.Single(exports, export => export.Nid == "pjkDsgxli6c");
        var configure = Assert.Single(exports, export => export.Nid == "N1bEoJ4SRw4");
        _context[CpuRegister.Rdi] = Status;
        _context[CpuRegister.Rsi] = 0x20;
        Assert.Equal(0, initialize.Function(_context));
        Span<byte> mode = stackalloc byte[0x20];
        Assert.True(_memory.TryRead(Status, mode));
        Assert.Equal(0x20u, BinaryPrimitives.ReadUInt32LittleEndian(mode));
        Assert.False(mode[4..].ContainsAnyExcept((byte)0xFF));

        _context[CpuRegister.Rdi] = (uint)_handle;
        _context[CpuRegister.Rsi] = 0;
        _context[CpuRegister.Rdx] = Status;
        _context[CpuRegister.R8] = 0x20;
        _context[CpuRegister.R9] = 0x10;
        Assert.Equal(0, configure.Function(_context));

        mode[6] = 0x20;
        Assert.True(_memory.TryWrite(Status, mode));
        Assert.Equal(unchecked((int)0x80290016), configure.Function(_context));
    }
}
