// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System;
using System.Collections.Generic;
using Iced.Intel;
using SharpEmu.HLE;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Core.Cpu.Native;

public sealed unsafe partial class DirectExecutionBackend
{
	internal const string PthreadSelfStubNid = "aI+OeCz8xrQ";
	internal const string PosixPthreadSelfStubNid = "EotR8a3ASf4";
	internal const string PthreadGetspecificStubNid = "eoht7mQOCmo";
	internal const string PosixPthreadGetspecificStubNid = "0-KXaS70xy4";

	private static readonly bool FastPathStubsEnabled =
		!string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_HLE_FAST_PATH"), "0", StringComparison.Ordinal);

	internal static bool IsThreadStubImport(string nid) =>
		nid is PthreadSelfStubNid or PosixPthreadSelfStubNid or PthreadGetspecificStubNid or PosixPthreadGetspecificStubNid;

	internal static List<byte> EmitGuestThreadStub(string nid, uint blockTlsIndex, nint fallbackTrampoline) => nid switch
	{
		PthreadSelfStubNid or PosixPthreadSelfStubNid => EmitGuestPthreadSelfStub(blockTlsIndex, fallbackTrampoline),
		PthreadGetspecificStubNid or PosixPthreadGetspecificStubNid => EmitGuestPthreadGetspecificStub(blockTlsIndex, fallbackTrampoline),
		_ => throw new InvalidOperationException("The import has no thread stub: " + nid),
	};

	internal static List<byte> EmitGuestPthreadSelfStub(uint blockTlsIndex, nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		EmitGuestFastPathBlockLoad(a, blockTlsIndex, slow);
		a.mov(r11, __qword_ptr[r10 + GuestFastPath.BlockSelfHandleOffset]);
		a.test(r11, r11);
		a.jz(slow);
		a.inc(__qword_ptr[r10 + GuestFastPath.BlockSelfHitsOffset]);
		a.mov(rax, r11);
		a.ret();

		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}

	internal static List<byte> EmitGuestPthreadGetspecificStub(uint blockTlsIndex, nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		EmitGuestFastPathBlockLoad(a, blockTlsIndex, slow);
		a.mov(r11, __qword_ptr[r10 + GuestFastPath.BlockTlsValuesOffset]);
		a.test(r11, r11);
		a.jz(slow);
		a.cmp(edi, GuestFastPath.TlsSlotCount);
		a.jae(slow);
		a.inc(__qword_ptr[r10 + GuestFastPath.BlockGetspecificHitsOffset]);
		a.mov(eax, edi);
		a.mov(rax, __qword_ptr[r11 + rax * 8]);
		a.ret();

		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}
}
