// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.Libs.Gpu.Buffers;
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

            if (value is IEnumerable items)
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
        Return(presenter, requests);

        Assert.Same(requests, Rent(presenter));
        Assert.Empty(buffers);
    }

    [Fact]
    public void WithoutRenderWorkersEverySegmentGetsNewRequests()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        var requests = Rent(presenter);
        Return(presenter, requests);

        Assert.NotSame(requests, Rent(presenter));
    }

    private static void Dirty(object requests, FieldInfo field)
    {
        var type = field.FieldType;
        if (type == typeof(bool))
        {
            field.SetValue(requests, true);
        }
        else if (type == typeof(long) || type == typeof(long?))
        {
            field.SetValue(requests, 7L);
        }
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
