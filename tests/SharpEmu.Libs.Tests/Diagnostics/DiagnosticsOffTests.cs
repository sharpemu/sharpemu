// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using SharpEmu.Libs.Diagnostics;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Diagnostics;

// The developer diagnostics are off unless their variable is set; off, a hook must cost nothing on the hot paths.
[Collection(AllocationMeasurementCollection.Name)]
public sealed class DiagnosticsOffTests
{
    [Fact]
    public void First_present_label_allocates_nothing_with_debug_utils_off()
    {
        // A presenter with no debug-utils entry points, without creating a window or device.
        var presenter = typeof(VulkanVideoPresenter).GetNestedType("Presenter", BindingFlags.NonPublic)!;
        var instance = RuntimeHelpers.GetUninitializedObject(presenter);
        presenter.GetField("_commandBuffer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(instance, new CommandBuffer((nint)1));
        var begin = presenter.GetMethod("BeginPresentDebugLabel", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<ulong>>(instance);

        var allocated = AllocationMeasurementCollection.Measure(() => begin(0x1000));
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Cold_guest_command_labels_initialization_allocates_nothing_when_off()
    {
        if (GuestCommandLabels.Enabled)
        {
            return; // the run sets SHARPEMU_VK_DEBUG_LABELS=1: this test covers the default
        }

        Assert.Equal(0, MeasureColdInitialization(typeof(GuestCommandLabels), nameof(GuestCommandLabels.IsEnabled)));
    }

    [Fact]
    public void Cold_skip_report_initialization_allocates_nothing_when_off()
    {
        if (SkipReport.Enabled)
        {
            return; // the run sets SHARPEMU_SKIP_REPORT: this test covers the default
        }

        Assert.Equal(0, MeasureColdInitialization(typeof(SkipReport), nameof(SkipReport.ResolveOutputBase)));
    }

    [Fact]
    public void A_skip_report_event_allocates_nothing_while_the_report_is_off()
    {
        if (SkipReport.Enabled)
        {
            return; // the run sets SHARPEMU_SKIP_REPORT: this test covers the default
        }

        var allocated = AllocationMeasurement.SteadyState(
            () => SkipReport.Note(SkipKind.DrawDropped, "mesh draw", 0x1234, 0x1000, 0x20),
            () =>
            {
                for (var index = 0; index < 10_000; index++)
                {
                    SkipReport.Note(SkipKind.DrawDropped, "mesh draw", (ulong)index, 0x1000, 0x20);
                }
            });

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Cold_device_fault_report_initialization_allocates_nothing_when_off()
    {
        if (Environment.GetEnvironmentVariable("SHARPEMU_DEVICE_FAULT_REPORT") != "1")
        {
            Assert.Equal(0, MeasureColdInitialization(typeof(DeviceFaultReport)));
        }
    }

    [Fact]
    public void Cold_gpu_checkpoints_initialization_allocates_nothing_when_off()
    {
        if (Environment.GetEnvironmentVariable("SHARPEMU_VK_CHECKPOINTS") != "1")
        {
            Assert.Equal(0, MeasureColdInitialization(typeof(GpuCheckpoints)));
        }
    }

    [Fact]
    public void Device_fault_report_and_checkpoints_are_off_and_no_op_by_default()
    {
        if (Environment.GetEnvironmentVariable("SHARPEMU_DEVICE_FAULT_REPORT") != "1")
        {
            Assert.False(DeviceFaultReport.Requested);
            var allocated = AllocationMeasurement.SteadyState(
                () => DeviceFaultReport.Write(),
                () =>
                {
                    for (var index = 0; index < 1_000; index++)
                    {
                        DeviceFaultReport.Write();
                    }
                });
            Assert.Equal(0, allocated);
        }

        if (Environment.GetEnvironmentVariable("SHARPEMU_VK_CHECKPOINTS") != "1")
        {
            Assert.False(GpuCheckpoints.Requested);
            Assert.False(GpuCheckpoints.Enabled);
        }
    }

    private static long MeasureColdInitialization(Type type, params string[] helperMethodNames)
    {
        var context = new AssemblyLoadContext("cold diagnostics", isCollectible: true);
        try
        {
            // A fresh type initializer, even if another test has accessed the normal assembly first.
            var assembly = context.LoadFromAssemblyPath(type.Assembly.Location);
            var isolated = assembly.GetType(type.FullName!, throwOnError: true)!;

            // Compile the methods without invoking them, so the counter measures the cold initializer's execution.
            RuntimeHelpers.PrepareMethod(isolated.TypeInitializer!.MethodHandle);
            foreach (var helperName in helperMethodNames)
            {
                if (isolated.GetMethod(helperName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) is { } helper)
                {
                    RuntimeHelpers.PrepareMethod(helper.MethodHandle);
                }
            }

            var handle = isolated.TypeHandle;
            return AllocationMeasurementCollection.Measure(() => RuntimeHelpers.RunClassConstructor(handle));
        }
        finally
        {
            context.Unload();
        }
    }
}
