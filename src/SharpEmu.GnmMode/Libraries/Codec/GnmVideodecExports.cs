// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Codec;

namespace SharpEmu.GnmMode.Libraries.Codec;

public static class GnmVideodecExports
{
    private const int InvalidArgumentPointer = unchecked((int)0x80C1000F);
    private const int InvalidStructSize = unchecked((int)0x80C10002);
    private const int ApiFailure = unchecked((int)0x80C10000);
    private const int InvalidCodec = unchecked((int)0x80C10001);
    private const int InvalidHandle = unchecked((int)0x80C10003);
    private const int InvalidInputSize = unchecked((int)0x80C10009);
    private const int InvalidInputPointer = unchecked((int)0x80C1000A);
    private const int InvalidFrameSize = unchecked((int)0x80C1000B);
    private const int InvalidFramePointer = unchecked((int)0x80C1000C);
    private const int InvalidFrameAlignment = unchecked((int)0x80C1000D);
    private const int DecodeFailure = unchecked((int)0x80C10011);
    private const int ConfigSize = 40;
    private const int ResourceInfoSize = 56;
    private const int ControlSize = 24;
    private const int InputSize = 48;
    private const int FrameBufferSize = 24;
    private const int PictureSize = 112;
    private const uint FrameAlignment = 256;
    private const ulong CpuWorkBytes = 16 * 1024 * 1024;
    private const ulong GpuWorkBytes = 8 * 1024 * 1024;
    private const ulong FrameOverheadBytes = 16 * 1024;
    private const ulong MaxInputBytes = 32 * 1024 * 1024;
    private static readonly ConditionalWeakTable<ICpuMemory, ConcurrentDictionary<ulong, Videodec2Decoder>> Decoders = new();
    private static long _nextDecoder;

    public static int QueryResourceInfo(CpuContext context)
    {
        var configAddress = context[CpuRegister.Rdi];
        var resourceAddress = context[CpuRegister.Rsi];
        if (configAddress == 0 || resourceAddress == 0 ||
            !context.TryReadUInt64(configAddress, out var configSize) ||
            !context.TryReadUInt64(resourceAddress, out var resourceSize))
        {
            return SetReturn(context, InvalidArgumentPointer);
        }

        if (configSize != ConfigSize || resourceSize != ResourceInfoSize)
            return SetReturn(context, InvalidStructSize);

        Span<byte> config = stackalloc byte[ConfigSize];
        if (!context.Memory.TryRead(configAddress, config))
            return SetReturn(context, InvalidArgumentPointer);
        if (BinaryPrimitives.ReadUInt32LittleEndian(config[8..]) != 0)
            return SetReturn(context, InvalidCodec);

        var level = BinaryPrimitives.ReadUInt32LittleEndian(config[16..]);
        var width = BinaryPrimitives.ReadInt32LittleEndian(config[20..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(config[24..]);
        var referenceFrames = BinaryPrimitives.ReadInt32LittleEndian(config[28..]);
        if (width <= 0 || height <= 0)
            (width, height) = level >= 150 ? (3840, 2160) : (1920, 1080);

        // Budget pitched NV12 surfaces for reference pictures, decode, and display.
        // The work areas are conservative compatibility estimates for the legacy decoder.
        var pitch = AlignUp((ulong)width, FrameAlignment);
        var rows = AlignUp((ulong)height, 16);
        var frameSize = AlignUp(pitch * rows * 3 / 2, FrameAlignment) + FrameOverheadBytes;
        var surfaces = (ulong)(referenceFrames > 0 ? referenceFrames : 8) + 2;
        if (frameSize > (ulong.MaxValue - GpuWorkBytes) / surfaces)
            return SetReturn(context, ApiFailure);

        // The caller allocates the work areas after the query. Leave both pointers null.
        Span<byte> output = stackalloc byte[ResourceInfoSize - sizeof(uint)];
        output.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(output, ResourceInfoSize);
        BinaryPrimitives.WriteUInt64LittleEndian(output[8..], CpuWorkBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(output[24..], frameSize * surfaces + GpuWorkBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(output[40..], frameSize);
        BinaryPrimitives.WriteUInt32LittleEndian(output[48..], FrameAlignment);
        return SetReturn(context, context.Memory.TryWrite(resourceAddress, output) ? 0 : InvalidArgumentPointer);
    }

    public static int CreateDecoder(CpuContext context)
    {
        var control = context[CpuRegister.Rdx];
        var config = context[CpuRegister.Rdi];
        if (control == 0 || !context.TryReadUInt64(config, out var configSize) ||
            !context.TryReadUInt64(context[CpuRegister.Rsi], out var resourceSize) ||
            !context.TryReadUInt32(config + 8, out var codec))
            return SetReturn(context, InvalidArgumentPointer);
        if (configSize != ConfigSize || resourceSize != ResourceInfoSize)
            return SetReturn(context, InvalidStructSize);
        if (codec != 0)
            return SetReturn(context, InvalidCodec);

        var decoder = Videodec2Decoder.TryCreateGuestOutput();
        if (decoder is null)
        {
            Console.Error.WriteLine("[GNMMODE][WARN] sceVideodecCreateDecoder could not open the FFmpeg H.264 decoder.");
            return SetReturn(context, ApiFailure);
        }

        var handle = (ulong)Interlocked.Increment(ref _nextDecoder);
        var sessions = Decoders.GetValue(MemoryRoot(context.Memory), static _ => new());
        sessions[handle] = decoder;
        Span<byte> output = stackalloc byte[ControlSize];
        BinaryPrimitives.WriteUInt64LittleEndian(output, ControlSize);
        BinaryPrimitives.WriteUInt64LittleEndian(output[8..], handle);
        BinaryPrimitives.WriteUInt64LittleEndian(output[16..], 1);
        if (context.Memory.TryWrite(control, output))
            return SetReturn(context, 0);

        sessions.TryRemove(handle, out _);
        decoder.Dispose();
        return SetReturn(context, InvalidArgumentPointer);
    }

    public static int ResetDecoder(CpuContext context)
    {
        var error = FindDecoder(context, out var handle, out var sessions, out var decoder);
        if (error != 0)
            return SetReturn(context, error);

        lock (decoder!)
        {
            if (!sessions!.ContainsKey(handle))
                return SetReturn(context, InvalidHandle);
            decoder.Reset();
            return SetReturn(context, 0);
        }
    }

    public static int DeleteDecoder(CpuContext context)
    {
        var error = FindDecoder(context, out var handle, out var sessions, out var decoder);
        if (error != 0)
            return SetReturn(context, error);

        lock (decoder!)
        {
            if (!sessions!.TryRemove(handle, out _))
                return SetReturn(context, InvalidHandle);
            decoder.Dispose();
            return SetReturn(context, 0);
        }
    }

    public static int Decode(CpuContext context) => DecodeOrFlush(context, flush: false);

    public static int Flush(CpuContext context) => DecodeOrFlush(context, flush: true);

    private static int DecodeOrFlush(CpuContext context, bool flush)
    {
        var error = FindDecoder(context, out var handle, out var sessions, out var decoder);
        if (error != 0)
            return SetReturn(context, error);

        var pictureAddress = context[flush ? CpuRegister.Rdx : CpuRegister.Rcx];
        var frameAddress = context[flush ? CpuRegister.Rsi : CpuRegister.Rdx];
        Span<byte> frameBuffer = stackalloc byte[FrameBufferSize];
        if (!context.TryReadUInt64(pictureAddress, out var pictureSize) || !context.Memory.TryRead(frameAddress, frameBuffer))
            return SetReturn(context, InvalidArgumentPointer);
        if (pictureSize != PictureSize || BinaryPrimitives.ReadUInt64LittleEndian(frameBuffer) != FrameBufferSize)
            return SetReturn(context, InvalidStructSize);
        if (!context.TryWriteUInt32(pictureAddress + 8, 0))
            return SetReturn(context, InvalidArgumentPointer);

        var pixels = BinaryPrimitives.ReadUInt64LittleEndian(frameBuffer[8..]);
        var capacity = BinaryPrimitives.ReadUInt64LittleEndian(frameBuffer[16..]);
        if (pixels == 0 || capacity == 0)
            return SetReturn(context, pixels == 0 ? InvalidFramePointer : InvalidFrameSize);
        if ((pixels & (FrameAlignment - 1)) != 0)
            return SetReturn(context, InvalidFrameAlignment);

        lock (decoder!)
        {
            if (!sessions!.ContainsKey(handle))
                return SetReturn(context, InvalidHandle);

            Videodec2DecodedFrame? picture;
            if (flush)
            {
                if (!decoder.SendEndOfStream() || !decoder.FlushOutput(out picture))
                    return SetReturn(context, DecodeFailure);
            }
            else
            {
                error = DecodeAccessUnit(context, decoder, out picture);
                if (error != 0)
                    return SetReturn(context, error);
            }

            return SetReturn(context, picture is null ? 0 : WritePicture(context, pictureAddress, pixels, capacity, picture));
        }
    }

    private static int DecodeAccessUnit(CpuContext context, Videodec2Decoder decoder, out Videodec2DecodedFrame? picture)
    {
        picture = null;
        Span<byte> input = stackalloc byte[InputSize];
        if (!context.Memory.TryRead(context[CpuRegister.Rsi], input))
            return InvalidArgumentPointer;
        if (BinaryPrimitives.ReadUInt64LittleEndian(input) != InputSize)
            return InvalidStructSize;

        var inputAddress = BinaryPrimitives.ReadUInt64LittleEndian(input[8..]);
        var size = BinaryPrimitives.ReadUInt64LittleEndian(input[16..]);
        if (size is 0 or > MaxInputBytes)
            return InvalidInputSize;
        var packet = new byte[(int)size];
        if (inputAddress == 0 || !context.Memory.TryRead(inputAddress, packet))
            return InvalidInputPointer;

        var pts = BinaryPrimitives.ReadUInt64LittleEndian(input[24..]);
        var dts = BinaryPrimitives.ReadUInt64LittleEndian(input[32..]);
        var attached = BinaryPrimitives.ReadUInt64LittleEndian(input[40..]);
        return decoder.DecodeAccessUnit(packet, pts, dts, attached, out picture) ? 0 : DecodeFailure;
    }

    private static int WritePicture(CpuContext context, ulong pictureAddress, ulong pixels, ulong capacity, Videodec2DecodedFrame frame)
    {
        var width = (uint)AlignUp(frame.Width, 16);
        var height = (uint)AlignUp(frame.Height, 16);
        var pitch = (uint)AlignUp(frame.Width, 64);
        var bytes = (ulong)pitch * height * 3 / 2;
        if (bytes > capacity || bytes > int.MaxValue)
            return InvalidFrameSize;

        var buffer = ArrayPool<byte>.Shared.Rent((int)bytes);
        try
        {
            GnmVideodec2Exports.CopyPlane(frame.Nv12, buffer, frame.Width, frame.Height, height, frame.Pitch, pitch, 1);
            GnmVideodec2Exports.CopyPlane(frame.Nv12.AsSpan((int)(frame.Pitch * frame.Height)), buffer.AsSpan((int)(pitch * height)),
                (frame.Width + 1) & ~1u, (frame.Height + 1) / 2, height / 2, frame.Pitch, pitch, 2);
            if (!context.Memory.TryWrite(pixels, buffer.AsSpan(0, (int)bytes)))
                return InvalidFramePointer;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        Span<byte> output = stackalloc byte[PictureSize];
        output.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(output, PictureSize);
        BinaryPrimitives.WriteUInt32LittleEndian(output[8..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(output[16..], width);
        BinaryPrimitives.WriteUInt32LittleEndian(output[20..], pitch);
        BinaryPrimitives.WriteUInt32LittleEndian(output[24..], height);
        BinaryPrimitives.WriteUInt32LittleEndian(output[28..], frame.ErrorFrame ? 1u : 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(output[32..], frame.Pts);
        BinaryPrimitives.WriteUInt64LittleEndian(output[40..], frame.AttachedData);
        var (sarWidth, sarHeight) = frame.SampleAspectRatio;
        if (sarWidth is > 0 and <= ushort.MaxValue && sarHeight is > 0 and <= ushort.MaxValue)
        {
            output[57] = 255; // Extended SAR supplies the numerator and denominator explicitly.
            BinaryPrimitives.WriteUInt16LittleEndian(output[58..], (ushort)sarWidth);
            BinaryPrimitives.WriteUInt16LittleEndian(output[60..], (ushort)sarHeight);
        }
        output[62] = frame.ColorPrimaries;
        output[63] = frame.ColorTransfer;
        output[64] = frame.ColorMatrix;
        output[65] = frame.FullRange ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(output[72..], width - frame.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(output[80..], height - frame.Height);
        return context.Memory.TryWrite(pictureAddress, output) ? 0 : InvalidArgumentPointer;
    }

    private static int FindDecoder(CpuContext context, out ulong handle,
        out ConcurrentDictionary<ulong, Videodec2Decoder>? sessions, out Videodec2Decoder? decoder)
    {
        sessions = null;
        decoder = null;
        handle = 0;
        var control = context[CpuRegister.Rdi];
        if (!context.TryReadUInt64(control, out var size) || !context.TryReadUInt64(control + 8, out handle))
            return InvalidArgumentPointer;
        if (size != ControlSize)
            return InvalidStructSize;
        return Decoders.TryGetValue(MemoryRoot(context.Memory), out sessions) && sessions.TryGetValue(handle, out decoder)
            ? 0 : InvalidHandle;
    }

    internal static void Reset(ICpuMemory memory)
    {
        var root = MemoryRoot(memory);
        if (!Decoders.TryGetValue(root, out var sessions) || !Decoders.Remove(root))
            return;

        foreach (var entry in sessions)
        {
            lock (entry.Value)
            {
                if (sessions.TryRemove(entry.Key, out var decoder))
                    decoder.Dispose();
            }
        }
    }

    private static ICpuMemory MemoryRoot(ICpuMemory memory)
    {
        while (memory is ICpuMemoryWrapper wrapper && !ReferenceEquals(memory, wrapper.Inner))
            memory = wrapper.Inner;
        return memory;
    }

    private static ulong AlignUp(ulong value, uint alignment) => (value + alignment - 1) & ~((ulong)alignment - 1);

    private static int SetReturn(CpuContext context, int result)
    {
        context[CpuRegister.Rax] = unchecked((ulong)result);
        return result;
    }
}
