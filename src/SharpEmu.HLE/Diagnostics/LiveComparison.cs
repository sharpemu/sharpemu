// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SharpEmu.HLE.Diagnostics;

public static class LiveComparison
{
    public const string NoSliceStores = "no_stores";
    public const string NoCopyMirror = "no_copy_mirror";
    public const string NoTicketsPastWaits = "no_past_waits";
    public const string NormalPriority = "priority";
    public const string NoDirectPackets = "no_direct_packets";
    public const string NoDirectTables = "no_direct_tables";
    public const string NoDirectDraws = "no_direct_draws";
    public const string NoDirectStrands = "no_direct_strands";
    private const string Baseline = "base";
    private const int SlotMilliseconds = 5000;
    private const int SettleMilliseconds = 1000;

    private static readonly string[] _known =
        [NoSliceStores, NoCopyMirror, NoTicketsPastWaits, NormalPriority, NoDirectPackets, NoDirectTables, NoDirectDraws, NoDirectStrands];
    private static readonly string[] _variants = Parse(Environment.GetEnvironmentVariable("SHARPEMU_COMPARE"));
    public static readonly bool Enabled = _variants.Length != 0;

    private static readonly object _gate = new();
    private static volatile string _current = Baseline;
    private static long _settledAt = long.MaxValue;
    private static long _firstFrame;
    private static long _lastFrame;
    private static int _frames;
    private static double _firstBusy;
    private static double _lastBusy;

    public static event Action? Changed;

    public static bool IsActive(string variant) => Enabled && ReferenceEquals(_current, variant);

    public static void Start()
    {
        if (Enabled)
        {
            new Thread(Run) { IsBackground = true, Name = "SharpEmu live comparison" }.Start();
        }
    }

    public static void NoteFrame()
    {
        if (!Enabled)
        {
            return;
        }

        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            if (now < _settledAt)
            {
                return;
            }

            if (_frames++ == 0)
            {
                _firstFrame = now;
                _firstBusy = BusyMilliseconds();
            }

            _lastFrame = now;
            _lastBusy = BusyMilliseconds();
        }
    }

    private static double BusyMilliseconds() =>
        OperatingSystem.IsWindows() && GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user) ? (kernel + user) / 1e4 : 0;

    [DllImport("kernel32")]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(nint thread, out long creation, out long exit, out long kernel, out long user);

    private static string[] Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "0")
        {
            return [];
        }

        return value is "1" or "all"
            ? _known
            : _known.Where(name => value.Split(',', StringSplitOptions.TrimEntries).Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray();
    }

    private static void Run()
    {
        Console.Error.WriteLine($"[PERF][COMPARE] variants={string.Join(",", _variants)} slot_ms={SlotMilliseconds} settle_ms={SettleMilliseconds}");
        for (var round = 1; ; round++)
        {
            for (var index = 0; index < _variants.Length; index++)
            {
                if (index % 2 == 0)
                {
                    Measure(round, Baseline);
                }

                Measure(round, _variants[(index + round - 1) % _variants.Length]);
            }
        }
    }

    private static void Measure(int round, string variant)
    {
        lock (_gate)
        {
            _current = variant;
            _frames = 0;
            _settledAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * SettleMilliseconds / 1000;
        }

        Changed?.Invoke();
        Thread.Sleep(SlotMilliseconds);
        lock (_gate)
        {
            var fps = _frames > 1 ? (_frames - 1) * (double)Stopwatch.Frequency / (_lastFrame - _firstFrame) : 0;
            Console.Error.WriteLine(FormattableString.Invariant($"[PERF][COMPARE] round={round} variant={variant} fps={fps:F2} frames={_frames} render_ms={(_frames > 1 ? (_lastBusy - _firstBusy) / (_frames - 1) : 0):F2}"));
        }
    }
}
