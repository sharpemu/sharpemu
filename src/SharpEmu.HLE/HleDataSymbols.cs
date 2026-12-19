// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using System.Text;

namespace SharpEmu.HLE;

public static class HleDataSymbols
{
    private const string StackChkGuardNid = "f7uOxY9mM1U";
    private const string ProgNameNid = "djxxOmW6-aw";
    private const string LibcNeedFlagNid = "P330P3dFF68";
    private const string LibcInternalNeedFlagNid = "ZT4ODD2Ts9o";
    private const string EnvironNid = "+2thxYZ4syk";
    private const string In6AddrAnyNid = "ZRAJo-A-ukc";
    private const string GuestEnvironmentPrefix = "SHARPEMU_GUEST_ENV_";
    private const int ProgNameMaxBytes = 511;
    // Terminator canaries reserve the low byte as NUL. Keep the process data
    // symbol and every per-thread TLS copy byte-for-byte identical.
    private const ulong StackChkGuardValue = 0xC0DEC0DECAFEBA00UL;

    private static readonly object _gate = new();
    private static readonly nint _stackChkGuardAddress = Allocate(sizeof(ulong) * 2);
    private static readonly nint _progNameBufferAddress = Allocate(ProgNameMaxBytes + 1);
    private static readonly nint _progNamePointerAddress = Allocate(nint.Size);
    private static readonly nint _argumentVectorAddress = Allocate(nint.Size * 2);
    private static readonly nint _libcNeedFlagAddress = Allocate(sizeof(uint));
    private static readonly nint _libcInternalNeedFlagAddress = Allocate(sizeof(uint));
    private static readonly nint _environPointerAddress = Allocate(nint.Size);
    private static readonly nint _in6AddrAnyAddress = Allocate(16);
    private static int _processArgumentCount;
    private static ulong _processArgumentVector;

    static HleDataSymbols()
    {
        if (_stackChkGuardAddress != 0)
        {
            Marshal.WriteInt64(_stackChkGuardAddress, unchecked((long)StackChkGuardValue));
            Marshal.WriteInt64(
                IntPtr.Add(_stackChkGuardAddress, sizeof(ulong)),
                unchecked((long)StackChkGuardValue));
        }

        if (_libcNeedFlagAddress != 0)
        {
            Marshal.WriteInt32(_libcNeedFlagAddress, 1);
        }

        if (_libcInternalNeedFlagAddress != 0)
        {
            Marshal.WriteInt32(_libcInternalNeedFlagAddress, 1);
        }

        ConfigureProcessImageName("eboot.bin");
        ConfigureGuestEnvironment();
    }

    public static IEnumerable<string> EnumerateKnownNids()
    {
        yield return StackChkGuardNid;
        yield return ProgNameNid;
        yield return LibcNeedFlagNid;
        yield return LibcInternalNeedFlagNid;
        yield return EnvironNid;
        yield return In6AddrAnyNid;
    }

    public static int ProcessArgumentCount =>
        Volatile.Read(ref _processArgumentVector) != 0 ? Volatile.Read(ref _processArgumentCount) :
        _progNameBufferAddress != 0 && _argumentVectorAddress != 0 ? 1 : 0;

    public static ulong ProcessArgumentVectorAddress
    {
        get
        {
            var address = Volatile.Read(ref _processArgumentVector);
            return address != 0 ? address : unchecked((ulong)_argumentVectorAddress);
        }
    }

    public static void ConfigureProcessArguments(int count, ulong vector)
    {
        Volatile.Write(ref _processArgumentCount, count);
        Volatile.Write(ref _processArgumentVector, vector);
    }

    public static void ConfigureProcessImageName(string? processImageName)
    {
        var effectiveName = string.IsNullOrWhiteSpace(processImageName)
            ? "eboot.bin"
            : processImageName;
        var encodedName = Encoding.UTF8.GetBytes(effectiveName);
        var byteCount = Math.Min(encodedName.Length, ProgNameMaxBytes);

        lock (_gate)
        {
            ConfigureProcessArguments(0, 0);
            if (_progNameBufferAddress == 0 ||
                _progNamePointerAddress == 0 ||
                _argumentVectorAddress == 0)
            {
                return;
            }

            for (var i = 0; i <= ProgNameMaxBytes; i++)
            {
                Marshal.WriteByte(_progNameBufferAddress, i, 0);
            }

            Marshal.Copy(encodedName, 0, _progNameBufferAddress, byteCount);
            WritePointer(_progNamePointerAddress, _progNameBufferAddress);
            WritePointer(_argumentVectorAddress, _progNameBufferAddress);
            WritePointer(IntPtr.Add(_argumentVectorAddress, nint.Size), 0);
        }
    }

    public static bool TryGetAddress(string nid, out ulong address)
    {
        var pointer = nid switch
        {
            StackChkGuardNid => _stackChkGuardAddress,
            ProgNameNid => _progNamePointerAddress,
            LibcNeedFlagNid => _libcNeedFlagAddress,
            LibcInternalNeedFlagNid => _libcInternalNeedFlagAddress,
            EnvironNid => _environPointerAddress,
            In6AddrAnyNid => _in6AddrAnyAddress,
            _ => 0,
        };

        if (pointer == 0)
        {
            address = 0;
            return false;
        }

        address = unchecked((ulong)pointer);
        return true;
    }

    private static void ConfigureGuestEnvironment()
    {
        if (_environPointerAddress == 0)
        {
            return;
        }

        var entries = new List<byte[]>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key &&
                key.Length > GuestEnvironmentPrefix.Length &&
                key.StartsWith(GuestEnvironmentPrefix, StringComparison.Ordinal) &&
                entry.Value is string value)
            {
                entries.Add(Encoding.UTF8.GetBytes($"{key[GuestEnvironmentPrefix.Length..]}={value}\0"));
            }
        }

        entries.Sort(static (left, right) => left.AsSpan().SequenceCompareTo(right));
        var vector = Allocate(nint.Size * (entries.Count + 1));
        if (vector == 0)
        {
            return;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var text = Allocate(entries[i].Length);
            if (text == 0)
            {
                break;
            }

            Marshal.Copy(entries[i], 0, text, entries[i].Length);
            WritePointer(IntPtr.Add(vector, i * nint.Size), text);
        }

        WritePointer(_environPointerAddress, vector);
    }

    private static nint Allocate(int size)
    {
        try
        {
            var memory = Marshal.AllocHGlobal(size);
            for (var i = 0; i < size; i++)
            {
                Marshal.WriteByte(memory, i, 0);
            }

            return memory;
        }
        catch
        {
            return 0;
        }
    }

    private static void WritePointer(nint target, nint value)
    {
        if (nint.Size == sizeof(int))
        {
            Marshal.WriteInt32(target, value.ToInt32());
            return;
        }

        Marshal.WriteInt64(target, value.ToInt64());
    }
}
