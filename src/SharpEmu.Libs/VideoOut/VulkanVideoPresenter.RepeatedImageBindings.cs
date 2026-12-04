// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using System.Runtime.InteropServices;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler.Resources;

// This partial finds the image slots of one stage that bind the same image as an earlier slot. An indexed image table
// reserves room for every candidate it may name, and the room it does not use holds null descriptors; two tables that
// walk one list of records hold the same candidates. Such a slot has the same bound words and shape as the earlier one,
// which is the binding memo's key, so its binding, view and layout are the earlier slot's: the stage resolves, acquires,
// validates and transitions the earlier slot only, and the repeated slot copies its result.
internal static unsafe partial class VulkanVideoPresenter
{
    private static readonly ThreadCounter _repeatedSlots = new();
    private static readonly ThreadCounter _repeatedServed = new();

    internal static string TakeRepeatedImageBindingReport() =>
        FormattableString.Invariant($"repeated_images=slots:{_repeatedSlots.Take()},served:{_repeatedServed.Take()}");

    private sealed partial class RecordingHost
    {
        private Dictionary<ImageBindingKey, int>? _repeatedImageKeys;

        // Small tables usually have distinct addresses. A missing first-word bit proves a fresh binding;
        // a shared bit only selects candidates for the same normalized-word and shape comparison as the full key.
        private int[]? FindRepeatedImageBindings(ShaderProgramInfo program, ShaderResourceInfo info, uint[][] images, PreparedStageBindings prepared)
        {
            var count = info.Images.Count;
            if (count < 2 || program.Frontend is not null ||
                Gpu.Images.ImageClearTrace.Enabled || MeshDrawTrace.Active || Presenter.ShouldTraceTextureBindings())
            {
                return null;
            }

            Dictionary<ImageBindingKey, int>? keys = null;
            if (count > 16)
            {
                keys = _repeatedImageKeys ??= new();
                keys.Clear();
            }

            ulong seen = 0;
            int[]? repeats = null;
            for (var index = 0; index < count; index++)
            {
                var image = info.Images[index];
                if (image.ResourceClass != ShaderCompiler.Resources.ImageResourceClass.Sampled || images[index].Length < 4) continue;
                var words = BoundImageWords(image, images[index]);
                int first;
                if (keys is null)
                {
                    var bit = 1UL << (int)(unchecked(words[0] * 2654435761u) >> 26);
                    if ((seen & bit) == 0)
                    {
                        seen |= bit;
                        continue;
                    }

                    first = EarlierSampledImage(info, images, index, image, words);
                    if (first < 0) continue;
                }
                else
                {
                    var key = ImageBindingKey.Of(words, ImageRequestBuilders.ShapeOf(image));
                    ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(keys, key, out var exists);
                    if (!exists)
                    {
                        entry = index;
                        continue;
                    }

                    first = entry;
                }

                if (repeats is null)
                {
                    repeats = prepared.RepeatBuffer(count);
                    Array.Fill(repeats, -1, 0, count);
                }
                repeats[index] = first;
            }

            if (repeats is not null) _repeatedSlots.Add(count);
            return repeats;
        }

        private static int EarlierSampledImage(ShaderResourceInfo info, uint[][] images, int index, ImageResource image, uint[] words)
        {
            var length = Math.Min(8, words.Length);
            for (var earlier = 0; earlier < index; earlier++)
            {
                var other = info.Images[earlier];
                if (other.ResourceClass != ShaderCompiler.Resources.ImageResourceClass.Sampled || images[earlier].Length < 4) continue;
                var previous = BoundImageWords(other, images[earlier]);
                if (previous.Length == words.Length && previous[0] == words[0] &&
                    words.AsSpan(0, length).SequenceEqual(previous.AsSpan(0, length)) &&
                    (ReferenceEquals(image, other) || ImageRequestBuilders.ShapeOf(image) == ImageRequestBuilders.ShapeOf(other)))
                {
                    return earlier;
                }
            }
            return -1;
        }

        // The binding a repeated slot gets: the earlier slot's lookup, with no view yet (BindImages copies the view).
        private TextureResource RepeatImageBinding(TextureResource source)
        {
            var texture = RentTextureResource();
            texture.CopyBindingFrom(source);
            _repeatedServed.Increment();
            return texture;
        }
    }
}
