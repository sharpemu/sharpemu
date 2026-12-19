// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Iced.Intel;
using SharpEmu.HLE.GpuMemory;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Core.Cpu.Native;

public sealed unsafe partial class DirectExecutionBackend
{
	// RCX of a release request ("FCOPYREL"). The dispatch also requires the request's return address to be the
	// instruction after a stub's own call, which no guest call can have.
	internal const ulong CopyReleaseRequest = 0x4C45_5259_504F_4346UL;

	private readonly ConcurrentDictionary<ulong, byte> _copyReleaseReturns = new();

	// What the dispatch answers a request with: the stub runs its own copy, or the copy is done and the stub returns.
	internal const ulong CopyRequestRunStub = 0;
	internal const ulong CopyRequestDone = 1;

	// The stub with the destination test in front. returnOffset is the offset of the instruction after the call.
	// The test reads RDI and RDX only, so it serves the copies (destination, source, length) and the fill (destination,
	// value, length) alike, and it changes only registers the stubs themselves overwrite (RAX, RCX, R8-R11). The
	// trampoline returns with RDI, RSI and RDX as it was entered. The request carries the stub's kind in R8.
	internal static List<byte> EmitCopyReleasePrefix(List<byte> ordinary, bool fill, nint trampoline, nint map, out int returnOffset)
	{
		var a = new Assembler(64);
		var original = a.CreateLabel();
		var scan = a.CreateLabel();
		var nextWord = a.CreateLabel();
		var watched = a.CreateLabel();
		var resume = a.CreateLabel();

		a.mov(r8, (ulong)map);
		a.test(rdx, rdx);
		a.jz(original);
		a.cmp(rdx, int.MaxValue);
		a.ja(original);
		// Both ends inside the tracked space: the map has a bit for every page tested, and the sum cannot wrap.
		a.mov(r10, rdi);
		a.shr(r10, (byte)System.Numerics.BitOperations.Log2(TrackerLayout.SpaceBytes));
		a.jnz(original);
		a.lea(r9, __[rdi + rdx - 1]);
		a.mov(r10, r9);
		a.shr(r10, (byte)System.Numerics.BitOperations.Log2(TrackerLayout.SpaceBytes));
		a.jnz(original);
		a.shr(r9, 12);
		a.mov(r10, rdi);
		a.shr(r10, 12);
		a.Label(ref scan);
		a.mov(r11, r10);
		a.shr(r11, 6);
		a.mov(rax, __qword_ptr[r8 + r11 * 8]);
		a.test(rax, rax);
		a.jz(nextWord);
		a.bt(rax, r10);
		a.jc(watched);
		a.inc(r10);
		a.cmp(r10, r9);
		a.jbe(scan);
		a.jmp(original);
		a.Label(ref nextWord);
		a.or(r10, 63);
		a.inc(r10);
		a.cmp(r10, r9);
		a.jbe(scan);
		a.jmp(original);

		// The stub was entered by a call, so nothing below RSP is in use. Eight bytes keep the stack as a guest call
		// leaves it for the trampoline.
		a.Label(ref watched);
		a.sub(rsp, 8);
		a.mov(rcx, CopyReleaseRequest);
		a.mov(r8d, fill ? 1 : 0);
		a.mov(r11, (ulong)trampoline);
		a.call(r11);
		a.Label(ref resume);
		a.add(rsp, 8);
		a.cmp(rax, (int)CopyRequestDone);
		a.jne(original);
		a.mov(rax, rdi);
		a.ret();
		a.Label(ref original);
		a.db(ordinary.ToArray());

		var writer = new GuestStubCodeWriter();
		var result = a.Assemble(writer, 0, BlockEncoderOptions.ReturnNewInstructionOffsets);
		returnOffset = checked((int)result.GetLabelRIP(resume));
		return writer.Bytes;
	}

	private static ulong ReleaseCopyDestination(nint argPackPtr)
	{
		var destination = *(ulong*)argPackPtr;
		var argument = *(ulong*)(argPackPtr + 8);
		var size = *(ulong*)(argPackPtr + 16);
		var fill = *(ulong*)(argPackPtr + 32) != 0;
		try
		{
			if (GuestGpuMemoryHook.Current is { } memory)
			{
				if (size >= 1024 && memory.TryWriteProtected(destination, argument, size, fill))
					return CopyRequestDone;

				memory.ReleaseCopyDestination(destination, size);
			}
			return CopyRequestRunStub;
		}
		catch (Exception exception)
		{
			// As in the fault path: one store may already have released its watch, and continuing the copy after an
			// unexpected failure would lose the other store's notification.
			Environment.FailFast($"GPU copy destination release failed at 0x{destination:X} size 0x{size:X}.", exception);
			throw;
		}
	}
}
