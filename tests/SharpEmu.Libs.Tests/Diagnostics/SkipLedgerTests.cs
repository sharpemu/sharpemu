// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text.Json;
using SharpEmu.Libs.Diagnostics;
using Xunit;

namespace SharpEmu.Libs.Tests.Diagnostics;

public sealed class SkipLedgerTests
{
    private const string Clear = "HTile rewritten in place over part of the surface";
    private const string Rejected = "shader rejected";

    [Fact]
    public void Events_of_one_kind_reason_and_shader_merge_into_one_entry()
    {
        var ledger = new SkipLedger();
        ledger.Note(SkipKind.MetadataWriteIgnored, Clear, 0xA, 0x1000, 0x80, frame: 3);
        ledger.Note(SkipKind.MetadataWriteIgnored, Clear, 0xA, 0x1000, 0x80, frame: 3);
        ledger.Note(SkipKind.MetadataWriteIgnored, Clear, 0xA, 0x1000, 0x80, frame: 5);
        ledger.Note(SkipKind.MetadataWriteIgnored, Clear, 0xB, 0x1000, 0x80, frame: 5);
        ledger.Note(SkipKind.DispatchDropped, Clear, 0xA, 0, 0, frame: 6);

        var snapshot = ledger.Capture(frames: 7);

        Assert.Equal(3, snapshot.Entries.Count);
        Assert.Equal(5, snapshot.Events);
        var first = snapshot.Entries[0];
        Assert.Equal((SkipKind.MetadataWriteIgnored, 0xAUL, 3L, 2L, 3L, 5L), (first.Kind, first.Shader, first.Count, first.Frames, first.FirstFrame, first.LastFrame));
        Assert.Equal(new[] { (0x1000UL, 0x80UL) }, first.Resources);
    }

    [Fact]
    public void Entries_rank_by_count_then_by_first_frame()
    {
        var ledger = new SkipLedger();
        ledger.Note(SkipKind.DrawDropped, Rejected, 1, 0, 0, frame: 9);
        ledger.Note(SkipKind.DrawDropped, Rejected, 2, 0, 0, frame: 4);
        ledger.Note(SkipKind.DrawDropped, Rejected, 3, 0, 0, frame: 1);
        ledger.Note(SkipKind.DrawDropped, Rejected, 3, 0, 0, frame: 2);

        Assert.Equal(new[] { 3UL, 2UL, 1UL }, ledger.Capture(10).Entries.Select(entry => entry.Shader));
    }

    [Fact]
    public void An_entry_keeps_the_first_distinct_resources_and_marks_the_rest()
    {
        var ledger = new SkipLedger();
        for (var index = 0UL; index < SkipLedger.ResourceSamples + 2; index++)
        {
            ledger.Note(SkipKind.Unsupported, Rejected, 0, 0x1000 * (index + 1), 0x10, frame: 0);
            ledger.Note(SkipKind.Unsupported, Rejected, 0, 0x1000, 0x10, frame: 0);
        }

        var entry = Assert.Single(ledger.Capture(1).Entries);
        Assert.Equal(SkipLedger.ResourceSamples, entry.Resources.Count);
        Assert.Equal(0x1000UL, entry.Resources[0].Address);
        Assert.True(entry.MoreResources);
    }

    [Fact]
    public void Events_past_the_entry_limit_are_counted_but_not_listed()
    {
        var ledger = new SkipLedger(capacity: 2);
        ledger.Note(SkipKind.DrawDropped, Rejected, 1, 0, 0, 0);
        ledger.Note(SkipKind.DrawDropped, Rejected, 2, 0, 0, 0);
        ledger.Note(SkipKind.DrawDropped, Rejected, 3, 0, 0, 0);
        ledger.Note(SkipKind.DrawDropped, Rejected, 1, 0, 0, 0);

        var snapshot = ledger.Capture(1);
        Assert.Equal(2, snapshot.Entries.Count);
        Assert.Equal(1, snapshot.Overflow);
        Assert.Contains("1 events past the", SkipLedger.FormatText(snapshot));
    }

    [Fact]
    public void Concurrent_notes_lose_no_event()
    {
        var ledger = new SkipLedger();
        Parallel.For(0, 8, worker =>
        {
            for (var index = 0; index < 10_000; index++)
            {
                ledger.Note(SkipKind.DispatchDropped, Rejected, (ulong)(index % 4), (ulong)worker * 0x100, 0x100, index / 100);
            }
        });

        var snapshot = ledger.Capture(100);
        Assert.Equal(80_000, snapshot.Events);
        Assert.All(snapshot.Entries, entry => Assert.Equal(20_000, entry.Count));
    }

    [Fact]
    public void The_json_report_lists_each_entry_with_its_resource()
    {
        var ledger = new SkipLedger();
        ledger.Note(SkipKind.MetadataWriteIgnored, Clear, 0x0123456789ABCDEF, 0x200730000, 0x8000, frame: 12);
        using var stream = new MemoryStream();
        SkipLedger.WriteJson(stream, ledger.Capture(40));

        using var json = JsonDocument.Parse(stream.ToArray());
        var root = json.RootElement;
        Assert.Equal(40, root.GetProperty("frames").GetInt64());
        Assert.Equal(1, root.GetProperty("events").GetInt64());
        var entry = Assert.Single(root.GetProperty("entries").EnumerateArray().ToList());
        Assert.Equal("MetadataWriteIgnored", entry.GetProperty("kind").GetString());
        Assert.Equal(Clear, entry.GetProperty("reason").GetString());
        Assert.Equal("0x0123456789ABCDEF", entry.GetProperty("shader").GetString());
        Assert.Equal(12, entry.GetProperty("firstFrame").GetInt64());
        var resource = Assert.Single(entry.GetProperty("resources").EnumerateArray().ToList());
        Assert.Equal("0x0000000200730000", resource.GetProperty("address").GetString());
        Assert.Equal("0x0000000000008000", resource.GetProperty("size").GetString());
    }

    [Fact]
    public void The_text_summary_names_the_top_entries()
    {
        var ledger = new SkipLedger();
        ledger.Note(SkipKind.MetadataWriteIgnored, Clear, 0x0123456789ABCDEF, 0x200730000, 0x8000, frame: 12);
        var text = SkipLedger.FormatText(ledger.Capture(40));

        Assert.Contains("1 kinds of skipped guest work, 1 events, 40 frames", text);
        Assert.Contains("Most frequent:", text);
        Assert.Contains("0x0123456789ABCDEF", text);
        Assert.Contains("0x200730000+0x8000", text);
        Assert.Contains(Clear, text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    public void The_report_is_off_unless_the_variable_is_set(string? value) =>
        Assert.Null(SkipReport.ResolveOutputBase(value));

    [Fact]
    public void The_report_goes_to_the_log_folder_or_the_named_folder()
    {
        Assert.StartsWith(Path.Combine(SharpEmuPaths.DataRoot, "user", "logs", "skip-report-"), SkipReport.ResolveOutputBase("1"));
        var folder = Path.Combine(Path.GetTempPath(), "skip-report-test");
        Assert.StartsWith(Path.Combine(folder, "skip-report-"), SkipReport.ResolveOutputBase(folder));
    }

    // The write runs on the thread pool: a folder it cannot use must not throw into the emulator.
    [Fact]
    public void A_report_that_cannot_be_written_is_skipped()
    {
        var invalid = Path.Combine(Path.GetTempPath(), "skip-report-" + (char)0, "skip-report");

        Assert.Null(SkipReport.WriteFiles(new SkipLedger(), invalid, frames: 1));
    }
}
