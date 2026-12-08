// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.FileSystem;

// A host folder served as an app0 source, read on demand. Directories load the first time they are
// listed or looked into; file bytes are read from the host file at the time of the read.
public sealed class FolderApp0Source : TreeApp0Source
{
    private readonly string _root;

    public FolderApp0Source(string folder)
        : base(System.IO.Path.GetFullPath(folder))
    {
        _root = Path;
        GetNodeUnlocked(RootNode).Tag = _root;
    }

    protected override void LoadChildren(int directory)
    {
        if (GetNodeUnlocked(directory).Tag is not string hostPath)
        {
            return;
        }

        try
        {
            foreach (var entry in new DirectoryInfo(hostPath).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if (entry is FileInfo file)
                {
                    AddChild(directory, file.Name, true, file.Length, file.FullName);
                }
                else
                {
                    AddChild(directory, entry.Name, false, 0, entry.FullName);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A folder that cannot be listed looks empty.
        }
    }

    protected override int ReadFile(Node file, long offset, Span<byte> destination)
    {
        using var handle = File.OpenHandle((string)file.Tag!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
        var done = 0;
        while (done < destination.Length)
        {
            var read = RandomAccess.Read(handle, destination[done..], offset + done);
            if (read <= 0)
            {
                break;
            }

            done += read;
        }

        return done;
    }

    protected override void DisposeCore()
    {
    }
}
