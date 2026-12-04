// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using Silk.NET.Vulkan;

// This partial gives the read-only and the writable binding of one guest image in a stage one host image. On the GPU a
// shader that reads an image and writes it in the same dispatch or draw sees one image: an in-place temporal history, a
// G-buffer read-modify-write or a mip chain built level by level reads what earlier work wrote there. When the image cache
// serves the two bindings from two host images of that guest image, the read-only one holds a copy that only guest
// uploads refresh (a reflection history read that way froze and came back, and the reflection flickered).
internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class RecordingHost
    {
        // Bind the writable image for reading when the guest layouts match and the image supports the reader's view.
        // BindImage then holds the image for both uses in the general layout.
        private void BindReadWriteAliasesToOneImage(TextureResource[] images)
        {
            for (var write = 0; write < images.Length; write++)
            {
                var writer = images[write];
                if (!IsGuestWriter(writer))
                {
                    continue;
                }

                for (var read = 0; read < images.Length; read++)
                {
                    var reader = images[read];
                    if (reader.IsStorage || reader.IsHostMovie || !reader.ImageIdentifier.IsValid ||
                        reader.ImageIdentifier == writer.ImageIdentifier ||
                        !GuestImageCache.SameGuestLayout(reader.Request.Description, writer.Request.Description))
                    {
                        continue;
                    }

                    // A read-only image of other levels, layers or a format the writable image cannot view stays apart.
                    if (!CanViewAsReader(Image(writer.ImageIdentifier), Image(reader.ImageIdentifier), reader.Request.View))
                    {
                        continue;
                    }

                    reader.Preparation?.Invalidate();
                    reader.ImageIdentifier = writer.ImageIdentifier;
                    reader.CachedImage = null;
                    reader.Image = default;
                    reader.View = default;
                    reader.MipViews = [];
                    BindImage(writer.ImageIdentifier, storage: false);
                }
            }
        }

        private static bool IsGuestWriter(TextureResource binding) =>
            binding.IsStorage && !binding.IsHostMovie && binding.ImageIdentifier.IsValid &&
            !ImageDescription.IsEmptyRange(binding.Request.Description.Data);

        // The read-only view, rebased on the read-only image's levels, means the same subresources on the writable image.
        private static bool CanViewAsReader(CachedImage target, CachedImage source, in ImageViewDescription view) =>
            target.Backing.Exists && target.Description.FirstLevel == source.Description.FirstLevel &&
            target.Description.Resources == source.Description.Resources && target.Description.Type == source.Description.Type &&
            target.Backing.MipLevels == source.Backing.MipLevels && target.Backing.Layers == source.Backing.Layers &&
            (target.Backing.Usage & ImageUsageFlags.SampledBit) != 0 &&
            ViewFormatRules.AreImageViewFormatsCompatible(target.Backing.Format, view.Format, target.Backing.Flags);
    }
}
