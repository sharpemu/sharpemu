// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Network;
using Xunit;

namespace SharpEmu.Libs.Tests.Network;

// The libSceNet byte-order helpers take their operand in Rdi and return the converted value in
// Rax. They swap endianness unconditionally, which is correct on the little-endian hosts (and
// little-endian guest) the emulator targets, so network (big-endian) order is always a byte swap.
public sealed class NetExportsTests
{
    private readonly CpuContext _ctx = new(new FakeCpuMemory(0x1_0000_0000, 0x1000), Generation.Gen5);

    [Fact]
    public void UnregisterReleasesTheNetworkCallbackId()
    {
        _ctx[CpuRegister.Rdi] = 0x1234;
        _ctx[CpuRegister.Rdx] = 0x1_0000_0000;
        Assert.Equal(0, NetCtlExports.NetCtlRegisterCallback(_ctx));
        Assert.True(_ctx.TryReadUInt32(0x1_0000_0000, out var id));
        _ctx[CpuRegister.Rdi] = id;
        Assert.Equal(0, NetCtlExports.NetCtlUnregisterCallback(_ctx));
        Assert.Equal(unchecked((int)0x80412104), NetCtlExports.NetCtlUnregisterCallback(_ctx));
        _ctx[CpuRegister.Rdi] = ulong.MaxValue;
        Assert.Equal(unchecked((int)0x80412105), NetCtlExports.NetCtlUnregisterCallback(_ctx));
    }

    [Fact]
    public void SocketDescriptorsFitGuestFdSet()
    {
        _ctx[CpuRegister.Rsi] = 2; // AF_INET
        _ctx[CpuRegister.Rdx] = 2; // SOCK_DGRAM
        _ctx[CpuRegister.Rcx] = 17; // UDP

        Assert.Equal(0, NetExports.NetSocket(_ctx));
        var first = _ctx[CpuRegister.Rax];
        Assert.Equal(0, NetExports.NetSocket(_ctx));
        var second = _ctx[CpuRegister.Rax];

        try
        {
            Assert.InRange(first, 256UL, 1023UL);
            Assert.InRange(second, 256UL, 1023UL);
            Assert.NotEqual(first, second);
        }
        finally
        {
            _ctx[CpuRegister.Rdi] = first;
            NetExports.NetSocketClose(_ctx);
            _ctx[CpuRegister.Rdi] = second;
            NetExports.NetSocketClose(_ctx);
        }
    }

    [Fact]
    public void SocketInfoIncludesABoundDatagramWithoutAPeer()
    {
        const ulong address = 0x1_0000_0000;
        _ctx[CpuRegister.Rsi] = 2;
        _ctx[CpuRegister.Rdx] = 2;
        _ctx[CpuRegister.Rcx] = 17;
        Assert.Equal(0, NetExports.NetSocket(_ctx));
        var fd = _ctx[CpuRegister.Rax];
        try
        {
            Assert.True(_ctx.Memory.TryWrite(address, new byte[] { 16, 2, 0, 0, 127, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0 }));
            _ctx[CpuRegister.Rdi] = fd;
            _ctx[CpuRegister.Rsi] = address;
            _ctx[CpuRegister.Rdx] = 16;
            Assert.Equal(0, NetExports.NetBind(_ctx));
            _ctx[CpuRegister.Rdx] = 1;
            _ctx[CpuRegister.Rcx] = 0;
            Assert.Equal(1, NetExports.NetGetSockInfo(_ctx));
            Assert.True(_ctx.TryReadUInt32(address + 60, out var ports));
            Assert.NotEqual(0u, ports & 0xFFFFu);
            Assert.Equal(0u, ports >> 16);
        }
        finally
        {
            _ctx[CpuRegister.Rdi] = fd;
            NetExports.NetSocketClose(_ctx);
        }
    }

    [Fact]
    public void NonblockingReceiveWithoutDataReturnsWouldBlock()
    {
        _ctx[CpuRegister.Rsi] = 2;
        _ctx[CpuRegister.Rdx] = 2;
        _ctx[CpuRegister.Rcx] = 17;
        Assert.Equal(0, NetExports.NetSocket(_ctx));
        var socket = _ctx[CpuRegister.Rax];

        try
        {
            _ctx[CpuRegister.Rdi] = socket;
            _ctx[CpuRegister.Rsi] = 0x1_0000_0000;
            _ctx[CpuRegister.Rdx] = 1;
            _ctx[CpuRegister.Rcx] = 0x80;
            Assert.Equal(unchecked((int)0x80410123), NetExports.NetRecv(_ctx));
        }
        finally
        {
            _ctx[CpuRegister.Rdi] = socket;
            NetExports.NetSocketClose(_ctx);
        }
    }

    [Fact]
    public void Htonl_SwapsAllFourBytes()
    {
        _ctx[CpuRegister.Rdi] = 0x01020304;

        Assert.Equal(0, NetExports.NetHtonl(_ctx));
        Assert.Equal(0x04030201UL, _ctx[CpuRegister.Rax]);
    }

    [Fact]
    public void Ntohl_SwapsAllFourBytes()
    {
        _ctx[CpuRegister.Rdi] = 0x01020304;

        Assert.Equal(0, NetExports.NetNtohl(_ctx));
        Assert.Equal(0x04030201UL, _ctx[CpuRegister.Rax]);
    }

    [Fact]
    public void Htons_SwapsLowTwoBytesOnly()
    {
        // High bits above the 16-bit short must be ignored, not folded into the result.
        _ctx[CpuRegister.Rdi] = 0xFFFF_0102;

        Assert.Equal(0, NetExports.NetHtons(_ctx));
        Assert.Equal(0x0201UL, _ctx[CpuRegister.Rax]);
    }

    [Fact]
    public void Ntohs_SwapsLowTwoBytesOnly()
    {
        _ctx[CpuRegister.Rdi] = 0xFFFF_0102;

        Assert.Equal(0, NetExports.NetNtohs(_ctx));
        Assert.Equal(0x0201UL, _ctx[CpuRegister.Rax]);
    }

    [Fact]
    public void Htonl_IgnoresBitsAboveThe32BitWord()
    {
        _ctx[CpuRegister.Rdi] = 0xDEADBEEF_01020304;

        Assert.Equal(0, NetExports.NetHtonl(_ctx));
        Assert.Equal(0x04030201UL, _ctx[CpuRegister.Rax]);
    }

    [Theory]
    [InlineData(0xDEADBEEFUL)]
    [InlineData(0x00000000UL)]
    [InlineData(0xFFFFFFFFUL)]
    [InlineData(0x00000001UL)]
    public void HtonlThenNtohl_RoundTripsToOriginal(ulong value)
    {
        _ctx[CpuRegister.Rdi] = value;
        NetExports.NetHtonl(_ctx);

        _ctx[CpuRegister.Rdi] = _ctx[CpuRegister.Rax];
        NetExports.NetNtohl(_ctx);

        Assert.Equal(value, _ctx[CpuRegister.Rax]);
    }

    // Regression guard: a non-palindromic value must not come back as 0. The functions previously
    // computed the swap into Rax and then called SetReturn(0), which overwrote Rax, so every
    // sceNetHtonl/Htons/Ntohl/Ntohs call returned 0 regardless of input.
    [Fact]
    public void ByteOrderConversions_DoNotReturnZeroForNonZeroInput()
    {
        _ctx[CpuRegister.Rdi] = 0x01020304;
        NetExports.NetHtonl(_ctx);
        Assert.NotEqual(0UL, _ctx[CpuRegister.Rax]);

        _ctx[CpuRegister.Rax] = 0;
        _ctx[CpuRegister.Rdi] = 0x0102;
        NetExports.NetHtons(_ctx);
        Assert.NotEqual(0UL, _ctx[CpuRegister.Rax]);
    }

    private const ulong OptionValueAddress = 0x1_0000_0800;

    private int SetOption(ulong socket, ulong level, ulong option, params int[] value)
    {
        Assert.True(_ctx.Memory.TryWrite(OptionValueAddress, System.Runtime.InteropServices.MemoryMarshal.AsBytes(value.AsSpan())));
        _ctx[CpuRegister.Rdi] = socket;
        _ctx[CpuRegister.Rsi] = level;
        _ctx[CpuRegister.Rdx] = option;
        _ctx[CpuRegister.Rcx] = OptionValueAddress;
        _ctx[CpuRegister.R8] = (ulong)value.Length * 4;
        return NetExports.NetSetsockopt(_ctx);
    }

    private ulong OpenSocket(ulong type, ulong protocol)
    {
        _ctx[CpuRegister.Rsi] = 2;
        _ctx[CpuRegister.Rdx] = type;
        _ctx[CpuRegister.Rcx] = protocol;
        Assert.Equal(0, NetExports.NetSocket(_ctx));
        return _ctx[CpuRegister.Rax];
    }

    private void CloseSocket(ulong socket)
    {
        _ctx[CpuRegister.Rdi] = socket;
        NetExports.NetSocketClose(_ctx);
    }

    [Fact]
    public void SocketOptionsAreAppliedToTheHostSocket()
    {
        var fd = OpenSocket(1, 6);
        try
        {
            Assert.True(NetExports.TryGetHostSocket((int)fd, out var host));
            Assert.Equal(0, SetOption(fd, 0xFFFF, 0x1006, 1500)); // SO_RCVTIMEO, microseconds
            Assert.Equal(2, host!.ReceiveTimeout);
            Assert.Equal(0, SetOption(fd, 0xFFFF, 0x1005, 2_000_000)); // SO_SNDTIMEO
            Assert.Equal(2000, host.SendTimeout);
            Assert.Equal(0, SetOption(fd, 0xFFFF, 0x1006, 0));
            Assert.Equal(0, host.ReceiveTimeout);
            Assert.Equal(0, SetOption(fd, 0xFFFF, 0x1002, 65536)); // SO_RCVBUF
            Assert.True(host.ReceiveBufferSize >= 65536);
            Assert.Equal(0, SetOption(fd, 0xFFFF, 0x0008, 1)); // SO_KEEPALIVE
            Assert.Equal(1, (int)host.GetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.KeepAlive)!);
            Assert.Equal(0, SetOption(fd, 6, 1, 1)); // TCP_NODELAY
            Assert.True(host.NoDelay);
            Assert.Equal(0, SetOption(fd, 0xFFFF, 0x0800, 1)); // SO_NOSIGPIPE
            Assert.Equal(unchecked((int)0x80410116), SetOption(fd, 0xFFFF, 0x1006, -1));
        }
        finally
        {
            CloseSocket(fd);
        }
    }

    [Fact]
    public void LingerIsAppliedToAStreamSocketAndAcceptedByADatagramSocket()
    {
        var stream = OpenSocket(1, 6);
        var datagram = OpenSocket(2, 17);
        try
        {
            Assert.True(NetExports.TryGetHostSocket((int)stream, out var host));
            Assert.Equal(0, SetOption(stream, 0xFFFF, 0x0080, 1, 10));
            Assert.Equal((true, 10), (host!.LingerState!.Enabled, host.LingerState.LingerTime));
            Assert.Equal(0, SetOption(datagram, 0xFFFF, 0x0080, 1, 10));
            Assert.Equal(unchecked((int)0x80410116), SetOption(stream, 0xFFFF, 0x0080, 1, -1));
            Assert.Equal(unchecked((int)0x80410116), SetOption(stream, 0xFFFF, 0x0080, 1, 65536));
            Assert.Equal(unchecked((int)0x80410116), SetOption(stream, 0xFFFF, 0x0080, 1));
        }
        finally
        {
            CloseSocket(stream);
            CloseSocket(datagram);
        }
    }

    [Fact]
    public void ConnectReachesALoopbackListener()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var fd = OpenSocket(1, 6);
        try
        {
            Assert.Equal(unchecked((int)0x80410116), SetOption(fd, 0xFFFF, 0x1109, -1));
            Assert.Equal(0, SetOption(fd, 0xFFFF, 0x1109, 5_000_000));
            Assert.Equal(0, Connect(fd, System.Net.IPAddress.Loopback, ((System.Net.IPEndPoint)listener.LocalEndpoint).Port));
            Assert.True(NetExports.TryGetHostSocket((int)fd, out var host));
            Assert.True(host!.Connected);
        }
        finally
        {
            CloseSocket(fd);
        }
    }

    [Fact]
    public void ConnectReportsWhyThereIsNoConnection()
    {
        using var unused = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        unused.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var port = ((System.Net.IPEndPoint)unused.LocalEndPoint!).Port;
        var fd = OpenSocket(1, 6);
        try
        {
            Assert.Equal(unchecked((int)0x80410133), Connect(fd, System.Net.IPAddress.Parse("192.0.2.1"), port));
            Assert.Equal(unchecked((int)0x8041013D), Connect(fd, System.Net.IPAddress.Loopback, port));
        }
        finally
        {
            CloseSocket(fd);
        }

        Assert.Equal(unchecked((int)0x80410109), Connect(fd, System.Net.IPAddress.Loopback, port));
    }

    private int Connect(ulong socket, System.Net.IPAddress address, int port)
    {
        byte[] endpoint = [16, 2, (byte)(port >> 8), (byte)port, .. address.GetAddressBytes(), 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.True(_ctx.Memory.TryWrite(OptionValueAddress, endpoint));
        _ctx[CpuRegister.Rdi] = socket;
        _ctx[CpuRegister.Rsi] = OptionValueAddress;
        _ctx[CpuRegister.Rdx] = 16;
        return NetExports.NetConnect(_ctx);
    }

    [Fact]
    public void TcpNoDelayOnADatagramSocketReportsNoProtocolOption()
    {
        var fd = OpenSocket(2, 17);
        try
        {
            Assert.Equal(unchecked((int)0x8041012A), SetOption(fd, 6, 1, 1));
        }
        finally
        {
            CloseSocket(fd);
        }
    }
}
