// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Upscaling;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut.Upscaling;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

[Collection(SchedulingStateCollection.Name)]
public sealed class SparseMotionResolveTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const int Width = 6;
    private const int Height = 5;

    [Fact]
    public void WrittenTexelsAreDecodedAndTheRestFollowTheCamera()
    {
        if (fixture.Vulkan is not { SupportsDynamicRendering: true } v)
        {
            return;
        }

        using var harness = new ImageTestHarness(v);
        Assert.True(v.Vk.TryGetDeviceExtension(v.Instance, v.Device, out KhrPushDescriptor descriptors));
        using var resolve = new SparseMotionResolve(v.Vk, v.Physical, v.Device, descriptors);
        if (!resolve.IsAvailable)
        {
            return;
        }

        static ImageDescription Describe(Format format, GuestPixelFormat guestFormat, uint bytes, ulong offset)
        {
            var description = ImageDescription.Create();
            description.PixelFormat = format;
            description.GuestFormat = guestFormat;
            description.Extent = new Extent3D(Width, Height, 1);
            description.Pitch = Width;
            description.BytesPerBlock = bytes;
            description.Data = new GuestSpan(ArrayBackedSpace.Base + offset, ImageTestHarness.WholeImageBytes(description));
            return description;
        }

        var velocity = Describe(Format.R16G16B16A16Unorm, GuestPixelFormat.Bits16_16_16_16UNorm, 8, 0);
        var depth = Describe(Format.R32Sfloat, GuestPixelFormat.Bits32Float, 4, 0x1000);
        var output = Describe(SparseMotionResolve.MotionFormat, GuestPixelFormat.Bits16_16Float, 4, 0x2000);
        var velocityImage = harness.CreateImage(velocity);
        var depthImage = harness.CreateImage(depth);
        var outputImage = harness.CreateImage(output);
        var encoded = new ushort[Width * Height * 4];
        var depths = new float[Width * Height];
        Array.Fill(depths, 0.5f);
        encoded[(2 * Width + 3) * 4] = 49151;
        encoded[(2 * Width + 3) * 4 + 1] = 16384;
        var outputCopies = ImageTestHarness.WholeImageCopies(output, 0);
        harness.UploadImage(velocityImage, MemoryMarshal.AsBytes(encoded.AsSpan()), ImageTestHarness.WholeImageCopies(velocity, 0));
        harness.UploadImage(depthImage, MemoryMarshal.AsBytes(depths.AsSpan()), ImageTestHarness.WholeImageCopies(depth, 0));
        harness.UploadImage(outputImage, new byte[Width * Height * 4], outputCopies);

        try
        {
            Assert.True(harness.Run(() =>
            {
                var command = new CommandBuffer(harness.Scheduler.Current.Handle);
                velocityImage.Transition(AccessFlags.ShaderReadBit, null, command);
                depthImage.Transition(AccessFlags.ShaderReadBit, null, command);
                outputImage.Transition(AccessFlags.ShaderWriteBit, null, command);
                var camera = Matrix4x4.Identity;
                camera.M31 = 0.5f;
                camera.M42 = -0.5f;
                var target = outputImage.GetOrCreateView(ImageViewDescription.Default with
                {
                    Format = SparseMotionResolve.MotionFormat,
                    Usage = ImageUsageFlags.StorageBit,
                }, out _);
                resolve.Resolve(command, new SparseClipMotion(camera, new Vector2(2f), new Vector2(-1f)),
                    View(velocityImage, Format.R16G16B16A16Unorm), View(depthImage, Format.R32Sfloat), target,
                    new Offset2D(1, 1), new Extent2D(4, 2));
                return true;
            }));
            var result = MemoryMarshal.Cast<byte, Half>(harness.ReadImage(outputImage, outputCopies, output.Data.Size)).ToArray();
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var expected = (x, y) switch
                    {
                        (3, 2) => new Vector2(-1f, -0.5f),
                        ( >= 1 and < 5, >= 1 and < 3) => new Vector2(0.5f, 0.5f),
                        _ => Vector2.Zero,
                    };
                    Assert.Equal(expected.X, (float)result[(y * Width + x) * 2], 0.01f);
                    Assert.Equal(expected.Y, (float)result[(y * Width + x) * 2 + 1], 0.01f);
                }
            }
            harness.AssertNoValidationMessages();
        }
        finally
        {
            harness.Finish();
        }
    }

    private static SuperResolutionImage View(CachedImage image, Format format)
    {
        var handle = image.GetOrCreateView(ImageViewDescription.Default with { Format = format }, out var view);
        var backing = image.Backing;
        return new SuperResolutionImage(backing.Handle.Handle, handle.Handle, (uint)view.Format,
            backing.Extent.Width, backing.Extent.Height, 1, 1, (uint)backing.Usage, 0, false, false);
    }
}
