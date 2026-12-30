// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;

namespace SharpEmu.ShaderCompiler.Tests;

internal static class TestThreadPool
{
    private const int MinimumWorkers = 64;

    [ModuleInitializer]
    internal static void Prepare()
    {
        ThreadPool.GetMinThreads(out var workers, out var completionThreads);
        ThreadPool.SetMinThreads(Math.Max(workers, MinimumWorkers), completionThreads);
    }
}
