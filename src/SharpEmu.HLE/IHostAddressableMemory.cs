// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE;

public interface IHostAddressableMemory
{
}

public static class HostAddressableMemory
{
    public static bool Is(ICpuMemory memory)
    {
        while (true)
        {
            if (memory is IHostAddressableMemory)
            {
                return true;
            }

            if (memory is not ICpuMemoryWrapper wrapper)
            {
                return false;
            }

            memory = wrapper.Inner;
        }
    }
}
