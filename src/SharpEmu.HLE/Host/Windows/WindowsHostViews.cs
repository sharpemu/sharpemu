// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.GuestMemory;

namespace SharpEmu.HLE.Host.Windows;

internal sealed unsafe partial class WindowsHostViews : IHostViewMemory
{
    internal static bool FailAliasMapForTests;
    internal static bool FailProtectForTests;

    private const uint MEM_COMMIT = 0x1000;
    private const uint MEM_RESERVE = 0x2000;
    private const uint MEM_RELEASE = 0x8000;
    private const uint MEM_FREE = 0x10000;
    private const uint MEM_COALESCE_PLACEHOLDERS = 0x1;
    private const uint MEM_PRESERVE_PLACEHOLDER = 0x2;
    private const uint MEM_REPLACE_PLACEHOLDER = 0x4000;
    private const uint MEM_RESERVE_PLACEHOLDER = 0x40000;
    private const uint PAGE_NOACCESS = 0x01;
    private const uint PAGE_READONLY = 0x02;
    private const uint PAGE_READWRITE = 0x04;
    private const uint PAGE_EXECUTE = 0x10;
    private const uint PAGE_EXECUTE_READ = 0x20;
    private const uint PAGE_EXECUTE_READWRITE = 0x40;
    private const uint PAGE_EXECUTE_WRITECOPY = 0x80;
    private const uint SEC_COMMIT = 0x8000000;
    private const uint SEC_RESERVE = 0x4000000;
    private static readonly nint InvalidHandle = -1;

    // Windows moves pages in the background to put large ones together. For each page it goes through all views of the page's section,
    // under a lock that mapping and unmapping a view take. A title maps tens of thousands of views, so a backing has many sections.
    internal const ulong SectionBytes = 64UL << 20;

    public WindowsHostViews()
    {
        GetSystemInfo(out var info);
        PageSize = info.PageSize;
        Granularity = info.AllocationGranularity;
    }

    public ulong PageSize { get; }

    public ulong Granularity { get; }

    public bool TryCreateBacking(ulong size, out HostBackingObject? backing, out HostViewFailure failure) =>
        CreateBacking(size, false, out backing, out failure);

    public bool TryCreateDemandCommittedBacking(ulong size, out HostBackingObject? backing, out HostViewFailure failure) =>
        CreateBacking(size, true, out backing, out failure);

    private static bool CreateBacking(ulong size, bool demandCommitted, out HostBackingObject? backing, out HostViewFailure failure)
    {
        backing = null;
        failure = HostViewFailure.BackingUnavailable;
        if (size == 0)
        {
            return false;
        }

        // Keep the host alias above the guest mapping range.
        var requirements = new MemoryAddressRequirements
        {
            LowestStartingAddress = (void*)(WindowsGuestAddressReservation.DataStart + WindowsGuestAddressReservation.DataSize),
        };
        var parameter = new MemoryExtendedParameter { Type = 1, Pointer = &requirements };
        var process = GetCurrentProcess();
        var alias = (ulong)VirtualAlloc2(process, null, (nuint)size, MEM_RESERVE | MEM_RESERVE_PLACEHOLDER, PAGE_NOACCESS, &parameter, 1);
        if (alias == 0)
        {
            return false;
        }

        var created = new HostBackingObject(alias, size, ReleaseBackingObject)
        {
            Sections = new nint[(size - 1) / SectionBytes + 1],
            PartBytes = SectionBytes,
            DemandCommitted = demandCommitted,
        };
        for (ulong offset = 0; offset < size; offset += SectionBytes)
        {
            var part = (void*)(alias + offset);
            var bytes = created.BytesInPart(offset, size - offset);
            var last = offset + bytes == size;
            var section = CreateFileMappingW(InvalidHandle, null, PAGE_EXECUTE_READWRITE | (demandCommitted ? SEC_RESERVE : SEC_COMMIT),
                0, (uint)bytes, null);
            created.Sections[offset / SectionBytes] = section;
            if (section == 0 || (last && FailAliasMapForTests) ||
                (!last && !VirtualFree(part, (nuint)bytes, MEM_RELEASE | MEM_PRESERVE_PLACEHOLDER)) ||
                MapViewOfFile3(section, process, part, 0, (nuint)bytes, MEM_REPLACE_PLACEHOLDER, PAGE_READWRITE, null, 0) == null)
            {
                created.Dispose();
                return false;
            }
        }

        backing = created;
        failure = HostViewFailure.None;
        return true;
    }

    // Nothing decommits a backing's pages, so a range committed once stays committed. Committing it again costs time
    // that grows with its size, and a partial unmap maps the rest of a large view again, so the range is committed once.
    public bool CommitBacking(HostBackingObject backing, ulong offset, ulong size)
    {
        if (!backing.DemandCommitted)
            return true;
        if (offset >= backing.Size || size > backing.Size - offset)
            return false;
        if (size == 0)
            return true;
        lock (backing.Committed)
        {
            if (backing.Committed.Contains(offset, size))
                return true;
            backing.NativeCommits++;
            for (ulong done = 0; done < size;)
            {
                var bytes = backing.BytesInPart(offset + done, size - done);
                if (VirtualAlloc((void*)(backing.AliasBase + offset + done), (nuint)bytes, MEM_COMMIT, PAGE_READWRITE) == null)
                    return false;
                done += bytes;
            }

            backing.Committed.Add(offset, size);
            return true;
        }
    }

    public ulong ReserveHole(ulong address, ulong size)
    {
        if (!HostViewMemory.IsValidRange(address, size) || address % Granularity != 0)
        {
            return 0;
        }

        var ptr = VirtualAlloc2(GetCurrentProcess(), (void*)address, (nuint)size, MEM_RESERVE | MEM_RESERVE_PLACEHOLDER, PAGE_NOACCESS, null, 0);
        if (ptr == null)
        {
            ReservationDiagnostics.Record("native-reserve-failed", address, size, Granularity,
                error: Marshal.GetLastPInvokeError());
            return 0;
        }

        if ((ulong)ptr != address)
        {
            VirtualFree(ptr, 0, MEM_RELEASE);
            return 0;
        }

        return address;
    }

    public IReadOnlyList<HostAddressRange> ReserveFreeAddressRanges(ulong start, ulong end, ulong minimumSize)
    {
        var reserved = new List<HostAddressRange>();
        if (start >= end || minimumSize == 0)
        {
            return reserved;
        }

        var current = start;
        while (current < end)
        {
            if (VirtualQuery((void*)current, out var info, (nuint)sizeof(MemoryBasicInformation)) == 0)
            {
                break;
            }

            var regionEnd = Math.Min(end, info.BaseAddress + info.RegionSize);
            if (info.State == MEM_FREE)
            {
                var reserveStart = AlignUp(Math.Max(start, info.BaseAddress), Granularity);
                var reserveEnd = AlignDown(regionEnd, Granularity);
                if (reserveEnd > reserveStart && reserveEnd - reserveStart >= minimumSize)
                {
                    var size = reserveEnd - reserveStart;
                    if (ReserveHole(reserveStart, size) == reserveStart)
                    {
                        reserved.Add(new HostAddressRange(reserveStart, size));
                    }
                }
            }

            if (regionEnd <= current)
            {
                break;
            }
            current = regionEnd;
        }

        return reserved;
    }

    public bool SplitHole(ulong address, ulong size) =>
        VirtualFree((void*)address, (nuint)size, MEM_RELEASE | MEM_PRESERVE_PLACEHOLDER);

    public bool JoinHoles(ulong address, ulong size)
    {
        if (VirtualQuery((void*)address, out var region, (nuint)sizeof(MemoryBasicInformation)) != 0 &&
            region.BaseAddress == address && region.AllocationBase == address &&
            region.State == MEM_RESERVE && region.RegionSize == size)
            return true;
        return VirtualFree((void*)address, (nuint)size, MEM_RELEASE | MEM_COALESCE_PLACEHOLDERS);
    }

    public bool FreeHole(ulong address, ulong size) =>
        VirtualFree((void*)address, 0, MEM_RELEASE);

    public bool TryMapView(HostBackingObject backing, ulong address, ulong offset, ulong size, HostPageProtection protection, out HostViewFailure failure)
    {
        if (address == 0 || address % PageSize != 0)
        {
            failure = HostViewFailure.WrongHostAddress;
            return false;
        }

        lock (backing.Gate)
        {
            if (backing.IsDisposed)
            {
                failure = HostViewFailure.BackingUnavailable;
                return false;
            }

            if (!HostViewMemory.IsValidOffset(backing, offset, size, PageSize) || backing.BytesInPart(offset, size) != size)
            {
                failure = HostViewFailure.OffsetOutOfBounds;
                return false;
            }

            if (size > ulong.MaxValue - address)
            {
                failure = HostViewFailure.WrongHostAddress;
                return false;
            }

            // A view cannot map as no-access. Map writable, then apply the protection.
            var mapProtection = protection == HostPageProtection.NoAccess ? PAGE_READWRITE : GetNativeProtection(protection);
            var process = GetCurrentProcess();
            void* ptr;
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.HostViewNativeMap))
                ptr = MapViewOfFile3(backing.Sections[offset / SectionBytes], process, (void*)address, offset % SectionBytes, (nuint)size, MEM_REPLACE_PLACEHOLDER, mapProtection, null, 0);
            if (ptr == null)
            {
                failure = HostViewFailure.PlaceholderMapFailed;
                return false;
            }

            if ((ulong)ptr != address)
            {
                UnmapViewOfFile2(process, ptr, MEM_PRESERVE_PLACEHOLDER);
                failure = HostViewFailure.WrongHostAddress;
                return false;
            }

            // Commit through the writable alias even for read-only and executable guest views.
            if (!CommitBacking(backing, offset, size))
            {
                UnmapViewOfFile2(process, ptr, MEM_PRESERVE_PLACEHOLDER);
                failure = HostViewFailure.BackingUnavailable;
                return false;
            }

            if (protection == HostPageProtection.NoAccess)
            {
                bool protectedView;
                using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.HostViewProtection))
                    protectedView = !FailProtectForTests && VirtualProtect(ptr, (nuint)size, PAGE_NOACCESS, out _);
                if (!protectedView)
                {
                    UnmapViewOfFile2(process, ptr, MEM_PRESERVE_PLACEHOLDER);
                    failure = HostViewFailure.ProtectFailed;
                    return false;
                }
            }

            failure = HostViewFailure.None;
            return true;
        }
    }

    public bool UnmapView(ulong address, ulong size) =>
        UnmapViewOfFile2(GetCurrentProcess(), (void*)address, MEM_PRESERVE_PLACEHOLDER);

    public bool CommitPrivate(ulong address, ulong size, HostPageProtection protection)
    {
        var ptr = VirtualAlloc2(GetCurrentProcess(), (void*)address, (nuint)size, MEM_RESERVE | MEM_COMMIT | MEM_REPLACE_PLACEHOLDER, GetNativeProtection(protection), null, 0);
        if (ptr == null)
        {
            return false;
        }

        if ((ulong)ptr != address)
        {
            VirtualFree(ptr, 0, MEM_RELEASE);
            return false;
        }

        return true;
    }

    public bool ReleasePrivate(ulong address, ulong size) =>
        VirtualFree((void*)address, (nuint)size, MEM_RELEASE | MEM_PRESERVE_PLACEHOLDER);

    public bool ChangeAccess(ulong address, ulong size, HostPageProtection protection) =>
        VirtualProtect((void*)address, (nuint)size, GetNativeProtection(protection), out _);

    public IReadOnlyList<HostPageAccess> QueryAccess(ulong address, ulong size) =>
        HostViewMemory.CollectAccess(address, size, static current =>
        {
            if (VirtualQuery((void*)current, out var info, (nuint)sizeof(MemoryBasicInformation)) == 0)
            {
                return (false, default);
            }

            return (true, new HostMemory.BasicInfo
            {
                BaseAddress = info.BaseAddress,
                RegionSize = info.RegionSize,
                State = info.State,
                Protect = info.Protect,
            });
        });

    public bool FreeOwnedRange(ulong address, ulong size)
    {
        var end = address + size;
        var current = address;
        while (current < end)
        {
            if (VirtualQuery((void*)current, out var info, (nuint)sizeof(MemoryBasicInformation)) == 0)
            {
                return false;
            }

            if (info.State == MEM_COMMIT)
            {
                if (!VirtualFree((void*)info.BaseAddress, (nuint)info.RegionSize, MEM_RELEASE | MEM_PRESERVE_PLACEHOLDER))
                {
                    return false;
                }

                continue;
            }

            if (info.State == MEM_RESERVE && !VirtualFree((void*)info.AllocationBase, 0, MEM_RELEASE))
            {
                return false;
            }

            current = info.BaseAddress + info.RegionSize;
        }

        return true;
    }

    private static ulong AlignUp(ulong value, ulong alignment)
    {
        var remainder = value % alignment;
        return remainder == 0 ? value : value + (alignment - remainder);
    }

    private static ulong AlignDown(ulong value, ulong alignment) => value - value % alignment;

    public bool TryQueryResident(ulong address, Span<bool> resident)
    {
        const int MaximumPages = 4096;
        if (resident.Length > MaximumPages) return false;
        var entries = stackalloc WorkingSetExEntry[resident.Length];
        for (var index = 0; index < resident.Length; index++)
        {
            entries[index] = new WorkingSetExEntry { Address = address + (ulong)index * PageSize };
        }

        if (!QueryWorkingSetEx(GetCurrentProcess(), entries, (uint)(resident.Length * sizeof(WorkingSetExEntry)))) return false;
        for (var index = 0; index < resident.Length; index++)
        {
            resident[index] = (entries[index].Attributes & 1) != 0;
        }

        return true;
    }

    public bool ReleaseFromWorkingSet(ulong address, ulong size)
    {
        const int ERROR_NOT_LOCKED = 158;
        return VirtualUnlock((void*)address, (nuint)size) || Marshal.GetLastPInvokeError() == ERROR_NOT_LOCKED;
    }

    private static void ReleaseBackingObject(HostBackingObject backing)
    {
        for (var index = 0; index < backing.Sections.Length; index++)
        {
            // Only a creation that failed leaves a part without a view. One without a section is still reserved together with all behind it.
            var part = (void*)(backing.AliasBase + (ulong)index * SectionBytes);
            var section = backing.Sections[index];
            if (section == 0 || !UnmapViewOfFile(part)) VirtualFree(part, 0, MEM_RELEASE);
            if (section == 0) break;
            CloseHandle(section);
        }
    }

    private static uint GetNativeProtection(HostPageProtection protection) => protection switch
    {
        HostPageProtection.NoAccess => PAGE_NOACCESS,
        HostPageProtection.ReadOnly => PAGE_READONLY,
        HostPageProtection.ReadWrite => PAGE_READWRITE,
        HostPageProtection.Execute => PAGE_EXECUTE,
        HostPageProtection.ReadExecute => PAGE_EXECUTE_READ,
        HostPageProtection.ReadWriteExecute => PAGE_EXECUTE_READWRITE,
        HostPageProtection.ExecuteWriteCopy => PAGE_EXECUTE_WRITECOPY,
        _ => throw new ArgumentOutOfRangeException(nameof(protection), protection, null),
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemInfo
    {
        public ushort ProcessorArchitecture;
        public ushort Reserved;
        public uint PageSize;
        public void* MinimumApplicationAddress;
        public void* MaximumApplicationAddress;
        public nuint ActiveProcessorMask;
        public uint NumberOfProcessors;
        public uint ProcessorType;
        public uint AllocationGranularity;
        public ushort ProcessorLevel;
        public ushort ProcessorRevision;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public ulong BaseAddress;
        public ulong AllocationBase;
        public uint AllocationProtect;
        public uint Alignment1;
        public ulong RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
        public uint Alignment2;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nuint VirtualQuery(void* address, out MemoryBasicInformation info, nuint length);

    [LibraryImport("kernelbase.dll", SetLastError = true)]
    private static partial void* VirtualAlloc2(void* process, void* baseAddress, nuint size, uint allocationType, uint pageProtection, void* extendedParameters, uint parameterCount);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial void* VirtualAlloc(void* address, nuint size, uint allocationType, uint protection);

    [LibraryImport("kernelbase.dll", SetLastError = true)]
    private static partial void* MapViewOfFile3(nint fileMapping, void* process, void* baseAddress, ulong offset, nuint viewSize, uint allocationType, uint pageProtection, void* extendedParameters, uint parameterCount);

    [LibraryImport("kernelbase.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnmapViewOfFile2(void* process, void* baseAddress, uint unmapFlags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateFileMappingW(nint file, void* attributes, uint protect, uint maximumSizeHigh, uint maximumSizeLow, ushort* name);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryAddressRequirements
    {
        public void* LowestStartingAddress;
        public void* HighestEndingAddress;
        public nuint Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryExtendedParameter
    {
        public ulong Type;
        public void* Pointer;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnmapViewOfFile(void* baseAddress);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualFree(void* address, nuint size, uint freeType);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualProtect(void* address, nuint size, uint newProtect, out uint oldProtect);

    [LibraryImport("kernel32.dll")]
    private static partial void GetSystemInfo(out SystemInfo info);

    [LibraryImport("kernel32.dll", EntryPoint = "K32QueryWorkingSetEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryWorkingSetEx(void* process, WorkingSetExEntry* entries, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualUnlock(void* address, nuint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct WorkingSetExEntry
    {
        public ulong Address;
        public ulong Attributes;
    }

    [LibraryImport("kernel32.dll")]
    private static partial void* GetCurrentProcess();
}
