// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.FileSystem;

namespace SharpEmu.Libs.Ampr;

// Windows has a file checked when it is opened to be read for the first time, which takes milliseconds, and the reads of a title open
// thousands of files one after the other. So each file is opened and closed as soon as the title resolves its path: the read then finds it
// checked. Nothing is read here, and a read that comes first opens the file as ever.
internal sealed class HostFileOpenAhead(int threads, Action<string> open)
{
    private const int Threads = 6;

    internal static readonly HostFileOpenAhead? Shared = OperatingSystem.IsWindows() ? new HostFileOpenAhead(Threads, OpenAndClose) : null;

    // The newest first: a title resolves shortly before it reads.
    private readonly Stack<string> _paths = new();
    private int _started;

    public void Add(string hostPath)
    {
        lock (_paths)
        {
            _paths.Push(hostPath);
            Monitor.Pulse(_paths);
            if (_started == threads) return;
            _started++;
        }

        new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "SharpEmu file open" }.Start();
    }

    private void Run()
    {
        while (true)
        {
            string path;
            lock (_paths)
            {
                while (_paths.Count == 0) Monitor.Wait(_paths);
                path = _paths.Pop();
            }

            try
            {
                open(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // The read itself reports it.
            }
        }
    }

    private static void OpenAndClose(string hostPath)
    {
        var path = GameFileOverlay.ResolveFile(hostPath);
        // A file of a mounted archive is not on the disk.
        if (File.Exists(path)) File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete).Dispose();
    }
}
