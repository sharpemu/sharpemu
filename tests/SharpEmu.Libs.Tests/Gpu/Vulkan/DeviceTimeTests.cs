// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class DeviceTimeTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const double Frequency = EndOfPipe.ReferenceClockFrequency;

    [Theory]
    [InlineData(64, 0.1, 1.00003)]
    [InlineData(64, 0.1, 0.99996)]
    [InlineData(64, 1.0, 1.0)]
    [InlineData(64, 3.2, 1.00005)]
    [InlineData(40, 0.1, 0.99995)]
    [InlineData(36, 0.1, 1.00005)]
    public void ALaterTimeIsNeverBeforeAnEarlierOneOverCalibrations(int validBits, double ticksPerStep, double drift)
    {
        var random = new System.Random(validBits);
        var mask = validBits == 64 ? ulong.MaxValue : (1UL << validBits) - 1;
        var scale = new DeviceTimeScale(ticksPerStep, 64 - validBits);
        ulong Device(double seconds) => (0xFEDC_BA98_7654UL + (ulong)(seconds * Frequency / ticksPerStep * drift)) & mask;
        static ulong Reference(double seconds) => 5_000_000_000_000UL + (ulong)(seconds * Frequency);
        var now = 1.0;
        scale.Calibrate(Device(now), Reference(now));
        Assert.Equal(Reference(now), scale.Convert(Device(now)));
        var last = 0UL;
        for (var calibration = 0; calibration < 300; calibration++)
        {
            var end = now + 1 + random.NextDouble();
            for (; now < end; now += random.NextDouble() * 0.01)
            {
                var time = scale.Convert(Device(now));
                Assert.True(time >= last, $"{time} < {last}");
                Assert.InRange(time, Reference(now) - 50_000, Reference(now) + 50_000);
                last = time;
            }

            var inFlight = Enumerable.Range(-90, 130).Select(step => Device(now + step * 0.01)).ToArray();
            var before = inFlight.Select(time => scale.Convert(time)).ToArray();
            scale.Calibrate(Device(now), Reference(now) + (ulong)random.Next(400) - 200);
            Assert.Equal(before, inFlight.Select(time => scale.Convert(time)));
        }
    }

    [Fact]
    public void ATimeAfterALongBreakFollowsTheReferenceClockAtOnce()
    {
        var scale = new DeviceTimeScale(0.1, 0);
        scale.Calibrate(1_000_000_000, 77_000_000);
        scale.Calibrate(61_000_000_000, 90_000_000_000);
        Assert.Equal(90_000_000_000UL, scale.Convert(61_000_000_000));
        Assert.Equal(90_000_000_100UL, scale.Convert(61_000_001_000));
        scale.Calibrate(5, 95_000_000_000);
        Assert.Equal(95_000_000_000UL, scale.Convert(5));
    }

    [Theory]
    [InlineData(64, 0.1)]
    [InlineData(64, 1.0)]
    [InlineData(64, 10.416666)]
    [InlineData(36, 0.1)]
    public unsafe void TheGpuConvertsATimeAsTheCpuDoes(int validBits, double ticksPerStep)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        const int count = 256;
        var random = new System.Random(validBits);
        var mask = validBits == 64 ? ulong.MaxValue : (1UL << validBits) - 1;
        var second = (ulong)(Frequency / ticksPerStep);
        var scale = new DeviceTimeScale(ticksPerStep, 64 - validBits);
        var device = 0xF_FFF0_0000UL;
        scale.Calibrate(device & mask, 123_456_789_012_345);
        for (var calibration = 1; calibration < 4; calibration++)
            scale.Calibrate(device += second * 3 / 2 & mask, 123_456_789_012_345 + (ulong)(calibration * 1.5 * Frequency) + (ulong)random.Next(20_000));
        var times = Enumerable.Range(0, count).Select(index => device + (ulong)random.NextInt64((long)second * 8) - second * 5 & mask).ToArray();
        using var harness = new CacheHarness(fixture.Vulkan!);
        var converted = harness.Worker.Run(() =>
        {
            var info = fixture.Vulkan!.DeviceInfo;
            const ulong size = count * sizeof(ulong);
            using var upload = new GpuBuffer(info, harness.Scheduler, GpuBufferUsage.Upload, 0, GpuBuffer.AllFlags, size);
            using var slots = new GpuBuffer(info, harness.Scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, size);
            using var pipeline = new DeviceTimePipeline(info, slots);
            upload.Write(0, System.Runtime.InteropServices.MemoryMarshal.AsBytes(times.AsSpan()));
            slots.CopyFrom(harness.Scheduler.Current, upload, 0, 0, size, AccessFlags.HostWriteBit);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            for (var slot = 0UL; slot < count; slot++) pipeline.Record(command, scale, slot * sizeof(ulong));
            return harness.ReadBackOnWorker(slots, 0, size);
        });
        Assert.Equal(times.Select(time => scale.Convert(time)), System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(converted).ToArray());
        harness.Shutdown();
    }

    [Fact]
    public void TheGpuStoresTheTimeThatTheCpuReadsLater()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true) || fixture.Vulkan!.EndOfPipeClockExtension is not { } extension) return;
        var vulkan = fixture.Vulkan;
        using var clock = EndOfPipeClock.Create(vulkan.Vk, vulkan.Physical, vulkan.Device, vulkan.QueueFamily, extension, 64)!;
        using var harness = new CacheHarness(vulkan);
        harness.Worker.Run(() =>
        {
            var scheduler = harness.Scheduler;
            clock.EnableGpuTimes(vulkan.DeviceInfo, scheduler);
            var reference = typeof(EndOfPipeClock).GetField("_referenceTime", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var last = 0UL;
            for (var round = 0; round < 100; round++)
            {
                var (first, second) = (clock.Take(), clock.Take());
                clock.Record(scheduler.Current, first);
                clock.Record(scheduler.Current, second);
                if (round % 3 == 0) reference.SetValue(clock, 0UL);
                Assert.True(clock.TryStoreTime(first, out var firstSlot));
                if (round % 5 == 0) reference.SetValue(clock, 0UL);
                Assert.True(clock.TryStoreTime(second, out var secondSlot));
                var stored = new[] { firstSlot, secondSlot }.Select(slot => BitConverter.ToUInt64(harness.ReadBackOnWorker(clock.Times, (ulong)slot, 8))).ToArray();
                Assert.InRange(stored[0], last, stored[1]);
                var read = new[] { clock.Read(first, storedByGpu: true), clock.Read(second, storedByGpu: true) };
                Assert.Equal(stored, read);
                Assert.InRange(stored[1], 1UL, EndOfPipe.ReadReferenceClock());
                last = stored[1];
            }

            scheduler.Finish();
        });
        harness.Shutdown();
    }

    [Fact]
    public void AQueryIsNotUsedAgainBeforeItsTimeHasBeenCopiedAndRead()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true) || fixture.Vulkan!.EndOfPipeClockExtension is not { } extension) return;
        var vulkan = fixture.Vulkan;
        using var clock = EndOfPipeClock.Create(vulkan.Vk, vulkan.Physical, vulkan.Device, vulkan.QueueFamily, extension, 8)!;
        using var harness = new CacheHarness(vulkan);
        harness.Worker.Run(() =>
        {
            var scheduler = harness.Scheduler;
            clock.EnableGpuTimes(vulkan.DeviceInfo, scheduler);
            uint Stored()
            {
                var query = clock.Take();
                clock.Record(scheduler.Current, query);
                Assert.True(clock.TryStoreTime(query, out _));
                return query;
            }

            var held = new[] { Stored(), Stored() };
            var other = clock.Take();
            clock.Record(scheduler.Current, other);
            Assert.False(clock.TryStoreTime(other, out var none));
            Assert.Equal(-1, none);
            for (var take = 0; take < 20; take++) Assert.DoesNotContain(clock.Take(), held);
            scheduler.Finish();
            _ = clock.Read(held[0], storedByGpu: true);
            var next = Stored();
            Assert.DoesNotContain(next, held);
            var taken = Enumerable.Range(0, 8).Select(_ => clock.Take()).ToArray();
            Assert.Contains(held[0], taken);
            Assert.DoesNotContain(held[1], taken);
            scheduler.Finish();
        });
        harness.Shutdown();
    }
}
