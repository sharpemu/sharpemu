// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SharpEmu.Libs.Diagnostics;

// One line of the skip report: every event of one kind, reason and shader.
internal sealed record SkipEntry(
    SkipKind Kind,
    string Reason,
    ulong Shader,
    long Count,
    long Frames,
    long FirstFrame,
    long LastFrame,
    double FirstSeconds,
    IReadOnlyList<(ulong Address, ulong Size)> Resources,
    bool MoreResources);

internal sealed record SkipReportSnapshot(long Frames, double Seconds, long Events, long Overflow, IReadOnlyList<SkipEntry> Entries);

// The events of the skip report, merged by kind, reason and shader hash. Thread-safe: the command thread, the resolve
// workers and the render thread note events concurrently.
internal sealed class SkipLedger(int capacity = SkipLedger.DefaultCapacity)
{
    public const int DefaultCapacity = 4096;
    public const int ResourceSamples = 4;
    private const int TopByCount = 20;
    private const int TopByFirstFrame = 10;

    private readonly ConcurrentDictionary<(SkipKind Kind, string Reason, ulong Shader), Group> _groups = new();
    private readonly long _started = Stopwatch.GetTimestamp();
    private int _groupCount;
    private long _overflow;

    public void Note(SkipKind kind, string reason, ulong shader, ulong address, ulong size, long frame)
    {
        var key = (kind, reason, shader);
        if (!_groups.TryGetValue(key, out var group))
        {
            // ConcurrentDictionary.Count takes every lock: past the limit each new key would stall all noting threads.
            if (Volatile.Read(ref _groupCount) >= capacity)
            {
                Interlocked.Increment(ref _overflow);
                return;
            }

            var created = new Group(frame, Seconds());
            group = _groups.GetOrAdd(key, created);
            if (ReferenceEquals(group, created))
            {
                Interlocked.Increment(ref _groupCount);
            }
        }

        group.Add(frame, address, size);
    }

    // Entries ranked by count, then by the first frame they were seen in.
    public SkipReportSnapshot Capture(long frames)
    {
        var entries = new List<SkipEntry>(_groups.Count);
        long events = 0;
        foreach (var (key, group) in _groups)
        {
            var entry = group.ToEntry(key.Kind, key.Reason, key.Shader);
            events += entry.Count;
            entries.Add(entry);
        }

        entries.Sort(static (left, right) => left.Count != right.Count
            ? right.Count.CompareTo(left.Count)
            : left.FirstFrame.CompareTo(right.FirstFrame));
        return new SkipReportSnapshot(frames, Seconds(), events, Interlocked.Read(ref _overflow), entries);
    }

    private double Seconds() => (Stopwatch.GetTimestamp() - _started) / (double)Stopwatch.Frequency;

    public static void WriteJson(Stream stream, SkipReportSnapshot snapshot)
    {
        using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteNumber("version", 1);
        json.WriteNumber("frames", snapshot.Frames);
        json.WriteNumber("seconds", Math.Round(snapshot.Seconds, 1));
        json.WriteNumber("events", snapshot.Events);
        json.WriteNumber("overflowEvents", snapshot.Overflow);
        json.WriteStartArray("entries");
        foreach (var entry in snapshot.Entries)
        {
            json.WriteStartObject();
            json.WriteString("kind", entry.Kind.ToString());
            json.WriteString("reason", entry.Reason);
            json.WriteString("shader", Hex(entry.Shader));
            json.WriteNumber("count", entry.Count);
            json.WriteNumber("frames", entry.Frames);
            json.WriteNumber("firstFrame", entry.FirstFrame);
            json.WriteNumber("lastFrame", entry.LastFrame);
            json.WriteNumber("firstSeconds", Math.Round(entry.FirstSeconds, 1));
            json.WriteStartArray("resources");
            foreach (var (address, size) in entry.Resources)
            {
                json.WriteStartObject();
                json.WriteString("address", Hex(address));
                json.WriteString("size", Hex(size));
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteBoolean("moreResources", entry.MoreResources);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
    }

    public static string FormatText(SkipReportSnapshot snapshot)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"[GPU][SKIP_REPORT] {snapshot.Entries.Count} kinds of skipped guest work, {snapshot.Events} events, {snapshot.Frames} frames, {snapshot.Seconds:F1} s");
        if (snapshot.Overflow != 0)
        {
            text.Append(CultureInfo.InvariantCulture, $", {snapshot.Overflow} events past the {DefaultCapacity}-entry limit not listed");
        }

        text.AppendLine();
        if (snapshot.Entries.Count == 0)
        {
            return text.ToString();
        }

        text.AppendLine("Most frequent:");
        AppendTable(text, snapshot.Entries.Take(TopByCount));
        var earliest = snapshot.Entries.Skip(TopByCount).OrderBy(static entry => entry.FirstFrame).Take(TopByFirstFrame).ToList();
        if (earliest.Count != 0)
        {
            text.AppendLine("Earliest of the rest:");
            AppendTable(text, earliest);
        }

        return text.ToString();
    }

    private static void AppendTable(StringBuilder text, IEnumerable<SkipEntry> entries)
    {
        text.AppendLine("       count   frames    first  kind                  shader              resource                    reason");
        foreach (var entry in entries)
        {
            var resource = entry.Resources.Count == 0
                ? "-"
                : $"0x{entry.Resources[0].Address:X}+0x{entry.Resources[0].Size:X}" +
                  (entry.Resources.Count > 1 || entry.MoreResources ? $" (+{(entry.MoreResources ? "more" : (entry.Resources.Count - 1).ToString(CultureInfo.InvariantCulture))})" : string.Empty);
            text.Append(CultureInfo.InvariantCulture,
                $"{entry.Count,12} {entry.Frames,8} {entry.FirstFrame,8}  {entry.Kind,-20}  {Hex(entry.Shader),-18}  {resource,-26}  {entry.Reason}");
            text.AppendLine();
        }
    }

    private static string Hex(ulong value) => value == 0 ? "-" : $"0x{value:X16}";

    private sealed class Group(long firstFrame, double firstSeconds)
    {
        private readonly List<(ulong Address, ulong Size)> _resources = new(1);
        private long _count;
        private long _frames;
        private long _lastFrame = -1;
        private ulong _lastAddress;
        private bool _moreResources;

        public void Add(long frame, ulong address, ulong size)
        {
            Interlocked.Increment(ref _count);
            if (Interlocked.Exchange(ref _lastFrame, frame) != frame)
            {
                Interlocked.Increment(ref _frames);
            }

            if (address == 0 || Volatile.Read(ref _lastAddress) == address || Volatile.Read(ref _moreResources))
            {
                return;
            }

            lock (_resources)
            {
                Volatile.Write(ref _lastAddress, address);
                if (_resources.Exists(resource => resource.Address == address))
                {
                    return;
                }

                if (_resources.Count < ResourceSamples)
                {
                    _resources.Add((address, size));
                }
                else
                {
                    _moreResources = true;
                }
            }
        }

        public SkipEntry ToEntry(SkipKind kind, string reason, ulong shader)
        {
            lock (_resources)
            {
                return new SkipEntry(kind, reason, shader, Interlocked.Read(ref _count), Interlocked.Read(ref _frames), firstFrame,
                    Interlocked.Read(ref _lastFrame), firstSeconds, _resources.ToArray(), _moreResources);
            }
        }
    }
}
