// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

[Collection(SchedulingStateCollection.Name)]
public sealed class DeferredRecheckTests
{
    private const ulong CodeAddress = PipelineTestGuest.MemoryBase + 0x1000;
    private const ulong HeaderAddress = PipelineTestGuest.MemoryBase + 0x8000;
    private const uint Initiator = 0x8001;

    [Fact]
    public void ADispatchAtTheRecheckTurnIsDeferredWhileItsShaderIsUnchanged()
    {
        using var fatal = new FatalScope();
        var guest = new PipelineTestGuest();
        guest.RegisterProgram(CodeAddress, HeaderAddress, PipelineTestGuest.EndProgram);
        var cache = new ShaderPipelineCache(guest.Context, guest.Host, guest.Compiler, guest.Registry);
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        var compute = banks.Shader.Compute;
        compute.Address = CodeAddress;
        compute.ThreadsX = 1;
        compute.ThreadsY = 1;
        compute.ThreadsZ = 1;
        compute.UserScalarCount = 8;
        Assert.True(cache.GetComputeProgram(banks, Initiator, 1, 1, 1).Available);
        var inputs = new DeferredDispatchInputs();
        var claimed = 0;
        for (var dispatch = 0; dispatch < 200; dispatch++)
        {
            var kept = Assert.IsType<KeptComputeProgram>(cache.FindDeferrableKept(compute, Initiator));
            if (cache.ClaimDeferral(kept, compute, 1, 1, 1, Initiator, inputs))
            {
                claimed++;
            }
        }

        Assert.Equal(200, claimed);
    }
}
