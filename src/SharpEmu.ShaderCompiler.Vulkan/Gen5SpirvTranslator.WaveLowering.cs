// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        private enum SharedMemoryPhase { None, Read, Write, Atomic }

        // A guest wave finishes an LDS instruction in all its lanes before the next one starts. Host lanes of one wave do not
        // advance together, so the lowerings put a barrier where one kind of access follows another. Accesses of one kind in a
        // row stay unordered among each other. DS_APPEND and DS_CONSUME are not a kind: their count is exchanged across the wave.
        private static SharedMemoryPhase SharedMemoryPhaseOf(Gen5ShaderInstruction instruction) =>
            instruction.Control is not Gen5DataShareControl { Gds: false } ? SharedMemoryPhase.None
            : instruction.Opcode.StartsWith("DsRead", StringComparison.Ordinal) ? SharedMemoryPhase.Read
            : instruction.Opcode.StartsWith("DsWrite", StringComparison.Ordinal) ? SharedMemoryPhase.Write
            : instruction.Opcode == "DsMskorB32" || Gen5ShaderTranslator.IsDataShareAtomic(instruction.Opcode) ? SharedMemoryPhase.Atomic
            : SharedMemoryPhase.None;

        private interface IWaveLowering
        {
            bool RequiresCrossSubgroupSynchronization { get; }

            uint ReserveLdsDwords(uint guestDwordCount);
            void DeclareResources();
            void DeclareFunctionResources();
            void InitializeMasks();
            void BeginBlock();
            void BeforeInstruction(Gen5ShaderInstruction instruction);
            void EndBlock();
            uint BooleanToWaveMask(uint condition);
            uint SubgroupAny(uint condition);
            uint CurrentLaneBit();
            uint BroadcastFirstActive(uint value);
            uint BroadcastLane(uint value, uint lane);
            uint BroadcastValue(uint writer, uint value, uint lane);
            uint WaveMaskAny(uint register, uint laneActive);
            uint CurrentExecMask();
            uint NormalizeExecMask(uint mask);
            void StoreWaveMask(uint register, uint condition);
        }
    }
}

