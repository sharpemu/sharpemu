// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.Libs.Gpu.Scheduling;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Scheduling;

// The command thread reads GPU-written words by waiting for the GPU work already recorded: the group counts of an indirect
// dispatch whose LDS is in device memory (RenderExecutor.Dispatch), tessellation and DrawAuto arguments, atomic operands
// and polled labels. Such a wait ends only if that work can complete without the command thread, so no submission may wait
// on a semaphore that work the command thread has yet to translate would signal. Guest waits on other queues are resolved
// on the command thread before the waiting work is translated; the one semaphore a submission waits on is the swapchain
// image of a presentation, which the presentation engine signals (review3 #6).
public sealed class SubmissionWaitSourceTests
{
    [Fact]
    public void OnlyAPresentationWaitsOnASemaphore()
    {
        var addWait = typeof(SubmitBundle).GetMethod(nameof(SubmitBundle.AddWait))!;
        var callers = new List<string>();
        foreach (var type in typeof(SubmitBundle).Assembly.GetTypes())
        {
            const BindingFlags declared = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
                BindingFlags.Public | BindingFlags.NonPublic;
            foreach (var method in type.GetMethods(declared).Cast<MethodBase>().Concat(type.GetConstructors(declared)))
            {
                var il = method.GetMethodBody()?.GetILAsByteArray();
                if (il is null)
                {
                    continue;
                }

                // call (0x28) or callvirt (0x6F) with the method's token.
                for (var index = 0; index + 4 < il.Length; index++)
                {
                    if (il[index] is 0x28 or 0x6F && BitConverter.ToInt32(il, index + 1) == addWait.MetadataToken &&
                        method.Module.ResolveMethod(addWait.MetadataToken) == addWait)
                    {
                        callers.Add($"{type.Name}.{method.Name}");
                        break;
                    }
                }
            }
        }

        Assert.Equal(["Presenter.SubmitPresentation"], callers);
    }
}
