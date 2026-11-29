// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Generic;
using Iced.Intel;
using SharpEmu.Libs.Agc;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Core.Cpu.Native;

public sealed unsafe partial class DirectExecutionBackend
{
	internal static List<byte> EmitGuestAgcShRegistersStub(nint fallbackTrampoline)
	{
		const int SortFrameBytes = AgcExports.ShRegistersStubMaxSortedRegisters * 8;
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		var slowFrame = a.CreateLabel();
		var ascending = a.CreateLabel();
		var outer = a.CreateLabel();
		var inner = a.CreateLabel();
		var place = a.CreateLabel();
		var sorted = a.CreateLabel();
		var verify = a.CreateLabel();
		var verified = a.CreateLabel();

		a.test(rdi, rdi);
		a.jz(slow);
		a.test(rsi, rsi);
		a.jz(slow);
		a.lea(eax, __[rdx - 1]);
		a.cmp(eax, AgcExports.ShRegistersStubMaxRegisters - 1);
		a.ja(slow);
		a.cmp(eax, AgcExports.ShRegistersStubMaxSortedRegisters - 1);
		a.ja(ascending);

		a.sub(rsp, SortFrameBytes);
		a.xor(r8d, r8d);
		a.Label(ref outer);
		a.cmp(r8d, edx);
		a.jae(sorted);
		a.mov(r10, __qword_ptr[rsi + r8 * 8]);
		a.mov(r9d, r8d);
		a.Label(ref inner);
		a.test(r9d, r9d);
		a.jz(place);
		a.mov(r11, __qword_ptr[rsp + r9 * 8 - 8]);
		a.cmp(r11d, r10d);
		a.jbe(place);
		a.mov(__qword_ptr[rsp + r9 * 8], r11);
		a.dec(r9d);
		a.jmp(inner);
		a.Label(ref place);
		a.mov(__qword_ptr[rsp + r9 * 8], r10);
		a.inc(r8d);
		a.jmp(outer);
		a.Label(ref sorted);
		a.mov(rcx, rsp);
		EmitShRegistersBody(a, slowFrame, frameBytes: SortFrameBytes, checkSourceOverlap: false);

		a.Label(ref ascending);
		a.mov(r8d, __dword_ptr[rsi]);
		a.mov(r9d, 1);
		a.Label(ref verify);
		a.cmp(r9d, edx);
		a.jae(verified);
		a.mov(r10d, __dword_ptr[rsi + r9 * 8]);
		a.cmp(r10d, r8d);
		a.jbe(slow);
		a.mov(r8d, r10d);
		a.inc(r9d);
		a.jmp(verify);
		a.Label(ref verified);
		a.mov(rcx, rsi);
		EmitShRegistersBody(a, slow, frameBytes: 0, checkSourceOverlap: true);

		a.Label(ref slowFrame);
		a.add(rsp, SortFrameBytes);
		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}

	private static void EmitShRegistersBody(Assembler a, Label decline, int frameBytes, bool checkSourceOverlap)
	{
		const int CursorUpOffset = 0x10;
		const int CursorDownOffset = 0x18;
		const int ReservedDwordsOffset = 0x30;
		var countRuns = a.CreateLabel();
		var sameRun = a.CreateLabel();
		var counted = a.CreateLabel();
		var noOverlap = a.CreateLabel();
		var run = a.CreateLabel();
		var copy = a.CreateLabel();
		var close = a.CreateLabel();

		a.mov(r8d, __dword_ptr[rcx]);
		a.mov(r9d, 1);
		a.mov(r11d, 1);
		a.Label(ref countRuns);
		a.cmp(r9d, edx);
		a.jae(counted);
		a.mov(r10d, __dword_ptr[rcx + r9 * 8]);
		a.lea(eax, __[r8 + 1]);
		a.cmp(r10d, eax);
		a.je(sameRun);
		a.inc(r11d);
		a.Label(ref sameRun);
		a.mov(r8d, r10d);
		a.inc(r9d);
		a.jmp(countRuns);
		a.Label(ref counted);

		a.mov(r9d, edx);
		a.lea(r9, __[r9 + r11 * 2]);
		a.mov(rax, __qword_ptr[rdi + CursorUpOffset]);
		a.mov(r10, __qword_ptr[rdi + CursorDownOffset]);
		a.sub(r10, rax);
		a.lea(r11, __[r10 + 3]);
		a.test(r10, r10);
		a.cmovs(r10, r11);
		a.sar(r10, 2);
		a.mov(r10d, r10d);
		a.mov(r11d, __dword_ptr[rdi + ReservedDwordsOffset]);
		a.add(r11, r9);
		a.cmp(r10, r11);
		a.jb(decline);

		if (checkSourceOverlap)
		{
			a.lea(r8, __[rax + r9 * 4]);
			a.cmp(rsi, r8);
			a.jae(noOverlap);
			a.mov(r10d, edx);
			a.lea(r8, __[rsi + r10 * 8]);
			a.cmp(r8, rax);
			a.ja(decline);
		}

		a.Label(ref noOverlap);
		a.mov(edx, edx);
		a.lea(rdx, __[rcx + rdx * 8]);
		a.mov(r8, rax);
		a.Label(ref run);
		a.mov(r10, r8);
		a.mov(esi, __dword_ptr[rcx]);
		a.movzx(r11d, si);
		a.mov(__dword_ptr[r10 + 4], r11d);
		a.add(r8, 8);
		a.Label(ref copy);
		a.mov(r11d, __dword_ptr[rcx + 4]);
		a.mov(__dword_ptr[r8], r11d);
		a.add(r8, 4);
		a.add(rcx, 8);
		a.cmp(rcx, rdx);
		a.jae(close);
		a.inc(esi);
		a.cmp(esi, __dword_ptr[rcx]);
		a.je(copy);
		a.Label(ref close);
		a.mov(r11, r8);
		a.sub(r11, r10);
		a.shr(r11, 2);
		a.sub(r11d, 2);
		a.shl(r11d, 16);
		a.or(r11d, unchecked((int)AgcExports.SetShRegHeaderWithoutCount));
		a.mov(__dword_ptr[r10], r11d);
		a.cmp(rcx, rdx);
		a.jb(run);
		a.mov(__qword_ptr[rdi + CursorUpOffset], r8);
		if (frameBytes != 0)
		{
			a.add(rsp, frameBytes);
		}

		a.ret();
	}

	internal static List<byte> EmitGuestAgcPrimStateStub(nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		var typeAccepted = a.CreateLabel();
		var noHull = a.CreateLabel();
		var cxChecked = a.CreateLabel();
		var ucChecked = a.CreateLabel();
		var noCx = a.CreateLabel();
		var noGeometryOutput = a.CreateLabel();
		var outputChosen = a.CreateLabel();
		var writeCx = a.CreateLabel();
		var done = a.CreateLabel();

		a.mov(rax, rdi);
		a.or(rax, rsi);
		a.jz(slow);
		EmitGuestUserPointerCheck(a, rcx, slow);
		a.movzx(eax, __byte_ptr[rcx + AgcExports.PrimStateShaderTypeOffset]);
		a.cmp(eax, AgcExports.PrimStateGsShaderType);
		a.je(typeAccepted);
		a.cmp(eax, AgcExports.PrimStateGsBackShaderType);
		a.jne(slow);
		a.Label(ref typeAccepted);
		a.mov(r9, __qword_ptr[rcx + AgcExports.PrimStateSpecialsOffset]);
		EmitGuestUserPointerCheck(a, r9, slow);
		a.xor(r10d, r10d);
		a.test(rdx, rdx);
		a.jz(noHull);
		EmitGuestUserPointerCheck(a, rdx, slow);
		a.movzx(eax, __byte_ptr[rdx + AgcExports.PrimStateShaderTypeOffset]);
		a.cmp(eax, AgcExports.PrimStateHsShaderType);
		a.jne(slow);
		a.mov(r10, __qword_ptr[rdx + AgcExports.PrimStateSpecialsOffset]);
		EmitGuestUserPointerCheck(a, r10, slow);
		a.Label(ref noHull);
		a.test(rdi, rdi);
		a.jz(cxChecked);
		EmitGuestUserPointerCheck(a, rdi, slow);
		a.Label(ref cxChecked);
		a.test(rsi, rsi);
		a.jz(ucChecked);
		EmitGuestUserPointerCheck(a, rsi, slow);
		a.Label(ref ucChecked);

		a.test(rdi, rdi);
		a.jz(noCx);
		a.mov(eax, __dword_ptr[r9 + AgcExports.PrimStateStagesOffset]);
		a.mov(r11d, __dword_ptr[r9 + AgcExports.PrimStateStagesOffset + 4]);
		a.mov(__dword_ptr[rdi], eax);
		a.test(r11d, unchecked((int)AgcExports.PrimStateGsEnableBit));
		a.jz(noGeometryOutput);
		a.mov(eax, __dword_ptr[r9 + AgcExports.PrimStateGsOutOffset]);
		a.mov(ecx, __dword_ptr[r9 + AgcExports.PrimStateGsOutOffset + 4]);
		a.jmp(outputChosen);
		a.Label(ref noGeometryOutput);
		a.mov(eax, unchecked((int)AgcExports.PrimStateGsOutRegister));
		var defaultOutput = AgcExports.PrimStateGsOut(0);
		a.mov(ecx, unchecked((int)defaultOutput));
		var outputs = new SortedDictionary<uint, List<int>>();
		for (var primitive = 0; primitive < AgcExports.PrimStateMappedPrimitiveTypes; primitive++)
		{
			var output = AgcExports.PrimStateGsOut((uint)primitive);
			if (output != defaultOutput)
			{
				if (!outputs.TryGetValue(output, out var primitives))
				{
					outputs[output] = primitives = [];
				}

				primitives.Add(primitive);
			}
		}

		var outputLabels = new List<(uint Output, Label Label)>();
		foreach (var (output, primitives) in outputs)
		{
			var label = a.CreateLabel();
			foreach (var primitive in primitives)
			{
				a.cmp(r8d, primitive);
				a.je(label);
			}

			outputLabels.Add((output, label));
		}

		a.jmp(outputChosen);
		foreach (var (output, label) in outputLabels)
		{
			var target = label;
			a.Label(ref target);
			a.mov(ecx, unchecked((int)output));
			a.jmp(outputChosen);
		}

		a.Label(ref outputChosen);
		a.test(r10, r10);
		a.jz(writeCx);
		a.or(r11d, __dword_ptr[r10 + AgcExports.PrimStateStagesOffset + 4]);
		a.test(r11d, unchecked((int)AgcExports.PrimStateGsEnableBit));
		a.jnz(writeCx);
		a.mov(eax, __dword_ptr[r10 + AgcExports.PrimStateGsOutOffset]);
		a.mov(ecx, __dword_ptr[r10 + AgcExports.PrimStateGsOutOffset + 4]);
		a.Label(ref writeCx);
		a.mov(__dword_ptr[rdi + 4], r11d);
		a.mov(__dword_ptr[rdi + 8], eax);
		a.mov(__dword_ptr[rdi + 12], ecx);
		a.Label(ref noCx);

		a.test(rsi, rsi);
		a.jz(done);
		a.mov(eax, __dword_ptr[r9 + AgcExports.PrimStateGeCntlOffset]);
		a.mov(ecx, __dword_ptr[r9 + AgcExports.PrimStateGeCntlOffset + 4]);
		a.mov(__dword_ptr[rsi], eax);
		a.mov(__dword_ptr[rsi + 4], ecx);
		a.mov(rax, r10);
		a.test(rax, rax);
		a.cmovz(rax, r9);
		a.mov(ecx, __dword_ptr[rax + AgcExports.PrimStateGeUserVgprEnOffset]);
		a.mov(r11d, __dword_ptr[rax + AgcExports.PrimStateGeUserVgprEnOffset + 4]);
		a.mov(__dword_ptr[rsi + 8], ecx);
		a.mov(__dword_ptr[rsi + 12], r11d);
		a.mov(__dword_ptr[rsi + 16], unchecked((int)AgcExports.PrimStatePrimitiveTypeRegister));
		a.mov(__dword_ptr[rsi + 20], r8d);
		a.Label(ref done);
		a.xor(eax, eax);
		a.ret();

		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}
}
