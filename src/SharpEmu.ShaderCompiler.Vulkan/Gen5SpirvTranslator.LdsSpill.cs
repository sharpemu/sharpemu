// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    // The shared-memory words of a compute program's LDS (declared words; none declared takes 32 KB): up to 32 KB rounded
    // up to a power of two, above it the declared size up to what the device holds.
    private static uint ComputeLdsSharedDwords(uint declared, uint maxComputeSharedMemoryBytes)
    {
        if (declared == 0)
        {
            return LdsDwordCount;
        }

        var rounded = System.Numerics.BitOperations.RoundUpToPowerOf2(declared);
        return rounded <= LdsDwordCount
            ? rounded
            : Math.Max(LdsDwordCount, Math.Min(declared, maxComputeSharedMemoryBytes / sizeof(uint)));
    }

    // Whether the host keeps a compute program's LDS in device memory (LocalDataShareSpill): its LDS does not fit the device's
    // shared memory, or does not fit beside the wave exchange words the translator adds to shared memory for a wave64 it can
    // neither run in one host subgroup nor split into 32-lane subgroups (EmulatedWave64Lowering).
    public static bool ComputeLdsSpills(uint declaredDwords, uint waveSize, ulong threads, bool hostWave64Supported,
        bool hostComputeSubgroup32, uint maxComputeSharedMemoryBytes)
    {
        if (LocalDataShareSpill.Required(declaredDwords, maxComputeSharedMemoryBytes))
        {
            return true;
        }

        if (waveSize != 64 || hostWave64Supported || hostComputeSubgroup32)
        {
            return false;
        }

        var dwords = (ulong)ComputeLdsSharedDwords(declaredDwords, maxComputeSharedMemoryBytes) +
            CompilationContext.EmulatedWave64ExchangeDwords(threads);
        return dwords * sizeof(uint) > maxComputeSharedMemoryBytes;
    }

    private sealed partial class CompilationContext
    {
        // The shared-memory exchange words of a workgroup of this many threads under EmulatedWave64Lowering (not cooperative).
        internal static uint EmulatedWave64ExchangeDwords(ulong threads) => EmulatedWave64Lowering.ExchangeDwordsFor(threads);

        // The workgroup's LDS is the slot at its linear workgroup ID modulo the bound slots, a power of two
        // (LocalDataShareSpill): the host dispatches at most that many consecutive linear IDs at once (LocalDataShareSpill.Chunks),
        // so no workgroup that can run beside it shares the slot, the program's own workgroup barriers order it and no
        // workgroup waits for another. The 32-bit products may wrap: the slot count divides 2^32, so the slots stay distinct.
        // Within a workgroup the slot takes the ordering the translator assumes for LDS in shared memory: s_waitcnt lgkmcnt
        // emits nothing, and a wave's lanes exchange values relying on their host subgroup advancing together. A barrier
        // there ran in the per-lane loops of the cloth solvers, in non-uniform control flow, and corrupted their output.
        private void EmitLdsSpillBase()
        {
            if (_ldsSpillBase == 0)
            {
                return;
            }

            var numWorkgroups = _module.AddGlobalVariable(_module.TypePointer(SpirvStorageClass.Input, _uvec3Type), SpirvStorageClass.Input);
            _module.AddDecoration(numWorkgroups, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.NumWorkgroups);
            _interfaces.Add(numWorkgroups);
            uint Component(uint vector, uint index) => _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, vector, index);
            var group = Load(_uvec3Type, _workGroupIdInput);
            var count = Load(_uvec3Type, numWorkgroups);
            var row = IAdd(Component(group, 1), _module.AddInstruction(SpirvOp.IMul, _uintType, Component(count, 1), Component(group, 2)));
            var linear = IAdd(Component(group, 0), _module.AddInstruction(SpirvOp.IMul, _uintType, Component(count, 0), row));
            var slots = _module.AddInstruction(SpirvOp.UDiv, _uintType,
                _module.AddInstruction(SpirvOp.ArrayLength, _uintType, _ldsSpill, 0), UInt(LocalDataShareSpill.SlotDwords));
            var slot = BitwiseAnd(linear, _module.AddInstruction(SpirvOp.ISub, _uintType, slots, UInt(1)));
            Store(_ldsSpillBase, _module.AddInstruction(SpirvOp.IMul, _uintType, slot, UInt(LocalDataShareSpill.SlotDwords)));
        }
    }
}
