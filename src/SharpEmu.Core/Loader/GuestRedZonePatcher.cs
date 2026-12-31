// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Iced.Intel;
using SharpEmu.Core.Memory;
using SharpEmu.HLE;

namespace SharpEmu.Core.Loader;

// Protect the guest red zone from host exception writes on Windows.
internal static partial class GuestRedZonePatcher
{
    private const int GuestRedZoneBytes = 128;
    private const int MinimumJumpBytes = 5;
    private const int ShortJumpBytes = 2;
    private const int MaximumGroupedBytes = 128;
    private const ulong FunctionAlignment = 16;
    private const ulong PageSize = 0x1000;
    private const ulong AllocationAlignment = 0x10000;
    private const ulong MaximumRelativeJumpDistance = 0x7FFF_FFFF;
    private const int MaximumJumpTableEntries = 4096;
    // The first bytes of a function can look like one or two entries ('mov eax, -1', 'mov rax, 0x7FFFFFFFFFFFFFFF').
    private const int MinimumJumpTableEntries = 3;
    private const int MaximumJumpTableSetupInstructions = 6;
    private const int MaximumJumpTableSliceInstructions = 32;
    private const ulong LargeExecutableBytes = 32UL << 20;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(2);

    private sealed class Progress(string hostName, string phase, int total)
    {
        private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();
        private long _lastReport = System.Diagnostics.Stopwatch.GetTimestamp();

        public void Report(int done)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var last = Volatile.Read(ref _lastReport);
            if (System.Diagnostics.Stopwatch.GetElapsedTime(last, now) < ProgressInterval ||
                Interlocked.CompareExchange(ref _lastReport, now, last) != last)
            {
                return;
            }

            Console.Error.WriteLine(
                $"[LOADER] {hostName} red-zone {phase}: {done}/{total} ({(total == 0 ? 100 : done * 100L / total)}%) " +
                $"after {System.Diagnostics.Stopwatch.GetElapsedTime(_started, now).TotalSeconds:F0} s");
        }
    }

    private static ulong ExecutableBytes(IReadOnlyList<ProgramHeader> programHeaders)
    {
        var bytes = 0UL;
        foreach (var header in programHeaders)
        {
            if (header.HeaderType == ProgramHeaderType.Load && (header.Flags & ProgramHeaderFlags.Execute) != 0)
            {
                bytes += header.FileSize;
            }
        }

        return bytes;
    }

    internal enum SpanRefusal
    {
        None,
        ControlFlow,
        BranchTargetAfter,
        StackAfter,
        TooShort,
        IndirectBranch,
    }

    public static PatchResult Patch(
        IVirtualMemory memory,
        PhysicalVirtualMemory physicalMemory,
        IReadOnlyList<ProgramHeader> programHeaders,
        ulong imageBase,
        ulong imageSize,
        ReadOnlySpan<byte> imageData = default,
        IReadOnlyList<string>? appliedPatchIds = null,
        string? cacheDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(physicalMemory);
        ArgumentNullException.ThrowIfNull(programHeaders);

        if ((!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return default;
        }

        var protectRedZone = OperatingSystem.IsWindows() &&
            !string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_DISABLE_RED_ZONE_PATCH"), "1", StringComparison.Ordinal);
        var rewriteInstructions = ShaInstructionRewrite.IsRequired || Sse4aRewrite.IsRequired || CacheLineRewrite.IsRequired || RdtscRewrite.IsRequired;
        if (!protectRedZone && !rewriteInstructions)
        {
            return default;
        }

        var hostName = OperatingSystem.IsWindows() ? "Windows" : "Linux";
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var executableBytes = ExecutableBytes(programHeaders);
        var large = executableBytes >= LargeExecutableBytes;
        var cachePath = imageData.IsEmpty ? null : PatchCachePath(imageData, appliedPatchIds, protectRedZone, cacheDirectory);
        List<PatchSite> sites = [];
        List<TscTrapSite> trapSites = [];
        var scan = default(PatchResult);
        var cached = cachePath is not null && TryReadPatchCache(cachePath, memory, programHeaders, imageBase, imageSize, out sites, out trapSites, out scan);
        if (!cached)
        {
            if (!TryDecodeFunctionStarts(memory, programHeaders, imageBase, out var functionStarts))
            {
                Console.Error.WriteLine($"[LOADER][WARN] {hostName} red-zone patch skipped: no usable .eh_frame_hdr table.");
                return default;
            }

            if (large)
            {
                Console.Error.WriteLine(
                    $"[LOADER] {hostName} red-zone patch: scanning {functionStarts.Length} functions in {executableBytes >> 20} MB of code; " +
                    "a large executable takes a while before the game window opens.");
            }

            sites = CollectPatchSites(
                memory, programHeaders, imageBase, functionStarts, protectRedZone, rewriteInstructions, out scan,
                out trapSites, large ? new Progress(hostName, "scan", functionStarts.Length) : null);
            if (cachePath is not null)
                WritePatchCache(cachePath, imageBase, sites, trapSites, scan);
        }
        var cacheStatus = cachePath is null ? "off" : cached ? "hit" : "miss";
        // A read that no relocation span covers traps in place and is emulated when it faults.
        var trapped = ApplyTscTraps(memory, trapSites);
        if (sites.Count == 0)
        {
            Console.Error.WriteLine(
                $"[LOADER] {hostName} red-zone scan: functions={scan.Functions} red_zone={scan.RedZoneFunctions} " +
                $"sites=0 unrelocatable={scan.UnrelocatableSites} cache={cacheStatus}.");
            LogTscRewrite(hostName, 0, trapped, scan.TscCandidates);
            return scan with { TscTrapped = trapped };
        }

        var requiredBytes = PageSize;
        foreach (var site in sites)
        {
            // Reserve relocation expansion, stack guards, and alignment for each span.
            var relocatedInstructionCount = site.Instructions.Count + (site.TerminalBranch.HasValue ? 1 : 0);
            requiredBytes = checked(requiredBytes + 32UL + (ulong)relocatedInstructionCount * 32UL);
        }
        requiredBytes = AlignUp(checked(requiredBytes +
            (ulong)scan.ShaInstructionCount * ShaInstructionRewrite.MaximumExpansionBytes +
            (ulong)scan.Sse4aCandidates * Sse4aRewrite.MaximumExpansionBytes +
            (ulong)scan.CacheLineCandidates * CacheLineRewrite.MaximumExpansionBytes +
            (ulong)scan.TscInstructionCount * RdtscRewrite.MaximumExpansionBytes), PageSize);
        if (!TryAllocateTrampolines(
                physicalMemory,
                imageBase,
                imageSize,
                requiredBytes,
                sites,
                out var trampolineBase))
        {
            Console.Error.WriteLine(
                $"[LOADER][WARN] {hostName} red-zone patch skipped: no nearby trampoline range for {sites.Count} sites.");
            return scan with { FailedSites = sites.Count, TscTrapped = trapped };
        }

        var trampolineCursor = trampolineBase;
        var trampolineEnd = trampolineBase + requiredBytes;
        var patched = 0;
        var failed = 0;
        var sse4aRewrites = 0;
        var cacheLineRewrites = 0;
        var tscRewrites = 0;
        var previousEnd = 0UL;
        var patchProgress = large ? new Progress(hostName, "patch", sites.Count) : null;
        var relays = PlaceRelays(sites);
        // A relay lies in bytes that the patch of a longer site frees, so those come first.
        foreach (var site in sites.OrderBy(static site => site.ByteLength < MinimumJumpBytes))
        {
            patchProgress?.Report(patched + failed);
            // Sites are produced in increasing address order. Patching two that
            // overlap would write one jump over another and send the trampoline
            // into whatever follows, so refuse rather than corrupt guest code.
            if (site.ByteLength >= MinimumJumpBytes && site.Address < previousEnd)
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARN] {hostName} red-zone site 0x{site.Address:X16} overlaps the previous one " +
                    $"ending at 0x{previousEnd:X16}; left unpatched.");
                failed++;
                continue;
            }

            if (!TryPatchSite(
                    memory, site, relays.GetValueOrDefault(site.Address), ref trampolineCursor, trampolineEnd, rewriteInstructions))
            {
                failed++;
                continue;
            }

            previousEnd = site.Address + (ulong)site.ByteLength;
            patched++;
            sse4aRewrites += site.Instructions.Count(static instruction =>
                Sse4aRewrite.IsRequired && Sse4aRewrite.CanRewrite(instruction));
            cacheLineRewrites += site.Instructions.Count(static instruction =>
                CacheLineRewrite.IsRequired && CacheLineRewrite.CanRewrite(instruction));
            tscRewrites += site.Instructions.Count(static instruction =>
                RdtscRewrite.IsRequired && RdtscRewrite.CanRewrite(instruction));
        }

        var result = scan with
        {
            CandidateSites = sites.Count,
            PatchedSites = patched,
            FailedSites = failed,
            UnrelocatableSites = scan.UnrelocatableSites,
            ControlFlowRefusals = scan.ControlFlowRefusals,
            BranchTargetRefusals = scan.BranchTargetRefusals,
            StackRefusals = scan.StackRefusals,
            TooShortRefusals = scan.TooShortRefusals,
            IndirectBranchRefusals = scan.IndirectBranchRefusals,
            TrampolineBytes = trampolineCursor - trampolineBase,
            Sse4aRewrites = sse4aRewrites,
            CacheLineRewrites = cacheLineRewrites,
            TscRewrites = tscRewrites,
            TscTrapped = trapped,
        };
        Console.Error.WriteLine(
            $"[LOADER] {hostName} red-zone patch: functions={result.Functions} red_zone={result.RedZoneFunctions} " +
            $"sites={result.PatchedSites}/{result.CandidateSites} failed={result.FailedSites} " +
            $"unrelocatable={result.UnrelocatableSites} " +
            $"(control_flow={result.ControlFlowRefusals} branch_target_after={result.BranchTargetRefusals} " +
            $"stack_after={result.StackRefusals} too_short={result.TooShortRefusals} " +
            $"indirect_branch={result.IndirectBranchRefusals}) " +
            $"sha_rewrites={result.ShaInstructionCount} " +
            $"trampolines=0x{trampolineBase:X16}+0x{result.TrampolineBytes:X} " +
            $"cache={cacheStatus} ms={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1}.");
        if (Sse4aRewrite.IsRequired)
        {
            Console.Error.WriteLine(
                $"[LOADER] {hostName} SSE4a EXTRQ/INSERTQ rewrite: patched={sse4aRewrites} candidates={result.Sse4aCandidates}.");
        }

        if (CacheLineRewrite.IsRequired && result.CacheLineCandidates != 0)
        {
            Console.Error.WriteLine(
                $"[LOADER] {hostName} CLZERO/CLWB rewrite: patched={cacheLineRewrites} candidates={result.CacheLineCandidates}.");
        }

        LogTscRewrite(hostName, tscRewrites, trapped, result.TscCandidates);

        return result;
    }

    private static List<PatchSite> CollectPatchSites(
        IVirtualMemory memory,
        IReadOnlyList<ProgramHeader> programHeaders,
        ulong imageBase,
        IReadOnlyList<ulong> functionStarts,
        bool protectRedZone,
        bool rewriteInstructions,
        out PatchResult result,
        out List<TscTrapSite> trapSites,
        Progress? progress = null)
    {
        var sites = new List<PatchSite>();
        trapSites = [];
        var trapped = trapSites;
        var scannedFunctions = 0;
        var unrelocatableSites = 0;
        var refusalCounts = new int[6];
        var refused = new List<(Instruction Instruction, SpanRefusal Refusal, bool TakesRelay)>();
        var shaInstructionCount = 0;
        var sse4aCandidates = 0;
        var cacheLineCandidates = 0;
        var tscInstructionCount = 0;
        var scans = new List<FunctionScan>();

        foreach (var header in programHeaders)
        {
            if (header.HeaderType != ProgramHeaderType.Load ||
                (header.Flags & ProgramHeaderFlags.Execute) == 0 ||
                header.FileSize == 0 ||
                header.FileSize > int.MaxValue)
            {
                continue;
            }

            var segmentStart = imageBase + header.VirtualAddress;
            var segmentEnd = segmentStart + header.FileSize;
            var segmentFunctions = functionStarts
                .Where(address => address >= segmentStart && address < segmentEnd)
                .Distinct()
                .Order()
                .ToArray();
            if (segmentFunctions.Length == 0)
            {
                continue;
            }

            var segmentBytes = GC.AllocateUninitializedArray<byte>((int)header.FileSize);
            if (!memory.TryRead(segmentStart, segmentBytes))
            {
                continue;
            }

            segmentFunctions = AddFunctionStarts(segmentBytes, segmentStart, segmentEnd, segmentFunctions, protectRedZone);
            Parallel.For(0, segmentFunctions.Length, static () => new FunctionScan(), (functionIndex, _, scan) =>
            {
                progress?.Report(Interlocked.Increment(ref scannedFunctions));
                var functionStart = segmentFunctions[functionIndex];
                var functionEnd = functionIndex + 1 < segmentFunctions.Length
                    ? segmentFunctions[functionIndex + 1]
                    : segmentEnd;
                if (functionEnd <= functionStart || functionEnd - functionStart > int.MaxValue)
                {
                    return scan;
                }

                var decoded = DecodeFunction(segmentBytes, segmentStart, functionStart, functionEnd, scan.Decoded);
                if (decoded.Count == 0)
                {
                    return scan;
                }

                scan.Functions++;
                scan.Instructions += decoded.Count;
                CollectBranchTargets(decoded, scan.BranchTargets);
                var usesRedZone = protectRedZone &&
                    (decoded.Any(static entry => UsesRedZone(entry.Instruction)) ||
                     (decoded.Any(static entry => entry.Instruction.MemoryBase == Register.RBP &&
                         unchecked((long)entry.Instruction.MemoryDisplacement64) < 0) &&
                      GuestStackFrameAnalysis.UsesFrameRedZone(decoded.Select(static entry => entry.Instruction).ToArray(), () =>
                      {
                          var ownTargets = new HashSet<ulong>();
                          CollectBranchTargets(decoded, ownTargets);
                          TryCollectJumpTableTargets(
                              memory, programHeaders, imageBase, decoded, functionStart, functionEnd, ownTargets, out var jumpTargets);
                          return jumpTargets;
                      })));
                if (RdtscRewrite.IsRequired)
                {
                    scan.TscReads += decoded.Count(static entry => RdtscRewrite.CanRewrite(entry.Instruction));
                }

                if (usesRedZone || (rewriteInstructions && decoded.Any(static entry => CanRewriteInstruction(entry.Instruction))))
                {
                    scan.Candidates.Add((functionStart, functionEnd, [.. decoded], usesRedZone));
                }

                return scan;
            }, scan => { lock (scans) scans.Add(scan); });
        }

        // Collect incoming branches from all functions and segments before replacing bytes. Only those into a candidate matter.
        var candidates = scans.SelectMany(static scan => scan.Candidates).OrderBy(static candidate => candidate.Start).ToArray();
        var candidateStarts = Array.ConvertAll(candidates, static candidate => candidate.Start);
        var branchTargets = scans.AsParallel().SelectMany(static scan => scan.BranchTargets).Where(target =>
        {
            var index = Array.BinarySearch(candidateStarts, target);
            return index >= 0 || (index != -1 && target < candidates[~index - 1].End);
        }).ToHashSet();
        foreach (var (functionStart, functionEnd, decoded, usesRedZone) in candidates)
        {
            var canBorrowFollowingInstructions = TryCollectJumpTableTargets(
                memory,
                programHeaders,
                imageBase,
                decoded,
                functionStart,
                functionEnd,
                branchTargets,
                out var jumpTargets);
            if (canBorrowFollowingInstructions && jumpTargets is not null)
            {
                foreach (var targets in jumpTargets.Values)
                {
                    branchTargets.UnionWith(targets);
                }
            }

            sse4aCandidates += decoded.Count(static entry =>
                Sse4aRewrite.IsRequired && Sse4aRewrite.CanRewrite(entry.Instruction));
            cacheLineCandidates += decoded.Count(static entry =>
                CacheLineRewrite.IsRequired && CacheLineRewrite.CanRewrite(entry.Instruction));
            // An unresolved indirect jump can enter the middle of a span.
            var groupInstructions = canBorrowFollowingInstructions;
            var lastSiteEnd = 0UL;
            for (var instructionIndex = 0; instructionIndex < decoded.Count; instructionIndex++)
            {
                var instruction = decoded[instructionIndex].Instruction;
                var isRewriteSite = rewriteInstructions && CanRewriteInstruction(instruction);
                if (!isRewriteSite &&
                    (!usesRedZone || !IsFaultableGuestMemoryInstruction(instruction)))
                {
                    continue;
                }

                var forward = TryBuildPatchSpan(
                    decoded,
                    instructionIndex,
                    branchTargets,
                    canBorrowFollowingInstructions,
                    groupInstructions,
                    out var span,
                    out var refusal);
                var backward = !forward && canBorrowFollowingInstructions &&
                    TryBuildEnclosingPatchSpan(decoded, instructionIndex, branchTargets, out span);
                if (!forward && !backward)
                {
                    refused.Add((instruction, refusal, !isRewriteSite));
                    continue;
                }

                // A backward span must not replace bytes already covered by an earlier jump.
                if (span.Address < lastSiteEnd)
                {
                    refused.Add((instruction, SpanRefusal.TooShort, !isRewriteSite));
                    continue;
                }

                sites.Add(span);
                lastSiteEnd = span.Address + (ulong)span.ByteLength;
                // A backward span can start before instructions that earlier iterations refused, and relocates them too.
                while (refused.Count != 0 && refused[^1].Instruction.IP >= span.Address)
                {
                    refused.RemoveAt(refused.Count - 1);
                }

                if (rewriteInstructions)
                {
                    shaInstructionCount += span.Instructions.Count(static instruction =>
                        ShaInstructionRewrite.IsRequired && ShaInstructionRewrite.CanRewrite(instruction));
                    tscInstructionCount += span.Instructions.Count(static instruction =>
                        RdtscRewrite.IsRequired && RdtscRewrite.CanRewrite(instruction));
                }
                if (!backward)
                {
                    instructionIndex += span.Instructions.Count - 1;
                }
            }
        }

        sites.AddRange(refused.Where(static entry => entry.TakesRelay && entry.Instruction.Length is >= ShortJumpBytes and < MinimumJumpBytes)
            .Select(static entry => new PatchSite(entry.Instruction.IP, entry.Instruction.Length, [entry.Instruction], 0, 1)));
        sites.Sort(static (left, right) => left.Address.CompareTo(right.Address));
        var relays = PlaceRelays(sites);
        sites.RemoveAll(site => site.ByteLength < MinimumJumpBytes && !relays.ContainsKey(site.Address));
        foreach (var (instruction, refusal, _) in refused.Where(entry => !relays.ContainsKey(entry.Instruction.IP)))
        {
            // Stays where it is, without protection; the log line counts it.
            TrapUncoveredTscRead(trapped, instruction);
            unrelocatableSites++;
            refusalCounts[(int)refusal]++;
        }

        result = new PatchResult
        {
            Functions = scans.Sum(static scan => scan.Functions),
            RedZoneFunctions = candidates.Count(static candidate => candidate.UsesRedZone),
            Instructions = scans.Sum(static scan => scan.Instructions),
            CandidateSites = sites.Count,
            UnrelocatableSites = unrelocatableSites,
            ControlFlowRefusals = refusalCounts[(int)SpanRefusal.ControlFlow],
            BranchTargetRefusals = refusalCounts[(int)SpanRefusal.BranchTargetAfter],
            StackRefusals = refusalCounts[(int)SpanRefusal.StackAfter],
            TooShortRefusals = refusalCounts[(int)SpanRefusal.TooShort],
            IndirectBranchRefusals = refusalCounts[(int)SpanRefusal.IndirectBranch],
            ShaInstructionCount = shaInstructionCount,
            Sse4aCandidates = sse4aCandidates,
            CacheLineCandidates = cacheLineCandidates,
            TscCandidates = scans.Sum(static scan => scan.TscReads),
            TscInstructionCount = tscInstructionCount,
        };
        return sites;
    }

    // An access too short for the jump, between instructions that have to stay, takes a two-byte jump to a relay: a full
    // jump in bytes that the patch of a site nearby leaves unused. The sites are in address order; the result maps the
    // address of each short one to its relay, unless none is in reach.
    private static Dictionary<ulong, ulong> PlaceRelays(IReadOnlyList<PatchSite> sites)
    {
        var relays = new Dictionary<ulong, ulong>();
        var free = sites.Select(static site => site.Address + MinimumJumpBytes).ToArray();
        for (var index = 0; index < free.Length; index++)
        {
            if (sites[index].ByteLength >= MinimumJumpBytes)
            {
                continue;
            }

            var origin = sites[index].Address + ShortJumpBytes;
            var lowest = origin + unchecked((ulong)sbyte.MinValue);
            var owner = index;
            while (owner > 0 && sites[owner - 1].Address + (ulong)sites[owner - 1].ByteLength > lowest)
            {
                owner--;
            }

            for (; owner < free.Length && free[owner] <= origin + (ulong)sbyte.MaxValue; owner++)
            {
                var relay = Math.Max(free[owner], lowest);
                if (relay + MinimumJumpBytes <= sites[owner].Address + (ulong)sites[owner].ByteLength)
                {
                    free[owner] = relay + MinimumJumpBytes;
                    relays.Add(sites[index].Address, relay);
                    break;
                }
            }
        }

        return relays;
    }

    // What a thread finds in the functions that it scans: those that may get patches, and where the branches of all of them lead.
    private sealed class FunctionScan
    {
        public readonly List<DecodedInstruction> Decoded = [];
        public int Functions, Instructions, TscReads;
        public readonly List<(ulong Start, ulong End, List<DecodedInstruction> Instructions, bool UsesRedZone)> Candidates = [];
        public readonly List<ulong> BranchTargets = [];
    }

    // .eh_frame_hdr lists only the functions that have unwind entries, so the span between two entries can hold many
    // functions: one red-zone leaf among them sends every access of its neighbours to a trampoline, and one unresolved
    // indirect jump among them leaves the leaf unprotected. Direct call targets are function entries too. A function that
    // only pointers lead to has neither, but the linker fills the gap in front of it with INT3.
    private static ulong[] AddFunctionStarts(
        byte[] segmentBytes, ulong segmentStart, ulong segmentEnd, ulong[] functionStarts, bool behindPadding)
    {
        var starts = new HashSet<ulong>(functionStarts);
        Parallel.For(0, functionStarts.Length, static () => new HashSet<ulong>(), (index, _, found) =>
        {
            var start = functionStarts[index];
            var end = index + 1 < functionStarts.Length ? functionStarts[index + 1] : segmentEnd;
            var reader = new ArraySliceCodeReader(segmentBytes, checked((int)(start - segmentStart)), checked((int)(end - start)));
            var decoder = Decoder.Create(64, reader, DecoderOptions.None);
            decoder.IP = start;
            var flowEnded = false;
            var padded = false;
            while (decoder.IP < end && reader.CanRead)
            {
                decoder.Decode(out var instruction);
                if (instruction.Code == Code.INVALID)
                {
                    break;
                }

                if (behindPadding)
                {
                    // A breakpoint inside a function follows code that runs into it, padding never does.
                    if (instruction.Mnemonic == Mnemonic.Int3)
                    {
                        padded = flowEnded;
                        continue;
                    }

                    if (padded && instruction.IP % FunctionAlignment == 0)
                    {
                        found.Add(instruction.IP);
                    }

                    padded = false;
                    flowEnded = instruction.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch or
                        FlowControl.IndirectBranch or FlowControl.Exception;
                }

                if (instruction.FlowControl == FlowControl.Call &&
                    instruction.Op0Kind == OpKind.NearBranch64 &&
                    instruction.NearBranch64 >= segmentStart && instruction.NearBranch64 < segmentEnd)
                {
                    found.Add(instruction.NearBranch64);
                }
            }

            return found;
        }, found => { lock (starts) starts.UnionWith(found); });

        return starts.Count == functionStarts.Length ? functionStarts : starts.Order().ToArray();
    }

    private static List<DecodedInstruction> DecodeFunction(
        byte[] segmentBytes,
        ulong segmentStart,
        ulong functionStart,
        ulong functionEnd,
        List<DecodedInstruction>? decoded = null)
    {
        var offset = checked((int)(functionStart - segmentStart));
        var length = checked((int)(functionEnd - functionStart));
        var reader = new ArraySliceCodeReader(segmentBytes, offset, length);
        var decoder = Decoder.Create(64, reader, DecoderOptions.None);
        decoder.IP = functionStart;
        (decoded ??= []).Clear();
        var table = ulong.MaxValue;
        while (decoder.IP < functionEnd && reader.CanRead)
        {
            decoder.Decode(out var instruction);
            // A jump table behind the code decodes as instructions too, and a patch there would send its switch astray.
            if (instruction.NextIP > table)
            {
                var end = FindTableEnd(table);
                decoder.IP = end;
                reader.Position = checked((int)(end - segmentStart));
                table = ulong.MaxValue;
                foreach (var entry in decoded) NoteTable(entry.Instruction, end);
                continue;
            }

            if (instruction.Code == Code.INVALID || instruction.Length <= 0 || instruction.NextIP > functionEnd)
            {
                break;
            }

            decoded.Add(new DecodedInstruction(instruction));
            NoteTable(instruction, instruction.NextIP);
        }

        return decoded;

        void NoteTable(in Instruction instruction, ulong from)
        {
            if (instruction.Mnemonic == Mnemonic.Lea && instruction.IsIPRelativeMemoryOperand &&
                instruction.IPRelativeMemoryAddress is var address && address >= from && address < table &&
                FindTableEnd(address) - address >= MinimumJumpTableEntries * sizeof(int))
            {
                table = address;
            }
        }

        // A table holds signed distances from its own start back to the cases in front of it.
        ulong FindTableEnd(ulong start)
        {
            var end = start;
            while (end + sizeof(int) <= functionEnd &&
                TryAddSignedOffset(start, BinaryPrimitives.ReadInt32LittleEndian(segmentBytes.AsSpan((int)(end - segmentStart))), out var target) &&
                target >= functionStart && target < start)
            {
                end += sizeof(int);
            }

            return end;
        }
    }

    private static void CollectBranchTargets(IReadOnlyList<DecodedInstruction> instructions, ICollection<ulong> targets)
    {
        foreach (var decoded in instructions)
        {
            var instruction = decoded.Instruction;
            for (var operand = 0; operand < instruction.OpCount; operand++)
            {
                switch (instruction.GetOpKind(operand))
                {
                    case OpKind.NearBranch16:
                        targets.Add(instruction.NearBranch16);
                        break;
                    case OpKind.NearBranch32:
                        targets.Add(instruction.NearBranch32);
                        break;
                    case OpKind.NearBranch64:
                        targets.Add(instruction.NearBranch64);
                        break;
                }
            }
        }

    }

    // The result says whether every indirect jump is resolved; the targets of those that are come out either way.
    private static bool TryCollectJumpTableTargets(
        IVirtualMemory memory,
        IReadOnlyList<ProgramHeader> programHeaders,
        ulong imageBase,
        IReadOnlyList<DecodedInstruction> decoded,
        ulong functionStart,
        ulong functionEnd,
        IReadOnlySet<ulong> branchTargets,
        out Dictionary<int, List<ulong>>? jumpTargets)
    {
        HashSet<ulong>? instructionBoundaries = null;
        jumpTargets = null;
        List<int>? unresolved = null;
        for (var instructionIndex = 0; instructionIndex < decoded.Count; instructionIndex++)
        {
            if (decoded[instructionIndex].Instruction.FlowControl != FlowControl.IndirectBranch)
            {
                continue;
            }

            instructionBoundaries ??= decoded
                .Select(static entry => entry.Instruction.IP)
                .ToHashSet();
            var targets = new List<ulong>();
            if (LeavesFunction(decoded, instructionIndex, branchTargets) ||
                TryResolveJumpTable(
                    memory,
                    programHeaders,
                    imageBase,
                    decoded,
                    instructionIndex,
                    functionStart,
                    functionEnd,
                    instructionBoundaries,
                    branchTargets,
                    targets) ||
                TryResolveSlicedJumpTable(
                    memory,
                    programHeaders,
                    imageBase,
                    decoded,
                    instructionIndex,
                    functionStart,
                    functionEnd,
                    instructionBoundaries,
                    branchTargets,
                    null,
                    targets))
            {
                (jumpTargets ??= new())[instructionIndex] = targets;
            }
            else
            {
                (unresolved ??= new()).Add(instructionIndex);
            }
        }

        // A switch inside a loop loads its table address before the loop; the jumps resolved above give the data flow
        // their exact edges.
        if (unresolved is not null)
        {
            jumpTargets ??= new();
            List<int>? stuck = null;
            foreach (var jumpIndex in unresolved)
            {
                var targets = new List<ulong>();
                if (!TryResolveSlicedJumpTable(
                        memory,
                        programHeaders,
                        imageBase,
                        decoded,
                        jumpIndex,
                        functionStart,
                        functionEnd,
                        instructionBoundaries!,
                        branchTargets,
                        jumpTargets,
                        targets))
                {
                    (stuck ??= new()).Add(jumpIndex);
                    continue;
                }

                jumpTargets[jumpIndex] = targets;
            }

            // Switches whose case bodies reach each other's table loads each need the other's edges.
            if (stuck is not null &&
                !TryResolveJumpTablesJointly(
                    memory,
                    programHeaders,
                    imageBase,
                    decoded,
                    functionStart,
                    functionEnd,
                    instructionBoundaries!,
                    branchTargets,
                    stuck,
                    jumpTargets))
            {
                return false;
            }
        }

        return true;
    }

    // Behind the end of its stack frame a function only jumps to another one, unless the jump ends a table load.
    private static bool LeavesFunction(IReadOnlyList<DecodedInstruction> decoded, int jumpIndex, IReadOnlySet<ulong> knownBranchTargets)
    {
        var jump = decoded[jumpIndex].Instruction;
        if (jumpIndex == 0 || decoded[jumpIndex - 1].Instruction is not (
                { Mnemonic: Mnemonic.Pop or Mnemonic.Leave } or { Mnemonic: Mnemonic.Add, Op0Register: Register.RSP }))
        {
            return false;
        }

        if (jump.Op0Kind == OpKind.Memory)
        {
            return jump.MemoryIndex == Register.None;
        }

        var definition = FindDefinition(
            decoded, jumpIndex - 1, jump.Op0Register, Register.None, knownBranchTargets, new InstructionInfoFactory());
        return definition < 0 || decoded[definition].Instruction.Mnemonic == Mnemonic.Mov;
    }

    // Names every stuck switch's table, each one with the edges of the tables named before it, then re-resolves each one with the other
    // switches' current tables as edges until no table changes. The result is a fixed point: every table's base has
    // its one reaching definition in a flow graph that holds all the tables' edges, so by induction on the steps of
    // an execution each indirect jump lands inside its table. Any switch that fails to confirm fails the whole set.
    private static bool TryResolveJumpTablesJointly(
        IVirtualMemory memory,
        IReadOnlyList<ProgramHeader> programHeaders,
        ulong imageBase,
        IReadOnlyList<DecodedInstruction> decoded,
        ulong functionStart,
        ulong functionEnd,
        IReadOnlySet<ulong> instructionBoundaries,
        IReadOnlySet<ulong> knownBranchTargets,
        IReadOnlyList<int> stuck,
        Dictionary<int, List<ulong>> resolvedJumps)
    {
        const int MaximumRounds = 4;
        var tentative = new Dictionary<int, List<ulong>>();
        var pending = stuck.ToList();
        while (pending.Count != 0)
        {
            var progressed = false;
            foreach (var jumpIndex in pending.ToArray())
            {
                var known = new Dictionary<int, List<ulong>>(resolvedJumps);
                foreach (var (other, otherTargets) in tentative) known[other] = otherTargets;
                var targets = new List<ulong>();
                if (TryResolveSlicedJumpTable(
                        memory, programHeaders, imageBase, decoded, jumpIndex, functionStart, functionEnd,
                        instructionBoundaries, knownBranchTargets, known, targets, confirm: false))
                {
                    tentative[jumpIndex] = targets;
                    pending.Remove(jumpIndex);
                    progressed = true;
                }
            }

            if (!progressed)
            {
                return false;
            }
        }

        for (var round = 0; round < MaximumRounds; round++)
        {
            var changed = false;
            foreach (var jumpIndex in stuck)
            {
                var others = new Dictionary<int, List<ulong>>(resolvedJumps);
                foreach (var (other, otherTargets) in tentative)
                {
                    if (other != jumpIndex) others[other] = otherTargets;
                }

                var targets = new List<ulong>();
                if (!TryResolveSlicedJumpTable(
                        memory, programHeaders, imageBase, decoded, jumpIndex, functionStart, functionEnd,
                        instructionBoundaries, knownBranchTargets, others, targets))
                {
                    return false;
                }

                if (!targets.SequenceEqual(tentative[jumpIndex]))
                {
                    tentative[jumpIndex] = targets;
                    changed = true;
                }
            }

            if (!changed)
            {
                foreach (var (jumpIndex, targets) in tentative) resolvedJumps[jumpIndex] = targets;
                return true;
            }
        }

        return false;
    }

    private static bool TryResolveJumpTable(
        IVirtualMemory memory,
        IReadOnlyList<ProgramHeader> programHeaders,
        ulong imageBase,
        IReadOnlyList<DecodedInstruction> decoded,
        int jumpIndex,
        ulong functionStart,
        ulong functionEnd,
        IReadOnlySet<ulong> instructionBoundaries,
        IReadOnlySet<ulong> knownBranchTargets,
        List<ulong> targets)
    {
        if (jumpIndex < 4)
        {
            return false;
        }

        var jump = decoded[jumpIndex].Instruction;
        var add = decoded[jumpIndex - 1].Instruction;
        var load = decoded[jumpIndex - 2].Instruction;
        if (jump.OpCount != 1 || jump.GetOpKind(0) != OpKind.Register ||
            add.Mnemonic != Mnemonic.Add || add.OpCount != 2 ||
            add.GetOpKind(0) != OpKind.Register || add.GetOpKind(1) != OpKind.Register ||
            load.Mnemonic != Mnemonic.Movsxd || load.OpCount != 2 ||
            load.GetOpKind(0) != OpKind.Register || load.GetOpKind(1) != OpKind.Memory ||
            load.MemorySize.GetSize() != sizeof(int) || load.MemoryIndexScale != sizeof(int) ||
            load.MemoryBase == Register.None || load.MemoryIndex == Register.None ||
            load.MemoryDisplacement64 != 0)
        {
            return false;
        }

        var targetRegister = jump.GetOpRegister(0).GetFullRegister();
        var tableRegister = add.GetOpRegister(1).GetFullRegister();
        var selectorRegister = load.MemoryIndex.GetFullRegister();
        if (targetRegister != add.GetOpRegister(0).GetFullRegister() ||
            targetRegister != load.GetOpRegister(0).GetFullRegister() ||
            tableRegister != load.MemoryBase.GetFullRegister() ||
            targetRegister.GetSize() != sizeof(ulong) ||
            tableRegister.GetSize() != sizeof(ulong) ||
            selectorRegister.GetSize() != sizeof(ulong) ||
            tableRegister == selectorRegister)
        {
            return false;
        }

        var branchIndex = -1;
        for (var index = jumpIndex - 3;
             index >= 1 && index >= jumpIndex - MaximumJumpTableSetupInstructions;
             index--)
        {
            var candidate = decoded[index].Instruction;
            if (candidate.Mnemonic == Mnemonic.Ja)
            {
                branchIndex = index;
                break;
            }

            // A compiler may spill arguments to the stack between the bounds check and the table load; a store writes no register.
            if (candidate.Mnemonic != Mnemonic.Lea && !IsStoreToMemory(candidate))
            {
                return false;
            }
        }

        if (branchIndex < 1)
        {
            return false;
        }

        for (var index = branchIndex + 1; index <= jumpIndex; index++)
        {
            if (knownBranchTargets.Contains(decoded[index].Instruction.IP))
            {
                return false;
            }
        }

        var boundsBranch = decoded[branchIndex].Instruction;
        var boundsCompare = decoded[branchIndex - 1].Instruction;
        if (boundsBranch.FlowControl != FlowControl.ConditionalBranch ||
            !TryGetNearBranchTarget(boundsBranch, out var defaultTarget) ||
            defaultTarget < functionStart || defaultTarget >= functionEnd ||
            boundsCompare.Mnemonic != Mnemonic.Cmp || boundsCompare.OpCount != 2 ||
            boundsCompare.GetOpKind(0) != OpKind.Register ||
            boundsCompare.GetOpRegister(0).GetFullRegister() != selectorRegister ||
            boundsCompare.GetOpRegister(0).GetSize() != sizeof(int) ||
            !TryGetNonNegativeImmediate(boundsCompare, 1, out var maximumIndex) ||
            maximumIndex >= MaximumJumpTableEntries)
        {
            return false;
        }

        var tableAddress = 0UL;
        var tableDefinitionFound = false;
        for (var index = branchIndex + 1; index <= jumpIndex - 3; index++)
        {
            var candidate = decoded[index].Instruction;
            if (IsStoreToMemory(candidate))
            {
                continue;
            }

            if (candidate.OpCount < 1 || candidate.GetOpKind(0) != OpKind.Register)
            {
                return false;
            }

            var writtenRegister = candidate.GetOpRegister(0).GetFullRegister();
            if (writtenRegister == selectorRegister)
            {
                return false;
            }

            if (writtenRegister != tableRegister)
            {
                continue;
            }

            if (tableDefinitionFound || candidate.OpCount != 2 ||
                candidate.GetOpKind(1) != OpKind.Memory || !candidate.IsIPRelativeMemoryOperand)
            {
                return false;
            }

            tableAddress = candidate.IPRelativeMemoryAddress;
            tableDefinitionFound = true;
        }

        if (!tableDefinitionFound)
        {
            return false;
        }

        var entryCount = checked((int)maximumIndex + 1);
        var tableBytes = checked(entryCount * sizeof(int));
        if (!IsRangeInReadableLoad(programHeaders, imageBase, tableAddress, (ulong)tableBytes))
        {
            return false;
        }

        var entries = GC.AllocateUninitializedArray<byte>(tableBytes);
        if (!memory.TryRead(tableAddress, entries))
        {
            return false;
        }

        var firstTarget = targets.Count;
        for (var index = 0; index < entryCount; index++)
        {
            var relative = BinaryPrimitives.ReadInt32LittleEndian(entries.AsSpan(index * sizeof(int)));
            if (!TryAddSignedOffset(tableAddress, relative, out var target) ||
                target < functionStart || target >= functionEnd ||
                !instructionBoundaries.Contains(target))
            {
                targets.RemoveRange(firstTarget, targets.Count - firstTarget);
                return false;
            }

            targets.Add(target);
        }

        return true;
    }

    // Compilers interleave independent instructions with the table load, bound the selector with AND or with CMP; JA far
    // from the jump, and load the table address once before a loop that holds the switch. Follow the data flow instead of
    // fixed positions: jmp T, where T = movsxd [B + S*4] + B and B = lea [rip + table]. B comes from straight-line code no
    // branch enters, or, once 'resolvedJumps' gives the function's other tables, from the one LEA that reaches the load
    // on every path; that needs a bounded selector and holds only if the table's own edges keep it the one definition.
    // A bounded table must name instructions of this function throughout; any other is read until an entry stops naming
    // one, which can only add targets.
    private static bool TryResolveSlicedJumpTable(
        IVirtualMemory memory,
        IReadOnlyList<ProgramHeader> programHeaders,
        ulong imageBase,
        IReadOnlyList<DecodedInstruction> decoded,
        int jumpIndex,
        ulong functionStart,
        ulong functionEnd,
        IReadOnlySet<ulong> instructionBoundaries,
        IReadOnlySet<ulong> knownBranchTargets,
        IReadOnlyDictionary<int, List<ulong>>? resolvedJumps,
        List<ulong> targets,
        bool confirm = true)
    {
        var jump = decoded[jumpIndex].Instruction;
        if (jump.Mnemonic != Mnemonic.Jmp || jump.OpCount != 1 || jump.GetOpKind(0) != OpKind.Register ||
            jump.GetOpRegister(0).GetSize() != sizeof(ulong) || knownBranchTargets.Contains(jump.IP))
        {
            return false;
        }

        var factory = new InstructionInfoFactory();
        var targetRegister = jump.GetOpRegister(0);
        var addIndex = FindDefinition(decoded, jumpIndex - 1, targetRegister, Register.None, knownBranchTargets, factory);
        if (addIndex < 0)
        {
            return false;
        }

        var add = decoded[addIndex].Instruction;
        if (add.Mnemonic != Mnemonic.Add || add.OpCount != 2 ||
            add.GetOpKind(0) != OpKind.Register || add.GetOpRegister(0) != targetRegister ||
            add.GetOpKind(1) != OpKind.Register || add.GetOpRegister(1).GetSize() != sizeof(ulong) ||
            add.GetOpRegister(1) == targetRegister || knownBranchTargets.Contains(add.IP))
        {
            return false;
        }

        var tableRegister = add.GetOpRegister(1);
        var loadIndex = FindDefinition(decoded, addIndex - 1, targetRegister, tableRegister, knownBranchTargets, factory);
        if (loadIndex < 0)
        {
            return false;
        }

        var load = decoded[loadIndex].Instruction;
        if (load.Mnemonic != Mnemonic.Movsxd || load.OpCount != 2 ||
            load.GetOpKind(0) != OpKind.Register || load.GetOpRegister(0) != targetRegister ||
            load.GetOpKind(1) != OpKind.Memory || load.MemorySize.GetSize() != sizeof(int) ||
            load.MemoryIndexScale != sizeof(int) || load.MemoryIndex.GetSize() != sizeof(ulong) ||
            load.MemoryIndex == tableRegister || load.MemoryDisplacement64 != 0 || knownBranchTargets.Contains(load.IP))
        {
            return false;
        }

        // The load can overwrite its own base: mov B, T; movsxd T, [T + S*4]; add T, B.
        // Require the full address to be saved immediately before the load, then trace its original register.
        if (load.MemoryBase != tableRegister)
        {
            if (load.MemoryBase != targetRegister || load.MemoryIndex == targetRegister || loadIndex == 0 ||
                !TryGetFullRegisterCopy(decoded[loadIndex - 1].Instruction, tableRegister, out var source, out var size) ||
                source != targetRegister || size != sizeof(ulong))
            {
                return false;
            }

            tableRegister = source;
        }

        var entryLimit = MaximumJumpTableEntries;
        var bounded = TryFindSelectorBound(decoded, loadIndex, load.MemoryIndex, knownBranchTargets, factory, out var comparedEntries);
        if (bounded)
        {
            entryLimit = comparedEntries;
        }
        else
        {
            var selectorIndex = FindDefinition(decoded, loadIndex - 1, load.MemoryIndex, Register.None, knownBranchTargets, factory);
            if (selectorIndex >= 0)
            {
                var selector = decoded[selectorIndex].Instruction;
                // A 32-bit AND clears the upper half too; a narrower one would leave it.
                if (selector.Mnemonic == Mnemonic.And && selector.OpCount == 2 &&
                    selector.GetOpKind(0) == OpKind.Register && selector.GetOpRegister(0).GetSize() >= sizeof(int) &&
                    TryGetNonNegativeImmediate(selector, 1, out var mask) && mask < MaximumJumpTableEntries)
                {
                    entryLimit = (int)mask + 1;
                    bounded = true;
                }
                else if (ComparesBeforeRedefinition(decoded, selectorIndex, load.MemoryIndex))
                {
                    // The bounds check applied to the value the redefinition replaced.
                    return false;
                }
            }
        }

        Dictionary<ulong, int>? index = null;
        ulong tableAddress;
        var leaIndex = FindTableAddressDefinition(decoded, loadIndex - 1, tableRegister, knownBranchTargets, factory, out var addressRegister);
        if ((leaIndex < 0 || decoded[leaIndex].Instruction.Mnemonic != Mnemonic.Lea) && bounded && resolvedJumps is not null)
        {
            index = new Dictionary<ulong, int>(decoded.Count);
            for (var position = 0; position < decoded.Count; position++)
            {
                index[decoded[position].Instruction.IP] = position;
            }

            if (!TryFindReachingTableAddress(decoded, index, loadIndex, tableRegister, jumpIndex, null, resolvedJumps, factory, out tableAddress))
            {
                return false;
            }
        }
        else
        {
            if (leaIndex < 0)
            {
                return false;
            }

            var lea = decoded[leaIndex].Instruction;
            if (lea.Mnemonic != Mnemonic.Lea || lea.OpCount != 2 || !lea.IsIPRelativeMemoryOperand ||
                lea.GetOpRegister(0) != addressRegister)
            {
                return false;
            }

            tableAddress = lea.IPRelativeMemoryAddress;
        }

        var firstTarget = targets.Count;
        Span<byte> entry = stackalloc byte[sizeof(int)];
        for (var entryIndex = 0; entryIndex < entryLimit; entryIndex++)
        {
            var entryAddress = tableAddress + (ulong)entryIndex * sizeof(int);
            if (!IsRangeInReadableLoad(programHeaders, imageBase, entryAddress, sizeof(int)) ||
                !memory.TryRead(entryAddress, entry) ||
                !TryAddSignedOffset(tableAddress, BinaryPrimitives.ReadInt32LittleEndian(entry), out var target) ||
                target < functionStart || target >= functionEnd ||
                !instructionBoundaries.Contains(target))
            {
                if (bounded || entryIndex == 0)
                {
                    targets.RemoveRange(firstTarget, targets.Count - firstTarget);
                    return false;
                }

                break;
            }

            targets.Add(target);
        }

        if (confirm && index is not null &&
            (!TryFindReachingTableAddress(decoded, index, loadIndex, tableRegister, jumpIndex, targets.GetRange(firstTarget, targets.Count - firstTarget),
                resolvedJumps!, factory, out var confirmedAddress) || confirmedAddress != tableAddress))
        {
            targets.RemoveRange(firstTarget, targets.Count - firstTarget);
            return false;
        }

        return true;
    }

    // CMP S, N; JA default, then straight-line code that leaves S alone and that no known branch enters, up to the
    // table load: S indexes N + 1 entries. The straight-line code may also hand S on: a zero-extending register copy
    // ('mov r32, r32', or 'mov r64, r64' under a 64-bit compare) leaves the copy as bounded as its source, and a reload
    // of a stack slot stored right before the compare ('mov [slot], X; cmp X, N; ja; mov S, [slot]') as bounded as X.
    private static bool TryFindSelectorBound(
        IReadOnlyList<DecodedInstruction> decoded,
        int loadIndex,
        Register selector,
        IReadOnlySet<ulong> knownBranchTargets,
        InstructionInfoFactory factory,
        out int entryCount)
    {
        entryCount = 0;
        var tracked = selector.GetFullRegister();
        var requiredCompareSize = sizeof(int);
        for (var index = loadIndex - 1; index > 0 && index > loadIndex - MaximumJumpTableSliceInstructions; index--)
        {
            var instruction = decoded[index].Instruction;
            if (instruction.Mnemonic == Mnemonic.Ja)
            {
                // A branch into the JA skips the compare that set its flags.
                if (!TryFindFlagsDefinition(decoded, index, tracked, knownBranchTargets, factory, out var compareIndex))
                {
                    return false;
                }

                var compare = decoded[compareIndex].Instruction;
                if (TryReadSelectorBound(compare, tracked, requiredCompareSize, out entryCount))
                {
                    return true;
                }

                // The copy can come before the compare of its source too, which bounds both.
                var copyIndex = FindDefinition(decoded, compareIndex - 1, tracked, compare.Op0Register, knownBranchTargets, factory);
                return copyIndex >= 0 && !knownBranchTargets.Contains(compare.IP) &&
                    TryGetFullRegisterCopy(decoded[copyIndex].Instruction, tracked, out var original, out var originalSize) &&
                    original != tracked && TryReadSelectorBound(compare, original, originalSize, out entryCount);
            }

            if (instruction.FlowControl != FlowControl.Next || knownBranchTargets.Contains(instruction.IP))
            {
                return false;
            }

            if (!WritesRegister(instruction, tracked, factory))
            {
                continue;
            }

            if (TryGetFullRegisterCopy(instruction, tracked, out var source, out var copySize))
            {
                tracked = source;
                requiredCompareSize = copySize < sizeof(int) ? copySize : Math.Max(requiredCompareSize, copySize);
                continue;
            }

            return TryFindReloadedSlotBound(decoded, index, tracked, knownBranchTargets, out entryCount);
        }

        return false;
    }

    private static bool TryFindFlagsDefinition(
        IReadOnlyList<DecodedInstruction> decoded,
        int branchIndex,
        Register selector,
        IReadOnlySet<ulong> knownBranchTargets,
        InstructionInfoFactory factory,
        out int definitionIndex)
    {
        for (definitionIndex = branchIndex - 1;
             definitionIndex >= 0 && definitionIndex > branchIndex - MaximumJumpTableSetupInstructions;
             definitionIndex--)
        {
            if (knownBranchTargets.Contains(decoded[definitionIndex + 1].Instruction.IP))
            {
                return false;
            }

            var instruction = decoded[definitionIndex].Instruction;
            if (instruction.RflagsModified != RflagsBits.None)
            {
                return true;
            }

            if (instruction.FlowControl != FlowControl.Next || WritesRegister(instruction, selector, factory))
            {
                return false;
            }
        }

        return false;
    }

    // CMP R, N with R at least 'minimumSize' wide and N a small non-negative constant.
    private static bool TryReadSelectorBound(in Instruction compare, Register register, int minimumSize, out int entryCount)
    {
        entryCount = 0;
        if (compare.Mnemonic != Mnemonic.Cmp || compare.OpCount != 2 || compare.GetOpKind(0) != OpKind.Register ||
            compare.GetOpRegister(0).GetFullRegister() != register ||
            compare.GetOpRegister(0).GetSize() < minimumSize || IsHighByte(compare.GetOpRegister(0)) ||
            !TryGetNonNegativeImmediate(compare, 1, out var maximum) || maximum >= MaximumJumpTableEntries)
        {
            return false;
        }

        entryCount = (int)maximum + 1;
        return true;
    }

    // 'mov d, s' between two registers of the same width, 32 or 64 bits, or 'movzx d, s' from a narrower one: the 32-bit
    // form zero-extends, so the full destination holds the source's low 'size' bytes and nothing else.
    private static bool TryGetFullRegisterCopy(in Instruction instruction, Register destination, out Register source, out int size)
    {
        source = Register.None;
        size = 0;
        if (instruction.Mnemonic is not (Mnemonic.Mov or Mnemonic.Movzx) || instruction.OpCount != 2 ||
            instruction.GetOpKind(0) != OpKind.Register || instruction.GetOpKind(1) != OpKind.Register)
        {
            return false;
        }

        var from = instruction.GetOpRegister(1);
        var to = instruction.GetOpRegister(0);
        if (to.GetFullRegister() != destination || IsHighByte(from) ||
            (instruction.Mnemonic == Mnemonic.Mov && to.GetSize() != from.GetSize()) ||
            to.GetSize() is not (sizeof(int) or sizeof(ulong)) ||
            from.GetFullRegister().GetSize() != sizeof(ulong))
        {
            return false;
        }

        source = from.GetFullRegister();
        size = from.GetSize();
        return true;
    }

    private static bool IsHighByte(Register register) => register is Register.AH or Register.BH or Register.CH or Register.DH;

    // mov [slot], X; cmp X, N; ja default; mov S, [slot]: the four instructions in a row, so nothing runs between the store and
    // the reload but the compare, and S holds the low dword of X when the JA falls through. A branch into the compare,
    // the JA or the reload would skip the store or the compare; the store itself may be a branch target.
    private static bool TryFindReloadedSlotBound(
        IReadOnlyList<DecodedInstruction> decoded,
        int reloadIndex,
        Register selector,
        IReadOnlySet<ulong> knownBranchTargets,
        out int entryCount)
    {
        entryCount = 0;
        if (reloadIndex < 3)
        {
            return false;
        }

        var reload = decoded[reloadIndex].Instruction;
        var branch = decoded[reloadIndex - 1].Instruction;
        var compare = decoded[reloadIndex - 2].Instruction;
        var store = decoded[reloadIndex - 3].Instruction;
        if (reload.Mnemonic != Mnemonic.Mov || reload.OpCount != 2 ||
            reload.GetOpKind(0) != OpKind.Register || reload.GetOpRegister(0).GetSize() != sizeof(int) ||
            reload.GetOpRegister(0).GetFullRegister() != selector ||
            reload.GetOpKind(1) != OpKind.Memory || reload.MemorySize.GetSize() != sizeof(int) ||
            reload.MemoryIndex != Register.None || reload.IsIPRelativeMemoryOperand ||
            reload.MemoryBase is not (Register.RBP or Register.RSP) ||
            branch.Mnemonic != Mnemonic.Ja ||
            store.Mnemonic != Mnemonic.Mov || store.OpCount != 2 ||
            store.GetOpKind(0) != OpKind.Memory || store.GetOpKind(1) != OpKind.Register ||
            store.GetOpRegister(1).GetSize() is not (sizeof(int) or sizeof(ulong)) ||
            store.MemoryBase != reload.MemoryBase || store.MemoryIndex != Register.None ||
            store.MemoryDisplacement64 != reload.MemoryDisplacement64 ||
            store.MemorySegment != reload.MemorySegment ||
            knownBranchTargets.Contains(compare.IP) || knownBranchTargets.Contains(branch.IP) ||
            knownBranchTargets.Contains(reload.IP))
        {
            return false;
        }

        return TryReadSelectorBound(compare, store.GetOpRegister(1).GetFullRegister(), sizeof(int), out entryCount);
    }

    // The address that 'register' holds at 'use' on every path, or false. A forward data-flow over the 16 general registers:
    // a full-width LEA of a fixed address gives its register that address, a full-width register copy hands the
    // source's value on, and every other write makes the register unknown. Paths follow fall-through and direct branches
    // inside the function; a resolved jump table reaches its targets. With 'jumpTargets' (the confirming pass) every
    // other indirect jump may reach any instruction, and so does any instruction that neither direct flow nor a known
    // table reaches, which brings in unknown values. Without it (the naming pass) the unresolved jumps are ignored and
    // only the entry is unknown: the pass can name the address but not confirm it. A call ends the caller-saved
    // registers' values.
    private static bool TryFindReachingTableAddress(
        IReadOnlyList<DecodedInstruction> decoded,
        IReadOnlyDictionary<ulong, int> index,
        int use,
        Register register,
        int jumpIndex,
        IReadOnlyList<ulong>? jumpTargets,
        IReadOnlyDictionary<int, List<ulong>> resolvedJumps,
        InstructionInfoFactory factory,
        out ulong address)
    {
        const int Registers = 16;
        const int Empty = -2;
        const int Unknown = -1;
        const int MaximumPasses = 128;
        address = 0;
        var tracked = register.GetFullRegister() - Register.RAX;
        if (tracked < 0 || tracked >= Registers)
        {
            return false;
        }

        const ushort CallerSavedMask = 1 << 0 | 1 << 1 | 1 << 2 | 1 << 6 | 1 << 7 | 1 << 8 | 1 << 9 | 1 << 10 | 1 << 11;
        var count = decoded.Count;
        var writes = new ushort[count];
        var leaDestination = new sbyte[count];
        var leaClass = new int[count];
        var copyDestination = new sbyte[count];
        var copySource = new sbyte[count];
        var addresses = new List<ulong>();
        var classOfAddress = new Dictionary<ulong, int>();
        var reached = new bool[count];
        for (var position = 0; position < count; position++)
        {
            var instruction = decoded[position].Instruction;
            leaDestination[position] = -1;
            copyDestination[position] = -1;
            foreach (var used in factory.GetInfo(instruction).GetUsedRegisters())
            {
                if (used.Access is OpAccess.Write or OpAccess.CondWrite or OpAccess.ReadWrite or OpAccess.ReadCondWrite)
                {
                    var written = used.Register.GetFullRegister() - Register.RAX;
                    if (written >= 0 && written < Registers)
                    {
                        writes[position] |= (ushort)(1 << written);
                    }
                }
            }

            if (instruction.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
            {
                writes[position] |= CallerSavedMask;
            }
            else if (instruction.Mnemonic == Mnemonic.Lea && instruction.OpCount == 2 &&
                instruction.GetOpKind(0) == OpKind.Register && instruction.IsIPRelativeMemoryOperand &&
                instruction.GetOpRegister(0).GetSize() == sizeof(ulong) &&
                instruction.GetOpRegister(0).GetFullRegister() - Register.RAX is >= 0 and < Registers)
            {
                var addressOfLea = instruction.IPRelativeMemoryAddress;
                if (!classOfAddress.TryGetValue(addressOfLea, out var definitionClass))
                {
                    definitionClass = addresses.Count;
                    addresses.Add(addressOfLea);
                    classOfAddress[addressOfLea] = definitionClass;
                }

                leaDestination[position] = (sbyte)(instruction.GetOpRegister(0).GetFullRegister() - Register.RAX);
                leaClass[position] = definitionClass;
            }
            else if (TryGetFullWidthCopy(instruction, out var destination, out var source))
            {
                copyDestination[position] = (sbyte)(destination - Register.RAX);
                copySource[position] = (sbyte)(source - Register.RAX);
            }

            if (instruction.FlowControl is FlowControl.Next or FlowControl.ConditionalBranch or FlowControl.Call or
                FlowControl.IndirectCall && position + 1 < count)
            {
                reached[position + 1] = true;
            }

            if (instruction.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch &&
                TryGetNearBranchTarget(instruction, out var target) && index.TryGetValue(target, out var targetIndex))
            {
                reached[targetIndex] = true;
            }
        }

        // input[position * Registers + r]: the value of register r on entering the instruction.
        var input = new int[count * Registers];
        Array.Fill(input, Empty);
        Array.Fill(input, Unknown, 0, Registers);
        if (jumpTargets is not null)
        {
            foreach (var targets in resolvedJumps.Values)
                foreach (var target in targets)
                    if (index.TryGetValue(target, out var targetIndex)) reached[targetIndex] = true;
            foreach (var target in jumpTargets)
                if (index.TryGetValue(target, out var targetIndex)) reached[targetIndex] = true;
            for (var position = 1; position < count; position++)
            {
                var instruction = decoded[position].Instruction;
                if (!reached[position] && instruction.Mnemonic is not (Mnemonic.Nop or Mnemonic.Int3))
                {
                    Array.Fill(input, Unknown, position * Registers, Registers);
                }
            }
        }

        var anywhere = new int[Registers];
        Array.Fill(anywhere, Empty);
        var output = new int[Registers];
        for (var pass = 0; ; pass++)
        {
            if (pass == MaximumPasses) return false;
            var changed = false;
            for (var position = 0; position < count; position++)
            {
                var instruction = decoded[position].Instruction;
                for (var r = 0; r < Registers; r++)
                {
                    output[r] = Join(input[position * Registers + r], anywhere[r]);
                }

                var copied = copyDestination[position] >= 0 ? output[copySource[position]] : Unknown;
                for (var r = 0; r < Registers; r++)
                {
                    if ((writes[position] & (1 << r)) != 0) output[r] = Unknown;
                }

                if (leaDestination[position] >= 0) output[leaDestination[position]] = leaClass[position];
                else if (copyDestination[position] >= 0) output[copyDestination[position]] = copied;

                switch (instruction.FlowControl)
                {
                    case FlowControl.Next:
                    case FlowControl.Call:
                    case FlowControl.IndirectCall:
                        Flow(position + 1);
                        break;
                    case FlowControl.ConditionalBranch:
                        Flow(position + 1);
                        FlowTo(instruction);
                        break;
                    case FlowControl.UnconditionalBranch:
                        FlowTo(instruction);
                        break;
                    case FlowControl.IndirectBranch:
                        var targets = position == jumpIndex ? jumpTargets : resolvedJumps.GetValueOrDefault(position);
                        if (targets is null)
                        {
                            // Naming ignores the unresolved jumps: the confirming pass sees them.
                            for (var r = 0; r < Registers && jumpTargets is not null; r++)
                            {
                                var joined = Join(anywhere[r], output[r]);
                                if (joined != anywhere[r])
                                {
                                    anywhere[r] = joined;
                                    changed = true;
                                }
                            }
                        }
                        else
                        {
                            foreach (var target in targets)
                                if (index.TryGetValue(target, out var targetIndex)) Flow(targetIndex);
                        }

                        break;
                }
            }

            if (!changed) break;

            void Flow(int target)
            {
                if (target >= count) return;
                for (var r = 0; r < Registers; r++)
                {
                    var joined = Join(input[target * Registers + r], output[r]);
                    if (joined != input[target * Registers + r])
                    {
                        input[target * Registers + r] = joined;
                        changed = true;
                    }
                }
            }

            void FlowTo(in Instruction branch)
            {
                if (TryGetNearBranchTarget(branch, out var target) && index.TryGetValue(target, out var targetIndex))
                    Flow(targetIndex);
            }
        }

        var value = Join(input[use * Registers + tracked], anywhere[tracked]);
        if (value < 0)
        {
            return false;
        }

        address = addresses[value];
        return true;

        static int Join(int left, int right) => left == Empty ? right : right == Empty || left == right ? left : Unknown;
    }

    // 'mov d, s' between two 64-bit general registers.
    private static bool TryGetFullWidthCopy(in Instruction instruction, out Register destination, out Register source)
    {
        destination = source = Register.None;
        if (instruction.Mnemonic != Mnemonic.Mov || instruction.OpCount != 2 ||
            instruction.GetOpKind(0) != OpKind.Register || instruction.GetOpKind(1) != OpKind.Register ||
            instruction.GetOpRegister(0).GetSize() != sizeof(ulong) || instruction.GetOpRegister(1).GetSize() != sizeof(ulong) ||
            instruction.GetOpRegister(0) - Register.RAX is < 0 or >= 16 || instruction.GetOpRegister(1) - Register.RAX is < 0 or >= 16)
        {
            return false;
        }

        destination = instruction.GetOpRegister(0);
        source = instruction.GetOpRegister(1);
        return true;
    }

    private static bool WritesRegister(in Instruction instruction, Register fullRegister, InstructionInfoFactory factory)
    {
        foreach (var used in factory.GetInfo(instruction).GetUsedRegisters())
        {
            if (used.Access is (OpAccess.Write or OpAccess.CondWrite or OpAccess.ReadWrite or OpAccess.ReadCondWrite) &&
                used.Register.GetFullRegister() == fullRegister)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ComparesBeforeRedefinition(IReadOnlyList<DecodedInstruction> decoded, int definitionIndex, Register register)
    {
        var fullRegister = register.GetFullRegister();
        for (var index = definitionIndex - 1; index >= 0 && index > definitionIndex - MaximumJumpTableSliceInstructions; index--)
        {
            var instruction = decoded[index].Instruction;
            if (instruction.Mnemonic == Mnemonic.Cmp && instruction.OpCount == 2 &&
                instruction.GetOpKind(0) == OpKind.Register && instruction.GetOpRegister(0).GetFullRegister() == fullRegister)
            {
                return true;
            }

            if (instruction.FlowControl is not (FlowControl.Next or FlowControl.ConditionalBranch))
            {
                return false;
            }
        }

        return false;
    }

    // The last instruction at or before 'from' that writes 'register', through straight-line code that leaves
    // 'protectedRegister' alone and that no known branch enters past the definition; -1 when there is none nearby.
    private static int FindDefinition(
        IReadOnlyList<DecodedInstruction> decoded,
        int from,
        Register register,
        Register protectedRegister,
        IReadOnlySet<ulong> knownBranchTargets,
        InstructionInfoFactory factory)
    {
        var fullRegister = register.GetFullRegister();
        var fullProtected = protectedRegister == Register.None ? Register.None : protectedRegister.GetFullRegister();
        for (var index = from; index >= 0 && index > from - MaximumJumpTableSliceInstructions; index--)
        {
            var instruction = decoded[index].Instruction;
            if (instruction.FlowControl != FlowControl.Next)
            {
                return -1;
            }

            var writesRegister = false;
            foreach (var used in factory.GetInfo(instruction).GetUsedRegisters())
            {
                if (used.Access is not (OpAccess.Write or OpAccess.CondWrite or OpAccess.ReadWrite or OpAccess.ReadCondWrite))
                {
                    continue;
                }

                var written = used.Register.GetFullRegister();
                if (written == fullRegister)
                {
                    writesRegister = true;
                }
                else if (written == fullProtected)
                {
                    return -1;
                }
            }

            if (writesRegister)
            {
                return index;
            }

            if (knownBranchTargets.Contains(instruction.IP))
            {
                return -1;
            }
        }

        return -1;
    }

    private static int FindTableAddressDefinition(
        IReadOnlyList<DecodedInstruction> decoded,
        int from,
        Register tableRegister,
        IReadOnlySet<ulong> knownBranchTargets,
        InstructionInfoFactory factory,
        out Register addressRegister)
    {
        addressRegister = tableRegister;
        var definition = FindDefinition(decoded, from, addressRegister, Register.None, knownBranchTargets, factory);
        while (definition >= 0 && TryGetFullWidthCopy(decoded[definition].Instruction, out _, out var source))
        {
            if (knownBranchTargets.Contains(decoded[definition].Instruction.IP))
            {
                return -1;
            }

            addressRegister = source;
            definition = FindDefinition(decoded, definition - 1, addressRegister, Register.None, knownBranchTargets, factory);
        }

        return definition;
    }

    private static bool IsStoreToMemory(in Instruction instruction) =>
        instruction.Mnemonic == Mnemonic.Mov && instruction.OpCount == 2 && instruction.GetOpKind(0) == OpKind.Memory;

    private static bool IsRangeInReadableLoad(
        IReadOnlyList<ProgramHeader> programHeaders,
        ulong imageBase,
        ulong address,
        ulong length)
    {
        foreach (var header in programHeaders)
        {
            if (header.HeaderType != ProgramHeaderType.Load ||
                (header.Flags & ProgramHeaderFlags.Read) == 0 ||
                header.FileSize == 0 ||
                header.VirtualAddress > ulong.MaxValue - imageBase)
            {
                continue;
            }

            var start = imageBase + header.VirtualAddress;
            if (address < start || address - start > header.FileSize ||
                length > header.FileSize - (address - start))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool TryAddSignedOffset(ulong address, int offset, out ulong result)
    {
        if (offset >= 0)
        {
            var positive = (ulong)offset;
            if (positive <= ulong.MaxValue - address)
            {
                result = address + positive;
                return true;
            }
        }
        else
        {
            var negative = (ulong)-(long)offset;
            if (negative <= address)
            {
                result = address - negative;
                return true;
            }
        }

        result = 0;
        return false;
    }

    private static bool TryGetNearBranchTarget(in Instruction instruction, out ulong target)
    {
        for (var operand = 0; operand < instruction.OpCount; operand++)
        {
            switch (instruction.GetOpKind(operand))
            {
                case OpKind.NearBranch16:
                    target = instruction.NearBranch16;
                    return true;
                case OpKind.NearBranch32:
                    target = instruction.NearBranch32;
                    return true;
                case OpKind.NearBranch64:
                    target = instruction.NearBranch64;
                    return true;
            }
        }

        target = 0;
        return false;
    }

    private static bool TryGetNonNegativeImmediate(in Instruction instruction, int operand, out ulong value)
    {
        switch (instruction.GetOpKind(operand))
        {
            case OpKind.Immediate8:
                value = instruction.Immediate8;
                return true;
            case OpKind.Immediate16:
                value = instruction.Immediate16;
                return true;
            case OpKind.Immediate32:
                value = instruction.Immediate32;
                return true;
            case OpKind.Immediate64:
                value = instruction.Immediate64;
                return true;
            case OpKind.Immediate8to16 when instruction.Immediate8to16 >= 0:
                value = (ulong)instruction.Immediate8to16;
                return true;
            case OpKind.Immediate8to32 when instruction.Immediate8to32 >= 0:
                value = (ulong)instruction.Immediate8to32;
                return true;
            case OpKind.Immediate8to64 when instruction.Immediate8to64 >= 0:
                value = (ulong)instruction.Immediate8to64;
                return true;
            case OpKind.Immediate32to64 when instruction.Immediate32to64 >= 0:
                value = (ulong)instruction.Immediate32to64;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    /// <summary>
    /// Runs the enclosing-span search over a raw instruction range, so the
    /// behaviour can be pinned on the byte sequences that occur in real guest
    /// code rather than on a mocked decode.
    /// </summary>
    // Test hook: the forward span a site at siteAddress gets, as the patcher builds it.
    internal static bool TryBuildForwardSpan(
        byte[] code,
        ulong baseAddress,
        ulong siteAddress,
        out int spanLength,
        out int coreStart,
        out int coreCount)
    {
        spanLength = 0;
        coreStart = 0;
        coreCount = 0;
        var decoded = DecodeFunction(code, baseAddress, baseAddress, baseAddress + (ulong)code.Length);
        var siteIndex = -1;
        for (var index = 0; index < decoded.Count; index++)
        {
            if (decoded[index].Instruction.IP == siteAddress)
            {
                siteIndex = index;
                break;
            }
        }

        var branchTargets = new HashSet<ulong>();
        CollectBranchTargets(decoded, branchTargets);
        var groupInstructions = !decoded.Any(static entry => entry.Instruction.FlowControl == FlowControl.IndirectBranch);
        if (siteIndex < 0 ||
            !TryBuildPatchSpan(decoded, siteIndex, branchTargets, true, groupInstructions, out var site, out _))
        {
            return false;
        }

        spanLength = site.ByteLength;
        coreStart = site.CoreStart;
        coreCount = site.CoreCount;
        return true;
    }

    internal static bool TryBuildEnclosingSpan(
        byte[] code,
        ulong baseAddress,
        ulong faultAddress,
        out ulong spanAddress,
        out int spanLength,
        out int coreStart,
        out int coreCount)
    {
        spanAddress = 0;
        spanLength = 0;
        coreStart = 0;
        coreCount = 0;

        var decoded = DecodeFunction(code, baseAddress, baseAddress, baseAddress + (ulong)code.Length);
        var faultIndex = -1;
        for (var index = 0; index < decoded.Count; index++)
        {
            if (decoded[index].Instruction.IP == faultAddress)
            {
                faultIndex = index;
                break;
            }
        }

        if (faultIndex < 0)
        {
            return false;
        }

        var branchTargets = new HashSet<ulong>();
        CollectBranchTargets(decoded, branchTargets);
        var hasIndirectBranch = decoded.Any(static entry =>
            entry.Instruction.FlowControl == FlowControl.IndirectBranch);
        if (hasIndirectBranch ||
            !TryBuildEnclosingPatchSpan(decoded, faultIndex, branchTargets, out var site))
        {
            return false;
        }

        spanAddress = site.Address;
        spanLength = site.ByteLength;
        coreStart = site.CoreStart;
        coreCount = site.CoreCount;
        return true;
    }

    /// <summary>
    /// Finds the faultable instructions of a span. The RSP shift has to bracket
    /// all of them and nothing that reads or writes through RSP, because the
    /// shift would move such an access by 128 bytes.
    /// </summary>
    private static bool TryComputeShiftedCore(IList<Instruction> instructions, out int coreStart, out int coreCount)
    {
        coreStart = -1;
        var coreEnd = -1;
        for (var index = 0; index < instructions.Count; index++)
        {
            if (!IsFaultableGuestMemoryInstruction(instructions[index]) && !CanRewriteInstruction(instructions[index]))
            {
                continue;
            }

            if (coreStart < 0)
            {
                coreStart = index;
            }

            coreEnd = index;
        }

        if (coreStart < 0)
        {
            // Nothing in the span touches guest memory: it is a SHA or vector-store rewrite over
            // register-only instructions. The span builder already refused anything that touches
            // RSP, so the whole span can run inside the shift. Refusing it here left every SHA
            // instruction unrewritten, trapping on each execution on hosts without SHA.
            coreStart = 0;
            coreCount = instructions.Count;
            return true;
        }

        for (var index = coreStart; index <= coreEnd; index++)
        {
            if (TouchesStackPointer(instructions[index]))
            {
                coreCount = 0;
                return false;
            }
        }

        coreCount = coreEnd - coreStart + 1;
        return true;
    }

    /// <summary>
    /// Builds a span that <em>ends</em> at the faulting instruction, taking the
    /// bytes it needs from the instructions before it. The instruction after the
    /// site is never overwritten, so branches into it keep working - which is
    /// what the forward search cannot offer when that instruction is a branch
    /// target or touches RSP.
    /// </summary>
    private static bool TryBuildEnclosingPatchSpan(
        IReadOnlyList<DecodedInstruction> decoded,
        int faultIndex,
        IReadOnlySet<ulong> branchTargets,
        out PatchSite site)
    {
        site = default;
        var faulting = decoded[faultIndex].Instruction;
        if (faulting.FlowControl != FlowControl.Next || TouchesStackPointer(faulting))
        {
            return false;
        }

        // Starting before the faulting instruction only works when nothing
        // branches directly to it: such a branch would land inside the new jump.
        if (branchTargets.Contains(faulting.IP))
        {
            return false;
        }

        var byteLength = faulting.Length;
        for (var startIndex = faultIndex - 1; startIndex >= 0; startIndex--)
        {
            var candidate = decoded[startIndex].Instruction;
            if (candidate.FlowControl != FlowControl.Next)
            {
                return false;
            }

            byteLength += candidate.Length;

            // A branch target on the first instruction is fine: it lands on the
            // jump that replaces the span. One in the middle is not, so stop as
            // soon as the span is long enough rather than growing past it.
            if (byteLength < MinimumJumpBytes)
            {
                if (branchTargets.Contains(candidate.IP))
                {
                    return false;
                }

                continue;
            }

            var instructions = new List<Instruction>(faultIndex - startIndex + 1);
            for (var index = startIndex; index <= faultIndex; index++)
            {
                instructions.Add(decoded[index].Instruction);
            }

            if (!TryComputeShiftedCore(instructions, out var coreStart, out var coreCount))
            {
                return false;
            }

            site = new PatchSite(candidate.IP, byteLength, instructions, coreStart, coreCount);
            return true;
        }

        return false;
    }

    private static bool TryBuildPatchSpan(
        IReadOnlyList<DecodedInstruction> decoded,
        int startIndex,
        IReadOnlySet<ulong> branchTargets,
        bool canBorrowFollowingInstructions,
        bool groupInstructions,
        out PatchSite site,
        out SpanRefusal refusal)
    {
        refusal = SpanRefusal.None;
        var instructions = new List<Instruction>(3);
        Instruction? terminalBranch = null;
        var byteLength = 0;
        for (var index = startIndex; index < decoded.Count; index++)
        {
            var instruction = decoded[index].Instruction;
            if (byteLength < MinimumJumpBytes && index != startIndex &&
                canBorrowFollowingInstructions &&
                !branchTargets.Contains(instruction.IP) &&
                IsRelocatableDirectBranch(instruction))
            {
                // A short access followed by its branch (TEST mem; JZ) closes the
                // span with that branch; the trampoline runs it once RSP is restored.
                terminalBranch = instruction;
                byteLength += instruction.Length;
                break;
            }

            if (index != startIndex && !canBorrowFollowingInstructions)
            {
                refusal = SpanRefusal.IndirectBranch;
            }
            else if (instruction.FlowControl != FlowControl.Next)
            {
                refusal = SpanRefusal.ControlFlow;
            }
            else if (index != startIndex && branchTargets.Contains(instruction.IP))
            {
                refusal = SpanRefusal.BranchTargetAfter;
            }
            else if (TouchesStackPointer(instruction))
            {
                refusal = SpanRefusal.StackAfter;
            }

            if (refusal != SpanRefusal.None || byteLength + instruction.Length > MaximumGroupedBytes)
            {
                break;
            }

            instructions.Add(instruction);
            byteLength += instruction.Length;
            if (!groupInstructions && byteLength >= MinimumJumpBytes)
            {
                break;
            }
        }

        if (byteLength < MinimumJumpBytes)
        {
            if (refusal == SpanRefusal.None) refusal = SpanRefusal.TooShort;
            site = default;
            return false;
        }

        if (!TryComputeShiftedCore(instructions, out var coreStart, out var coreCount))
        {
            refusal = SpanRefusal.TooShort;
            site = default;
            return false;
        }

        refusal = SpanRefusal.None;
        site = new PatchSite(decoded[startIndex].Instruction.IP, byteLength, instructions, coreStart, coreCount, terminalBranch);
        return true;
    }

    // Instructions replaced by a software expansion inside the trampoline.
    internal static bool CanRewriteInstruction(in Instruction instruction) =>
        (ShaInstructionRewrite.IsRequired && ShaInstructionRewrite.CanRewrite(instruction)) ||
        (Sse4aRewrite.IsRequired && Sse4aRewrite.CanRewrite(instruction)) ||
        (CacheLineRewrite.IsRequired && CacheLineRewrite.CanRewrite(instruction)) ||
        (RdtscRewrite.IsRequired && RdtscRewrite.CanRewrite(instruction));

    private static IList<Instruction> ExpandRewrites(IList<Instruction> instructions)
    {
        if (ShaInstructionRewrite.IsRequired)
        {
            instructions = ShaInstructionRewrite.Expand(instructions);
        }

        if (Sse4aRewrite.IsRequired)
        {
            instructions = Sse4aRewrite.Expand(instructions);
        }

        if (CacheLineRewrite.IsRequired)
        {
            instructions = CacheLineRewrite.Expand(instructions);
        }

        return RdtscRewrite.IsRequired ? RdtscRewrite.Expand(instructions) : instructions;
    }

    private static bool IsRelocatableDirectBranch(in Instruction instruction) =>
        instruction.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch &&
        instruction.OpCount == 1 &&
        instruction.GetOpKind(0) is OpKind.NearBranch16 or OpKind.NearBranch32 or OpKind.NearBranch64;

    internal static bool UsesRedZone(in Instruction instruction)
    {
        if (!HasMemoryOperand(instruction) || instruction.MemoryBase != Register.RSP)
        {
            return false;
        }

        var displacement = unchecked((long)instruction.MemoryDisplacement64);
        return displacement < 0 && displacement >= -GuestRedZoneBytes;
    }


    private static bool UsesStackMemory(in Instruction instruction)
    {
        if (!HasMemoryOperand(instruction))
        {
            return false;
        }

        return instruction.MemoryBase is Register.RSP or Register.ESP or Register.SP;
    }

    private static bool TouchesStackPointer(in Instruction instruction)
    {
        if (UsesStackMemory(instruction) || instruction.IsStackInstruction ||
            instruction.Mnemonic is
                Mnemonic.Push or
                Mnemonic.Pop or
                Mnemonic.Pushfq or
                Mnemonic.Popfq or
                Mnemonic.Enter or
                Mnemonic.Leave)
        {
            return true;
        }

        for (var operand = 0; operand < instruction.OpCount; operand++)
        {
            if (instruction.GetOpKind(operand) == OpKind.Register &&
                instruction.GetOpRegister(operand) is Register.RSP or Register.ESP or Register.SP or Register.SPL)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsFaultableGuestMemoryInstruction(in Instruction instruction)
    {
        return instruction.FlowControl == FlowControl.Next &&
               instruction.Mnemonic is not (Mnemonic.Lea or Mnemonic.Nop) &&
               HasMemoryOperand(instruction) &&
               !TouchesStackPointer(instruction);
    }

    private static bool HasMemoryOperand(in Instruction instruction)
    {
        for (var operand = 0; operand < instruction.OpCount; operand++)
        {
            if (instruction.GetOpKind(operand) is
                OpKind.Memory or
                OpKind.MemorySegSI or
                OpKind.MemorySegESI or
                OpKind.MemorySegRSI or
                OpKind.MemorySegDI or
                OpKind.MemorySegEDI or
                OpKind.MemorySegRDI or
                OpKind.MemoryESDI or
                OpKind.MemoryESEDI or
                OpKind.MemoryESRDI)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryEncodeSegment(
        IList<Instruction> instructions,
        int start,
        int count,
        ulong address,
        out byte[]? encoded)
    {
        encoded = null;
        if (count <= 0)
        {
            return true;
        }

        var writer = new ListCodeWriter();
        var segment = instructions.Skip(start).Take(count).ToList();
        if (!BlockEncoder.TryEncode(64, new InstructionBlock(writer, segment, address), out _, out _, BlockEncoderOptions.None))
        {
            return false;
        }

        encoded = writer.ToArray();
        return true;
    }

    private static bool TryPatchSite(
        IVirtualMemory memory,
        PatchSite site,
        ulong relay,
        ref ulong trampolineCursor,
        ulong trampolineEnd,
        bool rewriteInstructions)
    {
        // A span that starts before the faulting instruction may relocate an
        // RSP-relative access, which must run before the shift or it would read
        // 128 bytes away. Emit such a span as prefix / shifted core / suffix.
        // A forward span starts at the faulting instruction and never steals a
        // stack-dependent one, so it keeps the original single-block shape.
        byte[]? prefix = null;
        if (site.CoreStart > 0 &&
            !TryEncodeSegment(site.Instructions, 0, site.CoreStart, trampolineCursor, out prefix))
        {
            return false;
        }

        var prefixLength = prefix?.Length ?? 0;
        var writer = new ListCodeWriter();
        var relocatedAddress = trampolineCursor + (ulong)prefixLength + 5;
        var core = prefix is null
            ? site.Instructions
            : site.Instructions.Skip(site.CoreStart).Take(site.CoreCount).ToList();
        var instructions = rewriteInstructions ? ExpandRewrites(core) : core;
        var block = new InstructionBlock(writer, instructions, relocatedAddress);
        if (!BlockEncoder.TryEncode(64, block, out _, out _, BlockEncoderOptions.None))
        {
            return false;
        }

        var relocated = writer.ToArray();
        byte[]? branch = null;
        if (site.TerminalBranch is { } terminalBranch &&
            !TryEncodeSegment(
                [terminalBranch],
                0,
                1,
                trampolineCursor + (ulong)prefixLength + 5 + (ulong)relocated.Length + 8,
                out branch))
        {
            return false;
        }

        var branchLength = branch?.Length ?? 0;
        var trampolineLength = checked(prefixLength + 5 + relocated.Length + 8 + branchLength + 5);
        if (trampolineCursor > trampolineEnd || (ulong)trampolineLength > trampolineEnd - trampolineCursor)
        {
            return false;
        }

        var trampoline = new byte[trampolineLength];
        prefix?.CopyTo(trampoline, 0);
        // lea rsp,[rsp-128] -- LEA preserves guest flags.
        trampoline[prefixLength] = 0x48;
        trampoline[prefixLength + 1] = 0x8D;
        trampoline[prefixLength + 2] = 0x64;
        trampoline[prefixLength + 3] = 0x24;
        trampoline[prefixLength + 4] = 0x80;
        relocated.CopyTo(trampoline, prefixLength + 5);
        var restoreOffset = prefixLength + 5 + relocated.Length;
        // lea rsp,[rsp+128]
        trampoline[restoreOffset] = 0x48;
        trampoline[restoreOffset + 1] = 0x8D;
        trampoline[restoreOffset + 2] = 0xA4;
        trampoline[restoreOffset + 3] = 0x24;
        trampoline[restoreOffset + 4] = 0x80;
        trampoline[restoreOffset + 5] = 0;
        trampoline[restoreOffset + 6] = 0;
        trampoline[restoreOffset + 7] = 0;
        // LEA leaves the flags alone, so a conditional branch still sees the
        // result of the relocated compare.
        branch?.CopyTo(trampoline, restoreOffset + 8);
        var returnJumpOffset = restoreOffset + 8 + branchLength;
        if (!TryWriteRelativeJump(
                trampoline.AsSpan(returnJumpOffset, 5),
                trampolineCursor + (ulong)returnJumpOffset,
                site.Address + (ulong)site.ByteLength))
        {
            return false;
        }

        var originalPatch = new byte[site.ByteLength];
        originalPatch.AsSpan().Fill(0x90);
        if (site.ByteLength < MinimumJumpBytes)
        {
            Span<byte> jump = stackalloc byte[MinimumJumpBytes];
            // Anything but NOPs there means that the site that frees these bytes was not patched.
            if (!memory.TryRead(relay, jump) || jump.ContainsAnyExcept((byte)0x90) ||
                !TryWriteRelativeJump(jump, relay, trampolineCursor) ||
                !memory.TryWrite(trampolineCursor, trampoline) ||
                !memory.TryWrite(relay, jump))
            {
                return false;
            }

            originalPatch[0] = 0xEB;
            originalPatch[1] = unchecked((byte)(relay - (site.Address + ShortJumpBytes)));
        }
        else if (!TryWriteRelativeJump(originalPatch.AsSpan(0, 5), site.Address, trampolineCursor) ||
            !memory.TryWrite(trampolineCursor, trampoline))
        {
            return false;
        }

        if (!memory.TryWrite(site.Address, originalPatch))
        {
            return false;
        }

        trampolineCursor = AlignUp(trampolineCursor + (ulong)trampolineLength, 16);
        return true;
    }

    internal static bool TryWriteRelativeJump(Span<byte> destination, ulong instructionAddress, ulong targetAddress)
    {
        var displacement = unchecked((long)targetAddress - (long)(instructionAddress + 5));
        if (displacement < int.MinValue || displacement > int.MaxValue)
        {
            return false;
        }

        destination[0] = 0xE9;
        BinaryPrimitives.WriteInt32LittleEndian(destination[1..], (int)displacement);
        return true;
    }

    private static bool TryAllocateTrampolines(
        PhysicalVirtualMemory memory,
        ulong imageBase,
        ulong imageSize,
        ulong requiredBytes,
        IReadOnlyList<PatchSite> sites,
        out ulong address)
    {
        var minimumSite = sites.Min(static site => site.Address);
        var maximumReturn = sites.Max(static site => checked(site.Address + (ulong)site.ByteLength));
        // Keep the complete allocation in reach of every site and return address.
        // Leave room for the five-byte jump when calculating either displacement.
        var distance = MaximumRelativeJumpDistance - MinimumJumpBytes;
        var start = maximumReturn > distance ? maximumReturn - distance : AllocationAlignment;
        var end = minimumSite > ulong.MaxValue - distance ? ulong.MaxValue : minimumSite + distance;
        address = 0;
        if (start >= end) return false;
        var imageEnd = checked(imageBase + imageSize);
        var preferred = Math.Clamp(imageEnd, start, end);
        return memory.TryAllocateWithinRange(preferred, end, requiredBytes, out address) ||
            memory.TryAllocateWithinRange(start, preferred, requiredBytes, out address);
    }

    private static bool TryDecodeFunctionStarts(
        IVirtualMemory memory,
        IReadOnlyList<ProgramHeader> programHeaders,
        ulong imageBase,
        out ulong[] functionStarts)
    {
        foreach (var header in programHeaders)
        {
            if (header.HeaderType != ProgramHeaderType.GnuEhFrame ||
                header.MemorySize < 8 ||
                header.MemorySize > int.MaxValue)
            {
                continue;
            }

            var headerAddress = imageBase + header.VirtualAddress;
            var bytes = GC.AllocateUninitializedArray<byte>((int)header.MemorySize);
            if (!memory.TryRead(headerAddress, bytes) ||
                !EhFrameHeaderDecoder.TryDecode(bytes, headerAddress, out functionStarts))
            {
                continue;
            }

            return true;
        }

        functionStarts = Array.Empty<ulong>();
        return false;
    }

    private static ulong AlignUp(ulong value, ulong alignment) => checked((value + alignment - 1) & ~(alignment - 1));

    private readonly record struct DecodedInstruction(Instruction Instruction);

    /// <summary>
    /// A run of guest instructions relocated into one trampoline.
    /// <paramref name="CoreStart"/> and <paramref name="CoreCount"/> delimit the
    /// faultable instructions the RSP shift must bracket. Instructions outside
    /// that core run unshifted, which is what lets a span start before the
    /// faulting instruction and still relocate an RSP-relative one correctly.
    /// </summary>
    private readonly record struct PatchSite(
        ulong Address,
        int ByteLength,
        IList<Instruction> Instructions,
        int CoreStart,
        int CoreCount,
        Instruction? TerminalBranch = null);

    internal readonly record struct PatchResult
    {
        public int Functions { get; init; }

        public int RedZoneFunctions { get; init; }

        public int Instructions { get; init; }

        public int CandidateSites { get; init; }

        public int ShaInstructionCount { get; init; }

        public int Sse4aCandidates { get; init; }
        public int CacheLineCandidates { get; init; }
        public int CacheLineRewrites { get; init; }

        public int Sse4aRewrites { get; init; }

        public int TscCandidates { get; init; }

        public int TscInstructionCount { get; init; }

        public int TscRewrites { get; init; }

        public int TscTrapped { get; init; }

        public int PatchedSites { get; init; }

        public int FailedSites { get; init; }

        /// <summary>
        /// Faultable instructions inside a red-zone function that no trampoline
        /// span could cover. These stay unprotected and are not counted by
        /// <see cref="FailedSites"/>, which only tracks sites that were selected
        /// and then failed to patch.
        /// </summary>
        public int UnrelocatableSites { get; init; }

        public int ControlFlowRefusals { get; init; }

        public int BranchTargetRefusals { get; init; }

        public int StackRefusals { get; init; }

        public int TooShortRefusals { get; init; }

        public int IndirectBranchRefusals { get; init; }

        public ulong TrampolineBytes { get; init; }
    }

    private sealed class ArraySliceCodeReader : CodeReader
    {
        private readonly byte[] _bytes;
        private readonly int _end;
        private int _offset;

        public ArraySliceCodeReader(byte[] bytes, int offset, int length)
        {
            _bytes = bytes;
            _offset = offset;
            _end = checked(offset + length);
        }

        public bool CanRead => _offset < _end;

        public int Position { set => _offset = value; }

        public override int ReadByte() => _offset < _end ? _bytes[_offset++] : -1;
    }

    private sealed class ListCodeWriter : CodeWriter
    {
        private readonly List<byte> _bytes = new();

        public override void WriteByte(byte value) => _bytes.Add(value);

        public byte[] ToArray() => _bytes.ToArray();
    }

    private static class EhFrameHeaderDecoder
    {
        private const byte FormatMask = 0x0F;
        private const byte ApplicationMask = 0x70;
        private const byte PcRelative = 0x10;
        private const byte DataRelative = 0x30;
        private const byte Indirect = 0x80;
        private const byte Omit = 0xFF;

        public static bool TryDecode(ReadOnlySpan<byte> bytes, ulong address, out ulong[] starts)
        {
            starts = Array.Empty<ulong>();
            if (bytes.Length < 4 || bytes[0] != 1)
            {
                return false;
            }

            var cursor = 4;
            if (!TryReadPointer(bytes, ref cursor, bytes[1], address, out _) ||
                bytes[2] == Omit ||
                bytes[3] == Omit ||
                !TryReadPointer(bytes, ref cursor, bytes[2], address, out var count) ||
                count > (ulong)bytes.Length / 2 ||
                count > int.MaxValue)
            {
                return false;
            }

            var result = new ulong[(int)count];
            for (var index = 0; index < result.Length; index++)
            {
                if (!TryReadPointer(bytes, ref cursor, bytes[3], address, out result[index]) ||
                    !TryReadPointer(bytes, ref cursor, bytes[3], address, out _))
                {
                    starts = Array.Empty<ulong>();
                    return false;
                }
            }

            starts = result;
            return true;
        }

        private static bool TryReadPointer(
            ReadOnlySpan<byte> bytes,
            ref int cursor,
            byte encoding,
            ulong dataRelativeBase,
            out ulong value)
        {
            value = 0;
            if (encoding == Omit)
            {
                return false;
            }

            var fieldAddress = dataRelativeBase + (ulong)cursor;
            long signedValue;
            ulong unsignedValue;
            var isSigned = false;
            switch (encoding & FormatMask)
            {
                case 0x00 when TryTake(bytes, ref cursor, 8, out var native):
                    unsignedValue = BinaryPrimitives.ReadUInt64LittleEndian(native);
                    break;
                case 0x02 when TryTake(bytes, ref cursor, 2, out var unsigned16):
                    unsignedValue = BinaryPrimitives.ReadUInt16LittleEndian(unsigned16);
                    break;
                case 0x03 when TryTake(bytes, ref cursor, 4, out var unsigned32):
                    unsignedValue = BinaryPrimitives.ReadUInt32LittleEndian(unsigned32);
                    break;
                case 0x04 when TryTake(bytes, ref cursor, 8, out var unsigned64):
                    unsignedValue = BinaryPrimitives.ReadUInt64LittleEndian(unsigned64);
                    break;
                case 0x0A when TryTake(bytes, ref cursor, 2, out var signed16):
                    signedValue = BinaryPrimitives.ReadInt16LittleEndian(signed16);
                    unsignedValue = unchecked((ulong)signedValue);
                    isSigned = true;
                    break;
                case 0x0B when TryTake(bytes, ref cursor, 4, out var signed32):
                    signedValue = BinaryPrimitives.ReadInt32LittleEndian(signed32);
                    unsignedValue = unchecked((ulong)signedValue);
                    isSigned = true;
                    break;
                case 0x0C when TryTake(bytes, ref cursor, 8, out var signed64):
                    signedValue = BinaryPrimitives.ReadInt64LittleEndian(signed64);
                    unsignedValue = unchecked((ulong)signedValue);
                    isSigned = true;
                    break;
                default:
                    return false;
            }

            var relativeBase = (encoding & ApplicationMask) switch
            {
                0x00 => 0UL,
                PcRelative => fieldAddress,
                DataRelative => dataRelativeBase,
                _ => ulong.MaxValue,
            };
            if (relativeBase == ulong.MaxValue || (encoding & Indirect) != 0)
            {
                return false;
            }

            value = isSigned
                ? unchecked((ulong)((long)relativeBase + (long)unsignedValue))
                : checked(relativeBase + unsignedValue);
            return true;
        }

        private static bool TryTake(ReadOnlySpan<byte> bytes, ref int cursor, int length, out ReadOnlySpan<byte> value)
        {
            if (cursor < 0 || length < 0 || cursor > bytes.Length - length)
            {
                value = default;
                return false;
            }

            value = bytes.Slice(cursor, length);
            cursor += length;
            return true;
        }
    }
}
