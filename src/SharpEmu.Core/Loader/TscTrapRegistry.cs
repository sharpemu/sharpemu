// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Frozen;
using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;

namespace SharpEmu.Core.Loader;

/// <summary>
/// Emulates the RDTSC and RDTSCP instructions the red-zone patcher overwrote in place with UD2 because no
/// relocation span could cover them. The exception handlers ask <see cref="TryEmulate"/> before treating a UD2
/// as a guest fault.
/// </summary>
internal static unsafe class TscTrapRegistry
{
    private const long SummaryIntervalMilliseconds = 10_000;
    private const int SummaryTopSites = 5;

    private sealed class Site(TscTrapSite trap)
    {
        public readonly TscTrapSite Trap = trap;
        public long Hits;
        public int Announced;
    }

    private static readonly object RegistrationLock = new();
    private static FrozenDictionary<ulong, Site> _sites = FrozenDictionary<ulong, Site>.Empty;
    private static long _totalHits;
    private static long _summarizedHits;
    private static long _nextSummaryTick;
    private static nint _rdtscpReader;

    internal static int SiteCount => _sites.Count;

    internal static long TotalHits => Interlocked.Read(ref _totalHits);

    internal static long HitsAt(ulong address) =>
        _sites.TryGetValue(address, out var site) ? Interlocked.Read(ref site.Hits) : 0;

    internal static bool IsTrapped(ulong address) => _sites.ContainsKey(address);

    /// <summary>Adds the sites of one loaded module; a site registered again starts new counters.</summary>
    internal static void Register(IEnumerable<TscTrapSite> traps)
    {
        lock (RegistrationLock)
        {
            var merged = new Dictionary<ulong, Site>(_sites);
            foreach (var trap in traps)
            {
                merged[trap.Address] = new Site(trap);
            }

            _sites = merged.ToFrozenDictionary();
        }
    }

    internal static void Clear()
    {
        lock (RegistrationLock)
        {
            _sites = FrozenDictionary<ulong, Site>.Empty;
            Interlocked.Exchange(ref _totalHits, 0);
            Interlocked.Exchange(ref _summarizedHits, 0);
        }
    }

    /// <summary>
    /// Computes the register state after the trapped read at <paramref name="rip"/>: EAX and EDX hold the scaled
    /// counter, RCX the TSC_AUX of an RDTSCP, and execution resumes after the original instruction.
    /// </summary>
    internal static bool TryEmulate(
        ulong rip, out ulong rax, out ulong rcx, out ulong rdx, out bool writesRcx, out ulong nextRip)
    {
        rax = rcx = rdx = nextRip = 0;
        writesRcx = false;
        if (!_sites.TryGetValue(rip, out var site))
        {
            return false;
        }

        ulong counter;
        if (site.Trap.IsRdtscp)
        {
            if (!TryReadHostRdtscp(out counter, out var aux))
            {
                return false;
            }

            rcx = aux;
            writesRcx = true;
        }
        else if (!KernelRuntimeCompatExports.TryReadHostTsc(out counter))
        {
            return false;
        }

        var scaled = KernelRuntimeCompatExports.ScaleTsc(counter, RdtscRewrite.Multiplier);
        rax = (uint)scaled;
        rdx = scaled >> 32;
        nextRip = rip + (ulong)site.Trap.Length;
        RecordHit(site);
        return true;
    }

    private static bool TryReadHostRdtscp(out ulong counter, out uint aux)
    {
        counter = 0;
        aux = 0;
        var reader = _rdtscpReader;
        if (reader == 0)
        {
            reader = CreateRdtscpReader();
            if (reader == 0)
            {
                return false;
            }
        }

        uint auxiliary;
        counter = ((delegate* unmanaged<uint*, ulong>)reader)(&auxiliary);
        aux = auxiliary;
        return true;
    }

    // ulong ReadRdtscp(uint* aux): the pointer arrives in RCX on Windows and in RDI elsewhere.
    private static nint CreateRdtscpReader()
    {
        var block = (nint)HostMemory.Alloc(null, 0x1000, HostMemory.MEM_RESERVE | HostMemory.MEM_COMMIT,
            HostMemory.PAGE_EXECUTE_READWRITE);
        if (block == 0)
        {
            return 0;
        }

        byte[] stub =
        [
            0x49, 0x89, OperatingSystem.IsWindows() ? (byte)0xC8 : (byte)0xF8, // mov r8, rcx|rdi
            0x0F, 0x01, 0xF9,                                                  // rdtscp
            0x41, 0x89, 0x08,                                                  // mov [r8], ecx
            0x48, 0xC1, 0xE2, 0x20,                                            // shl rdx, 32
            0x48, 0x09, 0xD0,                                                  // or rax, rdx
            0xC3,
        ];
        Marshal.Copy(stub, 0, block, stub.Length);
        var previous = Interlocked.CompareExchange(ref _rdtscpReader, block, 0);
        if (previous != 0)
        {
            HostMemory.Free((void*)block, 0, HostMemory.MEM_RELEASE);
            return previous;
        }

        return block;
    }

    private static void RecordHit(Site site)
    {
        Interlocked.Increment(ref site.Hits);
        var total = Interlocked.Increment(ref _totalHits);
        if (Interlocked.Exchange(ref site.Announced, 1) == 0)
        {
            Console.Error.WriteLine(
                $"[LOADER] Guest TSC trap: first {(site.Trap.IsRdtscp ? "RDTSCP" : "RDTSC")} at 0x{site.Trap.Address:X16}; " +
                "the read is emulated on each execution.");
        }

        var now = Environment.TickCount64;
        var due = Interlocked.Read(ref _nextSummaryTick);
        if (now < due || Interlocked.CompareExchange(ref _nextSummaryTick, now + SummaryIntervalMilliseconds, due) != due)
        {
            return;
        }

        if (Interlocked.Exchange(ref _summarizedHits, total) == total)
        {
            return;
        }

        var top = _sites.Values
            .OrderByDescending(static candidate => Interlocked.Read(ref candidate.Hits))
            .Take(SummaryTopSites)
            .Select(static candidate => $"0x{candidate.Trap.Address:X16}={candidate.Hits}");
        Console.Error.WriteLine($"[LOADER] Guest TSC trap hits: total={total} top: {string.Join(' ', top)}");
    }
}
