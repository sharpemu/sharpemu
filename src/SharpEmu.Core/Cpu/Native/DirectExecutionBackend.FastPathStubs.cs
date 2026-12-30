// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Iced.Intel;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.LibcStdio;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Core.Cpu.Native;

public sealed unsafe partial class DirectExecutionBackend
{
	internal const string PthreadSelfStubNid = "aI+OeCz8xrQ";
	internal const string PosixPthreadSelfStubNid = "EotR8a3ASf4";
	internal const string PthreadGetspecificStubNid = "eoht7mQOCmo";
	internal const string PosixPthreadGetspecificStubNid = "0-KXaS70xy4";
	internal const string PthreadGetthreadidStubNid = "EI-5-jlq2dE";
	internal const string PosixPthreadGetthreadidStubNid = "3eqs37G74-s";
	internal const string GettimeofdayStubNid = "n88vx3C5nW8";
	internal const string GetpctypeStubNid = "sUP1hBaouOw";
	internal const string StrchrStubNid = "ob5xAW4ln-0";
	internal const string WcschrStubNid = "Ezzq78ZgHPs";
	internal const string ClockGettimeStubNid = "lLMT9vJAck0";
	internal const string KernelClockGettimeStubNid = "QBi7HCK03hw";
	internal const string ProcessTimeCounterStubNid = "fgxnMeTNUtY";
	internal const string SchedYieldStubNid = "6XG4B33N09g";
	internal const string PosixPthreadYieldStubNid = "B5GmVDKwpn0";
	internal const string PthreadYieldStubNid = "T72hz6ffq08";
	internal const string PosixPthreadOnceStubNid = "Z4QosVuAsA0";
	internal const string PthreadOnceStubNid = "14bOACANTBo";
	internal const int StringScanStubLimit = 1 << 20;
	internal const ulong UnixEpochFileTime = 116444736000000000UL;
	internal const int RealtimeClockId = 0;
	internal const int ProcessTimeClockId = 15;
	internal const int PthreadOnceDoneState = 2;

	private static readonly bool FastPathStubsEnabled =
		!string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_HLE_FAST_PATH"), "0", StringComparison.Ordinal);

	private static readonly nint PreciseSystemTimeAddress = ResolveKernel32Export("GetSystemTimePreciseAsFileTime");
	private static readonly nint PerformanceCounterAddress = ResolveKernel32Export("QueryPerformanceCounter");
	private static readonly nint SwitchToThreadAddress = ResolveKernel32Export("SwitchToThread");
	private static readonly nint SleepAddress = ResolveKernel32Export("Sleep");

	internal static bool IsThreadStubImport(string nid) =>
		nid is PthreadSelfStubNid or PosixPthreadSelfStubNid or PthreadGetspecificStubNid or PosixPthreadGetspecificStubNid or
			PthreadGetthreadidStubNid or PosixPthreadGetthreadidStubNid;

	internal static bool IsQueryStubImport(string nid) =>
		nid is GettimeofdayStubNid or GetpctypeStubNid or StrchrStubNid or WcschrStubNid or
			ClockGettimeStubNid or KernelClockGettimeStubNid or ProcessTimeCounterStubNid or SchedYieldStubNid or PosixPthreadYieldStubNid or
			PthreadYieldStubNid or PosixPthreadOnceStubNid or PthreadOnceStubNid;

	private static nint ResolveKernel32Export(string name) =>
		OperatingSystem.IsWindows() &&
		RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
		NativeLibrary.TryLoad("kernel32.dll", out var kernel32) &&
		NativeLibrary.TryGetExport(kernel32, name, out var address)
			? address
			: 0;

	internal static List<byte> EmitGuestThreadStub(string nid, uint blockTlsIndex, nint fallbackTrampoline) => nid switch
	{
		PthreadSelfStubNid or PosixPthreadSelfStubNid => EmitGuestPthreadSelfStub(blockTlsIndex, fallbackTrampoline),
		PthreadGetspecificStubNid or PosixPthreadGetspecificStubNid => EmitGuestPthreadGetspecificStub(blockTlsIndex, fallbackTrampoline),
		PthreadGetthreadidStubNid or PosixPthreadGetthreadidStubNid => EmitGuestPthreadGetthreadidStub(blockTlsIndex, fallbackTrampoline),
		_ => throw new InvalidOperationException("The import has no thread stub: " + nid),
	};

	internal static List<byte>? TryEmitGuestQueryStub(string nid, nint fallbackTrampoline) => nid switch
	{
		GettimeofdayStubNid => PreciseSystemTimeAddress != 0 ? EmitGuestGettimeofdayStub(PreciseSystemTimeAddress, fallbackTrampoline) : null,
		GetpctypeStubNid => EmitGuestConstantStub(unchecked((ulong)LibcStdioExports.CtypeTableAddress)),
		StrchrStubNid => EmitGuestStrchrStub(fallbackTrampoline),
		WcschrStubNid => EmitGuestWcschrStub(fallbackTrampoline),
		ClockGettimeStubNid or KernelClockGettimeStubNid =>
			PreciseSystemTimeAddress != 0 && PerformanceCounterAddress != 0
				? EmitGuestClockGettimeStub(PreciseSystemTimeAddress, PerformanceCounterAddress, GuestClockHold.NativeState,
					KernelRuntimeCompatExports.MonotonicClockOrigin, Stopwatch.Frequency, fallbackTrampoline)
				: null,
		ProcessTimeCounterStubNid => KernelRuntimeCompatExports.HostTscIsRdtsc
			? EmitGuestProcessTimeCounterStub(GuestClockHold.NativeState, KernelRuntimeCompatExports.GuestTscMultiplier,
				KernelRuntimeCompatExports.ProcessTimeOrigin, fallbackTrampoline)
			: null,
		SchedYieldStubNid or PosixPthreadYieldStubNid or PthreadYieldStubNid =>
			SwitchToThreadAddress != 0 && SleepAddress != 0 ? EmitGuestYieldStub(SwitchToThreadAddress, SleepAddress) : null,
		PosixPthreadOnceStubNid or PthreadOnceStubNid => EmitGuestPthreadOnceStub(fallbackTrampoline),
		_ => null,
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

	internal static List<byte> EmitGuestPthreadGetthreadidStub(uint blockTlsIndex, nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		EmitGuestFastPathBlockLoad(a, blockTlsIndex, slow);
		a.mov(r11, __qword_ptr[r10 + GuestFastPath.BlockThreadUniqueIdOffset]);
		a.test(r11, r11);
		a.jz(slow);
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

	internal static List<byte> EmitGuestGettimeofdayStub(nint preciseSystemTime, nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		var timeOnly = a.CreateLabel();
		var done = a.CreateLabel();
		a.test(rsi, rsi);
		a.jz(timeOnly);
		EmitGuestUserPointerCheck(a, rsi, slow);
		a.Label(ref timeOnly);
		EmitGuestUserPointerCheck(a, rdi, slow);
		a.sub(rsp, 40);
		a.lea(rcx, __[rsp + 32]);
		a.mov(rax, (ulong)preciseSystemTime);
		a.call(rax);
		a.mov(rax, __qword_ptr[rsp + 32]);
		a.add(rsp, 40);
		a.mov(rcx, UnixEpochFileTime);
		a.sub(rax, rcx);
		a.xor(edx, edx);
		a.mov(ecx, (uint)TimeSpan.TicksPerSecond);
		a.div(rcx);
		a.mov(__qword_ptr[rdi], rax);
		a.mov(rax, rdx);
		a.xor(edx, edx);
		a.mov(ecx, (uint)(TimeSpan.TicksPerSecond / 1_000_000));
		a.div(rcx);
		a.mov(__qword_ptr[rdi + 8], rax);
		a.test(rsi, rsi);
		a.jz(done);
		a.mov(__qword_ptr[rsi], 0);
		a.Label(ref done);
		a.xor(eax, eax);
		a.ret();

		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}

	internal static List<byte> EmitGuestProcessTimeCounterStub(nint clockState, ulong tscMultiplier, ulong processOrigin,
		nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		a.mov(r10, (ulong)clockState);
		a.mov(r11, __qword_ptr[r10 + GuestClockHold.NativeSequenceOffset]);
		a.test(r11b, 1);
		a.jnz(slow);
		a.cmp(__qword_ptr[r10 + GuestClockHold.NativePausedOffset], 0);
		a.jne(slow);
		a.lfence();
		a.rdtsc();
		a.lfence();
		a.shl(rdx, 32);
		a.or(rax, rdx);
		if (tscMultiplier != 0)
		{
			a.mov(rcx, tscMultiplier);
			a.mul(rcx);
			a.shrd(rax, rdx, 32);
		}

		a.sub(rax, __qword_ptr[r10 + GuestClockHold.NativeHeldTscOffset]);
		a.jb(slow);
		a.cmp(r11, __qword_ptr[r10 + GuestClockHold.NativeSequenceOffset]);
		a.jne(slow);
		a.mov(rcx, processOrigin);
		a.sub(rax, rcx);
		a.jb(slow);
		a.ret();

		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}

	internal static List<byte> EmitGuestClockGettimeStub(nint preciseSystemTime, nint performanceCounter, nint clockState,
		long monotonicOrigin, long counterFrequency, nint fallbackTrampoline)
	{
		const int frame = 56;
		const int counterSlot = 32;
		const int sequenceSlot = 40;
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		var slowWithFrame = a.CreateLabel();
		var realtime = a.CreateLabel();
		EmitGuestUserPointerCheck(a, rsi, slow);
		a.test(edi, edi);
		a.jz(realtime);
		a.cmp(edi, ProcessTimeClockId);
		a.je(slow);

		a.sub(rsp, frame);
		a.mov(r10, (ulong)clockState);
		a.mov(rax, __qword_ptr[r10 + GuestClockHold.NativeSequenceOffset]);
		a.test(al, 1);
		a.jnz(slowWithFrame);
		a.mov(__qword_ptr[rsp + sequenceSlot], rax);
		a.cmp(__qword_ptr[r10 + GuestClockHold.NativePausedOffset], 0);
		a.jne(slowWithFrame);
		a.lea(rcx, __[rsp + counterSlot]);
		a.mov(rax, (ulong)performanceCounter);
		a.call(rax);
		a.mov(r10, (ulong)clockState);
		a.mov(rax, __qword_ptr[rsp + counterSlot]);
		a.sub(rax, __qword_ptr[r10 + GuestClockHold.NativeHeldStopwatchOffset]);
		a.mov(rcx, __qword_ptr[rsp + sequenceSlot]);
		a.cmp(rcx, __qword_ptr[r10 + GuestClockHold.NativeSequenceOffset]);
		a.jne(slowWithFrame);
		a.add(rsp, frame);
		a.mov(rcx, unchecked((ulong)monotonicOrigin));
		a.sub(rax, rcx);
		a.js(slow);
		a.mov(rcx, unchecked((ulong)counterFrequency));
		a.xor(edx, edx);
		a.div(rcx);
		a.mov(__qword_ptr[rsi], rax);
		a.imul(rdx, rdx, 1_000_000_000);
		a.mov(rax, rdx);
		a.xor(edx, edx);
		a.div(rcx);
		a.mov(__qword_ptr[rsi + 8], rax);
		a.xor(eax, eax);
		a.ret();

		a.Label(ref realtime);
		a.sub(rsp, 40);
		a.lea(rcx, __[rsp + counterSlot]);
		a.mov(rax, (ulong)preciseSystemTime);
		a.call(rax);
		a.mov(rax, __qword_ptr[rsp + counterSlot]);
		a.add(rsp, 40);
		a.mov(rcx, UnixEpochFileTime);
		a.sub(rax, rcx);
		a.xor(edx, edx);
		a.mov(ecx, (uint)TimeSpan.TicksPerSecond);
		a.div(rcx);
		a.mov(__qword_ptr[rsi], rax);
		a.imul(rdx, rdx, (int)TimeSpan.NanosecondsPerTick);
		a.mov(__qword_ptr[rsi + 8], rdx);
		a.xor(eax, eax);
		a.ret();

		a.Label(ref slowWithFrame);
		a.add(rsp, frame);
		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}

	internal static List<byte> EmitGuestYieldStub(nint switchToThread, nint sleep)
	{
		var a = new Assembler(64);
		var done = a.CreateLabel();
		a.sub(rsp, 40);
		a.mov(rax, (ulong)switchToThread);
		a.call(rax);
		a.test(eax, eax);
		a.jnz(done);
		a.xor(ecx, ecx);
		a.mov(rax, (ulong)sleep);
		a.call(rax);
		a.Label(ref done);
		a.add(rsp, 40);
		a.xor(eax, eax);
		a.ret();
		return AssembleGuestStub(a);
	}

	internal static List<byte> EmitGuestPthreadOnceStub(nint fallbackTrampoline)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		a.test(rsi, rsi);
		a.jz(slow);
		EmitGuestUserPointerCheck(a, rdi, slow);
		a.cmp(__dword_ptr[rdi], PthreadOnceDoneState);
		a.jne(slow);
		a.xor(eax, eax);
		a.ret();

		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}

	internal static List<byte> EmitGuestConstantStub(ulong value)
	{
		var a = new Assembler(64);
		a.mov(rax, value);
		a.ret();
		return AssembleGuestStub(a);
	}

	internal static List<byte> EmitGuestStrchrStub(nint fallbackTrampoline) =>
		EmitGuestStringScanStub(fallbackTrampoline, wide: false);

	internal static List<byte> EmitGuestWcschrStub(nint fallbackTrampoline) =>
		EmitGuestStringScanStub(fallbackTrampoline, wide: true);

	private static List<byte> EmitGuestStringScanStub(nint fallbackTrampoline, bool wide)
	{
		var a = new Assembler(64);
		var slow = a.CreateLabel();
		var loop = a.CreateLabel();
		var found = a.CreateLabel();
		var none = a.CreateLabel();
		EmitGuestUserPointerCheck(a, rdi, slow);
		if (wide)
		{
			a.movzx(ecx, si);
		}
		else
		{
			a.movzx(ecx, sil);
		}

		a.mov(rax, rdi);
		a.mov(r8d, StringScanStubLimit);
		a.Label(ref loop);
		if (wide)
		{
			a.movzx(edx, __word_ptr[rax]);
		}
		else
		{
			a.movzx(edx, __byte_ptr[rax]);
		}

		a.cmp(edx, ecx);
		a.je(found);
		a.test(edx, edx);
		a.jz(none);
		a.add(rax, wide ? 2 : 1);
		a.dec(r8d);
		a.jnz(loop);
		a.Label(ref none);
		a.xor(eax, eax);
		a.Label(ref found);
		a.ret();

		a.Label(ref slow);
		EmitGuestStubFallback(a, fallbackTrampoline);
		return AssembleGuestStub(a);
	}
}
