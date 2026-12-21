// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

public sealed class ShallowCopyParityTests
{
    [Fact]
    public void StageShallowCopiesCopyEveryField()
    {
        var vertex = Filled<VertexStageRegisters>();
        AssertSameFields(vertex, vertex.ShallowCopy());
        var pixel = Filled<PixelStageRegisters>();
        AssertSameFields(pixel, pixel.ShallowCopy());
        var scalars = Filled<UserScalarRegisters>();
        AssertSameFields(scalars, scalars.Copy());
    }

    private static T Filled<T>() where T : class, new()
    {
        var value = new T();
        var seed = 1;
        foreach (var field in Fields(typeof(T)))
        {
            field.SetValue(value, Distinct(field.FieldType, ref seed));
        }

        return value;
    }

    private static object? Distinct(Type type, ref int seed)
    {
        seed++;
        if (type == typeof(bool)) return true;
        if (type.IsEnum) return Enum.ToObject(type, seed);
        if (type.IsPrimitive) return Convert.ChangeType(seed, type, System.Globalization.CultureInfo.InvariantCulture);
        if (type.IsArray) return Array.CreateInstance(type.GetElementType()!, 1);
        if (type.IsValueType)
        {
            var boxed = RuntimeHelpers.GetUninitializedObject(type);
            var first = Fields(type).FirstOrDefault(static field => field.FieldType.IsPrimitive || field.FieldType.IsEnum);
            first?.SetValue(boxed, Distinct(first.FieldType, ref seed));
            return boxed;
        }

        return RuntimeHelpers.GetUninitializedObject(type);
    }

    private static IEnumerable<FieldInfo> Fields(Type type) =>
        type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static void AssertSameFields(object expected, object actual)
    {
        foreach (var field in Fields(expected.GetType()))
        {
            var left = field.GetValue(expected);
            var right = field.GetValue(actual);
            if (field.FieldType.IsValueType)
                Assert.True(field.FieldType.GetCustomAttribute<InlineArrayAttribute>() is not null ? StructEquals(left, right) : Equals(left, right), field.Name);
            else
                Assert.Same(left, right);
        }
    }

    private static bool StructEquals(object? left, object? right) =>
        left is not null && right is not null && Fields(left.GetType()).All(field => Equals(field.GetValue(left), field.GetValue(right)));
}
