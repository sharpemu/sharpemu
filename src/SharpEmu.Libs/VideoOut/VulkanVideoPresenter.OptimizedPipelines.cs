// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Logging;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private static readonly bool OptimizedPipelines =
            Environment.GetEnvironmentVariable("SHARPEMU_OPTIMIZED_PIPELINES") != "0";
        private static readonly SharpEmuLogger PipelineLog = SharpEmuLog.For("Pipelines");

        private BackgroundPipelineBuilds<RenderPipelineEntry>? _optimizedPipelineBuilds;
        private int _optimizedPipelineCount;
        private long _optimizedPipelineMilliseconds;

        private void StartOptimizedPipelines()
        {
            if (OptimizedPipelines && _graphicsPipelineLibraries)
            {
                _optimizedPipelineBuilds = new BackgroundPipelineBuilds<RenderPipelineEntry>(
                    Math.Max(1, Environment.ProcessorCount / 8), DeferOrReserveCompiler, BuildOptimizedPipeline);
            }
        }

        private void QueueOptimizedPipeline(RenderPipelineEntry entry)
        {
            if (entry.FastLinked && !entry.RectangleList && entry.Description?.PixelStage is not null)
            {
                _optimizedPipelineBuilds?.Add(entry);
            }
        }

        private bool DeferOrReserveCompiler()
        {
            lock (_pendingGraphicsPipelines)
            {
                if (_pendingGraphicsPipelines.Count != 0) return true;
                lock (_waitingCompiles)
                {
                    if (_waitingCompiles.Count != 0 || !CompilerAvailable || _busyGraphics >= GraphicsLimit) return true;
                    _busyCompilers++;
                    _busyGraphics++;
                    return false;
                }
            }
        }

        private void BuildOptimizedPipeline(RenderPipelineEntry entry)
        {
            var description = entry.Description!;
            var started = Stopwatch.GetTimestamp();
            try
            {
                var optimized = CreateRenderPipeline(description, description.StaticParameters.Topology, entry.Layout, prewarm: true);
                entry.FastLinkedPipeline = entry.Pipeline;
                Volatile.Write(ref entry.Pipeline.Handle, optimized.Handle);
            }
            catch (Exception exception)
            {
                PipelineLog.Warn($"A linked pipeline keeps its unoptimized build: vs=0x{entry.ProfileVertexHash:X16} ps=0x{entry.ProfilePixelHash:X16} {exception.Message}");
                return;
            }
            finally
            {
                ReleaseCompiler(graphics: true);
            }

            var count = Interlocked.Increment(ref _optimizedPipelineCount);
            var milliseconds = Interlocked.Add(ref _optimizedPipelineMilliseconds, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (_optimizedPipelineBuilds is { Queued: 0 } || count % 100 == 0)
            {
                PipelineLog.Debug($"Optimized pipelines replaced linked ones: count={count} build_ms={milliseconds} queued={_optimizedPipelineBuilds?.Queued ?? 0}");
            }
        }
    }
}
