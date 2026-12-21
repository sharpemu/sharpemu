// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Iced.Intel;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Core.Cpu.Native;

public sealed unsafe partial class DirectExecutionBackend
{
	internal const string MutexLockStubNid = "9UK1vLZQft4";
	internal const string MutexUnlockStubNid = "tn3VlD0hG60";
	internal const string MutexTrylockStubNid = "upoVrzMHFeE";
	internal const string PosixMutexLockStubNid = "7H0iTOciTLo";
	internal const string PosixMutexUnlockStubNid = "2Z+PpY6CaJg";
	internal const string PosixMutexTrylockStubNid = "K-jXhbt2gn4";
	internal const uint WindowsTebTlsSlotsOffset = 0x1480;
	internal const uint WindowsTebTlsExpansionSlotsOffset = 0x1780;
	internal const uint WindowsTebTlsSlotCount = 64;
	internal const uint WindowsTlsMaximumSlots = 1088;

	private static readonly bool MutexStubsEnabled =
		!string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_HLE_FAST_MUTEX"), "0", StringComparison.Ordinal);

	private uint _guestFastPathTlsIndex = uint.MaxValue;
	private bool _mutexStubsReady;
	private bool _threadStubsReady;

	internal static bool IsMutexStubImport(string nid) =>
		nid is MutexLockStubNid or MutexUnlockStubNid or MutexTrylockStubNid or
			PosixMutexLockStubNid or PosixMutexUnlockStubNid or PosixMutexTrylockStubNid;

	private void ConfigureGuestStubs()
	{
		_mutexStubsReady = false;
		_threadStubsReady = false;
		if (!OperatingSystem.IsWindows() ||
			RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
			_logAllImports ||
			!string.IsNullOrEmpty(_importFilter))
		{
			return;
		}

		var mutexStubs = MutexStubsEnabled && KernelPthreadCompatExports.NativeMutexStubsAllowed;
		var threadStubs = FastPathStubsEnabled && KernelPthreadCompatExports.NativeThreadStubsAllowed;
		if (!mutexStubs && !threadStubs)
		{
			return;
		}

		if (_guestFastPathTlsIndex == uint.MaxValue)
		{
			_guestFastPathTlsIndex = TlsAlloc();
		}

		if (_guestFastPathTlsIndex >= WindowsTlsMaximumSlots)
		{
			Console.Error.WriteLine("[LOADER][WARN] Native mutex and thread stubs disabled: no TLS slot for the guest fast-path block.");
			return;
		}

		var tlsIndex = _guestFastPathTlsIndex;
		GuestFastPath.Enable(block => TlsSetValue(tlsIndex, block));
		if (mutexStubs)
		{
			KernelPthreadCompatExports.EnableNativeMutexWords();
			_mutexStubsReady = true;
			Console.Error.WriteLine($"[LOADER][INFO] Native mutex stubs enabled: TLS slot {tlsIndex}.");
		}

		if (threadStubs)
		{
			_threadStubsReady = true;
			Console.Error.WriteLine($"[LOADER][INFO] Native pthread_self and pthread_getspecific stubs enabled: TLS slot {tlsIndex}.");
		}
	}

	internal static List<byte> EmitGuestMutexStub(string nid, uint blockTlsIndex, nint fallbackTrampoline) => nid switch
	{
		MutexLockStubNid or PosixMutexLockStubNid => EmitGuestMutexLockStub(blockTlsIndex, fallbackTrampoline),
		MutexUnlockStubNid or PosixMutexUnlockStubNid => EmitGuestMutexUnlockStub(blockTlsIndex, fallbackTrampoline),
		MutexTrylockStubNid => EmitGuestMutexTrylockStub(blockTlsIndex, unchecked((ulong)(long)KernelPthreadCompatExports.NativeMutexBusy), fallbackTrampoline),
		PosixMutexTrylockStubNid => EmitGuestMutexTrylockStub(blockTlsIndex, KernelPthreadCompatExports.NativeMutexPosixBusy, fallbackTrampoline),
		_ => throw new InvalidOperationException("The import has no mutex stub: " + nid),
	};

	internal static List<byte> EmitGuestMutexTrylockStub(uint blockTlsIndex, ulong busy, nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		var held = a.CreateLabel();
		var refused = a.CreateLabel();
		EmitGuestMutexEntry(a, blockTlsIndex, slow);
		a.mov(rax, __qword_ptr[r11 + KernelPthreadCompatExports.NativeMutexOwnerOffset]);
		a.mov(rdx, rax);
		a.btr(rdx, 63);
		a.test(rdx, rdx);
		a.jnz(held);
		a.mov(rdx, rax);
		a.or(rdx, r10);
		a.@lock.cmpxchg(__qword_ptr[r11 + KernelPthreadCompatExports.NativeMutexOwnerOffset], rdx);
		a.jne(slow);
		a.mov(__dword_ptr[r11 + KernelPthreadCompatExports.NativeMutexRecursionOffset], 1);
		a.xor(eax, eax);
		a.ret();

		a.Label(ref held);
		a.cmp(rdx, r10);
		a.jne(refused);
		a.cmp(__dword_ptr[r11 + KernelPthreadCompatExports.NativeMutexTypeOffset], KernelPthreadCompatExports.NativeMutexRecursiveType);
		a.jne(refused);
		a.@lock.inc(__dword_ptr[r11 + KernelPthreadCompatExports.NativeMutexRecursionOffset]);
		a.xor(eax, eax);
		a.ret();

		a.Label(ref refused);
		a.mov(rax, busy);
		a.ret();

		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}

	internal static void EmitGuestFastPathBlockLoad(Assembler a, uint blockTlsIndex, Label slow)
	{
		if (blockTlsIndex >= WindowsTlsMaximumSlots)
		{
			throw new ArgumentOutOfRangeException(nameof(blockTlsIndex));
		}

		a.db(0x65, 0x4C, 0x8B, 0x14, 0x25);
		if (blockTlsIndex < WindowsTebTlsSlotCount)
		{
			a.dd(WindowsTebTlsSlotsOffset + blockTlsIndex * 8);
		}
		else
		{
			a.dd(WindowsTebTlsExpansionSlotsOffset);
			a.test(r10, r10);
			a.jz(slow);
			a.mov(r10, __qword_ptr[r10 + (int)((blockTlsIndex - WindowsTebTlsSlotCount) * 8)]);
		}

		a.test(r10, r10);
		a.jz(slow);
	}

	private static void EmitGuestMutexEntry(Assembler a, uint blockTlsIndex, Label slow)
	{
		if (blockTlsIndex >= WindowsTlsMaximumSlots)
		{
			throw new ArgumentOutOfRangeException(nameof(blockTlsIndex));
		}

		a.test(rdi, rdi);
		a.jz(slow);
		EmitGuestUserPointerCheck(a, rdi, slow);
		a.mov(rax, __qword_ptr[rdi]);
		EmitGuestUserPointerCheck(a, rax, slow);
		a.mov(r10, KernelPthreadCompatExports.NativeMutexMagic);
		a.cmp(__qword_ptr[rax + KernelPthreadCompatExports.NativeMutexMagicOffset], r10);
		a.jne(slow);
		EmitGuestFastPathBlockLoad(a, blockTlsIndex, slow);
		a.mov(r10, __qword_ptr[r10 + GuestFastPath.BlockOwnerHandleOffset]);
		a.test(r10, r10);
		a.jz(slow);
		a.mov(r11, rax);
	}

	internal static List<byte> EmitGuestMutexLockStub(uint blockTlsIndex, nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		var held = a.CreateLabel();
		EmitGuestMutexEntry(a, blockTlsIndex, slow);
		a.xor(eax, eax);
		a.@lock.cmpxchg(__qword_ptr[r11 + KernelPthreadCompatExports.NativeMutexOwnerOffset], r10);
		a.jne(held);
		a.mov(__dword_ptr[r11 + KernelPthreadCompatExports.NativeMutexRecursionOffset], 1);
		a.xor(eax, eax);
		a.ret();

		a.Label(ref held);
		a.btr(rax, 63);
		a.cmp(rax, r10);
		a.jne(slow);
		a.cmp(__dword_ptr[r11 + KernelPthreadCompatExports.NativeMutexTypeOffset], KernelPthreadCompatExports.NativeMutexRecursiveType);
		a.jne(slow);
		a.@lock.inc(__dword_ptr[r11 + KernelPthreadCompatExports.NativeMutexRecursionOffset]);
		a.xor(eax, eax);
		a.ret();

		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}

	internal static List<byte> EmitGuestMutexUnlockStub(uint blockTlsIndex, nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		var restore = a.CreateLabel();
		var nested = a.CreateLabel();
		EmitGuestMutexEntry(a, blockTlsIndex, slow);
		a.mov(rax, __qword_ptr[r11 + KernelPthreadCompatExports.NativeMutexOwnerOffset]);
		a.btr(rax, 63);
		a.cmp(rax, r10);
		a.jne(slow);
		a.cmp(__dword_ptr[r11 + KernelPthreadCompatExports.NativeMutexRecursionOffset], 1);
		a.jl(slow);
		a.jg(nested);
		a.mov(__dword_ptr[r11 + KernelPthreadCompatExports.NativeMutexRecursionOffset], 0);
		a.mov(rax, r10);
		a.xor(r10d, r10d);
		a.@lock.cmpxchg(__qword_ptr[r11 + KernelPthreadCompatExports.NativeMutexOwnerOffset], r10);
		a.jne(restore);
		a.xor(eax, eax);
		a.ret();

		a.Label(ref nested);
		a.@lock.dec(__dword_ptr[r11 + KernelPthreadCompatExports.NativeMutexRecursionOffset]);
		a.xor(eax, eax);
		a.ret();

		a.Label(ref restore);
		a.mov(__dword_ptr[r11 + KernelPthreadCompatExports.NativeMutexRecursionOffset], 1);
		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}
}
