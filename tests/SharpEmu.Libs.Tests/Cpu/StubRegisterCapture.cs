// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Libs.Tests.Cpu;

/// <summary>
/// The registers a guest stub hands its fallback, against those it was called with. The adapter that calls the stub
/// loads the callee-saved registers with known values, records the RSP the stub is entered with and records the
/// callee-saved registers again when the stub returns. The fallback records the argument registers, RSP and the
/// callee-saved registers before it answers. A decline must leave all of them as they came.
/// </summary>
internal sealed unsafe class StubRegisterCapture : IDisposable
{
    // Slots: RDI, RSI, RDX, RCX and R8 at the fallback, then RSP and the callee-saved registers there, a flag the
    // fallback sets, the RSP the stub was entered with and the callee-saved registers after it returned.
    private const int ArgumentSlots = 0;
    private const int RspSlot = 5;
    private const int CalleeSavedSlots = 6;
    private const int FallbackRanSlot = 12;
    private const int EntryRspSlot = 13;
    private const int AfterReturnSlots = 14;
    private const int SlotCount = 20;

    private static readonly AssemblerRegister64[] CalleeSaved = [rbx, rbp, r12, r13, r14, r15];
    private static readonly ulong[] CalleeSavedValues =
    [
        0x0BB0_1111_2222_3301, 0x0BB0_4444_5555_6602, 0x0BB0_7777_8888_9903,
        0x0BB0_AAAA_BBBB_CC04, 0x0BB0_DDDD_EEEE_FF05, 0x0BB0_1357_9BDF_2406,
    ];

    private readonly ulong* _slots = (ulong*)NativeMemory.AlignedAlloc(SlotCount * sizeof(ulong), 64);

    public StubRegisterCapture() => NativeMemory.Clear(_slots, SlotCount * sizeof(ulong));

    public bool FallbackRan => _slots[FallbackRanSlot] != 0;

    /// <summary>The fallback: it records the registers, then answers <paramref name="answer"/> (XOR RDI and RSI when echoing).</summary>
    public List<byte> EmitFallback(ulong answer, bool echoArguments)
    {
        var a = new Assembler(64);
        a.mov(rax, (ulong)_slots);
        a.mov(__qword_ptr[rax + (ArgumentSlots + 0) * 8], rdi);
        a.mov(__qword_ptr[rax + (ArgumentSlots + 1) * 8], rsi);
        a.mov(__qword_ptr[rax + (ArgumentSlots + 2) * 8], rdx);
        a.mov(__qword_ptr[rax + (ArgumentSlots + 3) * 8], rcx);
        a.mov(__qword_ptr[rax + (ArgumentSlots + 4) * 8], r8);
        a.mov(__qword_ptr[rax + RspSlot * 8], rsp);
        for (var index = 0; index < CalleeSaved.Length; index++)
        {
            a.mov(__qword_ptr[rax + (CalleeSavedSlots + index) * 8], CalleeSaved[index]);
        }

        a.mov(__qword_ptr[rax + FallbackRanSlot * 8], 1);
        a.mov(rax, answer);
        if (echoArguments)
        {
            a.xor(rax, rdi);
            a.xor(rax, rsi);
        }

        a.ret();
        return Assemble(a);
    }

    /// <summary>
    /// The entry the test calls: from the host's calling convention (five integer arguments) to the stub's (RDI, RSI,
    /// RDX, RCX, R8), with the callee-saved registers loaded with known values for the call and restored after it.
    /// </summary>
    public List<byte> EmitAdapter(ulong stubEntry)
    {
        var windows = OperatingSystem.IsWindows();
        AssemblerRegister64[] saved = windows ? [rbx, rbp, rdi, rsi, r12, r13, r14, r15] : [rbx, rbp, r12, r13, r14, r15];
        var a = new Assembler(64);
        foreach (var register in saved)
        {
            a.push(register);
        }

        // An even number of pushes and eight bytes more keep the call 16-byte aligned.
        a.sub(rsp, 8);
        if (windows)
        {
            a.mov(rdi, rcx);
            a.mov(rsi, rdx);
            a.mov(rdx, r8);
            a.mov(rcx, r9);
            a.mov(r8, __qword_ptr[rsp + 8 + saved.Length * 8 + 0x28]);
        }

        for (var index = 0; index < CalleeSaved.Length; index++)
        {
            a.mov(CalleeSaved[index], CalleeSavedValues[index]);
        }

        a.mov(rax, (ulong)_slots);
        a.lea(r10, __[rsp - 8]);
        a.mov(__qword_ptr[rax + EntryRspSlot * 8], r10);
        a.mov(rax, stubEntry);
        a.call(rax);
        a.mov(r10, (ulong)_slots);
        for (var index = 0; index < CalleeSaved.Length; index++)
        {
            a.mov(__qword_ptr[r10 + (AfterReturnSlots + index) * 8], CalleeSaved[index]);
        }

        a.add(rsp, 8);
        for (var index = saved.Length - 1; index >= 0; index--)
        {
            a.pop(saved[index]);
        }

        a.ret();
        return Assemble(a);
    }

    /// <summary>Clears the fallback's flag before a call.</summary>
    public void Reset() => _slots[FallbackRanSlot] = 0;

    /// <summary>
    /// The stub declined: the fallback ran with these argument registers (R8 too when given), the RSP the stub was
    /// entered with and the callee-saved registers as the adapter loaded them.
    /// </summary>
    public void AssertDeclinedWith(ulong rdi, ulong rsi, ulong rdx, ulong rcx, ulong? r8 = null)
    {
        Assert.True(FallbackRan, "the fallback did not run");
        Assert.Equal(rdi, _slots[ArgumentSlots + 0]);
        Assert.Equal(rsi, _slots[ArgumentSlots + 1]);
        Assert.Equal(rdx, _slots[ArgumentSlots + 2]);
        Assert.Equal(rcx, _slots[ArgumentSlots + 3]);
        if (r8 is { } expectedR8)
        {
            Assert.Equal(expectedR8, _slots[ArgumentSlots + 4]);
        }

        Assert.Equal(_slots[EntryRspSlot], _slots[RspSlot]);
        for (var index = 0; index < CalleeSaved.Length; index++)
        {
            Assert.Equal(CalleeSavedValues[index], _slots[CalleeSavedSlots + index]);
        }
    }

    /// <summary>The stub answered itself and returned with the callee-saved registers the adapter loaded.</summary>
    public void AssertAnsweredKeepingCalleeSaved()
    {
        Assert.False(FallbackRan, "the fallback ran");
        for (var index = 0; index < CalleeSaved.Length; index++)
        {
            Assert.Equal(CalleeSavedValues[index], _slots[AfterReturnSlots + index]);
        }
    }

    public void Dispose() => NativeMemory.AlignedFree(_slots);

    private static List<byte> Assemble(Assembler assembler)
    {
        var writer = new ByteWriter();
        assembler.Assemble(writer, 0);
        return writer.Bytes;
    }

    private sealed class ByteWriter : CodeWriter
    {
        public readonly List<byte> Bytes = new(256);

        public override void WriteByte(byte value) => Bytes.Add(value);
    }
}
