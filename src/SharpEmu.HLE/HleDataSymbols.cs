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
    }

    public static IEnumerable<string> EnumerateKnownNids()
    {
        yield return StackChkGuardNid;
        yield return ProgNameNid;
        yield return LibcNeedFlagNid;
        yield return LibcInternalNeedFlagNid;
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

    /// <summary>
    /// Current process image name as the C runtime exposes it through
    /// <c>__progname</c>, or the shared default buffer when the guest has not
    /// replaced it yet.
    /// </summary>
    public static ulong ProcessNameAddress
    {
        get
        {
            var pointer = _progNamePointerAddress != 0
                ? Marshal.ReadIntPtr(_progNamePointerAddress)
                : _progNameBufferAddress;
            return unchecked((ulong)pointer);
        }
    }

    /// <summary>
    /// BSD <c>setprogname</c> stores the caller's pointer instead of copying
    /// the string, so the runtime alias has to follow it.
    /// </summary>
    public static void SetProcessNameAddress(ulong address)
    {
        if (address == 0 || _progNamePointerAddress == 0)
        {
            return;
        }

        lock (_gate)
        {
            WritePointer(_progNamePointerAddress, (nint)address);
        }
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
