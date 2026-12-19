// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SharpEmu.HLE;
using SharpEmu.Libs.Network;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelPosixCompatExports
{
    private const int Enotsock = 38;
    private const int Eprotonosupport = 43;
    private const int Eafnosupport = 47;
    private const int Enotconn = 57;
    private const int Enospc = 28;
    private const int AddressFamilyLocal = 1;
    private const int AddressFamilyInet = 2;
    private const int AddressFamilyInet6 = 28;
    private const int SocketStream = 1;
    private const int SocketTypeMask = 0x0FFFFFFF;
    private const int SocketNonBlocking = 0x20000000;
    private const int MessagePeek = 0x2;
    private const int MessageDontWait = 0x80;
    private const int MessageHeaderSize = 48;
    private const int IoVectorSize = 16;
    private const int MaximumIoVectors = 1024;

    [SysAbiExport(Nid = "4pYihoPggn8", ExportName = "__inet_ntop", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int InetNtop(CpuContext ctx)
    {
        var family = unchecked((int)ctx[CpuRegister.Rdi]);
        var source = ctx[CpuRegister.Rsi];
        var destination = ctx[CpuRegister.Rdx];
        var size = unchecked((uint)ctx[CpuRegister.Rcx]);
        var length = family switch
        {
            AddressFamilyInet => 4,
            AddressFamilyInet6 => 16,
            _ => 0,
        };
        if (length == 0)
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, Eafnosupport);
            return ReturnPosix(ctx, 0);
        }

        var bytes = new byte[length];
        if (!GuestRead(ctx, source, bytes))
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
            return ReturnPosix(ctx, 0);
        }

        var text = Encoding.ASCII.GetBytes(new IPAddress(bytes).ToString() + "\0");
        if (text.Length > size)
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, Enospc);
            return ReturnPosix(ctx, 0);
        }

        if (!GuestWrite(ctx, destination, text))
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, Efault);
            return ReturnPosix(ctx, 0);
        }

        return ReturnPosix(ctx, unchecked((long)destination));
    }

    [SysAbiExport(Nid = "fyPeCKJ94Hg", ExportName = "__inet_pton", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int InetPton(CpuContext ctx)
    {
        var family = unchecked((int)ctx[CpuRegister.Rdi]);
        if (family is not (AddressFamilyInet or AddressFamilyInet6))
        {
            return PosixFailure(ctx, Eafnosupport);
        }

        if (!KernelMemoryCompatExports.TryReadNullTerminatedUtf8(ctx, ctx[CpuRegister.Rsi], 64, out var text))
        {
            return PosixFailure(ctx, Efault);
        }

        byte[]? bytes = null;
        if (family == AddressFamilyInet)
        {
            var parts = text.Split('.');
            if (parts.Length == 4 && parts.All(part => part.Length is > 0 and <= 3 && part.All(char.IsAsciiDigit) &&
                    int.Parse(part, System.Globalization.CultureInfo.InvariantCulture) <= 255))
            {
                bytes = parts.Select(part => byte.Parse(part, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            }
        }
        else if (!text.Contains('%') && IPAddress.TryParse(text, out var address) &&
                 address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            bytes = address.GetAddressBytes();
        }

        if (bytes is null)
        {
            return ReturnPosix(ctx, 0);
        }

        return GuestWrite(ctx, ctx[CpuRegister.Rdx], bytes) ? ReturnPosix(ctx, 1) : PosixFailure(ctx, Efault);
    }

    private static byte[] EncodeSocketAddress(IPEndPoint endpoint)
    {
        if (endpoint.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var address6 = new byte[28];
            address6[0] = 28;
            address6[1] = AddressFamilyInet6;
            BinaryPrimitives.WriteUInt16BigEndian(address6.AsSpan(2), (ushort)endpoint.Port);
            endpoint.Address.GetAddressBytes().CopyTo(address6, 8);
            BinaryPrimitives.WriteUInt32LittleEndian(address6.AsSpan(24), unchecked((uint)endpoint.Address.ScopeId));
            return address6;
        }

        var address = new byte[16];
        address[0] = 16;
        address[1] = AddressFamilyInet;
        BinaryPrimitives.WriteUInt16BigEndian(address.AsSpan(2), (ushort)endpoint.Port);
        endpoint.Address.MapToIPv4().GetAddressBytes().CopyTo(address, 4);
        return address;
    }

    private static bool TryWriteSocketAddress(CpuContext ctx, ulong address, ulong lengthAddress, IPEndPoint endpoint)
    {
        if (lengthAddress == 0 || !GuestReadU32(ctx, lengthAddress, out var capacity))
        {
            return false;
        }

        var encoded = EncodeSocketAddress(endpoint);
        var copied = (int)Math.Min(capacity, (uint)encoded.Length);
        return (copied == 0 || GuestWrite(ctx, address, encoded.AsSpan(0, copied))) &&
            GuestWriteU32(ctx, lengthAddress, (uint)encoded.Length);
    }

    private static int SocketLookupFailure(CpuContext ctx, int descriptor) =>
        PosixFailure(ctx, KernelMemoryCompatExports.DescribeDescriptor(descriptor, out _) == KernelMemoryCompatExports.GuestDescriptorKind.None
            ? Ebadf
            : Enotsock);

    [SysAbiExport(Nid = "TXFFFiNldU8", ExportName = "getpeername", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Getpeername(CpuContext ctx)
    {
        var descriptor = unchecked((int)ctx[CpuRegister.Rdi]);
        if (!KernelSocketCompatExports.TryDescribeSocket(descriptor, out _, out _, out _, out var socket))
        {
            return SocketLookupFailure(ctx, descriptor);
        }

        IPEndPoint? peer;
        try
        {
            peer = socket?.Connected == true ? socket.RemoteEndPoint as IPEndPoint : null;
        }
        catch (SocketException)
        {
            peer = null;
        }

        if (peer is null) return PosixFailure(ctx, Enotconn);
        return TryWriteSocketAddress(ctx, ctx[CpuRegister.Rsi], ctx[CpuRegister.Rdx], peer)
            ? ReturnPosix(ctx, 0)
            : PosixFailure(ctx, Efault);
    }

    private static bool TryReadMessageHeader(CpuContext ctx, ulong header, out byte[] message, out (ulong Base, int Length)[] vectors)
    {
        message = new byte[MessageHeaderSize];
        vectors = [];
        if (header == 0 || !GuestRead(ctx, header, message)) return false;
        var vectorAddress = BinaryPrimitives.ReadUInt64LittleEndian(message.AsSpan(16));
        var vectorCount = BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(24));
        if (vectorCount is < 0 or > MaximumIoVectors) return false;
        var raw = new byte[vectorCount * IoVectorSize];
        if (vectorCount != 0 && !GuestRead(ctx, vectorAddress, raw)) return false;
        vectors = new (ulong Base, int Length)[vectorCount];
        long total = 0;
        for (var index = 0; index < vectorCount; index++)
        {
            var length = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(index * IoVectorSize + 8));
            if (length > int.MaxValue || (total += (long)length) > int.MaxValue) return false;
            vectors[index] = (BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(index * IoVectorSize)), (int)length);
        }

        return true;
    }

    [SysAbiExport(Nid = "aNeavPDNKzA", ExportName = "sendmsg", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Sendmsg(CpuContext ctx)
    {
        var descriptor = unchecked((int)ctx[CpuRegister.Rdi]);
        if (!TryReadMessageHeader(ctx, ctx[CpuRegister.Rsi], out var message, out var vectors))
        {
            return PosixFailure(ctx, Einval);
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(40)) != 0)
        {
            ReportUnsupportedProcessCall("sendmsg-control", "control messages (SCM_RIGHTS and similar) are not supported; returning EOPNOTSUPP.");
            return PosixFailure(ctx, Eopnotsupp);
        }

        var payload = new byte[vectors.Sum(vector => (long)vector.Length)];
        var offset = 0;
        foreach (var (vectorBase, length) in vectors)
        {
            if (length != 0 && !GuestRead(ctx, vectorBase, payload.AsSpan(offset, length))) return PosixFailure(ctx, Efault);
            offset += length;
        }

        if (KernelMemoryCompatExports.TryGetPipeEndStream(descriptor, out var pipeEnd))
        {
            if (pipeEnd.WritePipe is not { } pipe) return PosixFailure(ctx, Ebadf);
            return pipe.Write(payload) ? ReturnPosix(ctx, payload.Length) : PosixFailure(ctx, 32);
        }

        if (!KernelSocketCompatExports.TryDescribeSocket(descriptor, out _, out _, out _, out var socket) || socket is null)
        {
            return SocketLookupFailure(ctx, descriptor);
        }

        try
        {
            var nameAddress = BinaryPrimitives.ReadUInt64LittleEndian(message);
            var nameLength = BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(8));
            if (nameAddress != 0 && nameLength >= 8)
            {
                var name = new byte[Math.Min(nameLength, 28)];
                if (!GuestRead(ctx, nameAddress, name)) return PosixFailure(ctx, Efault);
                if (name[1] != AddressFamilyInet) return PosixFailure(ctx, Eafnosupport);
                var endpoint = new IPEndPoint(new IPAddress(name.AsSpan(4, 4)), BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(2)));
                return ReturnPosix(ctx, socket.SendTo(payload, endpoint));
            }

            return socket.Connected ? ReturnPosix(ctx, socket.Send(payload)) : PosixFailure(ctx, Enotconn);
        }
        catch (SocketException exception)
        {
            return PosixFailure(ctx, KernelSocketCompatExports.MapSocketErrorToPosixErrno(exception.SocketErrorCode));
        }
    }

    [SysAbiExport(Nid = "hI7oVeOluPM", ExportName = "recvmsg", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Recvmsg(CpuContext ctx)
    {
        var descriptor = unchecked((int)ctx[CpuRegister.Rdi]);
        var header = ctx[CpuRegister.Rsi];
        var flags = unchecked((int)ctx[CpuRegister.Rdx]);
        if (!TryReadMessageHeader(ctx, header, out var message, out var vectors))
        {
            return PosixFailure(ctx, Einval);
        }

        var buffer = new byte[vectors.Sum(vector => (long)vector.Length)];
        int received;
        IPEndPoint? source = null;
        if (KernelMemoryCompatExports.TryGetPipeEndStream(descriptor, out var pipeEnd))
        {
            if (pipeEnd.ReadPipe is not { } pipe) return PosixFailure(ctx, Ebadf);
            var nonBlocking = pipeEnd.NonBlocking || (flags & MessageDontWait) != 0;
            if (pipe.Read(buffer, nonBlocking, out received) == GuestPipeReadOutcome.WouldBlock)
            {
                return PosixFailure(ctx, Eagain);
            }
        }
        else if (KernelSocketCompatExports.TryDescribeSocket(descriptor, out _, out _, out _, out var socket) && socket is not null)
        {
            try
            {
                var socketFlags = (flags & MessagePeek) != 0 ? SocketFlags.Peek : SocketFlags.None;
                if ((flags & MessageDontWait) == 0 && !GuestSocketWait.WaitUntilReadable(ctx, socket))
                {
                    return PosixFailure(ctx, Eagain);
                }

                if ((flags & MessageDontWait) != 0 && socket.Available == 0 && !socket.Poll(0, SelectMode.SelectRead))
                {
                    return PosixFailure(ctx, Eagain);
                }

                if (socket.Connected || socket.SocketType == SocketType.Stream)
                {
                    received = socket.Receive(buffer, socketFlags);
                }
                else
                {
                    EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    received = socket.ReceiveFrom(buffer, socketFlags, ref remote);
                    source = remote as IPEndPoint;
                }
            }
            catch (SocketException exception)
            {
                return PosixFailure(ctx, KernelSocketCompatExports.MapSocketErrorToPosixErrno(exception.SocketErrorCode));
            }
        }
        else
        {
            return SocketLookupFailure(ctx, descriptor);
        }

        var offset = 0;
        foreach (var (vectorBase, length) in vectors)
        {
            var count = Math.Min(length, received - offset);
            if (count <= 0) break;
            if (!GuestWrite(ctx, vectorBase, buffer.AsSpan(offset, count))) return PosixFailure(ctx, Efault);
            offset += count;
        }

        var nameAddress = BinaryPrimitives.ReadUInt64LittleEndian(message);
        if (nameAddress != 0)
        {
            if (source is null)
            {
                BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(8), 0);
            }
            else
            {
                var encoded = EncodeSocketAddress(source);
                var capacity = BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(8));
                if (!GuestWrite(ctx, nameAddress, encoded.AsSpan(0, Math.Clamp(capacity, 0, encoded.Length))))
                {
                    return PosixFailure(ctx, Efault);
                }

                BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(8), encoded.Length);
            }
        }

        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(40), 0);
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(44), 0);
        return GuestWrite(ctx, header, message) ? ReturnPosix(ctx, received) : PosixFailure(ctx, Efault);
    }

    [SysAbiExport(Nid = "MZb0GKT3mo8", ExportName = "socketpair", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Socketpair(CpuContext ctx)
    {
        var domain = unchecked((int)ctx[CpuRegister.Rdi]);
        var type = unchecked((int)ctx[CpuRegister.Rsi]);
        var protocol = unchecked((int)ctx[CpuRegister.Rdx]);
        var output = ctx[CpuRegister.Rcx];
        if (domain != AddressFamilyLocal) return PosixFailure(ctx, Eafnosupport);
        if (protocol != 0) return PosixFailure(ctx, Eprotonosupport);
        if ((type & SocketTypeMask & 0xFFFF) != SocketStream)
        {
            ReportUnsupportedProcessCall("socketpair-type", $"socket type {type & 0xFFFF} is not supported for local socket pairs; returning EOPNOTSUPP.");
            return PosixFailure(ctx, Eopnotsupp);
        }

        var forward = new GuestPipe();
        var backward = new GuestPipe();
        var nonBlocking = (type & SocketNonBlocking) != 0;
        var first = new GuestPipeEndStream(backward, forward) { NonBlocking = nonBlocking };
        var second = new GuestPipeEndStream(forward, backward) { NonBlocking = nonBlocking };
        var firstDescriptor = KernelMemoryCompatExports.RegisterOpenFileStream(first);
        var secondDescriptor = KernelMemoryCompatExports.RegisterOpenFileStream(second);
        return GuestWriteU32(ctx, output, unchecked((uint)firstDescriptor)) &&
            GuestWriteU32(ctx, output + 4, unchecked((uint)secondDescriptor))
            ? ReturnPosix(ctx, 0)
            : PosixFailure(ctx, Efault);
    }
}
