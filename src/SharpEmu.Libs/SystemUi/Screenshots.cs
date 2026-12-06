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
        var handle = GCHandle.Alloc(frame.Pixels, GCHandleType.Pinned);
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
