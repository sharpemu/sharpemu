// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace SharpEmu.Libs.Diagnostics;

// What the emulator did instead of the guest work it was asked for.
public enum SkipKind
{
    // A dispatch wrote surface metadata (HTile, CMask, FMask or DCC) and the image cache took no state from it, so the
    // host image keeps what the guest meant to clear or change.
    MetadataWriteIgnored,
    DispatchDropped,
    DrawDropped,
    // Guest state the emulator does not support: the operation is approximated or left out.
    Unsupported,
}

// The skip report: one ranked list of the guest work the emulator ignored, refused, dropped or approximated in a run.
// SHARPEMU_SKIP_REPORT=1 writes skip-report-<time>.json and .txt to user/logs under the data root, any other value
// except 0 names the directory. The files are rewritten every ten seconds and at exit. Off, Note costs one static
// read; on, one dictionary lookup per event. See docs/skip-report.md.
public static class SkipReport
{
    private const string EnvironmentVariable = "SHARPEMU_SKIP_REPORT";
    private static readonly long WriteInterval = Stopwatch.Frequency * 10;

    private static readonly string? OutputBase = ResolveOutputBase(Environment.GetEnvironmentVariable(EnvironmentVariable));

    public static readonly bool Enabled = OutputBase is not null;

    private static readonly object WriteGate = Enabled ? new() : null!;
    private static readonly SkipLedger? Ledger = Enabled ? Start() : null;
    private static long _frame;
    private static long _nextWrite;
    private static int _writing;

    // Records one skipped operation. The reason is a short constant sentence (it groups the events with the kind and
    // the shader hash); address and size name the guest resource the operation touched.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Note(SkipKind kind, string reason, ulong shader = 0, ulong address = 0, ulong size = 0)
    {
        if (Enabled)
        {
            Ledger!.Note(kind, reason, shader, address, size, Volatile.Read(ref _frame));
        }
    }

    // Called once per presented frame: the frame number events carry, and the clock of the periodic file write.
    public static void RecordFrame()
    {
        if (!Enabled)
        {
            return;
        }

        Interlocked.Increment(ref _frame);
        var now = Stopwatch.GetTimestamp();
        if (now < Volatile.Read(ref _nextWrite) || Interlocked.Exchange(ref _writing, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _nextWrite, now + WriteInterval);
        ThreadPool.UnsafeQueueUserWorkItem(static _ =>
        {
            try
            {
                Write();
            }
            finally
            {
                Volatile.Write(ref _writing, 0);
            }
        }, null);
    }

    internal static string? ResolveOutputBase(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim() == "0")
        {
            return null;
        }

        var directory = value.Trim() == "1" ? Path.Combine(SharpEmuPaths.DataRoot, "user", "logs") : value.Trim();
        return Path.Combine(directory, $"skip-report-{DateTime.Now:yyyyMMdd-HHmmss}");
    }

    private static SkipLedger Start()
    {
        AppDomain.CurrentDomain.ProcessExit += static (_, _) =>
        {
            var snapshot = Write();
            if (snapshot is not null)
            {
                Console.Error.Write(SkipLedger.FormatText(snapshot));
            }
        };
        Console.Error.WriteLine($"[GPU][SKIP_REPORT] Writing {OutputBase}.json and .txt every 10 s and at exit.");
        return new SkipLedger();
    }

    private static SkipReportSnapshot? Write()
    {
        lock (WriteGate)
        {
            return WriteFiles(Ledger!, OutputBase!, Volatile.Read(ref _frame));
        }
    }

    // Runs on the thread pool and at exit: a report that cannot be written is logged, never thrown into the game.
    internal static SkipReportSnapshot? WriteFiles(SkipLedger ledger, string outputBase, long frames)
    {
        try
        {
            var snapshot = ledger.Capture(frames);
            Directory.CreateDirectory(Path.GetDirectoryName(outputBase)!);
            Replace(outputBase + ".json", stream => SkipLedger.WriteJson(stream, snapshot));
            Replace(outputBase + ".txt", stream =>
            {
                using var writer = new StreamWriter(stream);
                writer.Write(SkipLedger.FormatText(snapshot));
            });
            return snapshot;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[GPU][SKIP_REPORT] The report could not be written: {exception.Message}");
            return null;
        }
    }

    // A reader never sees a half-written file.
    private static void Replace(string path, Action<Stream> write)
    {
        var temporary = path + ".tmp";
        using (var stream = File.Create(temporary))
        {
            write(stream);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
