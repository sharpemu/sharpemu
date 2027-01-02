// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed class SliceRequestsPoolTests
{
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Type PresenterType = typeof(VulkanVideoPresenter).GetNestedType("Presenter", BindingFlags.NonPublic)!;
    private static readonly Type RequestsType = typeof(VulkanVideoPresenter).GetNestedType("SliceRequests", BindingFlags.NonPublic)!;

    [Fact]
    public void ResetReturnsEveryFieldToItsInitialState()
    {
        var requests = Activator.CreateInstance(RequestsType, nonPublic: true)!;
        foreach (var field in RequestsType.GetFields(InstanceMembers))
        {
            Dirty(requests, field);
        }

        Reset(requests);

        foreach (var field in RequestsType.GetFields(InstanceMembers))
        {
            var value = field.GetValue(requests);
            if (value is null)
            {
                continue;
            }

            if (value is RecordedBufferReadPlan plan)
            {
                Assert.Empty(plan.Runs);
                Assert.Empty(plan.Owners);
            }
            else if (value is FilledRanges fills)
                Assert.Empty(fills.All);
            else if (value is byte[] slots)
                Assert.All(slots, slot => Assert.Equal(0, slot));
            else if (value is IEnumerable items)
            {
                Assert.False(items.GetEnumerator().MoveNext(), field.Name);
            }
            else
            {
                Assert.True(value.Equals(Activator.CreateInstance(field.FieldType)), field.Name);
            }
        }
    }

    [Fact]
    public void BufferDeduplicationStartsOverAfterReset()
    {
        var requests = Activator.CreateInstance(RequestsType, nonPublic: true)!;
        var first = new BufferSliceUse(0x1000, 0x10, false, false, false, null!);
        var second = first with { Address = 0x2000 };
        var buffers = (List<BufferSliceUse>)RequestsType.GetField("Buffers")!.GetValue(requests)!;

        AddBuffers(requests, first, second, first);
        Assert.Equal([first, second], buffers);

        Reset(requests);
        AddBuffers(requests, second, first, second);
        Assert.Equal([second, first], buffers);

        var extra = Enumerable.Range(1, 300).Select(i => first with { Address = (ulong)i }).ToArray();
        AddBuffers(requests, extra);
        AddBuffers(requests, extra);
        Assert.Equal(new[] { second, first }.Concat(extra), buffers);
    }

    [Fact]
    public void ReturnedRequestsAreRentedAgainEmpty()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        PresenterType.GetField("_spareSliceRequests", InstanceMembers)!
            .SetValue(presenter, Activator.CreateInstance(typeof(ConcurrentQueue<>).MakeGenericType(RequestsType)));

        var requests = Rent(presenter);
        var buffers = (IList)RequestsType.GetField("Buffers")!.GetValue(requests)!;
        buffers.Add(new BufferSliceUse(0x1000, 0x10, true, false, false, null!));
        var writer = RequestsType.GetField("WritesDeviceAddresses")!;
        var copies = RequestsType.GetField("GpuWordCopies")!;
        RecordSegmentWrites(requests);
        Assert.True((bool)writer.GetValue(requests)!);
        Assert.Equal(new GuestSpan(0x2000, sizeof(uint)), Assert.Single((List<GuestSpan>)copies.GetValue(requests)!));
        Return(presenter, requests);

        var reused = Rent(presenter);
        Assert.Same(requests, reused);
        Assert.Empty(buffers);
        Assert.Equal((false, 0), ((bool)writer.GetValue(reused)!, ((List<GuestSpan>)copies.GetValue(reused)!).Count));
    }

    [Fact]
    public void WithoutRenderWorkersEverySegmentGetsNewRequests()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        var requests = Rent(presenter);
        Return(presenter, requests);

        Assert.NotSame(requests, Rent(presenter));
    }

    private static void RecordSegmentWrites(object requests)
    {
        var hostType = PresenterUnderTest.RecordingHostType;
        var worker = RuntimeHelpers.GetUninitializedObject(hostType);
        var segment = hostType.GetField("_segment", InstanceMembers)!;
        segment.SetValue(worker, Activator.CreateInstance(segment.FieldType, requests));
        hostType.GetField("_worker", InstanceMembers)!.SetValue(worker, true);

        var preparation = hostType.GetField("_preparation", InstanceMembers)!;
        var draw = Activator.CreateInstance(preparation.FieldType, worker)!;
        preparation.FieldType.GetProperty("WritesDeviceAddresses")!.SetValue(draw, true);
        preparation.SetValue(worker, draw);
        hostType.GetMethod("CountDraw", InstanceMembers)!.Invoke(worker, null);
        ((IRenderHost)worker).NoteGpuWordCopy(0x2000, sizeof(uint));
    }

    private static void Dirty(object requests, FieldInfo field)
    {
        var type = field.FieldType;
        if (field.GetValue(requests) is byte[] slots)
            Array.Fill(slots, byte.MaxValue);
        else if (field.GetValue(requests) is FilledRanges fills)
            fills.Add(0, 0x1000, 7);
        else if (type == typeof(RecordedBufferReadPlan))
        {
            var plan = new RecordedBufferReadPlan();
            plan.Runs.Add(default);
            plan.Owners.Add(default);
            field.SetValue(requests, plan);
        }
        else if (type == typeof(SliceImageValidationProof))
        {
            var cache = (GuestImageCache)RuntimeHelpers.GetUninitializedObject(typeof(GuestImageCache));
            field.SetValue(requests, new SliceImageValidationProof(cache));
        }
        else if (field.GetValue(requests) is Dictionary<CachedImage, uint> images)
            images.Add((CachedImage)RuntimeHelpers.GetUninitializedObject(typeof(CachedImage)), 7);
        else if (type == typeof(bool))
        {
            field.SetValue(requests, true);
        }
        else if (type == typeof(int))
        {
            field.SetValue(requests, 7);
        }
        else if (type == typeof(long) || type == typeof(long?))
        {
            field.SetValue(requests, 7L);
        }
        else if (type.IsEnum)
            field.SetValue(requests, Enum.GetValues(type).GetValue(1));
        else if (type == typeof(ulong))
        {
            field.SetValue(requests, 7UL);
        }
        else if (type.IsInterface && type.IsGenericType)
        {
            field.SetValue(requests, Array.CreateInstance(type.GetGenericArguments()[0], 1));
        }
        else
        {
            var add = type.GetMethod("Add") ?? throw new InvalidOperationException($"No way to dirty {field.Name} ({type}).");
            var collection = field.GetValue(requests) ?? Activator.CreateInstance(type)!;
            add.Invoke(collection, add.GetParameters().Select(parameter => DefaultOf(parameter.ParameterType)).ToArray());
            if (!field.IsInitOnly)
            {
                field.SetValue(requests, collection);
            }
        }
    }

    private static object? DefaultOf(Type type) => type.IsValueType ? Activator.CreateInstance(type) : null;

    private static void AddBuffers(object requests, params BufferSliceUse[] uses)
    {
        var add = RequestsType.GetMethod("AddBuffer")!;
        foreach (var use in uses)
        {
            add.Invoke(requests, [use]);
        }
    }

    private static void Reset(object requests) => RequestsType.GetMethod("Reset")!.Invoke(requests, null);

    private static object Rent(object presenter) =>
        PresenterType.GetMethod("RentSliceRequests", InstanceMembers)!.Invoke(presenter, null)!;

    private static void Return(object presenter, object requests) =>
        PresenterType.GetMethod("ReturnSliceRequests", InstanceMembers)!.Invoke(presenter, [requests]);
}
