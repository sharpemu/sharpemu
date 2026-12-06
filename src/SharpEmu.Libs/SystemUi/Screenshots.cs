// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Pad;
using SharpEmu.Libs.VideoOut;
using SkiaSharp;

namespace SharpEmu.Libs.SystemUi;

internal enum ScreenshotTrigger
{
    Keyboard,
    Controller,
    Menu,
}

internal sealed record ScreenshotResult(bool Saved, string? FileName, SKImage? Thumbnail);

internal static class Screenshots
{
    private const int ThumbnailWidth = 384;

    private static readonly Action<CapturedFrame?> CapturedCallback = OnCaptured;
    private static readonly ConcurrentQueue<ScreenshotResult> Completed = new();
    private static int _pending;

    internal static void Take(ScreenshotTrigger trigger)
    {
        if (SystemMenu.FrozenFrame is { } frozen)
        {
            Save(frozen);
            return;
        }

        if (Interlocked.Exchange(ref _pending, 1) != 0)
        {
            return;
        }

        Console.Error.WriteLine($"[LOADER][INFO] screenshot.requested trigger={trigger}");
        VulkanVideoPresenter.RequestFrameCapture(CapturedCallback);
    }

    internal static void DeliverCompleted()
    {
        while (Completed.TryDequeue(out var result))
        {
            SystemMenuHintLayer.Instance.Hide();
            ScreenshotNotificationLayer.Instance.Show(result, SystemDialogInput.CurrentScheme());
        }
    }

    private static void OnCaptured(CapturedFrame? frame)
    {
        Volatile.Write(ref _pending, 0);
        if (frame is null)
        {
            Completed.Enqueue(new ScreenshotResult(false, null, null));
            return;
        }

        Save(frame);
    }

    private static void Save(CapturedFrame frame)
    {
        var titleId = VideoOutExports.GetApplicationTitleId();
        var takenAt = DateTime.Now;
        ThreadPool.QueueUserWorkItem(_ => Completed.Enqueue(Write(frame, titleId, takenAt)));
    }

    private static ScreenshotResult Write(CapturedFrame frame, string titleId, DateTime takenAt)
    {
        var name = string.Concat(titleId.Select(static c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var pixels = frame.IsHdr ? ToneMapPq(frame.Pixels, frame.SdrWhiteLevel) : frame.Pixels;
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var directory = Path.Combine(SharpEmuPaths.DataRoot, "user", "screenshots", name);
            Directory.CreateDirectory(directory);
            var path = UniquePath(directory, $"{name}_{takenAt:yyyy-MM-dd_HH-mm-ss}");
            using var pixmap = new SKPixmap(info, handle.AddrOfPinnedObject(), frame.Width * 4);
            using (var encoded = pixmap.Encode(SKEncodedImageFormat.Png, 100))
            {
                if (encoded is null)
                {
                    throw new IOException("The screenshot could not be encoded as PNG.");
                }

                using var file = File.Create(path);
                encoded.SaveTo(file);
            }

            var thumbnailHeight = Math.Max(1, frame.Height * ThumbnailWidth / Math.Max(1, frame.Width));
            using var source = SKImage.FromPixels(pixmap);
            using var surface = SKSurface.Create(new SKImageInfo(ThumbnailWidth, thumbnailHeight,
                SKColorType.Bgra8888, SKAlphaType.Premul));
            surface.Canvas.DrawImage(source, new SKRect(0, 0, ThumbnailWidth, thumbnailHeight),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            var thumbnail = surface.Snapshot();
            Console.Error.WriteLine($"[LOADER][INFO] screenshot.saved path=\"{path}\" size={frame.Width}x{frame.Height}");
            return new ScreenshotResult(true, Path.GetFileName(path), thumbnail);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[LOADER][WARN] screenshot.failed {exception.GetType().Name}: {exception.Message}");
            return new ScreenshotResult(false, null, null);
        }
        finally
        {
            handle.Free();
        }
    }

    private static byte[] ToneMapPq(byte[] source, float sdrWhiteLevel)
    {
        const double m1 = 2610.0 / 16384.0;
        const double m2 = 2523.0 / 32.0;
        const double c1 = 3424.0 / 4096.0;
        const double c2 = 2413.0 / 128.0;
        const double c3 = 2392.0 / 128.0;
        const float knee = 0.8f;
        const int encodeSize = 4096;
        var whiteNits = Math.Max(1f, sdrWhiteLevel) * 80.0;
        Span<float> decode = stackalloc float[256];
        for (var code = 0; code < decode.Length; code++)
        {
            var powered = Math.Pow(code / 255.0, 1 / m2);
            var nits = Math.Pow(Math.Max(powered - c1, 0) / (c2 - c3 * powered), 1 / m1) * 10000;
            decode[code] = (float)(nits / whiteNits);
        }

        var encode = new byte[encodeSize];
        for (var index = 0; index < encode.Length; index++)
        {
            var linear = index / (double)(encodeSize - 1);
            var srgb = linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055;
            encode[index] = (byte)Math.Clamp((int)Math.Round(srgb * 255), 0, 255);
        }

        var pixels = new byte[source.Length];
        for (var offset = 0; offset < source.Length; offset += 4)
        {
            var blue2020 = decode[source[offset]];
            var green2020 = decode[source[offset + 1]];
            var red2020 = decode[source[offset + 2]];
            var red = Math.Max(0f, 1.660491f * red2020 - 0.587641f * green2020 - 0.072850f * blue2020);
            var green = Math.Max(0f, -0.124550f * red2020 + 1.132900f * green2020 - 0.008349f * blue2020);
            var blue = Math.Max(0f, -0.018151f * red2020 - 0.100579f * green2020 + 1.118730f * blue2020);
            var peak = Math.Max(red, Math.Max(green, blue));
            if (peak > knee)
            {
                var mapped = knee + (1 - knee) * (1 - MathF.Exp(-(peak - knee) / (1 - knee)));
                var scale = mapped / peak;
                red *= scale;
                green *= scale;
                blue *= scale;
            }

            pixels[offset] = encode[(int)(Math.Min(blue, 1f) * (encodeSize - 1) + 0.5f)];
            pixels[offset + 1] = encode[(int)(Math.Min(green, 1f) * (encodeSize - 1) + 0.5f)];
            pixels[offset + 2] = encode[(int)(Math.Min(red, 1f) * (encodeSize - 1) + 0.5f)];
            pixels[offset + 3] = 0xFF;
        }

        return pixels;
    }

    private static string UniquePath(string directory, string stem)
    {
        var path = Path.Combine(directory, stem + ".png");
        for (var suffix = 2; File.Exists(path); suffix++)
        {
            path = Path.Combine(directory, $"{stem}_{suffix}.png");
        }

        return path;
    }
}
