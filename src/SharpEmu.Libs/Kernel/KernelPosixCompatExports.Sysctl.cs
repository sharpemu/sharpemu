// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Text;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelPosixCompatExports
{
    private const int Eperm = 1;
    private const int Enoent = 2;
    private const int Esrch = 3;
    private const int Enomem = 12;
    private const int Enametoolong = 63;
    private const int MaximumSysctlName = 256;
    private const int GuestPageSize = 0x4000;
    private const int KinfoProcSize = 1096;

    private static readonly (int[] Mib, string Name, string Value)[] SysctlStrings =
    [
        ([1, 1], "kern.ostype", "FreeBSD"),
        ([1, 2], "kern.osrelease", "0.0-prototype"),
        ([1, 4], "kern.version", "FreeBSD 11.4-RELEASE\n"),
        ([1, 10], "kern.hostname", ""),
        ([6, 2], "hw.model", "100-000001020                                  "),
        ([6, 1], "hw.machine", "amd64"),
    ];

    private static readonly (int[] Mib, string Name, int Value)[] SysctlIntegers =
    [
        ([1, 3], "kern.osrevision", 199506),
        ([1, 8], "kern.argmax", 262144),
        ([1, 18], "kern.ngroups", 1023),
        ([1, 24], "kern.osreldate", 900000),
        ([1, 46], "kern.sdk_version", 0x01000000),
    ];

    private static readonly (int[] Mib, string Name)[] SysctlComputed =
    [
        ([6, 7], "hw.pagesize"),
        ([6, 3], "hw.ncpu"),
        ([6, 5], "hw.physmem"),
        ([6, 12], "hw.realmem"),
    ];

    private static readonly Dictionary<int, long> SysconfConstants = new()
    {
        [4] = 1023, [6] = 1, [7] = -1, [8] = 200112, [9] = 99, [10] = 2048, [11] = 99, [12] = 1000, [13] = 0, [14] = 32,
        [15] = 2048, [16] = 255, [17] = 199212, [18] = 200112, [19] = -1, [20] = 1, [21] = -1, [22] = 200112,
        [23] = -1, [24] = -1, [25] = 200112, [28] = 200112, [29] = 200112, [30] = -1, [31] = 200112, [32] = 200112,
        [33] = 200112, [34] = -1, [35] = 200112, [36] = 200112, [37] = 200112, [38] = 200112, [39] = 200112,
        [40] = -1, [41] = 200112, [42] = 16, [43] = 1024, [44] = 0, [45] = 2147483647, [46] = -1, [48] = 62,
        [49] = 30, [50] = 2147483647, [51] = 128, [52] = 32, [56] = 1024, [59] = -1, [60] = -1, [61] = -1, [62] = -1,
        [63] = -1, [64] = -1, [65] = 200112, [66] = 200112, [67] = -1, [68] = 200112, [72] = 255, [73] = 33,
        [74] = 200112, [75] = 64, [76] = 200112, [77] = 1, [78] = 1, [79] = 200112, [80] = 200112, [81] = -1,
        [82] = 200112, [83] = 200112, [84] = 200112, [85] = 4, [86] = 256, [87] = 200112, [88] = 200112,
        [89] = 200112, [90] = -1, [91] = -1, [93] = 16384, [94] = -1, [95] = 200112, [96] = 200112, [97] = -1,
        [101] = 255, [102] = -1, [103] = -1, [104] = -1, [105] = 1, [106] = -1, [107] = 64, [108] = -1, [109] = -1,
        [110] = -1, [111] = -1, [112] = -1, [113] = -1, [114] = -1, [115] = -1, [118] = 200112, [119] = 200112,
        [120] = 32, [122] = 8,
    };

    private static readonly ConcurrentDictionary<int, byte> _reportedSysconfNames = new();

    private static readonly ConcurrentDictionary<string, byte> _reportedSysctlNames = new(StringComparer.Ordinal);

    [SysAbiExport(Nid = "mkawd0NA9ts", ExportName = "sysconf", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Sysconf(CpuContext ctx)
    {
        var name = unchecked((int)ctx[CpuRegister.Rdi]);
        if (name == 27)
        {
            return PosixFailure(ctx, Enoent);
        }

        if (name is 2 or 5 or 26)
        {
            if (_reportedSysconfNames.TryAdd(name, 0))
            {
                Console.Error.WriteLine($"[LOADER][WARN] sysconf: name {name} depends on resource limits that are not emulated; returning EINVAL.");
            }

            return PosixFailure(ctx, Einval);
        }

        long? result = name switch
        {
            1 => 262144,
            3 => 128,
            47 => GuestPageSize,
            57 or 58 => Environment.ProcessorCount,
            121 => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / GuestPageSize,
            _ => SysconfConstants.TryGetValue(name, out var constant) ? constant : null,
        };

        return result is { } value ? ReturnPosix(ctx, value) : PosixFailure(ctx, Einval);
    }

    private static int SysctlCopyOut(CpuContext ctx, ReadOnlySpan<byte> value, ulong oldValue, ulong oldLength)
    {
        if (oldValue == 0)
        {
            return oldLength != 0 && !GuestWriteU64(ctx, oldLength, (ulong)value.Length) ? PosixFailure(ctx, Efault) : ReturnPosix(ctx, 0);
        }

        ulong capacity = 0;
        if (oldLength != 0 && !GuestReadU64(ctx, oldLength, out capacity)) return PosixFailure(ctx, Efault);
        var copied = (int)Math.Min(capacity, (ulong)value.Length);
        if ((copied != 0 && !GuestWrite(ctx, oldValue, value[..copied])) ||
            (oldLength != 0 && !GuestWriteU64(ctx, oldLength, (ulong)copied)))
        {
            return PosixFailure(ctx, Efault);
        }

        return copied < value.Length ? PosixFailure(ctx, Enomem) : ReturnPosix(ctx, 0);
    }

    private static byte[] KinfoProcRecord()
    {
        var record = new byte[KinfoProcSize];
        BitConverter.GetBytes(KinfoProcSize).CopyTo(record, 0);
        BitConverter.GetBytes(Environment.ProcessId).CopyTo(record, 72);
        BitConverter.GetBytes(1).CopyTo(record, 76);
        "eboot.bin"u8.CopyTo(record.AsSpan(447));
        return record;
    }

    private static bool MibEquals(ReadOnlySpan<int> name, int[] mib) => name.SequenceEqual(mib);

    [SysAbiExport(Nid = "DFmMT80xcNI", ExportName = "sysctl", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Sysctl(CpuContext ctx)
    {
        var nameAddress = ctx[CpuRegister.Rdi];
        var nameLength = unchecked((uint)ctx[CpuRegister.Rsi]);
        var oldValue = ctx[CpuRegister.Rdx];
        var oldLength = ctx[CpuRegister.Rcx];
        var newValue = ctx[CpuRegister.R8];
        var newLength = ctx[CpuRegister.R9];
        if (nameLength is < 2 or > 24) return PosixFailure(ctx, Einval);
        var raw = new byte[nameLength * 4];
        if (!GuestRead(ctx, nameAddress, raw)) return PosixFailure(ctx, Efault);
        var name = new int[nameLength];
        for (var index = 0; index < name.Length; index++) name[index] = BitConverter.ToInt32(raw, index * 4);
        return SysctlCore(ctx, name, oldValue, oldLength, newValue, newLength);
    }

    [SysAbiExport(Nid = "MhC53TKmjVA", ExportName = "sysctlbyname", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Sysctlbyname(CpuContext ctx)
    {
        if (!KernelMemoryCompatExports.TryReadNullTerminatedUtf8(ctx, ctx[CpuRegister.Rdi], MaximumSysctlName, out var requested))
        {
            return PosixFailure(ctx, Efault);
        }

        var mib = FindSysctlMib(requested);
        if (mib is null)
        {
            if (_reportedSysctlNames.TryAdd(requested, 0))
            {
                Console.Error.WriteLine($"[LOADER][WARN] sysctlbyname: '{requested}' is not supported; returning ENOENT.");
            }

            return PosixFailure(ctx, Enoent);
        }

        return SysctlCore(ctx, mib, ctx[CpuRegister.Rsi], ctx[CpuRegister.Rdx], ctx[CpuRegister.Rcx], ctx[CpuRegister.R8]);
    }

    private static int[]? FindSysctlMib(string requested) =>
        SysctlStrings.Where(entry => entry.Name == requested).Select(entry => entry.Mib)
            .Concat(SysctlIntegers.Where(entry => entry.Name == requested).Select(entry => entry.Mib))
            .Concat(SysctlComputed.Where(entry => entry.Name == requested).Select(entry => entry.Mib))
            .FirstOrDefault();

    private static int SysctlCore(CpuContext ctx, int[] name, ulong oldValue, ulong oldLength, ulong newValue, ulong newLength)
    {
        if (name.Length == 2 && name[0] == 0 && name[1] == 3)
        {
            if (newValue == 0 || newLength == 0) return PosixFailure(ctx, Enoent);
            if (newLength >= MaximumSysctlName) return PosixFailure(ctx, Enametoolong);
            var text = new byte[newLength];
            if (!GuestRead(ctx, newValue, text)) return PosixFailure(ctx, Efault);
            var requested = Encoding.ASCII.GetString(text).TrimEnd('\0');
            var mib = FindSysctlMib(requested);
            if (mib is null) return PosixFailure(ctx, Enoent);
            var bytes = new byte[mib.Length * 4];
            for (var index = 0; index < mib.Length; index++) BitConverter.GetBytes(mib[index]).CopyTo(bytes, index * 4);
            return SysctlCopyOut(ctx, bytes, oldValue, oldLength);
        }

        foreach (var entry in SysctlStrings)
        {
            if (!MibEquals(name, entry.Mib)) continue;
            return newValue != 0 ? PosixFailure(ctx, Eperm) : SysctlCopyOut(ctx, [.. Encoding.ASCII.GetBytes(entry.Value), 0], oldValue, oldLength);
        }

        foreach (var entry in SysctlIntegers)
        {
            if (!MibEquals(name, entry.Mib)) continue;
            return newValue != 0 ? PosixFailure(ctx, Eperm) : SysctlCopyOut(ctx, BitConverter.GetBytes(entry.Value), oldValue, oldLength);
        }

        if (name.Length == 2 && name[0] == 6 && name[1] is 7 or 3 or 5 or 12)
        {
            if (newValue != 0) return PosixFailure(ctx, Eperm);
            return name[1] switch
            {
                7 => SysctlCopyOut(ctx, BitConverter.GetBytes(GuestPageSize), oldValue, oldLength),
                3 => SysctlCopyOut(ctx, BitConverter.GetBytes(Environment.ProcessorCount), oldValue, oldLength),
                _ => SysctlCopyOut(ctx, BitConverter.GetBytes((ulong)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / GuestPageSize * GuestPageSize), oldValue, oldLength),
            };
        }

        if (name.Length >= 3 && name[0] == 1 && name[1] == 14 && name[2] == 1)
        {
            if (newValue != 0) return PosixFailure(ctx, Eperm);
            if (name.Length != 4) return PosixFailure(ctx, Einval);
            if (name[3] != Environment.ProcessId) return PosixFailure(ctx, Esrch);
            return SysctlCopyOut(ctx, KinfoProcRecord(), oldValue, oldLength);
        }

        var described = string.Join('.', name);
        if (_reportedSysctlNames.TryAdd(described, 0))
        {
            Console.Error.WriteLine($"[LOADER][WARN] sysctl: MIB {described} is not supported; returning ENOENT.");
        }

        return PosixFailure(ctx, Enoent);
    }
}
