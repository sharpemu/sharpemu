// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

public sealed class IgnoredMetadataWriteTests
{
    [Fact]
    public void An_ignored_htile_layer_rewrite_is_named_as_a_part_of_the_surface()
    {
        var pool = new SurfaceMetadataRange(SurfaceMetadataKind.HTile, 0x200000000, 0x800000);
        var layer = new MetadataBufferProbe(0x200730000, Written: true, Read: true, Size: 0x8000);
        var whole = new MetadataBufferProbe(0x200000000, Written: true, Read: false, Size: 0x800000);

        Assert.Equal("HTile rewritten in place over part of the surface by a dispatch; no clear or state change taken",
            RenderRecorder.IgnoredMetadataWriteReason(in layer, in pool));
        Assert.Equal("HTile written over the whole surface by a dispatch; no clear or state change taken",
            RenderRecorder.IgnoredMetadataWriteReason(in whole, in pool));
    }
}
