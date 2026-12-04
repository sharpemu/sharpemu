// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Resources;

// A seekable, read-only copy of a stream's bytes, kept in chunks below the large object heap's threshold, so a reader that
// needs the length and position of megabytes of data leaves no large arrays behind it.
internal sealed class ChunkedReadStream : Stream
{
    internal const int ChunkBytes = 64 * 1024;
    private readonly List<byte[]> _chunks = [];
    private long _length;
    private long _position;

    // Reads source to its end; more than limit bytes throws InvalidDataException with message.
    public static ChunkedReadStream ReadAll(Stream source, long limit, string message)
    {
        var stream = new ChunkedReadStream();
        while (true)
        {
            var chunk = new byte[ChunkBytes];
            var filled = 0;
            int read;
            while (filled < ChunkBytes && (read = source.Read(chunk, filled, ChunkBytes - filled)) > 0)
            {
                filled += read;
            }

            if (filled == 0)
            {
                return stream;
            }

            stream._chunks.Add(chunk);
            stream._length += filled;
            if (stream._length > limit)
            {
                throw new InvalidDataException(message);
            }

            if (filled < ChunkBytes)
            {
                return stream;
            }
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length && _position < _length)
        {
            var chunk = _chunks[(int)(_position / ChunkBytes)];
            var start = (int)(_position % ChunkBytes);
            var count = (int)Math.Min(Math.Min(buffer.Length - total, ChunkBytes - start), _length - _position);
            chunk.AsSpan(start, count).CopyTo(buffer[total..]);
            total += count;
            _position += count;
        }

        return total;
    }

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => _length + offset,
    };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
