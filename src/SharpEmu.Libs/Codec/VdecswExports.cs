// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Collections.Concurrent;
using FFmpeg.AutoGen;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Codec;

/// <summary>
/// libSceVdecsw, the software H.264/HEVC decoder. Structure layouts, codec types and result codes follow the public
/// shadPS4 and AnyPS5 implementations; the asynchronous result codes follow what AnyPS5 checked against a movie
/// decoder. An access unit is decoded by FFmpeg (Videodec2Decoder) when it is submitted, so its input result is ready at
/// once; decoded pictures wait for an output buffer and are written to it as NV12.
/// </summary>
public static class VdecswExports
{
    private const int Ok = 0;
    private const int ErrorApiFail = unchecked((int)0x81510100);
    private const int ErrorStructSize = unchecked((int)0x81510101);
    private const int ErrorArgumentPointer = unchecked((int)0x81510102);
    private const int ErrorDecoderInstance = unchecked((int)0x81510103);
    private const int ErrorMemoryPointer = unchecked((int)0x81510105);
    private const int ErrorFrameBufferSize = unchecked((int)0x81510106);
    private const int ErrorFrameBufferPointer = unchecked((int)0x81510107);
    private const int ErrorAccessUnitSize = unchecked((int)0x8151010D);
    private const int ErrorAccessUnitPointer = unchecked((int)0x8151010E);
    private const int ErrorOutputInfo = unchecked((int)0x8151010F);
    private const int ErrorOutputBufferFull = unchecked((int)0x81510114);
    private const int ErrorOutputPending = unchecked((int)0x81510115);
    private const int ErrorInputQueueEmpty = unchecked((int)0x81510116);
    private const int ErrorOutputBufferEmpty = unchecked((int)0x81510118);
    private const int ErrorConfigInfo = unchecked((int)0x81510200);
    private const int ErrorComputePipeId = unchecked((int)0x81510201);
    private const int ErrorComputeQueueId = unchecked((int)0x81510202);
    private const int ErrorCodecType = unchecked((int)0x81510204);

    private const uint CodecAvc = 1;
    private const uint CodecHevc = 974921;

    private const ulong ComputeMemoryInfoSize = 0x18;
    private const ulong ComputeConfigInfoSize = 0x10;
    private const ulong DecoderConfigInfoSize = 0x50;
    private const ulong DecoderConfigInfoV1Size = 0x48;
    private const ulong DecoderMemoryInfoSize = 0x48;
    private const ulong InputDataSize = 0x30;
    private const ulong FrameBufferSize = 0x18;
    private const ulong OutputInfoSize = 0x38;
    private const ulong OutputInfoV1Size = 0x30;
    private const ulong AvcPictureInfoSize = 0x78;
    private const ulong AvcPictureInfoV1Size = 0x68;
    private const ulong HevcPictureInfoSize = 0xB8;

    private const ulong MinimumMemoryBytes = 16UL * 1024 * 1024;
    private const uint FrameBufferAlignment = 0x100;
    private const ulong MaxAccessUnitBytes = 32UL * 1024 * 1024;

    private static readonly ConcurrentDictionary<ulong, Session> Sessions = new();
    // The picture each delivered frame buffer holds, for the picture-info getters.
    private static readonly ConcurrentDictionary<ulong, (Videodec2DecodedFrame Picture, uint CodecType)> Delivered = new();
    private static long _nextHandle = 0x5644_5357_0000L;

    private sealed class Session(Videodec2Decoder decoder, uint codecType)
    {
        public readonly Videodec2Decoder Decoder = decoder;
        public readonly uint CodecType = codecType;
        public readonly object Gate = new();
        public readonly Queue<(ulong AccessUnit, uint FrameCount, int Result)> CompletedInputs = new();
        public readonly Queue<Videodec2DecodedFrame> Pictures = new();
        public readonly Dictionary<ulong, ulong> AttachedDataByPts = new();
        public (ulong Address, ulong Size)? Output;
        public bool Finalized;
        public bool Deleted;
    }

    [SysAbiExport(
        Nid = "0moTubWCsTM",
        ExportName = "sceVdecswQueryComputeMemoryInfo",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswQueryComputeMemoryInfo(CpuContext ctx)
    {
        var info = ctx[CpuRegister.Rdi];
        if (info == 0)
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        if (!ctx.TryReadUInt64(info, out var size) || size != ComputeMemoryInfoSize)
        {
            return SetReturn(ctx, ErrorStructSize);
        }

        return SetReturn(ctx,
            ctx.TryWriteUInt64(info + 0x08, MinimumMemoryBytes) && ctx.TryWriteUInt64(info + 0x10, 0)
                ? Ok
                : ErrorArgumentPointer);
    }

    // The queue handle is the caller's compute memory, as the console library returns a pointer into it.
    [SysAbiExport(
        Nid = "hIgrg5h4V6s",
        ExportName = "sceVdecswAllocateComputeQueue",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswAllocateComputeQueue(CpuContext ctx)
    {
        var config = ctx[CpuRegister.Rdi];
        var memory = ctx[CpuRegister.Rsi];
        var queue = ctx[CpuRegister.Rdx];
        if (config == 0 || memory == 0 || queue == 0)
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        if (!ctx.TryReadUInt64(config, out var configSize) || configSize != ComputeConfigInfoSize ||
            !ctx.TryReadUInt64(memory, out var memorySize) || memorySize != ComputeMemoryInfoSize)
        {
            return SetReturn(ctx, ErrorStructSize);
        }

        if (!ctx.TryReadUInt32(config + 0x08, out var queueIds) ||
            !ctx.TryReadUInt32(config + 0x0C, out var reserved) ||
            !ctx.TryReadUInt64(memory + 0x10, out var computeMemory))
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        // check_memory_type is the low byte of the word at 0x0C; the rest is reserved.
        if ((reserved & 0xFFFFFF00u) != 0)
        {
            return SetReturn(ctx, ErrorConfigInfo);
        }

        if ((queueIds & 0xFFFF) > 4)
        {
            return SetReturn(ctx, ErrorComputePipeId);
        }

        if ((queueIds >> 16) > 7)
        {
            return SetReturn(ctx, ErrorComputeQueueId);
        }

        if (computeMemory == 0)
        {
            return SetReturn(ctx, ErrorMemoryPointer);
        }

        return SetReturn(ctx, ctx.TryWriteUInt64(queue, computeMemory) ? Ok : ErrorArgumentPointer);
    }

    [SysAbiExport(
        Nid = "fX-zOOefbbs",
        ExportName = "sceVdecswReleaseComputeQueue",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswReleaseComputeQueue(CpuContext ctx) => SetReturn(ctx, Ok);

    [SysAbiExport(
        Nid = "A+2M7EivuOU",
        ExportName = "sceVdecswQueryDecoderMemoryInfo",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswQueryDecoderMemoryInfo(CpuContext ctx)
    {
        var config = ctx[CpuRegister.Rdi];
        var memory = ctx[CpuRegister.Rsi];
        if (config == 0 || memory == 0)
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        if (!TryReadDecoderConfigSize(ctx, config) ||
            !ctx.TryReadUInt64(memory, out var memorySize) || memorySize != DecoderMemoryInfoSize)
        {
            return SetReturn(ctx, ErrorStructSize);
        }

        if (!ctx.TryReadUInt32(config + 0x14, out var maxLevel) ||
            !ctx.TryReadUInt32(config + 0x18, out var maxWidth) ||
            !ctx.TryReadUInt32(config + 0x1C, out var maxHeight))
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        // Without a declared size, level 5.0 and above may carry 4K pictures.
        if ((int)maxWidth <= 0 || (int)maxHeight <= 0)
        {
            (maxWidth, maxHeight) = maxLevel >= 150 ? (3840u, 2160u) : (1920u, 1080u);
        }

        var pitch = AlignUp(maxWidth, FrameBufferAlignment);
        var rows = AlignUp(maxHeight, 16);
        var frameBytes = (ulong)pitch * rows * 3 / 2;
        var written =
            ctx.TryWriteUInt64(memory + 0x08, MinimumMemoryBytes) &&
            ctx.TryWriteUInt64(memory + 0x10, 0) &&
            ctx.TryWriteUInt64(memory + 0x18, MinimumMemoryBytes) &&
            ctx.TryWriteUInt64(memory + 0x20, 0) &&
            ctx.TryWriteUInt64(memory + 0x28, MinimumMemoryBytes) &&
            ctx.TryWriteUInt64(memory + 0x30, 0) &&
            ctx.TryWriteUInt64(memory + 0x38, AlignUp(frameBytes, FrameBufferAlignment)) &&
            ctx.TryWriteUInt32(memory + 0x40, FrameBufferAlignment) &&
            ctx.TryWriteUInt32(memory + 0x44, 0);
        return SetReturn(ctx, written ? Ok : ErrorArgumentPointer);
    }

    [SysAbiExport(
        Nid = "+L5ArV1tPGA",
        ExportName = "sceVdecswCreateDecoder",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswCreateDecoder(CpuContext ctx)
    {
        var config = ctx[CpuRegister.Rdi];
        var memory = ctx[CpuRegister.Rsi];
        var instance = ctx[CpuRegister.Rdx];
        if (config == 0 || memory == 0 || instance == 0)
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        if (!TryReadDecoderConfigSize(ctx, config) ||
            !ctx.TryReadUInt64(memory, out var memorySize) || memorySize != DecoderMemoryInfoSize)
        {
            return SetReturn(ctx, ErrorStructSize);
        }

        if (!ctx.TryReadUInt32(config + 0x0C, out var codecType))
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        AVCodecID codec;
        switch (codecType)
        {
            case CodecAvc:
                codec = AVCodecID.AV_CODEC_ID_H264;
                break;
            case CodecHevc:
                codec = AVCodecID.AV_CODEC_ID_HEVC;
                break;
            default:
                Console.Error.WriteLine($"[VDECSW][ERROR] sceVdecswCreateDecoder: unsupported codec type {codecType}.");
                return SetReturn(ctx, ErrorCodecType);
        }

        var decoder = Videodec2Decoder.TryCreate(codec);
        if (decoder is null)
        {
            Console.Error.WriteLine($"[VDECSW][ERROR] sceVdecswCreateDecoder: FFmpeg could not open a {codec} decoder.");
            return SetReturn(ctx, ErrorApiFail);
        }

        var handle = unchecked((ulong)Interlocked.Increment(ref _nextHandle));
        Sessions[handle] = new Session(decoder, codecType);
        if (!ctx.TryWriteUInt64(instance, handle))
        {
            Sessions.TryRemove(handle, out _);
            decoder.Dispose();
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        return SetReturn(ctx, Ok);
    }

    [SysAbiExport(
        Nid = "ecUtPX+dBYk",
        ExportName = "sceVdecswDeleteDecoder",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswDeleteDecoder(CpuContext ctx)
    {
        if (!Sessions.TryRemove(ctx[CpuRegister.Rdi], out var session))
        {
            return SetReturn(ctx, ErrorDecoderInstance);
        }

        lock (session.Gate)
        {
            session.Deleted = true;
            Monitor.PulseAll(session.Gate);
        }

        session.Decoder.Dispose();
        return SetReturn(ctx, Ok);
    }

    [SysAbiExport(
        Nid = "veb-YBrOqo0",
        ExportName = "sceVdecswResetDecoder",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswResetDecoder(CpuContext ctx)
    {
        if (!Sessions.TryGetValue(ctx[CpuRegister.Rdi], out var session))
        {
            return SetReturn(ctx, ErrorDecoderInstance);
        }

        lock (session.Gate)
        {
            session.Decoder.Reset();
            session.CompletedInputs.Clear();
            session.Pictures.Clear();
            session.AttachedDataByPts.Clear();
            session.Output = null;
            session.Finalized = false;
            Monitor.PulseAll(session.Gate);
        }

        return SetReturn(ctx, Ok);
    }

    // The access unit is copied and decoded before the call returns; the guest may reuse its buffer at once.
    [SysAbiExport(
        Nid = "aqMiF0AgUYI",
        ExportName = "sceVdecswSetDecodeInput",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswSetDecodeInput(CpuContext ctx)
    {
        if (!Sessions.TryGetValue(ctx[CpuRegister.Rdi], out var session))
        {
            return SetReturn(ctx, ErrorDecoderInstance);
        }

        var input = ctx[CpuRegister.Rsi];
        if (input == 0)
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        if (!ctx.TryReadUInt64(input, out var size) || size != InputDataSize)
        {
            return SetReturn(ctx, ErrorStructSize);
        }

        if (!ctx.TryReadUInt64(input + 0x08, out var accessUnit) ||
            !ctx.TryReadUInt64(input + 0x10, out var accessUnitSize) ||
            !ctx.TryReadUInt64(input + 0x18, out var pts) ||
            !ctx.TryReadUInt64(input + 0x20, out var dts) ||
            !ctx.TryReadUInt64(input + 0x28, out var attachedData))
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        if (accessUnit == 0)
        {
            return SetReturn(ctx, ErrorAccessUnitPointer);
        }

        if (accessUnitSize == 0 || accessUnitSize > MaxAccessUnitBytes)
        {
            return SetReturn(ctx, ErrorAccessUnitSize);
        }

        var bytes = new byte[accessUnitSize];
        if (!ctx.Memory.TryRead(accessUnit, bytes))
        {
            return SetReturn(ctx, ErrorAccessUnitPointer);
        }

        lock (session.Gate)
        {
            // An access unit after the end of a sequence starts a new one.
            if (session.Finalized)
            {
                session.Decoder.Reset();
                session.Finalized = false;
            }

            session.AttachedDataByPts[pts] = attachedData;
            var decoded = session.Decoder.DecodeAccessUnit(bytes, pts, dts, attachedData, out var picture);
            var frameCount = 0u;
            if (picture is not null)
            {
                QueuePicture(session, picture);
                frameCount++;
            }

            frameCount += DrainPictures(session);
            if (!decoded)
            {
                Console.Error.WriteLine($"[VDECSW][ERROR] sceVdecswSetDecodeInput: FFmpeg rejected a {accessUnitSize}-byte access unit.");
            }

            session.CompletedInputs.Enqueue((accessUnit, frameCount, decoded ? Ok : ErrorApiFail));
            Monitor.PulseAll(session.Gate);
        }

        return SetReturn(ctx, Ok);
    }

    // Decoding completes inside SetDecodeInput, so an input is never pending.
    [SysAbiExport(
        Nid = "AAMM-Q1X0g0",
        ExportName = "sceVdecswSyncDecodeInput",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswSyncDecodeInput(CpuContext ctx) => SyncDecodeInput(ctx);

    [SysAbiExport(
        Nid = "l4sQYy5wPkc",
        ExportName = "sceVdecswTrySyncDecodeInput",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswTrySyncDecodeInput(CpuContext ctx) => SyncDecodeInput(ctx);

    private static int SyncDecodeInput(CpuContext ctx)
    {
        if (!Sessions.TryGetValue(ctx[CpuRegister.Rdi], out var session))
        {
            return SetReturn(ctx, ErrorDecoderInstance);
        }

        var result = ctx[CpuRegister.Rsi];
        if (result == 0)
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        lock (session.Gate)
        {
            if (!session.CompletedInputs.TryPeek(out var completed))
            {
                return SetReturn(ctx, ErrorInputQueueEmpty);
            }

            if (!ctx.TryWriteUInt64(result + 0x08, completed.AccessUnit) ||
                !ctx.TryWriteUInt32(result + 0x10, completed.FrameCount) ||
                !ctx.TryWriteUInt32(result + 0x14, 0))
            {
                return SetReturn(ctx, ErrorArgumentPointer);
            }

            session.CompletedInputs.Dequeue();
            return SetReturn(ctx, completed.Result);
        }
    }

    [SysAbiExport(
        Nid = "rgtMCOpyBSc",
        ExportName = "sceVdecswSetDecodeOutput",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswSetDecodeOutput(CpuContext ctx)
    {
        if (!Sessions.TryGetValue(ctx[CpuRegister.Rdi], out var session))
        {
            return SetReturn(ctx, ErrorDecoderInstance);
        }

        var frameBuffer = ctx[CpuRegister.Rsi];
        if (frameBuffer == 0)
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        if (!ctx.TryReadUInt64(frameBuffer, out var size) || size != FrameBufferSize)
        {
            return SetReturn(ctx, ErrorStructSize);
        }

        if (!ctx.TryReadUInt64(frameBuffer + 0x08, out var address) ||
            !ctx.TryReadUInt64(frameBuffer + 0x10, out var bytes))
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        if (address == 0)
        {
            return SetReturn(ctx, ErrorFrameBufferPointer);
        }

        if (bytes == 0)
        {
            return SetReturn(ctx, ErrorFrameBufferSize);
        }

        lock (session.Gate)
        {
            if (session.Output is not null)
            {
                return SetReturn(ctx, ErrorOutputBufferFull);
            }

            session.Output = (address, bytes);
            Monitor.PulseAll(session.Gate);
        }

        return SetReturn(ctx, Ok);
    }

    // Waits until a picture is decoded into the output buffer or the sequence ends.
    [SysAbiExport(
        Nid = "tWiSgXov8GM",
        ExportName = "sceVdecswSyncDecodeOutput",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswSyncDecodeOutput(CpuContext ctx) => SyncDecodeOutput(ctx, wait: true);

    [SysAbiExport(
        Nid = "kMBw37oH8nI",
        ExportName = "sceVdecswTrySyncDecodeOutput",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswTrySyncDecodeOutput(CpuContext ctx) => SyncDecodeOutput(ctx, wait: false);

    private static int SyncDecodeOutput(CpuContext ctx, bool wait)
    {
        if (!Sessions.TryGetValue(ctx[CpuRegister.Rdi], out var session))
        {
            return SetReturn(ctx, ErrorDecoderInstance);
        }

        var output = ctx[CpuRegister.Rsi];
        if (output == 0)
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        if (!ctx.TryReadUInt64(output, out var size) || (size != OutputInfoSize && size != OutputInfoV1Size))
        {
            return SetReturn(ctx, ErrorStructSize);
        }

        var info = new byte[size];
        BinaryPrimitives.WriteUInt64LittleEndian(info, size);
        lock (session.Gate)
        {
            if (session.Output is not { } target)
            {
                return SetReturn(ctx, WriteOutputInfo(ctx, output, info, ErrorOutputBufferEmpty));
            }

            while (session.Pictures.Count == 0 && !session.Finalized)
            {
                if (!wait || session.Deleted)
                {
                    return SetReturn(ctx, WriteOutputInfo(ctx, output, info,
                        session.Deleted ? ErrorDecoderInstance : ErrorOutputPending));
                }

                Monitor.Wait(session.Gate, 10);
            }

            if (!session.Pictures.TryPeek(out var picture))
            {
                // The sequence ended and every picture was returned.
                info[0x09] = 1;
                session.Output = null;
                return SetReturn(ctx, WriteOutputInfo(ctx, output, info, Ok));
            }

            if ((ulong)picture.Nv12.Length > target.Size)
            {
                return SetReturn(ctx, WriteOutputInfo(ctx, output, info, ErrorFrameBufferSize));
            }

            if (!ctx.Memory.TryWrite(target.Address, picture.Nv12))
            {
                return SetReturn(ctx, WriteOutputInfo(ctx, output, info, ErrorFrameBufferPointer));
            }

            session.Pictures.Dequeue();
            session.Output = null;
            info[0x08] = 1;
            info[0x09] = session.Finalized && session.Pictures.Count == 0 ? (byte)1 : (byte)0;
            info[0x0A] = picture.ErrorFrame ? (byte)1 : (byte)0;
            info[0x0B] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0x0C), session.CodecType);
            BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0x10), picture.Width);
            BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0x14), picture.Pitch);
            BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0x18), picture.Height);
            BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(0x20), target.Address);
            BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(0x28), (ulong)picture.Nv12.Length);
            if (size == OutputInfoSize)
            {
                // Frame format 0 is NV12.
                BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0x34), picture.Pitch);
            }

            Delivered[target.Address] = (picture with { Nv12 = [] }, session.CodecType);
            return SetReturn(ctx, WriteOutputInfo(ctx, output, info, Ok));
        }
    }

    [SysAbiExport(
        Nid = "5Y6nZqIZvBg",
        ExportName = "sceVdecswFinalizeDecodeSequence",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswFinalizeDecodeSequence(CpuContext ctx)
    {
        if (!Sessions.TryGetValue(ctx[CpuRegister.Rdi], out var session))
        {
            return SetReturn(ctx, ErrorDecoderInstance);
        }

        lock (session.Gate)
        {
            if (!session.Finalized)
            {
                if (!session.Decoder.SendEndOfStream())
                {
                    Console.Error.WriteLine("[VDECSW][ERROR] sceVdecswFinalizeDecodeSequence: FFmpeg could not drain the decoder.");
                    return SetReturn(ctx, ErrorApiFail);
                }

                DrainPictures(session);
                session.Finalized = true;
                Monitor.PulseAll(session.Gate);
            }
        }

        return SetReturn(ctx, Ok);
    }

    [SysAbiExport(
        Nid = "FzECy3Wxxas",
        ExportName = "sceVdecswGetPictureInfo",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswGetPictureInfo(CpuContext ctx) => GetPictureInfo(ctx);

    [SysAbiExport(
        Nid = "ihNT-uuEAr4",
        ExportName = "sceVdecswGetAvcPictureInfo",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswGetAvcPictureInfo(CpuContext ctx) => GetPictureInfo(ctx);

    [SysAbiExport(
        Nid = "PzF+L5zXoyg",
        ExportName = "sceVdecswGetHevcPictureInfo",
        Target = Generation.Gen5,
        LibraryName = "libSceVdecsw")]
    public static int VdecswGetHevcPictureInfo(CpuContext ctx) => GetPictureInfo(ctx);

    // Every delivered output holds one picture, so only the first picture info is written.
    private static int GetPictureInfo(CpuContext ctx)
    {
        var output = ctx[CpuRegister.Rdi];
        var first = ctx[CpuRegister.Rsi];
        if (output == 0)
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        if (!ctx.TryReadUInt64(output, out var outputSize) || (outputSize | 8) != OutputInfoSize)
        {
            return SetReturn(ctx, ErrorStructSize);
        }

        Span<byte> pictureCount = stackalloc byte[1];
        if (!ctx.Memory.TryRead(output + 0x0B, pictureCount) ||
            !ctx.TryReadUInt64(output + 0x20, out var frameBuffer))
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        if (pictureCount[0] == 0 || first == 0)
        {
            return SetReturn(ctx, Ok);
        }

        if (!Delivered.TryGetValue(frameBuffer, out var delivered))
        {
            return SetReturn(ctx, ErrorOutputInfo);
        }

        if (!ctx.TryReadUInt64(first, out var infoSize))
        {
            return SetReturn(ctx, ErrorArgumentPointer);
        }

        byte[] picture;
        if (delivered.CodecType == CodecAvc)
        {
            if (infoSize != AvcPictureInfoSize && infoSize != AvcPictureInfoV1Size)
            {
                return SetReturn(ctx, ErrorStructSize);
            }

            picture = Videodec2Exports.BuildAvcPictureInfo(delivered.Picture, (int)infoSize);
        }
        else
        {
            if (infoSize != HevcPictureInfoSize)
            {
                return SetReturn(ctx, ErrorStructSize);
            }

            picture = BuildHevcPictureInfo(delivered.Picture);
        }

        return SetReturn(ctx, ctx.Memory.TryWrite(first, picture) ? Ok : ErrorArgumentPointer);
    }

    // The leading HEVC picture fields: validity, timestamps, coded size and an unspecified video format.
    private static byte[] BuildHevcPictureInfo(Videodec2DecodedFrame picture)
    {
        var info = new byte[HevcPictureInfoSize];
        BinaryPrimitives.WriteUInt64LittleEndian(info, HevcPictureInfoSize);
        info[0x08] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(0x10), picture.Pts);
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(0x18), picture.Dts);
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(0x20), picture.AttachedData);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0x28), picture.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0x2C), picture.Height);
        info[0x47] = 5;
        return info;
    }

    // Takes the pictures the decoder can return now; each carries the attached data of the input it came from.
    private static uint DrainPictures(Session session)
    {
        var count = 0u;
        while (session.Decoder.FlushOutput(out var picture) && picture is not null)
        {
            QueuePicture(session, picture);
            count++;
        }

        return count;
    }

    private static void QueuePicture(Session session, Videodec2DecodedFrame picture)
    {
        if (session.AttachedDataByPts.Remove(picture.Pts, out var attachedData))
        {
            picture = picture with { AttachedData = attachedData };
        }

        session.Pictures.Enqueue(picture);
    }

    private static bool TryReadDecoderConfigSize(CpuContext ctx, ulong config) =>
        ctx.TryReadUInt64(config, out var size) && size is DecoderConfigInfoSize or DecoderConfigInfoV1Size;

    private static int WriteOutputInfo(CpuContext ctx, ulong address, byte[] info, int result) =>
        ctx.Memory.TryWrite(address, info) ? result : ErrorArgumentPointer;

    private static uint AlignUp(uint value, uint alignment) => (value + alignment - 1) & ~(alignment - 1);

    private static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) & ~(alignment - 1);

    private static int SetReturn(CpuContext ctx, int result)
    {
        ctx[CpuRegister.Rax] = unchecked((ulong)result);
        return result;
    }
}
