// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text;

namespace SharpEmu.HLE;

// SHARPEMU_TRACE_BRANCH_PATHS=1: counts how often each risky path of the Horizon boot branch runs, so other games can be
// compared against the base branch. Lives in SharpEmu.HLE because the shader translator, the GPU layer and the kernel
// layer all reference it. Disabled, a hook is one static readonly bool test. Enabled, a hook is one Interlocked add and a
// summary line goes to Console.Error every 10 seconds with totals and the deltas since the previous line.
public static class BranchPathCounters
{
    public enum Path
    {
        RawReadPublishes,
        RawReadPublishBytes,
        RawWritePublishes,
        WorkerSerialImagePublication,
        SampleZeroPrograms,
        SampleZeroDraws,
        SparseArenas,
        SparseBoundBytes,
        LargeBufferTrims,
        MinLodFirstLevel,
        StreamedChainReleases,
        NullNoHardwareLayout,
        NullOutsideGpuMemory,
        NullFmaskOneFragment,
        NullDirectTextureSkips,
        VolumeGathers,
        MixedSampleDraws,
        MixedSampleFallbackDraws,
        AprIdProbes,
    }

    private static readonly string[] Names =
    [
        "rawReadPublishes", "rawReadPublishBytes", "rawWritePublishes", "workerSerialImagePublication",
        "sampleZeroPrograms", "sampleZeroDraws", "sparseArenas", "sparseBoundBytes", "largeBufferTrims",
        "minLodFirstLevel", "streamedChainReleases", "nullNoHardwareLayout", "nullOutsideGpuMemory",
        "nullFmaskOneFragment", "nullDirectTextureSkips", "volumeGathers", "mixedSampleDraws",
        "mixedSampleFallbackDraws", "aprIdProbes",
    ];

    public static readonly bool Enabled = Environment.GetEnvironmentVariable("SHARPEMU_TRACE_BRANCH_PATHS") == "1";

    private static readonly long[] Totals = new long[Names.Length];
    private static readonly long[] Previous = new long[Names.Length];
    private static Timer? _timer;

    // Callers test Enabled first, so a disabled hook costs one static readonly bool test.
    public static void Add(Path path, long amount = 1)
    {
        EnsureStarted();
        Interlocked.Add(ref Totals[(int)path], amount);
    }

    private static int _started;

    private static void EnsureStarted()
    {
        if (Volatile.Read(ref _started) != 0 || Interlocked.Exchange(ref _started, 1) != 0)
            return;
        _timer = new Timer(_ => Print(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    }

    private static void Print()
    {
        var line = new StringBuilder("[GPU][INFO] Branch paths:");
        lock (Previous)
        {
            for (var i = 0; i < Names.Length; i++)
            {
                var total = Interlocked.Read(ref Totals[i]);
                line.Append(' ').Append(Names[i]).Append('=').Append(total).Append("(+").Append(total - Previous[i]).Append(')');
                Previous[i] = total;
            }
        }

        Console.Error.WriteLine(line.ToString());
    }
}
