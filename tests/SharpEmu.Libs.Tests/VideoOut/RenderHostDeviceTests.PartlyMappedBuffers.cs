// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    private static readonly MethodInfo ClampBufferRange = PresenterUnderTest.RecordingHostType
        .GetMethods(PresenterUnderTest.InstanceMembers).Single(static method => method.Name == "ClampMappedSize" && method.GetParameters().Length == 6);

    private static readonly Type SegmentType = typeof(VulkanVideoPresenter).GetNestedType("SliceSegment", BindingFlags.NonPublic)!;

    private bool SparseReady() => Ready() && SparseGuestArena.IsSupported(_vulkan!.DeviceInfo);

    private static void ResolvePieces(GuestBufferCache cache, params GuestSpan[] pieces) =>
        cache.ResolveSparseSpan = (ulong address, ulong size, ulong limit, List<GuestSpan> mapped, out ulong begin, out ulong end) =>
        {
            mapped.Clear();
            foreach (var piece in pieces)
            {
                var start = Math.Max(piece.Address, address);
                var stop = Math.Min(piece.End, address + size);
                if (start < stop) mapped.Add(new GuestSpan(start, stop - start));
            }

            begin = Math.Min(address, pieces[0].Address);
            end = Math.Max(address + size, pieces[^1].End);
            return mapped.Count != 0;
        };

    private static object PrepareBuffer(PresenterUnderTest presenter, ulong address, ulong size, bool formatted, bool written = false)
    {
        var info = new ShaderResourceInfo
        {
            Buffers = [new BufferResource { Read = true, Written = written, Formatted = formatted, Source = 17, FirstUsePc = 0x4C }],
        };
        var snapshot = new ResourceSnapshot { Buffers = [[(uint)address, (uint)(address >> 32), (uint)size, 0]] };
        return presenter.RenderHost.PrepareBindings(new ShaderStageResources(
            FixedProgramProvider.EmptyProgram(ShaderStageKind.Vertex, 3, info), snapshot, 0x12340000));
    }

    private static (ResourceSlotIdentifier Buffer, ulong Size) BufferSourceOf(object prepared)
    {
        var sources = Assert.IsType<(BufferDescriptorWords Descriptor, ResourceSlotIdentifier Buffer, ulong MappedSize)[]>(
            prepared.GetType().GetProperty("BufferSources")!.GetValue(prepared));
        return (sources[0].Buffer, sources[0].MappedSize);
    }

    private static void AsWorker(PresenterUnderTest presenter, Action work)
    {
        presenter.SetField("_worker", true);
        presenter.SetField("_workerBuffer", presenter.Harness.Scheduler.Current);
        presenter.SetField("_segment", Activator.CreateInstance(SegmentType)!);
        try
        {
            work();
        }
        finally
        {
            presenter.SetField("_worker", false);
            presenter.SetField("_workerBuffer", null!);
            presenter.SetField("_segment", null!);
        }
    }

    private static (ulong Size, bool Sparse) ClampOnWorker(PresenterUnderTest presenter, object prepared, ulong address, ulong size)
    {
        object?[] arguments = [address, size, prepared, 0, false, false];
        var clamped = 0UL;
        AsWorker(presenter, () =>
        {
            try
            {
                clamped = (ulong)ClampBufferRange.Invoke(presenter.Recording, arguments)!;
            }
            catch (TargetInvocationException error) when (error.InnerException is SerialRequiredException serial)
            {
                throw serial;
            }
        });
        return (clamped, (bool)arguments[4]!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReadThatRunsPastItsMappingBindsTheMappedPart(bool formatted)
    {
        if (!SparseReady()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        var harness = presenter.Harness;
        var (_, granule, last) = harness.MapBackedSandwich();
        ResolvePieces(harness.Cache, new GuestSpan(last, granule));
        var address = last + granule - 0x2100;
        const ulong size = 0x2100 + 0x49D0;
        presenter.Run(() =>
        {
            Assert.NotEqual(0UL, harness.Cache.SparseBindingSize(address, size));
            using var preparation = presenter.RenderHost.BeginPreparation();
            var prepared = PrepareBuffer(presenter, address, size, formatted);
            var source = BufferSourceOf(prepared);
            Assert.NotEqual(GuestBufferCache.SparseBindingId, source.Buffer);
            Assert.Equal(0x2100UL, source.Size);
            Assert.Equal((0x2100UL, false), ClampOnWorker(presenter, prepared, address, size));
        });
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReadOverMappedPiecesKeepsItsWholeRange(bool formatted)
    {
        if (!SparseReady()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        var harness = presenter.Harness;
        var (first, granule, last) = harness.MapBackedSandwich();
        ResolvePieces(harness.Cache, new GuestSpan(first, granule), new GuestSpan(last, granule));
        presenter.Run(() =>
        {
            using var preparation = presenter.RenderHost.BeginPreparation();
            var prepared = PrepareBuffer(presenter, first, 3 * granule, formatted);
            Assert.Equal((GuestBufferCache.SparseBindingId, 3 * granule), BufferSourceOf(prepared));
            Assert.Throws<SerialRequiredException>(() => ClampOnWorker(presenter, prepared, first, 3 * granule));

            var fromTheHole = PrepareBuffer(presenter, first + granule, 2 * granule, formatted);
            Assert.Equal((GuestBufferCache.SparseBindingId, 2 * granule), BufferSourceOf(fromTheHole));
        });
        harness.Shutdown();
    }

    [Fact]
    public void AWriteOverMappedPiecesBindsTheFirstPiece()
    {
        if (!SparseReady()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        var harness = presenter.Harness;
        var (first, granule, last) = harness.MapBackedSandwich();
        ResolvePieces(harness.Cache, new GuestSpan(first, granule), new GuestSpan(last, granule));
        presenter.Run(() =>
        {
            using var preparation = presenter.RenderHost.BeginPreparation();
            var source = BufferSourceOf(PrepareBuffer(presenter, first, 3 * granule, formatted: true, written: true));
            Assert.NotEqual(GuestBufferCache.SparseBindingId, source.Buffer);
            Assert.Equal(granule, source.Size);
        });
        harness.Shutdown();
    }

    [Fact]
    public void AWorkerLeavesARangeThatStartsUnmappedToTheRenderThreadOnlyWhenAPieceFollows()
    {
        if (!SparseReady()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        var harness = presenter.Harness;
        var (first, granule, last) = harness.MapBackedSandwich();
        ResolvePieces(harness.Cache, new GuestSpan(first, granule), new GuestSpan(last, granule));
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                using var preparation = presenter.RenderHost.BeginPreparation();
                var hole = PrepareBuffer(presenter, first + granule, granule, formatted: true);
                Assert.Equal((default(ResourceSlotIdentifier), 0UL), BufferSourceOf(hole));
                AsWorker(presenter, () => presenter.InvokeMethod("FindBuffers", hole));
                Assert.Equal((default(ResourceSlotIdentifier), 0UL), BufferSourceOf(hole));

                var piece = PrepareBuffer(presenter, first + granule, 2 * granule, formatted: true);
                harness.Gpu.Register(first, granule, ReadWrite);
                Assert.Throws<SerialRequiredException>(() => AsWorker(presenter, () => presenter.InvokeMethod("FindBuffers", piece)));
            });
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }

        harness.Shutdown();
    }
}
