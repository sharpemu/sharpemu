// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Core.Cpu.Native;

public sealed partial class DirectExecutionBackend
{
    private const int GuestRegisterCount = 16;
    private const int ContinuationRegisters = HostStackStateBytes;
    private const int ContinuationRip = ContinuationRegisters + GuestRegisterCount * sizeof(ulong);
    private const int ContinuationStackTop = ContinuationRip + sizeof(ulong);
    private const int ContinuationStackBottom = ContinuationStackTop + sizeof(ulong);
    private const int ContinuationMxcsr = ContinuationStackBottom + sizeof(ulong);
    private const int ContinuationFpuControlWord = ContinuationMxcsr + sizeof(uint);
    private const int GuestContinuationFrameBytes = ContinuationFpuControlWord + sizeof(uint) - HostStackStateBytes;

    private static unsafe void WriteGuestContinuationFrame(byte* state, CpuContext context, ulong entryPoint)
    {
        var stackPointer = context[CpuRegister.Rsp];
        if (OperatingSystem.IsWindows())
        {
            if (!TryGetGuestStackBounds(stackPointer, out var bottom, out var top))
            {
                throw new InvalidOperationException("Guest stack has no committed host mapping.");
            }

            *(ulong*)(state + ContinuationStackTop) = top;
            *(ulong*)(state + ContinuationStackBottom) = bottom;
        }

        for (var register = 0; register < GuestRegisterCount; register++)
        {
            *(ulong*)(state + ContinuationRegisters + register * sizeof(ulong)) = context[(CpuRegister)register];
        }

        *(ulong*)(state + ContinuationRip) = entryPoint;
        *(uint*)(state + ContinuationMxcsr) = context.Mxcsr;
        *(uint*)(state + ContinuationFpuControlWord) = context.FpuControlWord;
    }

    private unsafe nint CreateGuestContinuationStub()
    {
        const uint stubSize = 512;
        const int rax = (int)CpuRegister.Rax;
        const int rsp = (int)CpuRegister.Rsp;
        const int r10 = (int)CpuRegister.R10;
        const int r11 = (int)CpuRegister.R11;
        var code = (byte*)VirtualAlloc(null, stubSize, 12288u, 4u);
        if (code == null)
        {
            return 0;
        }

        var offset = 0;
        void Emit(ReadOnlySpan<byte> bytes)
        {
            foreach (var value in bytes) EmitByte(code, ref offset, value);
        }
        void EmitLoad(int register, int displacementFromR10)
        {
            Emit([(byte)(0x49 | (register >= 8 ? 4 : 0)), 0x8B, (byte)(0x82 | ((register & 7) << 3))]);
            EmitUInt32(code, ref offset, (uint)displacementFromR10);
        }
        void EmitLoadRegister(int register) => EmitLoad(register, ContinuationRegisters + register * sizeof(ulong));

        ReadOnlySpan<byte> pushRbxRbpRdiRsi = [0x53, 0x55, 0x57, 0x56];
        ReadOnlySpan<byte> pushR12ToR15 = [0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57];
        ReadOnlySpan<byte> reserveCallFrame = [0x48, 0x83, 0xEC, 0x28];
        ReadOnlySpan<byte> releaseCallFrame = [0x48, 0x83, 0xC4, 0x28];
        ReadOnlySpan<byte> moveImmediateToEcx = [0xB9];
        ReadOnlySpan<byte> moveImmediateToRax = [0x48, 0xB8];
        ReadOnlySpan<byte> callRax = [0xFF, 0xD0];
        ReadOnlySpan<byte> moveRaxToR10 = [0x49, 0x89, 0xC2];
        ReadOnlySpan<byte> storeRspAtR10 = [0x49, 0x89, 0x22];
        ReadOnlySpan<byte> storeMxcsrAtR10 = [0x41, 0x0F, 0xAE, 0x5A, HostMxcsrOffset];
        ReadOnlySpan<byte> storeFpuControlWordAtR10 = [0x41, 0xD9, 0x7A, HostFpuControlWordOffset];
        ReadOnlySpan<byte> loadMxcsrFromR10 = [0x41, 0x0F, 0xAE, 0x92];
        ReadOnlySpan<byte> loadFpuControlWordFromR10 = [0x41, 0xD9, 0xAA];
        ReadOnlySpan<byte> reserveReturnSlot = [0x48, 0x83, 0xEC, 0x08];
        ReadOnlySpan<byte> storeRaxAtRsp = [0x48, 0x89, 0x04, 0x24];
        ReadOnlySpan<byte> returnToSlot = [0xC3];

        Emit(pushRbxRbpRdiRsi);
        Emit(pushR12ToR15);
        EmitHostNonvolatileXmmSave(code, ref offset);
        Emit(reserveCallFrame);
        Emit(moveImmediateToEcx);
        EmitUInt32(code, ref offset, _hostRspSlotTlsIndex);
        Emit(moveImmediateToRax);
        *(nint*)(code + offset) = _tlsGetValueAddress;
        offset += sizeof(nint);
        Emit(callRax);
        Emit(releaseCallFrame);
        Emit(moveRaxToR10);
        Emit(storeRspAtR10);
        Emit(storeMxcsrAtR10);
        Emit(storeFpuControlWordAtR10);
        Emit(loadMxcsrFromR10);
        EmitUInt32(code, ref offset, ContinuationMxcsr);
        Emit(loadFpuControlWordFromR10);
        EmitUInt32(code, ref offset, ContinuationFpuControlWord);
        if (OperatingSystem.IsWindows())
        {
            EmitHostStackBounds(code, ref offset, save: true);
            EmitLoad(r11, ContinuationStackTop);
            EmitStackBound(code, ref offset, r11, 8, store: true);
            EmitLoad(r11, ContinuationStackBottom);
            EmitStackBound(code, ref offset, r11, 16, store: true);
        }

        EmitLoadRegister(rsp);
        Emit(reserveReturnSlot);
        EmitLoad(rax, ContinuationRip);
        Emit(storeRaxAtRsp);
        for (var register = 0; register < GuestRegisterCount; register++)
        {
            if (register is not (rsp or r10)) EmitLoadRegister(register);
        }

        EmitLoadRegister(r10);
        Emit(returnToSlot);

        uint oldProtect = 0;
        if (!VirtualProtect(code, stubSize, 32u, &oldProtect))
        {
            VirtualFree(code, 0u, 32768u);
            return 0;
        }

        FlushInstructionCache(GetCurrentProcess(), code, (nuint)offset);
        return (nint)code;
    }
}
