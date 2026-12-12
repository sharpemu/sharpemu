// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

// Ghost of Yotei compute 0xE8E383355F93AB53 stores to an image picked from a 32-entry T# table in its user data:
// key = s_bfe_u32(s_buffer_load_dword at an offset the host cannot evaluate, 16 | 5 << 16), offset = (key << 5) + 2096 computed before a counted loop,
// s_load_dwordx8 at that offset and image_store inside the loop. The bindless heap serves only sampled images, so
// the store read as a null descriptor and its writes were dropped.
public sealed class DenseStorageImageTableTests
{
    private const uint TableOffset = 2096;

    private static Gen5ShaderProgram CreateProgram() => Program(
        ScalarLoad(0, 0, 8, count: 4),
        ReadFirstLane(8, 2, 0),
        ScalarBufferLoad(12, 8, 7, dynamicOffsetRegister: 2),
        Sop2(20, "SBfeU32", 16, Gen5Operand.Scalar(7), Operand(0x0005_0010)),
        Sop2(28, "SLshlB32", 106, Gen5Operand.Scalar(16), Operand(5)),
        Sop2(32, "SAddI32", 27, Gen5Operand.Scalar(106), Operand(TableOffset)),
        MoveScalar(40, 23, 0),
        ScalarLoad(44, 0, 28, count: 8, dynamicOffsetRegister: 27),
        Image(52, "ImageStore", 28, dmask: 1, vectorAddress: 1),
        Sop2(60, "SAddI32", 23, Gen5Operand.Scalar(23), Operand(1)),
        Sopc(64, "SCmpLtI32", Gen5Operand.Scalar(23), Operand(2)),
        Branch(68, "SCbranchScc1", -7),
        EndProgram(72));

    private static bool ReadTable(ulong address, out uint word)
    {
        word = 0;
        const ulong start = 0x1000 + TableOffset;
        if (address < 0x1000 || address >= start + 32 * 32) return false;
        if (address < start) return true;
        word = ((address - start) % 32 / 4) switch
        {
            0 => 0x2000u,
            1 => 20u << 20,
            3 => 0xFACu | (9u << 28),
            _ => 0,
        };
        return true;
    }

    [Fact]
    public void AStoreThroughABitFieldKeyedTableBindsTheTableInsteadOfANullImage()
    {
        var program = CreateProgram();
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 2,
            bindlessNullDescriptors: true, bindlessHeap: true, scalarDataOnDevice: false);
        Assert.Empty(plan.NullBindlessDescriptorPcs);
        var image = Assert.Single(plan.Info.Images);
        Assert.Equal(ImageResourceClass.Storage, image.ResourceClass);
        var selector = plan.DescriptorSources[(int)image.Source].IndirectImage!;
        Assert.True(selector.Dense);
        Assert.Equal(32u, selector.KeyBound);
        Assert.Equal(TableOffset, selector.TableOffset);

        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x1000, 0], ReadTable, ReadTable), ref snapshot, ref specialization,
            out var failure), $"materialize {failure}");
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 2),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 64, ThreadCountX = 64 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out _, out var error), error);
    }
}
