// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

public sealed unsafe partial class GuestImageCache
{
    private const ulong VerificationBand = 64 * 1024;
    private const uint VerificationSentinel = 0x5AFEC0DE;

    private sealed record BoundedVerification(GpuBuffer Download, GpuBuffer Buffer, ulong Begin, ulong End, ulong Address, ulong Size, bool Filled, ulong Program);

    private BoundedVerification? _boundedVerification;

    public bool ClipBoundedWrite(ref ulong address, ref ulong size, bool publishing)
    {
        if (!FormattedWriteExact.Bounded)
        {
            return true;
        }

        var window = (Address: address, Size: size);
        var written = FormattedWriteExact.TryClip(ref address, ref size, count: publishing);
        if (!publishing || !IsValidRange(window.Address, window.Size))
        {
            return written;
        }

        using var held = _lock.Hold();
        foreach (var imageIdentifier in FindImagesInRange(window.Address, window.Size, pageOverlap: false))
        {
            var image = _slots[imageIdentifier];
            if (image.IsGpuModified && image.SafeToDownload && !image.RawWriteAfterGpuWrite && image.Overlaps(window.Address, window.Size) &&
                !(written && image.Overlaps(address, size)))
            {
                FormattedWriteExact.NoteImageLeft(image.Description.Data.Size);
            }
        }

        return written;
    }

    internal static bool TryDecodeFill(in ImageDescription description, ReadOnlySpan<uint> fill, out ClearColorValue clear)
    {
        clear = default;
        if (description.Bgra16)
        {
            return false;
        }

        // Zero bits are zero in every colour format; Vulkan clears no compressed image.
        if (fill.IndexOfAnyExcept(0u) < 0)
        {
            return !description.IsBlock;
        }

        if (fill.Length == 1)
        {
            var first = (byte)fill[0];
            if (description.PixelFormat is Format.R8Unorm or Format.R8Uint && fill[0] == first * 0x01010101u)
            {
                clear = description.PixelFormat == Format.R8Unorm ? new ClearColorValue(first / 255.0f) : new ClearColorValue { Uint32_0 = first };
                return true;
            }

            return PackedClearValue.TryDecodeBufferColor(description.PixelFormat, fill[0], out clear);
        }

        if (fill.Length != 2)
        {
            return false;
        }

        switch (description.PixelFormat)
        {
            case Format.R16G16B16A16Sfloat:
                var red = BitConverter.UInt16BitsToHalf((ushort)fill[0]);
                var green = BitConverter.UInt16BitsToHalf((ushort)(fill[0] >> 16));
                var blue = BitConverter.UInt16BitsToHalf((ushort)fill[1]);
                var alpha = BitConverter.UInt16BitsToHalf((ushort)(fill[1] >> 16));
                if (Half.IsNaN(red) || Half.IsNaN(green) || Half.IsNaN(blue) || Half.IsNaN(alpha))
                {
                    return false;
                }

                clear.Float32_0 = (float)red;
                clear.Float32_1 = (float)green;
                clear.Float32_2 = (float)blue;
                clear.Float32_3 = (float)alpha;
                return true;
            case Format.R32G32Uint:
                clear.Uint32_0 = fill[0];
                clear.Uint32_1 = fill[1];
                return true;
            default:
                return false;
        }
    }

    // The images inside a fill whose buffer already holds it: each is cleared to what its next refresh would untile from there.
    // An image whose format cannot say the value exactly keeps that refresh. Metadata is applied after a refresh, so it does not matter here.
    // So does one with a larger size of its surface that was drawn after it: only the wait for the refresh keeps a texture use from copying
    // that older drawing over the fill.
    public int ClearImagesUnderFill(ulong address, ulong size, ReadOnlySpan<uint> fill)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("image clear");
        }

        var command = _scheduler.Current;
        if (command.IsInvalid || !IsValidRange(address, size) || fill.IsEmpty)
        {
            return 0;
        }

        var period = (ulong)fill.Length * sizeof(uint);
        var cleared = 0;
        using var held = _lock.Hold();
        foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap: false))
        {
            var image = _slots[imageIdentifier];
            ref readonly var description = ref image.Description;
            var range = description.Data;
            if (range.Address < address || range.Address + range.Size > address + size || (range.Address - address) % period != 0 ||
                !image.IsBufferModified || image.IsGpuModified || image.IsCpuDirty || image.DepthOwner.IsValid || !image.Backing.Exists ||
                description.IsDepth || description.Samples != 1 || image.Backing.Samples != 1 ||
                description.Metadata.Compression != DisplayCompression.Uncompressed || !TryDecodeFill(description, fill, out var color) ||
                FindNewerResizedSibling(imageIdentifier, refreshed: true).IsValid)
            {
                continue;
            }

            WatchImage(imageIdentifier);
            command.EndRendering();
            var native = new CommandBuffer(command.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, native);
            var subresources = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, Vk.RemainingMipLevels, 0, image.Backing.Layers);
            _device.Vk.CmdClearColorImage(native, image.Backing.Handle, ImageLayout.General, &color, 1, &subresources);
            image.SetGuestPieceHashes(null);
            image.ClearBufferModified();
            FormattedWriteExact.NoteImageCleared(range.Size);
            cleared++;
        }

        return cleared;
    }

    public void BeginBoundedWriteVerification(ulong program, ulong address, ulong size, bool dense)
    {
        _boundedVerification = null;
        if (_bufferCache.ObtainBufferForImageWriteBack(address, size) is not { } buffer || !buffer.IsInBounds(address, size))
        {
            return;
        }

        var begin = address - Math.Min(VerificationBand, address - buffer.CpuAddress);
        var end = Math.Min(buffer.CpuAddress + buffer.Size, address + size + VerificationBand);
        var lead = address - begin;
        var trail = end - address - size;
        var download = new GpuBuffer(_device, _scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, lead + trail + (end - begin));
        if (lead != 0)
        {
            download.CopyFrom(_scheduler.Current, buffer, buffer.Offset(begin), 0, lead);
        }

        if (trail != 0)
        {
            download.CopyFrom(_scheduler.Current, buffer, buffer.Offset(address + size), lead, trail);
        }

        var filled = dense && ((buffer.Offset(address) | size) & 3) == 0;
        if (filled)
        {
            buffer.Fill(buffer.Offset(address), size, VerificationSentinel);
        }

        _boundedVerification = new BoundedVerification(download, buffer, begin, end, address, size, filled, program);
    }

    public void EndBoundedWriteVerification()
    {
        if (_boundedVerification is not { } verification)
        {
            return;
        }

        _boundedVerification = null;
        var download = verification.Download;
        var lead = verification.Address - verification.Begin;
        var trail = verification.End - verification.Address - verification.Size;
        var bands = lead + trail;
        var total = verification.End - verification.Begin;
        download.CopyFrom(_scheduler.Current, verification.Buffer, verification.Buffer.Offset(verification.Begin), bands, total);
        _scheduler.QueueCompletionAction(() =>
        {
            try
            {
                download.Invalidate(0, bands + total);
                var bytes = download.Mapped;
                var after = bytes.Slice((int)bands, (int)total);
                var outside = bytes[..(int)lead].SequenceEqual(after[..(int)lead]) &&
                    bytes.Slice((int)lead, (int)trail).SequenceEqual(after.Slice((int)(lead + verification.Size), (int)trail));
                var unwritten = verification.Filled ? MemoryMarshal.Cast<byte, uint>(after.Slice((int)lead, (int)verification.Size)).IndexOf(VerificationSentinel) : -1;
                FormattedWriteExact.NoteVerified();
                if (!outside || unwritten >= 0)
                {
                    throw SubmissionScheduler.Fatal(
                        FormattableString.Invariant($"A bounded compute write does not match its kernel: program=0x{verification.Program:X16} ") +
                        FormattableString.Invariant($"range=0x{verification.Address:X16}+0x{verification.Size:X} ") +
                        FormattableString.Invariant($"wrote_outside={!outside} ") +
                        FormattableString.Invariant($"first_unwritten_word={unwritten}."));
                }
            }
            finally
            {
                download.Dispose();
            }
        });
    }
}
