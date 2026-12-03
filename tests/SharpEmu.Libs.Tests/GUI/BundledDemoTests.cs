// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.GUI;
using Xunit;

namespace SharpEmu.Libs.Tests.GUI;

public sealed class BundledDemoTests
{
    [Fact]
    public void FindPackageRequiresAPs5Package()
    {
        var directory = Directory.CreateTempSubdirectory("bundled-demo-test-");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(directory.FullName, BundledDemo.FolderName)).FullName;
            var package = Path.Combine(root, BundledDemo.PackageName);
            Assert.Null(BundledDemo.FindPackage(directory.FullName));

            File.WriteAllBytes(package, [0x7F, 0x43, 0x4E, 0x54]);
            Assert.Null(BundledDemo.FindPackage(directory.FullName));

            File.WriteAllBytes(package, [0x7F, 0x46, 0x49, 0x48]);
            Assert.Equal(package, BundledDemo.FindPackage(directory.FullName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
