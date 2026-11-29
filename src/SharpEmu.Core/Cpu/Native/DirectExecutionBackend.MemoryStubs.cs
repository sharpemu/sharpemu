// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System;
using System.Collections.Generic;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Core.Cpu.Native;

public sealed unsafe partial class DirectExecutionBackend
{
	internal const string MemcpyStubNid = "Q3VBxCXhUHs";
	internal const string MemmoveStubNid = "+P6FRGH4LfA";
	internal const string MemsetStubNid = "8zTFvBIAIN8";
	internal const ulong MemoryCopyStubMaxBytes = int.MaxValue;
	internal const ulong MemorySetStubMaxBytes = 0x100000;

	private static readonly bool MemoryStubsEnabled =
		!string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_HLE_FAST_MEMCPY"), "0", StringComparison.Ordinal);

	internal static bool IsMemoryStubImport(string nid) => nid is MemcpyStubNid or MemmoveStubNid or MemsetStubNid;

	internal static List<byte> EmitGuestMemoryStub(string nid, nint fallbackTrampoline) => nid switch
	{
		MemcpyStubNid or MemmoveStubNid => EmitGuestMemoryCopyStub(fallbackTrampoline),
		MemsetStubNid => EmitGuestMemorySetStub(fallbackTrampoline),
		_ => throw new InvalidOperationException("The import has no memory stub: " + nid),
	};

	internal static List<byte> EmitGuestMemoryCopyStub(nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		var empty = a.CreateLabel();
		var loop32 = a.CreateLabel();
		var below32 = a.CreateLabel();
		var tail = a.CreateLabel();

		a.test(rdx, rdx);
		a.jz(empty);
		a.mov(r10, MemoryCopyStubMaxBytes);
		a.cmp(rdx, r10);
		a.ja(slow);
		EmitGuestUserPointerCheck(a, rdi, slow);
		EmitGuestUserPointerCheck(a, rsi, slow);
		a.mov(rax, rdi);
		a.sub(rax, rsi);
		a.cmp(rax, rdx);
		a.jb(slow);

		a.mov(rax, rdi);
		a.mov(rcx, rdx);
		a.cmp(rcx, 32);
		a.jb(below32);
		a.Label(ref loop32);
		a.movdqu(xmm0, __xmmword_ptr[rsi]);
		a.movdqu(xmm1, __xmmword_ptr[rsi + 16]);
		a.movdqu(__xmmword_ptr[rdi], xmm0);
		a.movdqu(__xmmword_ptr[rdi + 16], xmm1);
		a.add(rsi, 32);
		a.add(rdi, 32);
		a.sub(rcx, 32);
		a.cmp(rcx, 32);
		a.jae(loop32);
		a.Label(ref below32);
		a.cmp(rcx, 16);
		a.jb(tail);
		a.movdqu(xmm0, __xmmword_ptr[rsi]);
		a.movdqu(__xmmword_ptr[rdi], xmm0);
		a.add(rsi, 16);
		a.add(rdi, 16);
		a.sub(rcx, 16);
		a.Label(ref tail);
		a.rep.movsb();
		a.ret();

		a.Label(ref empty);
		a.mov(rax, rdi);
		a.ret();

		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}

	internal static List<byte> EmitGuestMemorySetStub(nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		var empty = a.CreateLabel();
		var loop16 = a.CreateLabel();
		var tail = a.CreateLabel();

		a.test(rdx, rdx);
		a.jz(empty);
		a.cmp(rdx, (int)MemorySetStubMaxBytes);
		a.ja(slow);
		EmitGuestUserPointerCheck(a, rdi, slow);

		a.movzx(eax, sil);
		a.mov(rcx, 0x0101010101010101UL);
		a.imul(rax, rcx);
		a.movq(xmm0, rax);
		a.punpcklqdq(xmm0, xmm0);
		a.mov(r8, rdi);
		a.mov(rcx, rdx);
		a.cmp(rcx, 16);
		a.jb(tail);
		a.Label(ref loop16);
		a.movdqu(__xmmword_ptr[rdi], xmm0);
		a.add(rdi, 16);
		a.sub(rcx, 16);
		a.cmp(rcx, 16);
		a.jae(loop16);
		a.Label(ref tail);
		a.rep.stosb();
		a.mov(rax, r8);
		a.ret();

		a.Label(ref empty);
		a.mov(rax, rdi);
		a.ret();

		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}
}
