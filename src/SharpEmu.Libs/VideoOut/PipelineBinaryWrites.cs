// SPDX-FileCopyrightText: 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

// Only immutable file bytes leave the compile worker. A second request for the same driver key
// can use the bytes until the atomic rename publishes them. Teardown waits after the last compile.
internal sealed class PipelineBinaryWrites(Action<string, byte[]> write)
{
    private const int MaxQueuedBytes = 16 * 1024 * 1024;
    private readonly Dictionary<string, byte[]> _pending = new(StringComparer.Ordinal);
    private readonly Queue<string> _paths = new();
    private long _queuedBytes;
    private Task? _worker;

    public byte[]? Find(string path)
    {
        lock (_pending)
        {
            return _pending.GetValueOrDefault(path);
        }
    }

    public void Store(string path, byte[] contents, bool defer)
    {
        lock (_pending)
        {
            if (_pending.TryGetValue(path, out var previous))
            {
                // A refused import can rebuild the key while the old file is still being written.
                // The same writer must publish the replacement last.
                _pending[path] = contents;
                _queuedBytes += contents.Length - previous.Length;
                return;
            }
            if (defer && _queuedBytes + contents.Length <= MaxQueuedBytes)
            {
                _pending.Add(path, contents);
                _paths.Enqueue(path);
                _queuedBytes += contents.Length;
                _worker ??= Task.Run(Drain);
                return;
            }
        }

        write(path, contents);
    }

    private void Drain()
    {
        while (true)
        {
            string path;
            byte[] contents;
            lock (_pending)
            {
                if (_paths.Count == 0)
                {
                    _worker = null;
                    return;
                }

                path = _paths.Peek();
                contents = _pending[path];
            }

            write(path, contents);
            lock (_pending)
            {
                if (!ReferenceEquals(_pending[path], contents)) continue;
                _pending.Remove(path);
                _paths.Dequeue();
                _queuedBytes -= contents.Length;
            }
        }
    }

    public void Finish()
    {
        Task? worker;
        lock (_pending)
        {
            worker = _worker;
        }
        worker?.GetAwaiter().GetResult();
    }
}
