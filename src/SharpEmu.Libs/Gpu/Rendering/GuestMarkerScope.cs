// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using System.Text;

namespace SharpEmu.Libs.Gpu.Rendering;

// One level of a queue's debug-marker stack (sceAgcDcbPushMarker). Scopes never change, so a draw keeps the stack it was
// issued under by reference and any recording thread can label it. An instant scope (sceAgcDcbSetMarker) names a point,
// not a region: it labels the next command only.
public sealed class GuestMarkerScope
{
    private GuestMarkerScope(GuestMarkerScope? parent, string name, byte[] label, bool instant)
    {
        Parent = parent;
        Name = name;
        Label = label;
        Instant = instant;
        Depth = (parent?.Depth ?? 0) + 1;
    }

    public GuestMarkerScope? Parent { get; }

    public string Name { get; }

    // The name as UTF-8 with its terminator, as debug-utils labels take it.
    public byte[] Label { get; }

    public bool Instant { get; }

    public int Depth { get; }

    // Guest bytes kept of a marker name; a longer name is cut.
    public const int MaximumNameBytes = 256;

    // The marker packet carries the guest's string in its payload: bytes up to the first NUL. The guest's bytes need not
    // be UTF-8, so the label is the decoded name (invalid bytes replaced) encoded again: always valid for debug-utils.
    public static GuestMarkerScope Create(GuestMarkerScope? parent, ReadOnlySpan<uint> payload, bool instant = false)
    {
        var name = NameOf(payload);
        var label = new byte[Encoding.UTF8.GetByteCount(name) + 1];
        Encoding.UTF8.GetBytes(name, label);
        return new GuestMarkerScope(parent, name, label, instant);
    }

    public static string NameOf(ReadOnlySpan<uint> payload)
    {
        var bytes = MemoryMarshal.AsBytes(payload);
        var end = bytes.IndexOf((byte)0);
        var text = end >= 0 ? bytes[..end] : bytes;
        return Encoding.UTF8.GetString(text[..Math.Min(text.Length, MaximumNameBytes)]);
    }

    // The innermost scope both stacks share, or null when they share none.
    public static GuestMarkerScope? CommonAncestor(GuestMarkerScope? left, GuestMarkerScope? right)
    {
        while (left is not null && right is not null && !ReferenceEquals(left, right))
        {
            if (left.Depth >= right.Depth)
            {
                left = left.Parent;
            }
            else
            {
                right = right.Parent;
            }
        }

        return left is null || right is null ? null : left;
    }

    public override string ToString() => Parent is null ? Name : $"{Parent}/{Name}";
}

// A queue's marker stack as its packets push and pop it. Pushes past MaximumDepth are counted, not kept, so the pops that
// match them leave the kept scopes alone; a pop with nothing pushed is ignored.
public sealed class GuestMarkerStack
{
    public const int MaximumDepth = 32;

    private int _overflow;

    public GuestMarkerScope? Current { get; private set; }

    // False when the push is past MaximumDepth (counted, not kept).
    public bool Push(ReadOnlySpan<uint> payload)
    {
        if (Current?.Depth >= MaximumDepth)
        {
            _overflow++;
            return false;
        }

        Current = GuestMarkerScope.Create(Current, payload);
        return true;
    }

    // False when no push matches the pop.
    public bool Pop()
    {
        if (_overflow != 0)
        {
            _overflow--;
            return true;
        }

        if (Current is null)
        {
            return false;
        }

        Current = Current.Parent;
        return true;
    }

    public void Reset()
    {
        Current = null;
        _overflow = 0;
    }
}
