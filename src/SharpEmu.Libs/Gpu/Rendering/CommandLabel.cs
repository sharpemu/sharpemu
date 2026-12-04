// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text.Unicode;

namespace SharpEmu.Libs.Gpu.Rendering;

// Vulkan debug labels for guest commands, so RenderDoc, Nsight and validation messages name guest passes and shaders: each
// draw and dispatch gets a label with its guest shader hashes, inside labels for the guest's own debug markers. Controlled
// solely by SHARPEMU_VK_DEBUG_LABELS=1 (SHARPEMU_VK_VALIDATION=1 and SHARPEMU_TRACE_DRAW_INDEX_COUNT keep debug-utils
// object names and draw trace markers without enabling guest markers or per-command labels); off, no marker is decoded and
// no label is formatted.
public static class GuestCommandLabels
{
    public static readonly bool Enabled = IsEnabled(Environment.GetEnvironmentVariable("SHARPEMU_VK_DEBUG_LABELS"));

    internal static bool IsEnabled(string? debugLabelsValue) =>
        string.Equals(debugLabelsValue, "1", StringComparison.Ordinal);
}

public enum CommandLabelKind
{
    Draw,
    Dispatch,
    Clear,
    Resolve,
    DepthCopy,
}

// What one guest command's label says: its kind, its guest shader hashes (vertex and pixel, or compute; zero = none), its
// position in the command stream and its submission.
public readonly record struct CommandLabel(CommandLabelKind Kind, ulong FirstHash, ulong SecondHash, long Sequence, ulong SubmitId)
{
    // Room for the longest label with its terminator.
    public const int MaximumBytes = 128;

    // The label as UTF-8 with its terminator, in destination (at least MaximumBytes long).
    public ReadOnlySpan<byte> Format(Span<byte> destination)
    {
        bool written;
        int length;
        switch (Kind)
        {
            case CommandLabelKind.Draw when SecondHash != 0:
                written = Utf8.TryWrite(destination, $"draw vs=0x{FirstHash:X16} ps=0x{SecondHash:X16} #{Sequence} sub {SubmitId}\0", out length);
                break;
            case CommandLabelKind.Draw:
                written = Utf8.TryWrite(destination, $"draw vs=0x{FirstHash:X16} #{Sequence} sub {SubmitId}\0", out length);
                break;
            case CommandLabelKind.Dispatch:
                written = Utf8.TryWrite(destination, $"dispatch cs=0x{FirstHash:X16} #{Sequence} sub {SubmitId}\0", out length);
                break;
            default:
                written = Utf8.TryWrite(destination, $"{KindName(Kind)} #{Sequence} sub {SubmitId}\0", out length);
                break;
        }

        return written ? destination[..length] : "command\0"u8;
    }

    private static string KindName(CommandLabelKind kind) => kind switch
    {
        CommandLabelKind.Clear => "clear",
        CommandLabelKind.Resolve => "resolve",
        CommandLabelKind.DepthCopy => "depth copy",
        _ => "command",
    };
}
