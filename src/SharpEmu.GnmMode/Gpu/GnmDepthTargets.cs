// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE;
using SharpEmu.GnmMode.Libraries.VideoOut;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;

namespace SharpEmu.GnmMode.Gpu;

internal static class GnmDepthTargets
{
    private const uint DepthSetupFirst = 0x010;
    private const uint DepthSetupCount = 8;
    private const uint DepthSlice = 0x017;
    private const uint RequestedDepthControl = 0x401;
    private const uint RequestedRenderControl = 0x402;
    private const uint DepthMacroRows = 128;
    private static readonly ConcurrentDictionary<(ulong Guest, Plane Plane), Shadow> Shadows = new();
    private static readonly ConcurrentDictionary<string, byte> ReportedBindings = new();
    private static ICpuMemory? _memory;
    private static int _layoutVersion;

    private enum Plane { Depth, Stencil }

    private readonly record struct Shadow(ulong Address, ulong Size);

    internal sealed class GuestPlanes
    {
        public ulong ZRead;
        public ulong ZWrite;
        public ulong StencilRead;
        public ulong StencilWrite;
        public ulong Htile;
        public uint SliceTiles;
        public int TranslatedVersion;
        public int TranslatedGeneration;
    }

    internal static void NoteLayoutChange() => Interlocked.Increment(ref _layoutVersion);

    internal static void Reset(ICpuMemory memory)
    {
        _memory = memory;
        Shadows.Clear();
        NoteLayoutChange();
        ReportedBindings.Clear();
    }

    internal static bool Touches(uint start, uint count) =>
        Overlaps(start, count, ContextRegisterOffset.DbDepthControl, 1) ||
        Overlaps(start, count, ContextRegisterOffset.DbRenderControl, 1) ||
        Overlaps(start, count, ContextRegisterOffset.DbDepthView, 1) ||
        Overlaps(start, count, ContextRegisterOffset.DbHtileDataBase, 1) ||
        Overlaps(start, count, DepthSetupFirst, DepthSetupCount);

    internal static bool Places(uint start, uint count) =>
        Overlaps(start, count, ContextRegisterOffset.DbDepthSizeXy, 1) ||
        Overlaps(start, count, ContextRegisterOffset.DbZReadBaseHi, ContextRegisterOffset.DbHtileDataBaseHi - ContextRegisterOffset.DbZReadBaseHi + 1);

    internal static bool TryWriteControl(GpuCommandInterpreter interpreter, in PacketContext packet, GuestPlanes guest, uint offset, uint value)
    {
        if (guest.TranslatedGeneration != interpreter.TypedRegisters.ContextGeneration || guest.TranslatedVersion != Volatile.Read(ref _layoutVersion))
            return false;
        GnmCommandPackets.KeepRawRegister(interpreter, offset == ContextRegisterOffset.DbDepthControl ? RequestedDepthControl : RequestedRenderControl, value);
        WriteControls(interpreter, in packet);
        return true;
    }

    internal static void Observe(GpuCommandInterpreter interpreter, in PacketContext packet, uint start, ReadOnlySpan<uint> values)
    {
        var guest = GnmRegisterPackets.Of(interpreter).DepthPlanes;
        for (var index = 0; index < values.Length; index++)
        {
            var address = (ulong)values[index] << 8;
            switch (start + (uint)index)
            {
                case ContextRegisterOffset.DbDepthControl:
                    GnmCommandPackets.KeepRawRegister(interpreter, RequestedDepthControl, values[index]);
                    break;
                case ContextRegisterOffset.DbRenderControl:
                    GnmCommandPackets.KeepRawRegister(interpreter, RequestedRenderControl, values[index]);
                    break;
                case ContextRegisterOffset.DbZReadBase: guest.ZRead = address; break;
                case ContextRegisterOffset.DbZWriteBase: guest.ZWrite = address; break;
                case ContextRegisterOffset.DbStencilReadBase: guest.StencilRead = address; break;
                case ContextRegisterOffset.DbStencilWriteBase: guest.StencilWrite = address; break;
                case ContextRegisterOffset.DbHtileDataBase: guest.Htile = address; break;
                case DepthSlice: guest.SliceTiles = (values[index] & 0x3FFFFF) + 1; break;
            }
        }
        Translate(interpreter, in packet);
    }

    private static void WriteControls(GpuCommandInterpreter interpreter, in PacketContext packet)
    {
        var depth = interpreter.TypedRegisters.Context.DepthTarget;
        var raw = interpreter.TypedRegisters.Context.UnmodeledTableRegisters;
        var hasDepth = depth.DepthFormat != GuestDepthFormat.Invalid;
        var hasStencil = depth.StencilFormat != GuestStencilFormat.Invalid;
        var depthControl = raw.TryGetValue(RequestedDepthControl, out var requestedDepth) ? requestedDepth : depth.DepthControl;
        var renderControl = raw.TryGetValue(RequestedRenderControl, out var requestedRender) ? requestedRender : depth.RenderControl;
        depthControl &= ~((hasDepth ? 0u : 0xEu) | (hasStencil ? 0u : 1u));
        renderControl &= ~((hasDepth ? 0u : 5u) | (hasStencil ? 0u : 0xAu));
        Write(interpreter, in packet, ContextRegisterOffset.DbDepthControl, depth.DepthControl, depthControl);
        Write(interpreter, in packet, ContextRegisterOffset.DbRenderControl, depth.RenderControl, renderControl);
    }

    internal static void Translate(GpuCommandInterpreter interpreter, in PacketContext packet)
    {
        var guest = GnmRegisterPackets.Of(interpreter).DepthPlanes;
        guest.TranslatedVersion = Volatile.Read(ref _layoutVersion);
        guest.TranslatedGeneration = interpreter.TypedRegisters.ContextGeneration;
        WriteControls(interpreter, in packet);
        var depth = interpreter.TypedRegisters.Context.DepthTarget;
        var hasStencil = depth.StencilFormat != GuestStencilFormat.Invalid;
        var zRead = Guest(guest.ZRead, depth.ZReadBase);
        var zWrite = Guest(guest.ZWrite, depth.ZWriteBase);
        var stencilRead = hasStencil ? Guest(guest.StencilRead, depth.StencilReadBase) : 0;
        var stencilWrite = hasStencil ? Guest(guest.StencilWrite, depth.StencilWriteBase) : 0;
        var htile = Guest(guest.Htile, depth.HtileBase);
        var (hostZRead, hostZWrite, hostStencilRead, hostStencilWrite) = (zRead, zWrite, stencilRead, stencilWrite);

        var width = depth.XMax + 1;
        var height = depth.YMax + 1;
        var layers = depth.SliceMax + 1;
        var slicePixels = (ulong)guest.SliceTiles * 64 * layers << (int)depth.SamplesLog2;
        var allocatedDepth = slicePixels * (depth.DepthFormat == GuestDepthFormat.Z16 ? 2UL : 4UL);
        if (depth.DepthSizeValid &&
            TileGeometry.TryGetDepthSize(width, height, 0, depth.DepthFormat, depth.StencilFormat, depth.HtileAcceleration,
                out var stencilSize, out var htileSize, out var depthSize, depth.SamplesLog2))
        {
            hostZRead = Place(zRead, Plane.Depth, (ulong)depthSize.Size * layers, depthSize.Align, allocatedDepth);
            hostZWrite = zWrite == zRead ? hostZRead : Place(zWrite, Plane.Depth, (ulong)depthSize.Size * layers, depthSize.Align, allocatedDepth);
            if (hasStencil)
            {
                hostStencilRead = Place(stencilRead, Plane.Stencil, (ulong)stencilSize.Size * layers, stencilSize.Align, slicePixels);
                hostStencilWrite = stencilWrite == stencilRead ? hostStencilRead
                    : Place(stencilWrite, Plane.Stencil, (ulong)stencilSize.Size * layers, stencilSize.Align, slicePixels);
            }
            if (hasStencil && depth.SamplesLog2 == 0)
            {
                if (stencilRead != 0)
                    GcnImageDescriptor.ObserveDepthTarget(stencilRead, hostStencilRead, width, height, layers,
                        GuestPixelFormat.Bits8UInt, slicePixels, (ulong)stencilSize.Size * layers);
                if (stencilWrite != 0 && stencilWrite != stencilRead)
                    GcnImageDescriptor.ObserveDepthTarget(stencilWrite, hostStencilWrite, width, height, layers,
                        GuestPixelFormat.Bits8UInt, slicePixels, (ulong)stencilSize.Size * layers);
            }
            if (GnmDiagnostics.Log && ReportedBindings.Count < 128)
            {
                var details = $"read=0x{zRead:X}/0x{hostZRead:X} write=0x{zWrite:X}/0x{hostZWrite:X} " +
                    $"extent={width}x{height} zInfo=0x{depth.ZInfo:X8} sliceTiles=0x{guest.SliceTiles:X} " +
                    $"guestSize=0x{allocatedDepth:X} hostSize=0x{depthSize.Size:X} " +
                    $"htile={depth.HtileAcceleration}:0x{htile:X}:0x{htileSize.Size:X}";
                if (ReportedBindings.TryAdd(details, 0))
                    Console.Error.WriteLine($"[GNMMODE][TRACE] Depth plane binding {details}.");
            }
            if (DepthFormatRule.Find(depth.DepthFormat) is { } rule)
            {
                if (zRead != 0)
                    GcnImageDescriptor.ObserveDepthTarget(zRead, hostZRead, width, height, layers, rule.GuestFormat,
                        allocatedDepth, (ulong)depthSize.Size * layers, depth.SamplesLog2);
                if (zWrite != 0 && zWrite != zRead)
                    GcnImageDescriptor.ObserveDepthTarget(zWrite, hostZWrite, width, height, layers, rule.GuestFormat,
                        allocatedDepth, (ulong)depthSize.Size * layers, depth.SamplesLog2);
            }
        }

        Write(interpreter, in packet, ContextRegisterOffset.DbZReadBase, ContextRegisterOffset.DbZReadBaseHi, depth.ZReadBase, hostZRead);
        Write(interpreter, in packet, ContextRegisterOffset.DbZWriteBase, ContextRegisterOffset.DbZWriteBaseHi, depth.ZWriteBase, hostZWrite);
        Write(interpreter, in packet, ContextRegisterOffset.DbStencilReadBase, ContextRegisterOffset.DbStencilReadBaseHi, depth.StencilReadBase, hostStencilRead);
        Write(interpreter, in packet, ContextRegisterOffset.DbStencilWriteBase, ContextRegisterOffset.DbStencilWriteBaseHi, depth.StencilWriteBase, hostStencilWrite);
        Write(interpreter, in packet, ContextRegisterOffset.DbHtileDataBase, ContextRegisterOffset.DbHtileDataBaseHi, depth.HtileBase, htile);
        // GCN compute fills address HTile directly. Keep the DB_HTILE_DATA_BASE register's
        // 256-byte units so the metadata lookup sees the same address as the buffer store.
        ref var translated = ref interpreter.TypedRegisters.Context.DepthTarget;
        if (translated.HtileAlignment != 256)
            translated = translated with { HtileAlignment = 256 };
    }

    internal static bool TryRegisterStorage(ulong address, DepthFormatRule rule, uint width, uint height, uint pitch, uint layers, bool allowPreparation)
    {
        if (address == 0 || width > pitch ||
            !TileGeometry.TryGetDepthSize(width, height, 0, rule.DepthFormat, GuestStencilFormat.Invalid, false, out _, out _, out var size))
            return false;
        if (!allowPreparation)
            throw new SerialResolveRequiredException("gcn depth storage layout");

        var rows = (height + DepthMacroRows - 1) & ~(DepthMacroRows - 1);
        var guestBytes = (ulong)pitch * rows * layers * rule.BytesPerElement;
        var hostBytes = (ulong)size.Size * layers;
        var host = Place(address, Plane.Depth, hostBytes, size.Align, guestBytes);
        GcnImageDescriptor.ObserveDepthTarget(address, host, width, height, layers, rule.GuestFormat, guestBytes, hostBytes);
        return true;
    }

    private static ulong Guest(ulong observed, ulong current) => observed != 0 ? observed : current;

    private static ulong Place(ulong guest, Plane plane, ulong size, uint align, ulong allocated)
    {
        if (plane == Plane.Depth && GcnImageDescriptor.TryGetDepthShadow(guest, size, out var copied))
            return copied;
        var fits = allocated == 0 || size <= allocated;
        if (guest == 0 || size == 0 || align == 0 || fits && (guest & (align - 1UL)) == 0)
            return guest;
        if (Shadows.TryGetValue((guest, plane), out var shadow) && shadow.Size >= size)
            return shadow.Address;
        ulong address;
        lock (Shadows)
        {
            if (Shadows.TryGetValue((guest, plane), out shadow) && shadow.Size >= size)
                return shadow.Address;
            if (_memory is not { } memory ||
                !GnmVideoOutExports.TryAllocateTrackedShadow(new CpuContext(memory, Generation.Gen4), size, out address))
            {
                Console.Error.WriteLine($"[GNMMODE][ERROR] Depth {plane} shadow allocation failed: guest=0x{guest:X16} size=0x{size:X} align=0x{align:X}.");
                return guest;
            }
            Shadows[(guest, plane)] = new Shadow(address, size);
        }
        NoteLayoutChange();
        if (GnmDiagnostics.Log)
            Console.Error.WriteLine($"[GNMMODE][TRACE] Depth {plane} plane guest=0x{guest:X16} host=0x{address:X16} size=0x{size:X} align=0x{align:X} gcnSize=0x{allocated:X}.");
        return address;
    }

    private static void Write(GpuCommandInterpreter interpreter, in PacketContext packet, uint low, uint high, ulong current, ulong address)
    {
        if (current == address)
            return;
        var normalized = packet with { Header = PacketHeader.Make(3, PacketOpcode.SetContextRegister) };
        var handler = PacketDispatchTable.Opcodes[PacketOpcode.SetContextRegister]!;
        Span<uint> fields = [low, (uint)(address >> 8)];
        _ = handler(interpreter, in normalized, fields);
        fields[0] = high;
        fields[1] = (uint)(address >> 40);
        _ = handler(interpreter, in normalized, fields);
    }

    private static void Write(GpuCommandInterpreter interpreter, in PacketContext packet, uint offset, uint current, uint value)
    {
        if (current == value)
            return;
        var normalized = packet with { Header = PacketHeader.Make(3, PacketOpcode.SetContextRegister) };
        Span<uint> fields = [offset, value];
        _ = PacketDispatchTable.Opcodes[PacketOpcode.SetContextRegister]!(interpreter, in normalized, fields);
    }

    private static bool Overlaps(uint start, uint count, uint first, uint length) =>
        start < first + length && first < start + count;
}
