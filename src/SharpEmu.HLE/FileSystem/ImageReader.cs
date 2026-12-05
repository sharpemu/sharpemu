// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Microsoft.Win32.SafeHandles;

namespace SharpEmu.HLE.FileSystem;

// Positional, thread-safe reads over the bytes of a disk image: a file on the host, or any other
// source of bytes. Disposing a reader disposes what it reads through.
public interface IImageReader : IDisposable
{
    long Length { get; }

    // Copies up to destination.Length bytes at offset; short only at the end of the image.
    int ReadAt(long offset, Span<byte> destination);
}

public static class ImageReaderExtensions
{
    // Reads exactly destination.Length bytes or throws.
    public static void ReadExactAt(this IImageReader reader, long offset, Span<byte> destination)
    {
        var done = 0;
        while (done < destination.Length)
        {
            var read = reader.ReadAt(offset + done, destination[done..]);
            if (read <= 0)
            {
                throw new InvalidDataException(string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"The image ended unexpectedly: {destination.Length:N0} bytes were needed at 0x{offset:X}."));
            }

            done += read;
        }
    }

    public static byte[] ReadBytes(this IImageReader reader, long offset, int length)
    {
        var bytes = new byte[length];
        reader.ReadExactAt(offset, bytes);
        return bytes;
    }
}

// A host file read through a positional handle (the launcher's inherited handle in a sandbox).
public sealed class FileImageReader : IImageReader
{
    private readonly SafeFileHandle _handle;

    public FileImageReader(string path)
    {
        _handle = InheritedFiles.OpenReadHandle(path);
        Length = RandomAccess.GetLength(_handle);
    }

    public long Length { get; }

    public int ReadAt(long offset, Span<byte> destination)
    {
        if (offset < 0 || offset >= Length || destination.IsEmpty)
        {
            return 0;
        }

        if (destination.Length > Length - offset)
        {
            destination = destination[..(int)(Length - offset)];
        }

        var done = 0;
        while (done < destination.Length)
        {
            var read = RandomAccess.Read(_handle, destination[done..], offset + done);
            if (read == 0)
            {
                break;
            }

            done += read;
        }

        return done;
    }

    public void Dispose() => _handle.Dispose();
}

// An image held in memory (tests, small nested files).
public sealed class MemoryImageReader(ReadOnlyMemory<byte> data) : IImageReader
{
    public long Length => data.Length;

    public int ReadAt(long offset, Span<byte> destination)
    {
        if (offset < 0 || offset >= data.Length || destination.IsEmpty)
        {
            return 0;
        }

        var count = (int)Math.Min(destination.Length, data.Length - offset);
        data.Span.Slice((int)offset, count).CopyTo(destination);
        return count;
    }

    public void Dispose()
    {
    }
}
