// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Network;

public static partial class HttpExports
{
    private const int HttpErrorOutOfMemory = unchecked((int)0x80431022);
    private const int HttpErrorInvalidUrl = unchecked((int)0x80433060);
    private const int MaximumUriLength = 16 * 1024 - 1;

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    internal struct HttpUriComponents
    {
        [FieldOffset(0)] public int IsOpaque;
        [FieldOffset(8)] public ulong SchemeAddress;
        [FieldOffset(16)] public ulong UserNameAddress;
        [FieldOffset(24)] public ulong PasswordAddress;
        [FieldOffset(32)] public ulong HostNameAddress;
        [FieldOffset(40)] public ulong PathAddress;
        [FieldOffset(48)] public ulong QueryAddress;
        [FieldOffset(56)] public ulong FragmentAddress;
        [FieldOffset(64)] public ushort Port;
    }

    [SysAbiExport(
        Nid = "IWalAn-guFs",
        ExportName = "sceHttpUriParse",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceHttp")]
    public static int ParseHttpUri(CpuContext context)
    {
        var outputAddress = context[CpuRegister.Rdi];
        var sourceAddress = context[CpuRegister.Rsi];
        var poolAddress = context[CpuRegister.Rdx];
        var requiredSizeAddress = context[CpuRegister.Rcx];
        var poolCapacity = context[CpuRegister.R8];
        if (sourceAddress == 0)
        {
            return context.SetReturn(HttpErrorInvalidUrl);
        }

        if (outputAddress == 0 && poolAddress == 0 && requiredSizeAddress == 0)
        {
            return context.SetReturn(HttpErrorInvalidValue);
        }

        var readResult = ReadUriSource(context.Memory, sourceAddress, out var source);
        if (readResult != 0)
        {
            return context.SetReturn(readResult);
        }

        if (!TrySplitUri(source, out var components, out var isOpaque, out var port))
        {
            return context.SetReturn(HttpErrorInvalidUrl);
        }

        var requiredSize = 0;
        foreach (var component in components)
        {
            requiredSize += component.Length + 1;
        }

        if (requiredSizeAddress != 0)
        {
            Span<byte> sizeBytes = stackalloc byte[sizeof(ulong)];
            BinaryPrimitives.WriteUInt64LittleEndian(sizeBytes, (ulong)requiredSize);
            if (!TryWriteUriBytes(context.Memory, requiredSizeAddress, sizeBytes))
            {
                return context.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }
        }

        var output = new HttpUriComponents { IsOpaque = isOpaque ? 1 : 0, Port = port };
        if (outputAddress != 0 && poolAddress != 0)
        {
            if (poolCapacity < (ulong)requiredSize)
            {
                return context.SetReturn(HttpErrorOutOfMemory);
            }

            if (poolAddress > ulong.MaxValue - (ulong)(requiredSize - 1))
            {
                return context.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }

            var poolBytes = new byte[requiredSize];
            Span<ulong> componentAddresses = stackalloc ulong[7];
            componentAddresses.Clear();
            var poolOffset = 0;
            for (var componentIndex = 0; componentIndex < components.Length; componentIndex++)
            {
                var component = components[componentIndex];
                componentAddresses[componentIndex] = poolAddress + (ulong)poolOffset;
                Encoding.Latin1.GetBytes(component, poolBytes.AsSpan(poolOffset));
                poolOffset += component.Length + 1;
            }

            if (!TryWriteUriBytes(context.Memory, poolAddress, poolBytes))
            {
                return context.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }

            output.SchemeAddress = componentAddresses[0];
            output.UserNameAddress = componentAddresses[1];
            output.PasswordAddress = componentAddresses[2];
            output.HostNameAddress = componentAddresses[3];
            output.PathAddress = componentAddresses[4];
            output.QueryAddress = componentAddresses[5];
            output.FragmentAddress = componentAddresses[6];
        }

        if (outputAddress != 0 && !TryWriteUriBytes(
                context.Memory, outputAddress, MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref output, 1))))
        {
            return context.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        return context.SetReturn(0);
    }

    [Flags]
    internal enum HttpUriBuildOption : uint
    {
        Scheme = 0x01,
        HostName = 0x02,
        Port = 0x04,
        Path = 0x08,
        UserName = 0x10,
        Password = 0x20,
        Query = 0x40,
        Fragment = 0x80,
    }

    [SysAbiExport(
        Nid = "5LZA+KPISVA",
        ExportName = "sceHttpUriBuild",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceHttp")]
    public static int BuildHttpUri(CpuContext context)
    {
        var outputAddress = context[CpuRegister.Rdi];
        var requiredSizeAddress = context[CpuRegister.Rsi];
        var outputCapacity = context[CpuRegister.Rdx];
        var elementAddress = context[CpuRegister.Rcx];
        var options = (HttpUriBuildOption)unchecked((uint)context[CpuRegister.R8]);
        if (elementAddress == 0)
        {
            return context.SetReturn(HttpErrorInvalidValue);
        }

        Span<byte> elementBytes = stackalloc byte[Marshal.SizeOf<HttpUriComponents>()];
        if (!context.Memory.TryRead(elementAddress, elementBytes))
        {
            return context.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        var element = MemoryMarshal.Read<HttpUriComponents>(elementBytes);
        ReadOnlySpan<(ulong Address, HttpUriBuildOption Option)> sources =
        [
            (element.SchemeAddress, HttpUriBuildOption.Scheme),
            (element.UserNameAddress, HttpUriBuildOption.UserName),
            (element.PasswordAddress, HttpUriBuildOption.Password),
            (element.HostNameAddress, HttpUriBuildOption.HostName),
            (element.PathAddress, HttpUriBuildOption.Path),
            (element.QueryAddress, HttpUriBuildOption.Query),
            (element.FragmentAddress, HttpUriBuildOption.Fragment),
        ];
        var components = new string?[sources.Length];
        for (var componentIndex = 0; componentIndex < sources.Length; componentIndex++)
        {
            var (address, option) = sources[componentIndex];
            if ((options & option) == 0 || address == 0)
            {
                continue;
            }

            var readResult = ReadUriSource(context.Memory, address, out var component);
            if (readResult != 0)
            {
                return context.SetReturn(readResult);
            }

            components[componentIndex] = component;
        }

        var (scheme, userName, password, hostName, path, query, fragment) =
            (components[0], components[1], components[2], components[3], components[4], components[5], components[6]);
        ushort defaultPort = 0;
        if ((options & HttpUriBuildOption.Port) != 0 && element.Port != 0)
        {
            if (scheme is not null)
            {
                defaultPort = GetDefaultPort(scheme);
            }
            else if (element.SchemeAddress != 0)
            {
                var readResult = ReadUriSource(context.Memory, element.SchemeAddress, out var elementScheme);
                if (readResult != 0)
                {
                    return context.SetReturn(readResult);
                }

                defaultPort = GetDefaultPort(elementScheme);
            }
        }

        var uri = new StringBuilder();
        if (!string.IsNullOrEmpty(scheme))
        {
            uri.Append(scheme).Append(':');
            if (element.IsOpaque == 0)
            {
                uri.Append("//");
            }
        }

        if (element.IsOpaque == 0)
        {
            var hasUser = !string.IsNullOrEmpty(userName);
            var hasPassword = !string.IsNullOrEmpty(password);
            if (hasUser)
            {
                uri.Append(userName);
            }

            if (hasPassword)
            {
                uri.Append(':').Append(password);
            }

            if (hasUser || hasPassword)
            {
                uri.Append('@');
            }

            if (!string.IsNullOrEmpty(hostName))
            {
                uri.Append(hostName);
            }

            if ((options & HttpUriBuildOption.Port) != 0 && element.Port != 0 && element.Port != defaultPort)
            {
                uri.Append(':').Append(element.Port);
            }
        }

        if (!string.IsNullOrEmpty(path))
        {
            uri.Append(path);
        }
        // sceHttpUriParse keeps the '?' and '#' delimiters in these components.
        if (!string.IsNullOrEmpty(query))
        {
            uri.Append(query[0] == '?' ? "" : "?").Append(query);
        }

        if (!string.IsNullOrEmpty(fragment))
        {
            uri.Append(fragment[0] == '#' ? "" : "#").Append(fragment);
        }

        var uriBytes = Encoding.Latin1.GetBytes(uri.Append('\0').ToString());
        TraceHttp("uri_build", 0, outputAddress, outputCapacity, (ulong)options, (ulong)uriBytes.Length);
        return WriteUriOutput(context, outputAddress, requiredSizeAddress, outputCapacity, uriBytes);
    }

    [SysAbiExport(
        Nid = "YuOW3dDAKYc",
        ExportName = "sceHttpUriEscape",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceHttp")]
    public static int EscapeHttpUri(CpuContext context)
    {
        var sourceAddress = context[CpuRegister.Rcx];
        if (sourceAddress == 0)
        {
            return context.SetReturn(HttpErrorInvalidValue);
        }

        var readResult = ReadUriSource(context.Memory, sourceAddress, out var source);
        if (readResult != 0)
        {
            return context.SetReturn(readResult);
        }

        var escaped = new StringBuilder(source.Length + 1);
        foreach (var character in source)
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or '~')
            {
                escaped.Append(character);
            }
            else
            {
                escaped.Append($"%{(int)character:X2}");
            }
        }

        return WriteUriOutput(context, context[CpuRegister.Rdi], context[CpuRegister.Rsi], context[CpuRegister.Rdx],
            Encoding.Latin1.GetBytes(escaped.Append('\0').ToString()));
    }

    private static int WriteUriOutput(
        CpuContext context, ulong outputAddress, ulong requiredSizeAddress, ulong outputCapacity, byte[] uriBytes)
    {
        if (requiredSizeAddress != 0)
        {
            Span<byte> sizeBytes = stackalloc byte[sizeof(ulong)];
            BinaryPrimitives.WriteUInt64LittleEndian(sizeBytes, (ulong)uriBytes.Length);
            if (!TryWriteUriBytes(context.Memory, requiredSizeAddress, sizeBytes))
            {
                return context.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }
        }

        if (outputAddress != 0)
        {
            if (outputCapacity < (ulong)uriBytes.Length)
            {
                return context.SetReturn(HttpErrorOutOfMemory);
            }

            if (!TryWriteUriBytes(context.Memory, outputAddress, uriBytes))
            {
                return context.SetReturn(OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }
        }

        return context.SetReturn(0);
    }

    private static bool TryWriteUriBytes(ICpuMemory memory, ulong address, ReadOnlySpan<byte> bytes) =>
        address <= ulong.MaxValue - (ulong)(bytes.Length - 1) && memory.TryWrite(address, bytes);

    private static int ReadUriSource(ICpuMemory memory, ulong address, out string source)
    {
        source = string.Empty;
        var bytes = new byte[MaximumUriLength + 1];
        for (var byteIndex = 0; byteIndex < bytes.Length; byteIndex++)
        {
            if (address > ulong.MaxValue - (ulong)byteIndex ||
                !memory.TryRead(address + (ulong)byteIndex, bytes.AsSpan(byteIndex, 1)))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
            }

            if (bytes[byteIndex] == 0)
            {
                // Keep each source byte unchanged, including escaped and non-ASCII data.
                source = Encoding.Latin1.GetString(bytes, 0, byteIndex);
                return 0;
            }
        }

        return HttpErrorInvalidUrl;
    }

    private static ushort GetDefaultPort(string? scheme) =>
        string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase)
            ? (ushort)80
            : string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase)
                ? (ushort)443
                : (ushort)0;

    private static bool TrySplitUri(string source, out string[] components, out bool isOpaque, out ushort port)
    {
        components =
        [
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
        ];
        isOpaque = true;
        port = 0;
        if (source.Length == 0)
        {
            return true;
        }

        var schemeEnd = source.IndexOf(':');
        if (schemeEnd <= 0 || !char.IsAsciiLetter(source[0]))
        {
            return false;
        }

        for (var characterIndex = 1; characterIndex < schemeEnd; characterIndex++)
        {
            var character = source[characterIndex];
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('+' or '-' or '.'))
            {
                return false;
            }
        }

        components[0] = source[..schemeEnd];
        var position = schemeEnd + 1;
        if (source.AsSpan(position).StartsWith("//", StringComparison.Ordinal))
        {
            isOpaque = false;
            position += 2;
            var authorityEnd = position;
            while (authorityEnd < source.Length && source[authorityEnd] is not ('/' or '?' or '#'))
            {
                authorityEnd++;
            }

            var authority = source[position..authorityEnd];
            var credentialsEnd = authority.LastIndexOf('@');
            if (credentialsEnd >= 0)
            {
                var credentials = authority[..credentialsEnd];
                var passwordStart = credentials.IndexOf(':');
                components[1] = passwordStart < 0 ? credentials : credentials[..passwordStart];
                components[2] = passwordStart < 0 ? string.Empty : credentials[(passwordStart + 1)..];
                authority = authority[(credentialsEnd + 1)..];
            }

            var hostEnd = authority.Length;
            var portStart = -1;
            if (authority.StartsWith('['))
            {
                var bracketEnd = authority.IndexOf(']');
                if (bracketEnd < 0)
                {
                    return false;
                }

                hostEnd = bracketEnd + 1;
                if (hostEnd < authority.Length)
                {
                    if (authority[hostEnd] != ':')
                    {
                        return false;
                    }

                    portStart = hostEnd + 1;
                }
            }
            else
            {
                var portSeparator = authority.IndexOf(':');
                if (portSeparator >= 0)
                {
                    hostEnd = portSeparator;
                    portStart = portSeparator + 1;
                }
            }

            if (hostEnd > 0)
            {
                components[3] = authority[..hostEnd];
            }

            if (portStart >= 0)
            {
                if (portStart == authority.Length)
                {
                    return false;
                }

                var portValue = 0;
                foreach (var character in authority.AsSpan(portStart))
                {
                    if (!char.IsAsciiDigit(character))
                    {
                        return false;
                    }

                    portValue = portValue * 10 + character - '0';
                    if (portValue > ushort.MaxValue)
                    {
                        return false;
                    }
                }

                port = (ushort)portValue;
            }
            else
            {
                port = GetDefaultPort(components[0]);
            }

            position = authorityEnd;
        }

        var pathStart = position;
        while (position < source.Length && source[position] is not ('?' or '#'))
        {
            position++;
        }

        if (position > pathStart)
        {
            components[4] = source[pathStart..position];
        }

        if (position < source.Length && source[position] == '?')
        {
            var queryStart = position++;
            while (position < source.Length && source[position] != '#')
            {
                position++;
            }

            components[5] = source[queryStart..position];
        }

        if (position < source.Length)
        {
            components[6] = source[position..];
        }

        return true;
    }
}
