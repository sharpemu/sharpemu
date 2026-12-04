// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.Libs.Gpu.Rendering;

namespace SharpEmu.Libs.Gpu.Vulkan;

// The debug-utils label commands (vkCmdBegin/Insert/EndDebugUtilsLabelEXT) on a command buffer handle.
internal interface IDebugLabelCommands
{
    void Begin(nint commandBuffer, ReadOnlySpan<byte> label, LabelColor color);

    void Insert(nint commandBuffer, ReadOnlySpan<byte> label, LabelColor color);

    void End(nint commandBuffer);
}

internal readonly record struct LabelColor(float Red, float Green, float Blue);

// Keeps the labels of every recording command buffer balanced. Guest marker scopes can span many command buffers (several
// threads record slices of one stream), so each buffer opens the scopes its commands run under, closes the ones they leave
// and, when it ends, closes whatever is still open. A command's own label always opens and closes in one buffer.
internal sealed class CommandLabelTracker(IDebugLabelCommands commands)
{
    public static readonly LabelColor GuestMarkerColor = new(1.00f, 0.60f, 0.10f);
    public static readonly LabelColor CommandColor = new(0.20f, 0.60f, 1.00f);

    private sealed class OpenLabels
    {
        public GuestMarkerScope? Scope;
        public bool Command;
    }

    private readonly ConcurrentDictionary<nint, OpenLabels> _open = new();

    // The presenter's tracker while its device records debug labels; VulkanCommandPool closes buffers through it.
    public static CommandLabelTracker? Active { get; set; }

    public void Begin(nint commandBuffer, GuestMarkerScope? scope, ReadOnlySpan<byte> label)
    {
        var open = _open.GetOrAdd(commandBuffer, static _ => new OpenLabels());
        if (open.Command)
        {
            commands.End(commandBuffer);
            open.Command = false;
        }

        var target = scope is { Instant: true } ? scope.Parent : scope;
        var common = GuestMarkerScope.CommonAncestor(open.Scope, target);
        for (var closing = open.Scope; !ReferenceEquals(closing, common); closing = closing!.Parent)
        {
            commands.End(commandBuffer);
        }

        OpenBelow(commandBuffer, common, target);
        open.Scope = target;
        if (scope is { Instant: true })
        {
            commands.Insert(commandBuffer, scope.Label, GuestMarkerColor);
        }

        commands.Begin(commandBuffer, label, CommandColor);
        open.Command = true;
    }

    public void End(nint commandBuffer)
    {
        if (_open.TryGetValue(commandBuffer, out var open) && open.Command)
        {
            commands.End(commandBuffer);
            open.Command = false;
        }
    }

    // Before vkEndCommandBuffer: the buffer's labels close, and a buffer that records again starts with none open.
    public void Close(nint commandBuffer)
    {
        if (!_open.TryRemove(commandBuffer, out var open))
        {
            return;
        }

        if (open.Command)
        {
            commands.End(commandBuffer);
        }

        for (var scope = open.Scope; scope is not null; scope = scope.Parent)
        {
            commands.End(commandBuffer);
        }
    }

    // Opens the scopes from below common down to target, outermost first.
    private void OpenBelow(nint commandBuffer, GuestMarkerScope? common, GuestMarkerScope? target)
    {
        if (target is null || ReferenceEquals(target, common))
        {
            return;
        }

        OpenBelow(commandBuffer, common, target.Parent);
        commands.Begin(commandBuffer, target.Label, GuestMarkerColor);
    }
}
