// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Ngs2;

public static partial class Ngs2Exports
{
    private const int VagWindowUnits = 16;
    private const int VagWindowSamples = VagWindowUnits * Ngs2VagDecoder.UnitSamples;

    private static bool TryOpenVagBlock(CpuContext ctx, VoiceState voice, ulong address, ulong length, bool openEnded,
        out ulong unitsAddress, out int units)
    {
        unitsAddress = address;
        units = 0;
        if (length is 0 or > 8 * 1024 * 1024 || address > ulong.MaxValue - length) return false;
        Span<byte> header = stackalloc byte[Ngs2VagDecoder.VagHeaderSize];
        header = header[..(int)Math.Min(length, (ulong)header.Length)];
        if (!ctx.Memory.TryRead(address, header)) return false;
        if (Ngs2VagDecoder.IsVag(header))
        {
            if (voice.Channels != 1) return false;
            unitsAddress += Ngs2VagDecoder.VagHeaderSize;
            length = Ngs2VagDecoder.ContainerBytes(header, length - Ngs2VagDecoder.VagHeaderSize);
        }
        units = (int)length / (Ngs2VagDecoder.UnitBytes * voice.Channels);
        if (units == 0) return false;
        if (!openEnded) return true;
        var buffer = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            var data = buffer.AsSpan(0, (int)length);
            if (!ctx.Memory.TryRead(unitsAddress, data)) return false;
            units = Ngs2VagDecoder.PlayableUnits(data, voice.Channels);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool DecodeVagSamples(CpuContext ctx, VoiceState voice, WaveBlock block, uint sample)
    {
        if (sample < block.DecodedOffset) return false;
        if (sample < (ulong)block.DecodedOffset + (uint)block.DecodedFrames) return true;
        var channels = voice.Channels;
        var unitBytes = Ngs2VagDecoder.UnitBytes * channels;
        var windowValues = VagWindowSamples * channels;
        block.Decoded ??= new short[2 * windowValues];
        Span<byte> encoded = stackalloc byte[VagWindowUnits * Ngs2VagDecoder.UnitBytes * MaximumChannels];
        while (sample >= (ulong)block.DecodedOffset + (uint)block.DecodedFrames)
        {
            var lastUnit = ((ulong)block.Skip + block.Frames + Ngs2VagDecoder.UnitSamples - 1) / Ngs2VagDecoder.UnitSamples;
            var units = (int)Math.Min(VagWindowUnits, lastUnit - block.EncodedCursor / (uint)unitBytes);
            if (units == 0) return false;
            var data = encoded[..(units * unitBytes)];
            if (!ctx.Memory.TryRead(block.EncodedAddress + block.EncodedCursor, data)) return false;
            if (block.DecodedFrames == 2 * VagWindowSamples)
            {
                block.Decoded.AsSpan(windowValues, windowValues).CopyTo(block.Decoded);
                block.DecodedOffset += VagWindowSamples;
                block.DecodedFrames = VagWindowSamples;
            }
            for (var unit = 0; unit < units * channels; unit++)
            {
                var channel = unit % channels;
                var first = (block.DecodedFrames + unit / channels * Ngs2VagDecoder.UnitSamples) * channels + channel;
                Ngs2VagDecoder.DecodeUnit(data[(unit * Ngs2VagDecoder.UnitBytes)..],
                    voice.VagHistory.AsSpan(channel * Ngs2VagDecoder.HistoryLength, Ngs2VagDecoder.HistoryLength),
                    block.Decoded.AsSpan(first), channels);
            }
            block.EncodedCursor += (uint)data.Length;
            voice.DecodedBytes += (uint)data.Length;
            block.DecodedFrames += units * Ngs2VagDecoder.UnitSamples;
        }
        if (block.Repeats != 0 && block.LoopFirstSample is null)
            block.LoopFirstSample = block.Decoded.AsSpan((int)(block.Skip - block.DecodedOffset) * channels, channels).ToArray();
        return true;
    }
}
