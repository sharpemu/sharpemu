// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Iced.Intel;
using SharpEmu.Core.Cpu.Native;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.GnmMode.Libraries.Gnm;

internal static class GnmGuestStubs
{
    internal const string IsUserPaEnabledNid = "jg33rEKLfVs";
    internal const string SetVsShaderNid = "gAhCn6UiU4Y";
    internal const string SetPsShaderNid = "bQVd5YzCal0";
    internal const string SetCsShaderNid = "KXltnCwEJHQ";
    internal const int VsShaderDwords = 29;
    internal const int PsShaderDwords = 40;
    internal const int CsShaderDwords = 25;
    private const uint VsModifierMask = 0xFCFFFC3F;

    private static readonly bool Enabled =
        !string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_GNM_PACKET_STUBS"), "0", StringComparison.Ordinal);

    private readonly record struct Word(int Register, uint Value);

    private static readonly Word[] VsLayout = BuildLayout(VsShaderDwords, words =>
    {
        Append(words, PacketOpcode.SetShaderRegister, 0x48, 0, 2);
        Append(words, PacketOpcode.SetShaderRegister, 0x4A, 2, 2);
        Append(words, PacketOpcode.SetContextRegister, 0x207, 6, 1);
        Append(words, PacketOpcode.SetContextRegister, 0x1B1, 4, 1);
        Append(words, PacketOpcode.SetContextRegister, 0x1C3, 5, 1);
    });

    private static readonly Word[] PsLayout = BuildLayout(PsShaderDwords, words =>
    {
        Append(words, PacketOpcode.SetShaderRegister, 8, 0, 2);
        Append(words, PacketOpcode.SetShaderRegister, 10, 2, 2);
        Append(words, PacketOpcode.SetContextRegister, 0x1C4, 4, 2);
        Append(words, PacketOpcode.SetContextRegister, 0x1B3, 6, 2);
        Append(words, PacketOpcode.SetContextRegister, 0x1B6, 8, 1);
        Append(words, PacketOpcode.SetContextRegister, 0x1B8, 9, 1);
        Append(words, PacketOpcode.SetContextRegister, 0x203, 10, 1);
        Append(words, PacketOpcode.SetContextRegister, 0x8F, 11, 1);
    });

    private static readonly Word[] CsLayout = BuildLayout(CsShaderDwords, words =>
    {
        Append(words, PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputePgmLo, 0, 2);
        Append(words, PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputePgmRsrc1, 2, 2);
        Append(words, PacketOpcode.SetShaderRegister, ShaderRegisterOffset.ComputeNumThreadX, 4, 3);
    });

    public static List<byte>? TryEmit(string nid, nint fallbackTrampoline) =>
        !Enabled || GnmDiagnostics.Log ? null : nid switch
        {
            IsUserPaEnabledNid => DirectExecutionBackend.EmitGuestConstantStub(0),
            SetVsShaderNid => EmitShaderStub(VsLayout, wideRoomCheck: true, vsModifier: true, fallbackTrampoline),
            SetPsShaderNid => EmitShaderStub(PsLayout, wideRoomCheck: true, vsModifier: false, fallbackTrampoline),
            SetCsShaderNid => EmitShaderStub(CsLayout, wideRoomCheck: false, vsModifier: false, fallbackTrampoline),
            _ => null,
        };

    private static Word[] BuildLayout(int length, Action<List<Word>> append)
    {
        var words = new List<Word>(length);
        append(words);
        words.Add(new Word(-1, PacketHeader.Make((uint)(length - words.Count), PacketOpcode.Nop)));
        while (words.Count < length)
        {
            words.Add(new Word(-1, 0));
        }

        return words.ToArray();
    }

    private static void Append(List<Word> words, uint opcode, uint offset, int firstRegister, int count)
    {
        words.Add(new Word(-1, PacketHeader.Make((uint)count + 2, opcode)));
        words.Add(new Word(-1, offset));
        for (var index = 0; index < count; index++)
        {
            words.Add(new Word(firstRegister + index, 0));
        }
    }

    private static List<byte> EmitShaderStub(Word[] layout, bool wideRoomCheck, bool vsModifier, nint fallbackTrampoline)
    {
        var a = new Assembler(64);
        var slow = a.CreateLabel();
        a.test(rdi, rdi);
        a.jz(slow);
        if (wideRoomCheck)
        {
            a.cmp(rsi, layout.Length);
        }
        else
        {
            a.cmp(esi, layout.Length);
        }

        a.jb(slow);
        a.test(rdx, rdx);
        a.jz(slow);
        if (vsModifier)
        {
            a.test(ecx, unchecked((int)VsModifierMask));
            a.jnz(slow);
        }

        DirectExecutionBackend.EmitGuestUserPointerCheck(a, rdi, slow);
        DirectExecutionBackend.EmitGuestUserPointerCheck(a, rdx, slow);
        a.cmp(__dword_ptr[rdx + 4], 0);
        a.jne(slow);
        for (var index = 0; index < layout.Length; index++)
        {
            var word = layout[index];
            if (word.Register < 0)
            {
                a.mov(__dword_ptr[rdi + index * 4], unchecked((int)word.Value));
                continue;
            }

            a.mov(eax, __dword_ptr[rdx + word.Register * 4]);
            if (vsModifier && word.Register == 2)
            {
                var keep = a.CreateLabel();
                a.test(ecx, ecx);
                a.jz(keep);
                a.and(eax, unchecked((int)VsModifierMask));
                a.or(eax, ecx);
                a.Label(ref keep);
            }

            a.mov(__dword_ptr[rdi + index * 4], eax);
        }

        a.xor(eax, eax);
        a.ret();

        a.Label(ref slow);
        DirectExecutionBackend.EmitGuestStubFallback(a, fallbackTrampoline);
        return DirectExecutionBackend.AssembleGuestStub(a);
    }
}
