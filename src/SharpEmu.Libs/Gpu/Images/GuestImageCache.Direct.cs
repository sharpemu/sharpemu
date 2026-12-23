// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;

namespace SharpEmu.Libs.Gpu.Images;

public sealed partial class GuestImageCache
{
    internal void NoteDirectUse(CachedImage image)
    {
        using var held = _lock.Hold();
        image.DirectUseFrame = _collectionTick;
        image.LastAccessTick = _scheduler.CurrentTick;
        TouchImage(image);
    }

    internal bool SharesMemory(ResourceSlotIdentifier imageIdentifier)
    {
        using var held = _lock.Hold();
        if (_slots.TryGet(imageIdentifier) is not { } image) return true;
        if (ImageDescription.IsEmptyRange(image.Description.Data)) return false;
        if (image.KeptAlias is not null || image.DimensionTwin is not null) return true;
        foreach (var other in FindImagesInRange(image.Description.Data.Address, image.Description.Data.Size, pageOverlap: false))
        {
            if (other != imageIdentifier) return true;
        }

        return false;
    }
}
