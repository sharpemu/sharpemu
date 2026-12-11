// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Tests.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Tls;

[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class GuestTlsTemplateTests
{
    [Fact]
    public void StartupReservationAcceptsTlsSpansLargerThanOneHostPage()
    {
        try
        {
            GuestTlsTemplate.Reset();

            var staticOffset = GuestTlsTemplate.RegisterModule(
                moduleId: 1,
                initImage: new byte[0x20],
                memorySize: 0x1870,
                alignment: 0x10);

            Assert.Equal(0x1870UL, staticOffset);
            Assert.True(staticOffset <= GuestTlsTemplate.StartupStaticTlsReservation);
        }
        finally
        {
            GuestTlsTemplate.Reset();
        }
    }

    // A module loaded at run time whose TLS block is larger than the startup reservation (an IL2CPP assemblies
    // module needs 0x187AA0 bytes) gets no static offset, as rtld gives a dlopened module none it cannot fit:
    // threads reach its initialized block through the DTV.
    [Fact]
    public void ModuleLargerThanTheReservationResolvesThroughTheDtv()
    {
        try
        {
            GuestTlsTemplate.Reset();
            var mainOffset = GuestTlsTemplate.RegisterModule(1, new byte[0x10], 0x100, 0x10);
            byte[] initImage = [0x5A, 0xA5, 0x3C];
            var offset = GuestTlsTemplate.RegisterModule(2, initImage, 0x187AA0, 0x20);

            Assert.Equal(0UL, offset);
            Assert.True(GuestTlsTemplate.IsRegistered(2));
            Assert.False(GuestTlsTemplate.TryGetStaticOffset(2, out _));
            Assert.Equal(mainOffset, GuestTlsTemplate.StaticTlsSize);

            const ulong threadPointer = 0x30000;
            var context = new CpuContext(new FakeCpuMemory(0x10000, 0x40000), Generation.Gen5) { FsBase = threadPointer };
            GuestTlsTemplate.SeedThreadBlock(context, threadPointer);
            Assert.Equal(threadPointer - mainOffset, GuestTlsTemplate.ResolveAddress(context, 1, 0));

            var address = GuestTlsTemplate.ResolveAddress(context, 2, 0);
            Assert.NotEqual(0UL, address);
            Assert.Equal(0UL, address & 0x1F);
            var bytes = new byte[4];
            Marshal.Copy((nint)address, bytes, 0, bytes.Length);
            Assert.Equal([0x5A, 0xA5, 0x3C, 0x00], bytes);
            Assert.Equal(address + 0x187A9F, GuestTlsTemplate.ResolveAddress(context, 2, 0x187A9F));
        }
        finally
        {
            GuestTlsTemplate.Reset();
        }
    }
}
