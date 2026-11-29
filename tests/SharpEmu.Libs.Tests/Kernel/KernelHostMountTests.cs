// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class KernelHostMountTests : IDisposable
{
    private readonly string? _previousHostRoot =
        Environment.GetEnvironmentVariable("SHARPEMU_HOST_DIR");

    public KernelHostMountTests()
    {
        Environment.SetEnvironmentVariable("SHARPEMU_HOST_DIR", null);
        KernelMemoryCompatExports.ConfigureApplicationInfo("ppsa/01:342");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SHARPEMU_HOST_DIR", _previousHostRoot);
        KernelMemoryCompatExports.ConfigureApplicationInfo(null);

        var testRoot = Path.Combine(
            SharpEmuPaths.DataRoot,
            "user",
            "game_logs",
            "PPSA_01_342");
        if (Directory.Exists(testRoot))
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void HostRootUsesDefaultOverrideAndStaysContained()
    {
        Assert.Equal(
            Path.GetFullPath(Path.Combine(
                SharpEmuPaths.DataRoot,
                "user",
                "game_logs",
                "PPSA_01_342",
                "host",
                "logs",
                "game.log")),
            KernelMemoryCompatExports.ResolveGuestPath("/host/logs/game.log"));

        var root = Path.Combine(Path.GetTempPath(), "SharpEmuTests", Guid.NewGuid().ToString("N"));
        try
        {
            var fullRoot = Path.GetFullPath(root);
            Environment.SetEnvironmentVariable("SHARPEMU_HOST_DIR", root);

            Assert.Equal(
                Path.Combine(fullRoot, "logs", "game.log"),
                KernelMemoryCompatExports.ResolveGuestPath("/host/logs/game.log"));
            Assert.Equal(fullRoot, KernelMemoryCompatExports.ResolveGuestPath("/host"));
            Assert.Equal(
                Path.Combine(fullRoot, "outside.log"),
                KernelMemoryCompatExports.ResolveGuestPath("/host/../outside.log"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHARPEMU_HOST_DIR", null);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
