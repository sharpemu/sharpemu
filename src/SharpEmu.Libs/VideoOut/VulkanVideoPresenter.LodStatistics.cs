// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private static readonly bool GpuLodStatistics =
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOD_STATS"), "gpu", StringComparison.Ordinal);

    private static int _fragmentSubgroupArithmetic;

    internal static bool FragmentSubgroupArithmetic => Volatile.Read(ref _fragmentSubgroupArithmetic) != 0;

    private static void SetMipStatisticsCapabilities(bool fragmentStoresAndAtomics, SubgroupFeatureFlags operations, ShaderStageFlags stages)
    {
        ResourceMaterializer.RecordMipStatistics = GpuLodStatistics && fragmentStoresAndAtomics;
        var arithmetic = (operations & (SubgroupFeatureFlags.ArithmeticBit | SubgroupFeatureFlags.BallotBit | SubgroupFeatureFlags.BasicBit)) ==
                         (SubgroupFeatureFlags.ArithmeticBit | SubgroupFeatureFlags.BallotBit | SubgroupFeatureFlags.BasicBit) &&
                         (stages & ShaderStageFlags.FragmentBit) != 0;
        Volatile.Write(ref _fragmentSubgroupArithmetic, arithmetic ? 1 : 0);
    }

    private sealed partial class Presenter
    {
        internal LodStatisticsRecorder? _lodStatistics;

        internal LodStatisticsRecorder LodStatistics() =>
            _lodStatistics ??= new LodStatisticsRecorder(_deviceInfo, _scheduler);

        bool Gpu.Pipelines.IShaderPipelineHost.MipStatisticsSubgroupReduction => FragmentSubgroupArithmetic && GraphicsSubgroupOperationsEnabled;

        bool Gpu.Pipelines.IShaderPipelineHost.PixelSubgroupArithmetic =>
            VulkanGraphicsSubgroupPolicy.ShouldUsePixelSubgroupArithmetic(
                unchecked((uint)Volatile.Read(ref _nativeSubgroupSize)),
                GraphicsSubgroupOperationsEnabled,
                FragmentSubgroupArithmetic);

        bool Gpu.GpuCommands.ICommandStreamHost.TryRecordLodStatistics(ulong destination, uint size) =>
            ((Gpu.GpuCommands.ICommandStreamHost)this).TryRecordLodStatistics(0, destination, size);

        bool Gpu.GpuCommands.ICommandStreamHost.TryRecordLodStatistics(int queueId, ulong destination, uint size, bool repeatCounters)
        {
            if (!ResourceMaterializer.RecordMipStatistics)
            {
                if (!OnCommandThread)
                {
                    return false;
                }

                _commandThread!.PostRange(() => WriteBindingLodStatistics(destination, size, repeatCounters), destination, size, CommandThread.RangeKind.Lod);
                return true;
            }

            if (size < MipStatistics.ReportBytes)
            {
                return false;
            }

            var entry = _guestPublications.Add(queueId, destination, repeatCounters ? size : MipStatistics.ReportBytes);
            try
            {
                if (OnCommandThread)
                    _commandThread!.PostRange(() => RecordLodStatistics(entry), destination, entry.Size, CommandThread.RangeKind.Lod);
                else
                    RecordLodStatistics(entry);
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
            return true;
        }

        private void RecordLodStatistics(PendingGuestPublications.Entry entry)
        {
            try
            {
                Recording.EndRendering();
                EnsureBatchedGuestCommands();
                var report = LodStatistics().Record();
                var tick = _scheduler.QueueMemoryPublication(() => PublishGuestEntry(entry, () =>
                {
                    if (entry.Size > (ulong)report.Length)
                    {
                        Array.Resize(ref report, checked((int)entry.Size));
                        MipStatistics.RepeatCounters(report);
                    }

                    if (!_guestMemory.TryWrite(entry.Address, report))
                        throw SubmissionScheduler.Fatal($"The LOD statistics report could not be written: address=0x{entry.Address:X16} size={report.Length}.");
                }), _scheduler.CurrentTick);
                _guestPublications.Register(entry, tick);
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
        }

        private void WriteBindingLodStatistics(ulong destination, uint size, bool repeatCounters)
        {
            var report = new byte[size];
            MipStatistics.Shared.WriteReport(report, repeatCounters);
            if (!((Gpu.GpuCommands.ICommandStreamHost)this).Memory.TryWrite(destination, report))
            {
                throw SubmissionScheduler.Fatal($"The LOD statistics report could not be written: address=0x{destination:X16} size={report.Length}.");
            }
        }

        internal void WriteMipStatisticsFields(uint[] shaderData, BindingLayout layout, ShaderResourceInfo info, uint[][] images, uint[]? statistics)
        {
            for (var index = 0; index < layout.MipStatisticsCount; index++)
            {
                var image = index < info.Images.Count ? info.Images[index] : null;
                var words = index < images.Length ? images[index] : null;
                var current = statistics is not null && index < statistics.Length ? statistics[index] : ResourceSnapshot.NoMipStatistics;
                shaderData[layout.MipStatisticsDword + (uint)index] = image is { MipStatistics: true } && words is { Length: >= 8 }
                    ? MipStatistics.ImageField(words, current)
                    : MipStatistics.NoCounterField;
            }
        }

        internal DescriptorBufferInfo MipStatisticsDescriptor()
        {
            var counters = LodStatistics().Counters;
            return new DescriptorBufferInfo { Buffer = counters.Handle, Offset = 0, Range = counters.Size };
        }
    }

    internal sealed class LodStatisticsRecorder : IDisposable
    {
        private const int Slots = 32;
        private const ulong SlotStride = 4096;

        private readonly SubmissionScheduler _scheduler;
        private readonly GpuBuffer _publish;
        private readonly ulong[] _slotTicks = new ulong[Slots];
        private int _nextSlot;
        private bool _initialized;

        public LodStatisticsRecorder(GpuDeviceInfo device, SubmissionScheduler scheduler)
        {
            _scheduler = scheduler;
            Counters = new GpuBuffer(device, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, MipStatistics.CounterBufferBytes);
            _publish = new GpuBuffer(device, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, Slots * SlotStride);
        }

        public GpuBuffer Counters { get; }

        public void Reset()
        {
            Counters.Fill(0, MipStatistics.CounterWords * sizeof(uint), uint.MaxValue);
            Counters.Fill(MipStatistics.CounterWords * sizeof(uint), MipStatistics.CounterWords * sizeof(uint), 0);
            _initialized = true;
        }

        public void EnsureInitialized()
        {
            if (!_initialized)
            {
                Reset();
            }
        }

        public byte[] Record()
        {
            EnsureInitialized();
            var slot = _nextSlot;
            _nextSlot = (_nextSlot + 1) % Slots;
            if (_slotTicks[slot] != 0)
            {
                if (!_scheduler.IsTickComplete(_slotTicks[slot])) _scheduler.Wait(_slotTicks[slot]);
                _scheduler.WaitForPriorityOperations(_slotTicks[slot]);
            }

            var offset = (ulong)slot * SlotStride;
            _publish.CopyFrom(
                _scheduler.Current, Counters, 0, offset, MipStatistics.CounterBufferBytes,
                AccessFlags.ShaderWriteBit | AccessFlags.MemoryWriteBit, AccessFlags.None,
                AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit | AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit, AccessFlags.HostReadBit);
            Reset();
            _slotTicks[slot] = _scheduler.CurrentTick;
            var report = new byte[MipStatistics.ReportBytes];
            _scheduler.QueuePriorityCompletionAction(() =>
            {
                _publish.Invalidate(offset, MipStatistics.CounterBufferBytes);
                var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(
                    _publish.Mapped.Slice((int)offset, (int)MipStatistics.CounterBufferBytes));
                MipStatistics.PackReport(words, report);
            });
            return report;
        }

        public void Dispose()
        {
            _publish.Dispose();
            Counters.Dispose();
        }
    }
}
