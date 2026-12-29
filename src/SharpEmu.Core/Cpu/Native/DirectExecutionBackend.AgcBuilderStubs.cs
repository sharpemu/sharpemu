// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System;
using System.Collections.Generic;
using Iced.Intel;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Core.Cpu.Native;

public sealed unsafe partial class DirectExecutionBackend
{
	private const int AgcBufferCursorOffset = 0x10;
	private const int AgcBufferEndOffset = 0x18;
	private const int AgcBufferReserveOffset = 0x30;

	internal static List<byte> EmitGuestAgcBuilderStub(AgcBuilderStub kind, nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		switch (kind)
		{
			case AgcBuilderStub.CbNop:
				EmitAgcNopBuilder(a, slow);
				break;
			case AgcBuilderStub.CbReleaseMem:
				EmitAgcReleaseMemBuilder(a, slow);
				break;
			case AgcBuilderStub.DcbEventWrite:
			case AgcBuilderStub.AcbEventWrite:
				EmitAgcEventWriteBuilder(a, slow, kind == AgcBuilderStub.DcbEventWrite);
				break;
			case AgcBuilderStub.DcbWaitRegMem:
				EmitAgcDcbWaitRegMemBuilder(a, slow);
				break;
			case AgcBuilderStub.AcbWaitRegMem:
				EmitAgcAcbWaitRegMemBuilder(a, slow);
				break;
			case AgcBuilderStub.DcbAcquireMem:
				EmitAgcAcquireMemBuilder(a, slow, graphics: true);
				break;
			case AgcBuilderStub.AcbAcquireMem:
				EmitAgcAcquireMemBuilder(a, slow, graphics: false);
				break;
			case AgcBuilderStub.WriteData:
				EmitAgcWriteDataBuilder(a, slow);
				break;
			case AgcBuilderStub.ContextState:
				EmitAgcContextStateBuilder(a, slow);
				break;
			case AgcBuilderStub.InterpolantMapping:
			case AgcBuilderStub.InterpolantMapping2:
				EmitAgcInterpolantMapping(a, slow, second: kind == AgcBuilderStub.InterpolantMapping2);
				break;
			default:
				throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown AGC builder stub.");
		}

		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}

	private static void EmitAgcRoom(Assembler a, Label slow, Action<Assembler> loadDwordsIntoR11)
	{
		a.mov(rax, __qword_ptr[rdi + AgcBufferCursorOffset]);
		a.mov(r10, __qword_ptr[rdi + AgcBufferEndOffset]);
		a.sub(r10, rax);
		a.lea(r11, __[r10 + 3]);
		a.test(r10, r10);
		a.cmovs(r10, r11);
		a.sar(r10, 2);
		a.mov(r10d, r10d);
		a.mov(r11d, __dword_ptr[rdi + AgcBufferReserveOffset]);
		a.sub(r10, r11);
		a.jb(slow);
		loadDwordsIntoR11(a);
		a.cmp(r10, r11);
		a.jb(slow);
	}

	private static void EmitAgcRoom(Assembler a, Label slow, int dwords) =>
		EmitAgcRoom(a, slow, assembler => assembler.mov(r11d, dwords));

	private static void EmitAgcAdvance(Assembler a, int dwords)
	{
		a.lea(r11, __[rax + dwords * sizeof(uint)]);
		a.mov(__qword_ptr[rdi + AgcBufferCursorOffset], r11);
		a.ret();
	}

	private static void EmitAgcStore(Assembler a, int dword, uint value) =>
		a.mov(__dword_ptr[rax + dword * sizeof(uint)], unchecked((int)value));

	private static void EmitAgcNopBuilder(Assembler a, Label slow)
	{
		var multiple = a.CreateLabel();
		a.test(rdi, rdi);
		a.jz(slow);
		a.lea(eax, __[rsi - 1]);
		a.cmp(eax, unchecked((int)(AgcExports.BuilderMaximumNopDwords - 1)));
		a.ja(slow);
		a.mov(r9d, esi);
		EmitAgcRoom(a, slow, assembler => assembler.mov(r11, r9));
		a.cmp(r9d, 1);
		a.jne(multiple);
		EmitAgcStore(a, 0, AgcExports.BuilderType2Filler);
		EmitAgcAdvance(a, 1);

		a.Label(ref multiple);
		a.lea(r10d, __[r9 - 2]);
		a.and(r10d, 0x3FFF);
		a.shl(r10d, 16);
		a.or(r10d, unchecked((int)AgcExports.BuilderNopHeader));
		a.mov(__dword_ptr[rax], r10d);
		a.mov(r8, rdi);
		a.mov(r10, rax);
		a.lea(rdi, __[rax + 4]);
		a.lea(ecx, __[r9 - 1]);
		a.xor(eax, eax);
		a.rep.stosd();
		a.mov(rax, r10);
		a.lea(r11, __[rax + r9 * 4]);
		a.mov(__qword_ptr[r8 + AgcBufferCursorOffset], r11);
		a.ret();
	}

	private static void EmitAgcReleaseMemBuilder(Assembler a, Label slow)
	{
		var interruptChecked = a.CreateLabel();
		var notFive = a.CreateLabel();
		var addressKept = a.CreateLabel();
		var selectionChecked = a.CreateLabel();
		var dataKept = a.CreateLabel();
		a.test(rdi, rdi);
		a.jz(slow);
		a.cmp(cl, 1);
		a.ja(slow);
		a.cmp(__byte_ptr[rsp + 8], 5);
		a.je(selectionChecked);
		a.cmp(__byte_ptr[rsp + 8], 3);
		a.ja(slow);
		a.Label(ref selectionChecked);
		a.movzx(r10d, __byte_ptr[rsp + 40]);
		a.cmp(r10d, 6);
		a.ja(slow);
		a.cmp(r10d, 4);
		a.jbe(interruptChecked);
		a.test(dx, dx);
		a.jnz(slow);
		a.cmp(r10d, 5);
		a.jne(notFive);
		a.test(r9, r9);
		a.jz(slow);
		a.test(r9d, 3);
		a.jnz(slow);
		a.jmp(interruptChecked);
		a.Label(ref notFive);
		a.cmp(r10d, 6);
		a.jne(interruptChecked);
		a.test(r9, r9);
		a.jz(slow);
		a.test(r9d, 7);
		a.jnz(slow);
		a.Label(ref interruptChecked);
		EmitAgcRoom(a, slow, 8);

		EmitAgcStore(a, 0, AgcExports.BuilderReleaseMemHeader);
		a.movzx(r10d, sil);
		a.movzx(r11d, r8b);
		a.shl(r11d, 8);
		a.or(r10d, r11d);
		a.mov(__dword_ptr[rax + 4], r10d);
		a.movzx(r10d, dx);
		a.movzx(r11d, __byte_ptr[rsp + 8]);
		a.shl(r11d, 16);
		a.or(r10d, r11d);
		a.movzx(r11d, __byte_ptr[rsp + 40]);
		a.shl(r11d, 24);
		a.or(r10d, r11d);
		a.mov(__dword_ptr[rax + 8], r10d);
		a.mov(r11, __qword_ptr[rsp + 16]);
		a.cmp(__byte_ptr[rsp + 8], 5);
		a.jne(dataKept);
		a.movzx(r11d, __word_ptr[rsp + 32]);
		a.shl(r11d, 16);
		a.movzx(r10d, __word_ptr[rsp + 24]);
		a.or(r11d, r10d);
		a.Label(ref dataKept);
		a.mov(r10, r9);
		a.cmp(__byte_ptr[rsp + 40], 4);
		a.jne(addressKept);
		a.xor(r10d, r10d);
		a.xor(r11d, r11d);
		a.Label(ref addressKept);
		a.mov(__qword_ptr[rax + 12], r10);
		a.mov(__qword_ptr[rax + 20], r11);
		a.mov(r10d, __dword_ptr[rsp + 48]);
		a.and(r10d, 0x07FF_FFFF);
		a.mov(__dword_ptr[rax + 28], r10d);
		EmitAgcAdvance(a, 8);
	}

	private static void EmitAgcEventWriteBuilder(Assembler a, Label slow, bool graphics)
	{
		var withAddress = a.CreateLabel();
		var indexed = a.CreateLabel();
		var store = a.CreateLabel();
		a.test(rdi, rdi);
		a.jz(slow);
		if (!graphics)
		{
			EmitAgcRoom(a, slow, 2);
			EmitAgcStore(a, 0, AgcExports.BuilderEventWriteHeader);
			a.movzx(r10d, sil);
			a.cmp(r10d, 0x07);
			a.je(indexed);
			a.and(r10d, 0x3F);
			a.jmp(store);
			a.Label(ref indexed);
			a.mov(r10d, 0x407);
			a.Label(ref store);
			a.mov(__dword_ptr[rax + 4], r10d);
			EmitAgcAdvance(a, 2);
			return;
		}

		a.cmp(sil, 0x3F);
		a.ja(slow);
		a.cmp(sil, 0x38);
		a.je(withAddress);
		a.cmp(sil, 0x39);
		a.je(withAddress);
		EmitAgcRoom(a, slow, 2);
		EmitAgcStore(a, 0, AgcExports.BuilderEventWriteHeader);
		a.movzx(r10d, sil);
		if (graphics)
		{
			a.cmp(r10d, 0x07);
			a.je(indexed);
			a.cmp(r10d, 0x0F);
			a.je(indexed);
			a.cmp(r10d, 0x10);
			a.jne(store);
			a.Label(ref indexed);
			a.or(r10d, 0x400);
		}

		a.Label(ref store);
		a.mov(__dword_ptr[rax + 4], r10d);
		EmitAgcAdvance(a, 2);

		a.Label(ref withAddress);
		EmitAgcRoom(a, slow, 4);
		EmitAgcStore(a, 0, AgcExports.BuilderEventWriteAddressHeader);
		a.movzx(r10d, sil);
		a.or(r10d, 0x100);
		a.mov(__dword_ptr[rax + 4], r10d);
		a.mov(r10d, edx);
		a.and(r10d, ~7);
		a.mov(__dword_ptr[rax + 8], r10d);
		a.mov(r10, rdx);
		a.shr(r10, 32);
		a.mov(__dword_ptr[rax + 12], r10d);
		EmitAgcAdvance(a, 4);
	}

	private static void EmitAgcWaitControl(Assembler a, AssemblerRegister8 compare, AssemblerRegister8? operation, AssemblerRegister8 cachePolicy, bool wide)
	{
		a.movzx(r10d, compare);
		a.and(r10d, 7);
		a.or(r10d, 0x10);
		if (operation is { } op)
		{
			a.movzx(r11d, op);
			a.and(r11d, wide ? 1 : 3);
			a.shl(r11d, 8);
			a.or(r10d, r11d);
			a.movzx(r11d, op);
			a.and(r11d, wide ? 6 : 0xC);
			a.shl(r11d, (byte)(wide ? 5 : 4));
			a.or(r10d, r11d);
		}

		a.movzx(r11d, cachePolicy);
		a.and(r11d, 3);
		a.shl(r11d, 25);
		a.or(r10d, r11d);
	}

	private static void EmitAgcWaitPoll(Assembler a, AssemblerMemoryOperand poll)
	{
		a.mov(r10d, poll);
		a.shr(r10d, 4);
		a.mov(r11d, 0xFFFF);
		a.cmp(r10d, r11d);
		a.cmova(r10d, r11d);
	}

	private static void EmitAgcWaitAddress(Assembler a, AssemblerRegister64 address, AssemblerRegister32 addressLow, bool wide)
	{
		a.mov(r10d, addressLow);
		a.and(r10d, wide ? ~7 : ~3);
		a.mov(__dword_ptr[rax + 4], r10d);
		a.mov(r10, address);
		a.shr(r10, 32);
		a.and(r10d, 0x3FFFF);
		a.mov(__dword_ptr[rax + 8], r10d);
	}

	private static void EmitAgcDcbWaitRegMemBuilder(Assembler a, Label slow)
	{
		var operationChecked = a.CreateLabel();
		var wide = a.CreateLabel();
		const int Narrow = 7;
		const int Wide = 9;
		var pad = (int)AgcExports.BuilderWaitPadDwords;
		a.test(rdi, rdi);
		a.jz(slow);
		a.cmp(sil, 1);
		a.ja(slow);
		a.cmp(dl, 7);
		a.ja(slow);
		a.cmp(cl, 0);
		a.je(operationChecked);
		a.cmp(cl, 1);
		a.je(operationChecked);
		a.cmp(cl, 4);
		a.jne(slow);
		a.Label(ref operationChecked);
		a.cmp(r8b, 3);
		a.ja(slow);
		a.test(sil, sil);
		a.jnz(wide);

		EmitAgcRoom(a, slow, Narrow + pad);
		EmitAgcStore(a, 0, AgcExports.BuilderWaitMem32Header);
		EmitAgcWaitAddress(a, r9, r9d, wide: false);
		a.mov(r10d, __dword_ptr[rsp + 16]);
		a.mov(__dword_ptr[rax + 12], r10d);
		a.mov(r10d, __dword_ptr[rsp + 8]);
		a.mov(__dword_ptr[rax + 16], r10d);
		EmitAgcWaitControl(a, dl, cl, r8b, wide: false);
		a.mov(__dword_ptr[rax + 20], r10d);
		EmitAgcWaitPoll(a, __dword_ptr[rsp + 24]);
		a.mov(__dword_ptr[rax + 24], r10d);
		EmitAgcWaitPad(a, Narrow, pad);
		EmitAgcAdvance(a, Narrow + pad);

		a.Label(ref wide);
		EmitAgcRoom(a, slow, Wide + pad);
		EmitAgcStore(a, 0, AgcExports.BuilderWaitMem64Header);
		EmitAgcWaitAddress(a, r9, r9d, wide: true);
		a.mov(r10, __qword_ptr[rsp + 16]);
		a.mov(__qword_ptr[rax + 12], r10);
		a.mov(r10, __qword_ptr[rsp + 8]);
		a.mov(__qword_ptr[rax + 20], r10);
		EmitAgcWaitControl(a, dl, cl, r8b, wide: true);
		a.mov(__dword_ptr[rax + 28], r10d);
		EmitAgcWaitPoll(a, __dword_ptr[rsp + 24]);
		a.mov(__dword_ptr[rax + 32], r10d);
		EmitAgcWaitPad(a, Wide, pad);
		EmitAgcAdvance(a, Wide + pad);
	}

	private static void EmitAgcWaitPad(Assembler a, int first, int dwords)
	{
		EmitAgcStore(a, first, AgcExports.BuilderWaitPadHeader);
		for (var dword = first + 1; dword < first + dwords; dword++)
		{
			EmitAgcStore(a, dword, 0);
		}
	}

	private static void EmitAgcAcbWaitRegMemBuilder(Assembler a, Label slow)
	{
		var wide = a.CreateLabel();
		a.test(rdi, rdi);
		a.jz(slow);
		a.cmp(sil, 1);
		a.ja(slow);
		a.cmp(dl, 7);
		a.ja(slow);
		a.cmp(cl, 3);
		a.ja(slow);
		a.test(sil, sil);
		a.jnz(wide);

		EmitAgcRoom(a, slow, 7);
		EmitAgcStore(a, 0, AgcExports.BuilderWaitMem32Header);
		EmitAgcWaitAddress(a, r8, r8d, wide: false);
		a.mov(r10d, __dword_ptr[rsp + 8]);
		a.mov(__dword_ptr[rax + 12], r10d);
		a.mov(__dword_ptr[rax + 16], r9d);
		EmitAgcWaitControl(a, dl, null, cl, wide: false);
		a.mov(__dword_ptr[rax + 20], r10d);
		EmitAgcWaitPoll(a, __dword_ptr[rsp + 16]);
		a.mov(__dword_ptr[rax + 24], r10d);
		EmitAgcAdvance(a, 7);

		a.Label(ref wide);
		EmitAgcRoom(a, slow, 9);
		EmitAgcStore(a, 0, AgcExports.BuilderWaitMem64Header);
		EmitAgcWaitAddress(a, r8, r8d, wide: true);
		a.mov(r10, __qword_ptr[rsp + 8]);
		a.mov(__qword_ptr[rax + 12], r10);
		a.mov(__qword_ptr[rax + 20], r9);
		EmitAgcWaitControl(a, dl, null, cl, wide: true);
		a.mov(__dword_ptr[rax + 28], r10d);
		EmitAgcWaitPoll(a, __dword_ptr[rsp + 16]);
		a.mov(__dword_ptr[rax + 32], r10d);
		EmitAgcAdvance(a, 9);
	}

	private static void EmitAgcAcquireRangeCheck(Assembler a, Label slow, AssemblerRegister64 baseAddress)
	{
		a.mov(r10, AcquireAddressMask);
		a.cmp(baseAddress, r10);
		a.ja(slow);
	}

	private const ulong AcquireAddressMask = (1UL << 48) - 1;

	private static void EmitAgcAcquireRangeUnits(Assembler a, AssemblerRegister64 baseAddress, AssemblerRegister8 baseLow, AssemblerRegister64 size)
	{
		a.movzx(r10d, baseLow);
		a.add(r10, size);
		a.mov(r11, AcquireAddressMask);
		a.and(r10, r11);
		a.add(r10, 0xFF);
		a.mov(r11, AcquireAddressMask & ~0xFFUL);
		a.sub(r11, baseAddress);
		a.cmp(r11, r10);
		a.cmovb(r10, r11);
		a.shr(r10, 8);
		a.mov(r11, AcquireAddressMask >> 8);
		a.and(r10, r11);
		a.mov(__qword_ptr[rax + 8], r10);
		a.mov(r10, baseAddress);
		a.shr(r10, 8);
		a.mov(__qword_ptr[rax + 16], r10);
	}

	private static void EmitAgcAcquireMemBuilder(Assembler a, Label slow, bool graphics)
	{
		var baseAddress = graphics ? r8 : rdx;
		var baseLow = graphics ? r8b : dl;
		var size = graphics ? r9 : rcx;
		a.test(rdi, rdi);
		a.jz(slow);
		if (graphics)
		{
			a.cmp(sil, 1);
			a.ja(slow);
		}

		EmitAgcAcquireRangeCheck(a, slow, baseAddress);
		EmitAgcRoom(a, slow, 8);
		EmitAgcStore(a, 0, AgcExports.BuilderAcquireMemHeader);
		if (graphics)
		{
			a.movzx(r10d, sil);
			a.shl(r10d, 31);
			a.or(r10d, edx);
			a.mov(__dword_ptr[rax + 4], r10d);
		}
		else
		{
			EmitAgcStore(a, 1, 0x8000_0000u);
		}

		EmitAgcAcquireRangeUnits(a, baseAddress, baseLow, size);
		if (graphics)
		{
			a.mov(r10d, __dword_ptr[rsp + 8]);
		}
		else
		{
			a.mov(r10d, r8d);
		}

		a.mov(r11d, unchecked((int)0xCCCC_CCCDu));
		a.imul(r10, r11);
		a.shr(r10, 37);
		a.mov(__dword_ptr[rax + 24], r10d);
		a.mov(__dword_ptr[rax + 28], graphics ? ecx : esi);
		EmitAgcAdvance(a, 8);
	}

	private static void EmitAgcWriteDataBuilder(Assembler a, Label slow)
	{
		var noOverlap = a.CreateLabel();
		a.test(rdi, rdi);
		a.jz(slow);
		a.test(r8, r8);
		a.jz(slow);
		a.cmp(r9d, unchecked((int)AgcExports.BuilderWriteDataMaximumDwords));
		a.ja(slow);
		EmitGuestUserPointerCheck(a, r8, slow);
		EmitAgcRoom(a, slow, assembler =>
		{
			assembler.mov(r11d, r9d);
			assembler.add(r11, 4);
		});
		a.test(r9d, r9d);
		a.jz(noOverlap);
		a.lea(r10, __[rax + r11 * 4]);
		a.cmp(r8, r10);
		a.jae(noOverlap);
		a.mov(r10d, r9d);
		a.lea(r10, __[r8 + r10 * 4]);
		a.cmp(r10, rax);
		a.ja(slow);
		a.Label(ref noOverlap);

		a.lea(r10d, __[r9 + 2]);
		a.and(r10d, 0x3FFF);
		a.shl(r10d, 16);
		a.or(r10d, unchecked((int)AgcExports.BuilderWriteDataHeader));
		a.mov(__dword_ptr[rax], r10d);
		a.movzx(r10d, sil);
		a.movzx(r11d, dl);
		a.shl(r11d, 8);
		a.or(r10d, r11d);
		a.movzx(r11d, __byte_ptr[rsp + 8]);
		a.shl(r11d, 16);
		a.or(r10d, r11d);
		a.movzx(r11d, __byte_ptr[rsp + 16]);
		a.shl(r11d, 24);
		a.or(r10d, r11d);
		a.mov(__dword_ptr[rax + 4], r10d);
		a.mov(__qword_ptr[rax + 8], rcx);
		a.mov(r10, rax);
		a.mov(r11, rdi);
		a.lea(rdi, __[rax + 16]);
		a.mov(rsi, r8);
		a.mov(ecx, r9d);
		a.rep.movsd();
		a.mov(rdi, r11);
		a.mov(rax, r10);
		a.mov(r11d, r9d);
		a.lea(r11, __[rax + r11 * 4 + 16]);
		a.mov(__qword_ptr[rdi + AgcBufferCursorOffset], r11);
		a.ret();
	}

	// The second form refuses the tables that the first one cuts short or reads as empty, and it packs a mode of its own.
	private static void EmitAgcInterpolantMapping(Assembler a, Label slow, bool second)
	{
		const int Registers = AgcExports.InterpolantStubRegisters;
		const int TableBytes = Registers * 8;
		var noInputs = a.CreateLabel();
		var outputsCounted = a.CreateLabel();
		var outputsChecked = a.CreateLabel();
		var compute = a.CreateLabel();
		var defaults = a.CreateLabel();
		var input = a.CreateLabel();
		var search = a.CreateLabel();
		var found = a.CreateLabel();
		var foundHalf = a.CreateLabel();
		var mapped = a.CreateLabel();
		var notFound = a.CreateLabel();
		var notFoundHalf = a.CreateLabel();
		var defaultParameter = a.CreateLabel();
		var applyDefault = a.CreateLabel();
		var copy = a.CreateLabel();

		EmitGuestUserPointerCheck(a, rdi, slow);
		a.xor(r8d, r8d);
		a.test(rdx, rdx);
		a.jz(compute);
		EmitGuestUserPointerCheck(a, rdx, slow);
		a.mov(r9, __qword_ptr[rdx + AgcExports.InterpolantStubInputsOffset]);
		a.mov(r8d, __dword_ptr[rdx + AgcExports.InterpolantStubInputCountOffset]);
		a.test(r8d, r8d);
		a.jz(compute);
		if (second)
		{
			a.cmp(r8d, Registers);
			a.ja(slow);
		}

		a.test(r9, r9);
		a.jz(second ? slow : noInputs);
		a.test(rsi, rsi);
		a.jz(slow);
		EmitGuestUserPointerCheck(a, rsi, slow);
		EmitGuestUserPointerCheck(a, r9, slow);
		a.mov(r10, __qword_ptr[rsi + AgcExports.InterpolantStubOutputsOffset]);
		a.movzx(r11d, __word_ptr[rsi + AgcExports.InterpolantStubOutputCountOffset]);
		a.test(r10, r10);
		a.jnz(outputsCounted);
		if (second)
		{
			a.test(r11d, r11d);
			a.jnz(slow);
		}

		a.xor(r11d, r11d);
		a.Label(ref outputsCounted);
		a.test(r11d, r11d);
		a.jz(outputsChecked);
		a.cmp(r10, (int)GuestStubLowestAddress);
		a.jb(slow);
		a.mov(rax, r10);
		a.shr(rax, 47);
		a.jnz(slow);
		a.Label(ref outputsChecked);
		a.cmp(r8d, Registers);
		a.jbe(compute);
		a.mov(r8d, Registers);
		a.jmp(compute);
		a.Label(ref noInputs);
		a.xor(r8d, r8d);

		a.Label(ref compute);
		a.push(rbx);
		a.push(rbp);
		a.sub(rsp, TableBytes);
		a.xor(ecx, ecx);
		a.Label(ref defaults);
		a.lea(eax, __[rcx + (int)AgcExports.InterpolantStubFirstRegister]);
		a.mov(__dword_ptr[rsp + rcx * 8], eax);
		a.mov(__dword_ptr[rsp + rcx * 8 + 4], ecx);
		a.inc(ecx);
		a.cmp(ecx, Registers);
		a.jb(defaults);
		a.xor(ecx, ecx);
		a.Label(ref input);
		a.cmp(ecx, r8d);
		a.jae(copy);
		a.mov(eax, __dword_ptr[r9 + rcx * 4]);
		a.xor(esi, esi);
		a.Label(ref search);
		a.cmp(esi, r11d);
		a.jae(notFound);
		a.mov(edx, __dword_ptr[r10 + rsi * 4]);
		a.cmp(dl, al);
		a.je(found);
		a.inc(esi);
		a.jmp(search);

		a.Label(ref found);
		a.test(eax, 0x0030_0000);
		a.jnz(foundHalf);
		a.xor(esi, esi);
		a.test(eax, 0x0100_0000);
		a.jz(mapped);
		a.mov(esi, 0x20);
		a.jmp(mapped);
		a.Label(ref foundHalf);
		a.mov(esi, eax);
		a.shl(esi, 4);
		a.and(esi, 0x0300_0000);
		a.mov(ebx, eax);
		a.and(ebx, edx);
		a.and(esi, unchecked((int)0xFFF7_FFDFu));
		a.mov(ebp, ebx);
		a.shr(ebp, 15);
		a.and(ebp, 0x20);
		a.or(esi, ebp);
		a.xor(esi, 0x0008_0020);
		a.and(esi, ~0x0010_0000);
		a.mov(ebp, ebx);
		a.not(ebp);
		a.shr(ebp, 1);
		a.and(ebp, 0x0010_0000);
		a.or(esi, ebp);
		EmitAgcInterpolantHighDefault(a);
		a.Label(ref mapped);
		a.xor(ebp, ebp);
		a.test(eax, 0x0140_0000);
		a.setne(bpl);
		a.shl(ebp, 10);
		a.and(esi, ~0x1F);
		a.mov(ebx, edx);
		a.shr(ebx, 8);
		a.and(ebx, 0x1F);
		a.or(esi, ebx);
		a.and(esi, ~0x400);
		a.or(esi, ebp);
		a.jmp(applyDefault);

		a.Label(ref notFound);
		a.test(eax, 0x0030_0000);
		a.jnz(notFoundHalf);
		a.mov(esi, 0x20);
		a.jmp(defaultParameter);
		a.Label(ref notFoundHalf);
		a.mov(esi, eax);
		a.shl(esi, 4);
		a.and(esi, 0x0300_0000);
		a.or(esi, 0x0018_0020);
		EmitAgcInterpolantHighDefault(a);
		a.Label(ref defaultParameter);
		a.and(esi, ~0x41F);
		a.Label(ref applyDefault);
		a.and(esi, ~0x300);
		a.mov(ebx, eax);
		a.shr(ebx, 28);
		a.and(ebx, 3);
		a.shl(ebx, 8);
		a.or(esi, ebx);
		if (second)
		{
			// Mode 2 has bit 20 of the other modes in bit 5, and the high default in the low one, too.
			var packed = a.CreateLabel();
			a.mov(ebx, eax);
			a.and(ebx, 0x0030_0000);
			a.cmp(ebx, 0x0020_0000);
			a.jne(packed);
			a.mov(ebx, esi);
			a.shr(ebx, 15);
			a.and(ebx, 0x20);
			a.mov(ebp, esi);
			a.shr(ebp, 13);
			a.and(ebp, 0x300);
			a.and(esi, ~0x0010_0320);
			a.or(esi, ebx);
			a.or(esi, ebp);
			a.Label(ref packed);
		}

		a.mov(__dword_ptr[rsp + rcx * 8 + 4], esi);
		a.inc(ecx);
		a.jmp(input);

		a.Label(ref copy);
		a.mov(rsi, rsp);
		a.mov(ecx, Registers);
		a.rep.movsq();
		a.add(rsp, TableBytes);
		a.pop(rbp);
		a.pop(rbx);
		a.xor(eax, eax);
		a.ret();
	}

	private static void EmitAgcInterpolantHighDefault(Assembler a)
	{
		a.and(esi, ~0x0060_0000);
		a.mov(ebp, eax);
		a.shr(ebp, 30);
		a.shl(ebp, 21);
		a.or(esi, ebp);
	}

	private static void EmitAgcContextStateBuilder(Assembler a, Label slow)
	{
		a.test(rdi, rdi);
		a.jz(slow);
		a.cmp(esi, (int)ContextStateOperation.PushClear);
		a.ja(slow);
		var operations = new[]
		{
			ContextStateOperation.Clear,
			ContextStateOperation.Push,
			ContextStateOperation.Pop,
			ContextStateOperation.PushClear,
		};
		var labels = new Label[operations.Length];
		for (var index = 0; index < operations.Length; index++)
		{
			labels[index] = a.CreateLabel();
			a.cmp(esi, (int)operations[index]);
			a.je(labels[index]);
		}

		a.jmp(slow);
		for (var index = 0; index < operations.Length; index++)
		{
			var label = labels[index];
			a.Label(ref label);
			var dwords = AgcExports.BuilderContextStateDwords(operations[index]);
			EmitAgcRoom(a, slow, dwords.Length);
			a.pxor(xmm0, xmm0);
			for (var offset = 0; offset < dwords.Length * sizeof(uint); offset += 16)
			{
				if (offset + 16 <= dwords.Length * sizeof(uint))
				{
					a.movdqu(__xmmword_ptr[rax + offset], xmm0);
				}
				else
				{
					for (var tail = offset; tail < dwords.Length * sizeof(uint); tail += sizeof(uint))
					{
						a.mov(__dword_ptr[rax + tail], 0);
					}
				}
			}

			for (var dword = 0; dword < dwords.Length; dword++)
			{
				if (dwords[dword] != 0)
				{
					EmitAgcStore(a, dword, dwords[dword]);
				}
			}

			a.mov(__dword_ptr[rax + 4], esi);
			EmitAgcAdvance(a, dwords.Length);
		}
	}
}
