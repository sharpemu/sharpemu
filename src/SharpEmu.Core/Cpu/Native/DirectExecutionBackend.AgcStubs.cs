// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;

namespace SharpEmu.Core.Cpu.Native;

public sealed unsafe partial class DirectExecutionBackend
{
	private static readonly bool AgcPacketStubsEnabled = AgcExports.PacketStubsEnabled;

	private static readonly bool AgcPatchStubsEnabled = AgcExports.PatchStubsEnabled;

	internal static bool IsAgcStubImport(string nid) =>
		AgcExports.TryGetPacketStubSpec(nid, out _) || AgcExports.TryGetVariablePacketStub(nid, out _) ||
		AgcExports.TryGetRegIndirectPatchStub(nid, out _) || AgcExports.TryGetPayloadAddressStub(nid) ||
		AgcExports.TryGetPrimStateStub(nid);

	internal static bool IsAgcStubAllowed(string nid, bool packetStubsEnabled, bool patchStubsEnabled, IModuleManager exports)
	{
		if (!packetStubsEnabled)
		{
			return false;
		}

		if (AgcExports.TryGetRegIndirectPatchStub(nid, out _))
		{
			return patchStubsEnabled && exports.TryGetExport(nid, out _);
		}

		if (AgcExports.TryGetPayloadAddressStub(nid) || AgcExports.TryGetPrimStateStub(nid))
		{
			return exports.TryGetExport(nid, out _);
		}

		return AgcExports.TryGetPacketStubSpec(nid, out _) || AgcExports.TryGetVariablePacketStub(nid, out _);
	}

	internal static List<byte> EmitGuestAgcStub(string nid, nint fallbackTrampoline) =>
		AgcExports.TryGetPayloadAddressStub(nid)
			? EmitGuestAgcPayloadAddressStub(fallbackTrampoline)
			: AgcExports.TryGetPrimStateStub(nid)
			? EmitGuestAgcPrimStateStub(fallbackTrampoline)
			: AgcExports.TryGetRegIndirectPatchStub(nid, out var patchSpec)
			? EmitGuestAgcRegIndirectPatchStub(patchSpec, fallbackTrampoline)
			: AgcExports.TryGetVariablePacketStub(nid, out var variableKind)
			? variableKind == AgcVariablePacketStub.ShRegisters
				? EmitGuestAgcShRegistersStub(fallbackTrampoline)
				: EmitGuestAgcVariablePacketStub(variableKind, fallbackTrampoline)
			: AgcExports.TryGetPacketStubSpec(nid, out var packetSpec)
			? EmitGuestAgcPacketStub(packetSpec, fallbackTrampoline)
			: throw new InvalidOperationException("The import has no AGC stub: " + nid);

	/// <summary>
	/// With r10 = cursor end minus cursor (bytes), leaves r10 = the available dwords exactly as
	/// <c>AgcExports.GetRemainingCommandDwords</c> computes them before the reserve: the signed byte
	/// distance divided by four (toward zero), truncated to 32 bits. An end below the cursor (a null
	/// end) therefore still has room, as titles rely on. Uses r11; changes the flags.
	/// </summary>
	private static void EmitAgcAvailableDwords(List<byte> code)
	{
		code.AddRange([0x4D, 0x8D, 0x5A, 0x03]);   // lea r11, [r10+3]
		code.AddRange([0x4D, 0x85, 0xD2]);         // test r10, r10
		code.AddRange([0x4D, 0x0F, 0x48, 0xD3]);   // cmovs r10, r11       a negative span rounds toward zero
		code.AddRange([0x49, 0xC1, 0xFA, 0x02]);   // sar r10, 2
		code.AddRange([0x45, 0x89, 0xD2]);         // mov r10d, r10d       truncated to 32 bits
	}

	/// <summary>
	/// An sceAgc builder that appends one fixed-shape packet, as guest-side code: with the command
	/// buffer in RDI it reads the cursor, the end and the reserve, declines (jumps to the import's
	/// trampoline, with every argument register intact) unless the buffer is non-null and has the room
	/// <c>AgcExports.GetRemainingCommandDwords</c> demands, stores the packet's dwords at the cursor,
	/// advances the cursor, and returns the packet's address. The stores are plain guest stores, the
	/// kind the title makes into the same buffer: a page the GPU process watches faults and is
	/// resolved from the fault address, which the managed write hooks exist to emulate. Only RAX, R10,
	/// R11 and the flags change, all caller-saved.
	/// </summary>
	internal static List<byte> EmitGuestAgcPacketStub(SharpEmu.Libs.Agc.AgcPacketStubSpec spec, nint fallbackTrampoline)
	{
		const int CursorUpOffset = 0x10;
		const int CursorDownOffset = 0x18;
		const int ReservedDwordsOffset = 0x30;
		if (spec.SizeDwords is < 1 or > 15 || spec.Words.Length != spec.SizeDwords || spec.ReturnDwordOffset >= spec.SizeDwords)
		{
			throw new ArgumentException("Unsupported AGC packet stub shape.", nameof(spec));
		}

		var code = new List<byte>(256);
		var slowPathFixups = new List<int>();
		void Emit(params byte[] bytes) => code.AddRange(bytes);
		void EmitImm32(uint value) => code.AddRange(BitConverter.GetBytes(value));
		void EmitBranchToSlowPath(byte shortOpcode)
		{
			Emit(0x0F, (byte)(shortOpcode + 0x10), 0, 0, 0, 0);
			slowPathFixups.Add(code.Count - 4);
		}

		// test rdi, rdi / jz slow: a null buffer is the export's to refuse.
		Emit(0x48, 0x85, 0xFF);
		EmitBranchToSlowPath(0x74);
		Emit(0x48, 0x8B, 0x47, CursorUpOffset);                // mov rax, [rdi+0x10]      cursor
		Emit(0x4C, 0x8B, 0x57, CursorDownOffset);              // mov r10, [rdi+0x18]      end
		Emit(0x49, 0x29, 0xC2);                                // sub r10, rax
		EmitAgcAvailableDwords(code);                          // r10 = available dwords, as the export truncates them
		Emit(0x44, 0x8B, 0x5F, ReservedDwordsOffset);          // mov r11d, [rdi+0x30]     reserve
		Emit(0x49, 0x83, 0xC3, checked((byte)spec.SizeDwords)); // add r11, size
		Emit(0x4D, 0x39, 0xDA);                                // cmp r10, r11
		EmitBranchToSlowPath(0x72);                            // jb slow: size > available - reserve

		// Loads one part of a word into r10, or into r11 when intoR11.
		void EmitPart(SharpEmu.Libs.Agc.AgcPacketStubPart part, bool intoR11)
		{
			var destination = intoR11 ? (byte)3 : (byte)2;   // r11 / r10 low three bits
			var source = (byte)part.Register;
			var rex = (byte)(0x40 | (source >= 8 ? 0x04 : 0) | 0x01);     // REX.R for r8, REX.B for r10/r11
			var modrm = (byte)(0xC0 | ((source & 7) << 3) | destination);
			if (part.ShiftRight == 0)
			{
				Emit(rex, 0x89, modrm);                                   // mov r10d/r11d, reg32
			}
			else
			{
				Emit((byte)(rex | 0x08), 0x89, modrm);                    // mov r10/r11, reg64
				Emit(0x49, 0xC1, (byte)(0xE8 | destination), checked((byte)part.ShiftRight)); // shr r10/r11, n
			}

			Emit(0x41, 0x81, (byte)(0xE0 | destination)); EmitImm32(part.Mask);                // and r10d/r11d, mask
			if (part.ShiftLeft != 0)
			{
				Emit(0x41, 0xC1, (byte)(0xE0 | destination), checked((byte)part.ShiftLeft));   // shl r10d/r11d, n
			}
		}

		// One AgcModifierSgprSlot into r10d, r11d the temporary (AgcExports.IndexIndirectRegisterLocations).
		void EmitModifierSlot(SharpEmu.Libs.Agc.AgcModifierSgprSlot slot)
		{
			if (slot.EnableMask == 0 || slot.FieldShift is < -1 or > 27 || slot.ShiftLeft is < 0 or > 31)
			{
				throw new ArgumentException("Unsupported modifier slot.", nameof(spec));
			}

			var source = (byte)slot.Register;
			var rex = (byte)(0x40 | (source >= 8 ? 0x04 : 0) | 0x01);
			// test reg32, mask / jz disabled
			if (source >= 8)
			{
				Emit(0x41);
			}

			Emit(0xF7, (byte)(0xC0 | (source & 7))); EmitImm32(slot.EnableMask);
			Emit(0x74, 0);
			var disabledFixup = code.Count - 1;
			var vgprFixup = -1;
			if (slot.DisableMask != 0)
			{
				// test reg32, disableMask / jnz disabled (the values come in VGPRs: no slot)
				if (source >= 8)
				{
					Emit(0x41);
				}

				Emit(0xF7, (byte)(0xC0 | (source & 7))); EmitImm32(slot.DisableMask);
				Emit(0x75, 0);
				vgprFixup = code.Count - 1;
			}

			if (slot.FieldShift < 0)
			{
				Emit(0x41, 0xBA); EmitImm32(1);                                                 // mov r10d, 1
			}
			else
			{
				Emit(rex, 0x89, (byte)(0xC0 | ((source & 7) << 3) | 3));                       // mov r11d, reg32
				Emit(0x41, 0xC1, 0xEB, 29);                                                     // shr r11d, 29      the stage
				Emit(0x41, 0xBA); EmitImm32(0x28);                                              // mov r10d, 0x28    stages 3 and 5
				Emit(0x45, 0x0F, 0xA3, 0xDA);                                                   // bt r10d, r11d
				Emit(0x45, 0x19, 0xD2);                                                         // sbb r10d, r10d    -1 for stages 3 and 5
				Emit(0x41, 0x81, 0xE2); EmitImm32(0x80);                                        // and r10d, 0x80
				Emit(0x41, 0x81, 0xC2); EmitImm32(0x8C);                                        // add r10d, 0x8C    the stage's base
				Emit(rex, 0x89, (byte)(0xC0 | ((source & 7) << 3) | 3));                       // mov r11d, reg32
				if (slot.FieldShift != 0)
				{
					Emit(0x41, 0xC1, 0xEB, checked((byte)slot.FieldShift));                     // shr r11d, n
				}

				Emit(0x41, 0x83, 0xE3, 0x1F);                                                   // and r11d, 0x1F
				Emit(0x45, 0x01, 0xDA);                                                         // add r10d, r11d
			}

			Emit(0xEB, 0x06);                                                                   // jmp done
			code[disabledFixup] = checked((byte)(code.Count - (disabledFixup + 1)));
			if (vgprFixup >= 0)
			{
				code[vgprFixup] = checked((byte)(code.Count - (vgprFixup + 1)));
			}

			Emit(0x41, 0xBA); EmitImm32(slot.Disabled);                                         // disabled: mov r10d, imm32
			if (slot.ShiftLeft != 0)
			{
				Emit(0x41, 0xC1, 0xE2, checked((byte)slot.ShiftLeft));                          // done: shl r10d, n
			}
		}

		for (var index = 0; index < spec.Words.Length; index++)
		{
			var word = spec.Words[index];
			var displacement = checked((byte)(index * sizeof(uint)));
			if (word.Kind == SharpEmu.Libs.Agc.AgcPacketStubWordKind.Parts && word.Parts.Length == 0)
			{
				Emit(0xC7, 0x40, displacement); EmitImm32(word.Constant);                       // mov dword [rax+disp], imm32
				continue;
			}

			switch (word.Kind)
			{
				case SharpEmu.Libs.Agc.AgcPacketStubWordKind.Parts:
					EmitPart(word.Parts[0], intoR11: false);
					for (var part = 1; part < word.Parts.Length; part++)
					{
						EmitPart(word.Parts[part], intoR11: true);
						Emit(0x45, 0x09, 0xDA);                                                 // or r10d, r11d
					}

					if (word.Constant != 0)
					{
						Emit(0x41, 0x81, 0xCA); EmitImm32(word.Constant);                       // or r10d, imm32
					}

					break;

				case SharpEmu.Libs.Agc.AgcPacketStubWordKind.AtLeastOne:
					EmitPart(word.Parts[0], intoR11: false);
					Emit(0x45, 0x85, 0xD2);                                                     // test r10d, r10d
					Emit(0x75, 0x06);                                                           // jnz +6
					Emit(0x41, 0xBA); EmitImm32(1);                                             // mov r10d, 1
					break;

				case SharpEmu.Libs.Agc.AgcPacketStubWordKind.DrawInitiator:
				{
					// bit 32 of the modifier set: 0; else (uint)modifier >> 3 & 0x20.
					var source = (byte)word.Parts[0].Register;
					var rex = (byte)(0x40 | (source >= 8 ? 0x04 : 0) | 0x01);
					Emit(rex, 0x89, (byte)(0xC0 | ((source & 7) << 3) | 2));                   // mov r10d, reg32
					Emit(0x41, 0xC1, 0xEA, 0x03);                                               // shr r10d, 3
					Emit(0x41, 0x83, 0xE2, 0x20);                                               // and r10d, 0x20
					Emit((byte)(rex | 0x08), 0x89, (byte)(0xC0 | ((source & 7) << 3) | 3));    // mov r11, reg64
					Emit(0x49, 0xC1, 0xEB, 0x20);                                               // shr r11, 32
					Emit(0x41, 0xF7, 0xC3); EmitImm32(1);                                       // test r11d, 1
					Emit(0x74, 0x03);                                                           // jz +3
					Emit(0x45, 0x31, 0xD2);                                                     // xor r10d, r10d
					if (word.Constant != 0)
					{
						Emit(0x41, 0x81, 0xCA); EmitImm32(word.Constant);                       // or r10d, imm32
					}

					break;
				}

				case SharpEmu.Libs.Agc.AgcPacketStubWordKind.ModifierSgprSlots:
				{
					// Each slot is computed into r10d (r11d the temporary) and stored, or ORed, into
					// the packet dword itself: the stage base needs both scratch registers.
					if (word.Slots.Length == 0)
					{
						throw new ArgumentException("A modifier-slot word needs a slot.", nameof(spec));
					}

					for (var slotIndex = 0; slotIndex < word.Slots.Length; slotIndex++)
					{
						EmitModifierSlot(word.Slots[slotIndex]);
						if (slotIndex == 0)
						{
							Emit(0x44, 0x89, 0x50, displacement);                               // mov [rax+disp], r10d
						}
						else
						{
							Emit(0x44, 0x09, 0x50, displacement);                               // or [rax+disp], r10d
						}
					}

					if (word.Constant != 0)
					{
						Emit(0x81, 0x48, displacement); EmitImm32(word.Constant);               // or dword [rax+disp], imm32
					}

					continue;
				}

				default:
					throw new ArgumentOutOfRangeException(nameof(spec), word.Kind, "Unknown packet word kind.");
			}

			Emit(0x44, 0x89, 0x50, displacement);                                               // mov [rax+disp], r10d
		}

		Emit(0x4C, 0x8D, 0x58, checked((byte)(spec.SizeDwords * sizeof(uint))));                // lea r11, [rax + size*4]
		Emit(0x4C, 0x89, 0x5F, CursorUpOffset);                                                 // mov [rdi+0x10], r11
		if (spec.ReturnDwordOffset != 0)
		{
			Emit(0x48, 0x83, 0xC0, checked((byte)(spec.ReturnDwordOffset * sizeof(uint))));     // add rax, offset*4
		}

		Emit(0xC3);

		foreach (var fixup in slowPathFixups)
		{
			var delta = BitConverter.GetBytes(code.Count - (fixup + 4));
			for (var i = 0; i < 4; i++)
			{
				code[fixup + i] = delta[i];
			}
		}

		// jmp qword [rip+0] with the absolute trampoline address after it.
		Emit(0xFF, 0x25, 0x00, 0x00, 0x00, 0x00);
		code.AddRange(BitConverter.GetBytes((long)fallbackTrampoline));
		return code;
	}

	/// <summary>
	/// The two variable-length register-set builders as guest-side code, on the same terms as
	/// <see cref="EmitGuestAgcPacketStub"/> (plain stores, decline to the trampoline with the arguments
	/// intact; only RAX, R8-R11 and the flags change, all caller-saved). Both decline for a null
	/// pointer, a count outside the stub's range, a buffer without room for the packet plus its
	/// reserve, and a source that overlaps the packet being written; the export handles the rest.
	/// <list type="bullet">
	/// <item>ShRegisterRange(cb, offset, values, count): offset 1..0x3FF, count 1..64; writes the marker
	/// NOP, the SET_SH_REG header, the offset and the values, and returns the SET_SH_REG packet's address.
	/// A null source reserves the payload for the caller, as the export does: nothing is copied or
	/// checked for overlap, and the count may be anything the export takes (1..0x3FFF).</item>
	/// <item>ShRegisters(cb, pairs, count): count 1..32 and the pairs' offsets consecutive ascending (the
	/// export's sort is then a no-op and it emits exactly one packet); verified before anything is
	/// written, so a decline leaves the buffer untouched.</item>
	/// </list>
	/// </summary>
	internal static List<byte> EmitGuestAgcVariablePacketStub(SharpEmu.Libs.Agc.AgcVariablePacketStub kind, nint fallbackTrampoline)
	{
		const int CursorUpOffset = 0x10;
		const int CursorDownOffset = 0x18;
		const int ReservedDwordsOffset = 0x30;
		var range = kind == SharpEmu.Libs.Agc.AgcVariablePacketStub.ShRegisterRange;
		var code = new List<byte>(320);
		var slowPathFixups = new List<int>();
		void Emit(params byte[] bytes) => code.AddRange(bytes);
		void EmitImm32(uint value) => code.AddRange(BitConverter.GetBytes(value));
		void EmitBranchToSlowPath(byte shortOpcode)
		{
			Emit(0x0F, (byte)(shortOpcode + 0x10), 0, 0, 0, 0);
			slowPathFixups.Add(code.Count - 4);
		}

		// A forward short jump to a label PatchShortForward places.
		int EmitShortForward(byte opcode)
		{
			Emit(opcode, 0);
			return code.Count - 1;
		}

		void PatchShortForward(int fixup) => code[fixup] = checked((byte)(code.Count - (fixup + 1)));

		// A backwards short jump (opcode jb 0x72) to a code offset.
		void EmitLoopBack(int target)
		{
			var delta = target - (code.Count + 2);
			if (delta < -128)
			{
				throw new InvalidOperationException("Stub loop too long.");
			}

			Emit(0x72, unchecked((byte)(sbyte)delta));
		}

		// Arguments: rdi = buffer, then (range) rsi = offset, rdx = values, rcx = count
		//                       or (registers) rsi = pairs, rdx = count.
		Emit(0x48, 0x85, 0xFF);                                       // test rdi, rdi
		EmitBranchToSlowPath(0x74);                                   // jz slow
		if (range)
		{
			Emit(0x8D, 0x46, 0xFF);                                   // lea eax, [rsi-1]
			Emit(0x3D); EmitImm32(0x3FF);                             // cmp eax, 0x3FF
			EmitBranchToSlowPath(0x73);                               // jae slow: offset outside 1..0x3FF
			Emit(0x8D, 0x41, 0xFF);                                   // lea eax, [rcx-1]
			Emit(0x48, 0x85, 0xD2);                                   // test rdx, rdx
			var nullSourceCount = EmitShortForward(0x74);             // jz null-source count
			Emit(0x83, 0xF8, (byte)(SharpEmu.Libs.Agc.AgcExports.RangeStubMaxValues - 1)); // cmp eax, max-1
			EmitBranchToSlowPath(0x77);                               // ja slow: count 0 or too many values to copy
			var countChecked = EmitShortForward(0xEB);                // jmp count-ok
			PatchShortForward(nullSourceCount);
			// A null source reserves the payload for the caller (who asks for its address and fills
			// it): nothing is copied, so any count the export takes is the stub's too.
			Emit(0x3D); EmitImm32(SharpEmu.Libs.Agc.AgcExports.RangeStubMaxReservedValues - 1); // cmp eax, max-1
			EmitBranchToSlowPath(0x77);                               // ja slow: count 0 or over the packet's limit
			PatchShortForward(countChecked);
		}
		else
		{
			Emit(0x48, 0x85, 0xF6);                                   // test rsi, rsi
			EmitBranchToSlowPath(0x74);                               // jz slow
			Emit(0x8D, 0x42, 0xFF);                                   // lea eax, [rdx-1]
			Emit(0x83, 0xF8, (byte)(SharpEmu.Libs.Agc.AgcExports.RegistersStubMaxRegisters - 1)); // cmp eax, max-1
			EmitBranchToSlowPath(0x77);                               // ja slow
		}

		Emit(0x48, 0x8B, 0x47, CursorUpOffset);                       // mov rax, [rdi+0x10]      cursor
		Emit(0x4C, 0x8B, 0x57, CursorDownOffset);                     // mov r10, [rdi+0x18]      end
		Emit(0x49, 0x29, 0xC2);                                       // sub r10, rax
		EmitAgcAvailableDwords(code);                                 // r10 = available dwords, as the export truncates them
		Emit(0x44, 0x8B, 0x5F, ReservedDwordsOffset);                 // mov r11d, [rdi+0x30]     reserve
		if (range)
		{
			Emit(0x44, 0x8D, 0x49, 0x04);                             // lea r9d, [rcx+4]         dwords: marker 2 + header 2 + values
		}
		else
		{
			Emit(0x44, 0x8D, 0x4A, 0x02);                             // lea r9d, [rdx+2]         dwords: header 2 + values
		}

		Emit(0x4D, 0x01, 0xCB);                                       // add r11, r9
		Emit(0x4D, 0x39, 0xDA);                                       // cmp r10, r11
		EmitBranchToSlowPath(0x72);                                   // jb slow: no room

		// The source must not overlap the packet area [rax, rax + r9*4). A null source has none.
		var skipOverlap = -1;
		if (range)
		{
			Emit(0x48, 0x85, 0xD2);                                   // test rdx, rdx
			skipOverlap = EmitShortForward(0x74);                     // jz ok
		}

		Emit(0x4E, 0x8D, 0x04, 0x88);                                 // lea r8, [rax + r9*4]     end of the packet
		if (range)
		{
			Emit(0x4C, 0x39, 0xC2);                                   // cmp rdx, r8
			Emit(0x73, 0x0D);                                         // jae ok                   source starts at or after the packet's end
			Emit(0x4C, 0x8D, 0x04, 0x8A);                             // lea r8, [rdx + rcx*4]    end of the source
		}
		else
		{
			Emit(0x4C, 0x39, 0xC6);                                   // cmp rsi, r8
			Emit(0x73, 0x0D);                                         // jae ok
			Emit(0x4C, 0x8D, 0x04, 0xD6);                             // lea r8, [rsi + rdx*8]    end of the pairs
		}

		Emit(0x49, 0x39, 0xC0);                                       // cmp r8, rax
		EmitBranchToSlowPath(0x77);                                   // ja slow: the source ends after the packet starts
		// ok:
		if (skipOverlap >= 0)
		{
			PatchShortForward(skipOverlap);
		}

		if (!range)
		{
			Emit(0x44, 0x8B, 0x06);                                   // mov r8d, [rsi]           first offset
			Emit(0x45, 0x89, 0xC2);                                   // mov r10d, r8d
			Emit(0x41, 0x01, 0xD2);                                   // add r10d, edx
			EmitBranchToSlowPath(0x72);                               // jc slow: the offsets would wrap
			Emit(0x45, 0x31, 0xC9);                                   // xor r9d, r9d
			var verify = code.Count;
			Emit(0x46, 0x8B, 0x14, 0xCE);                             // mov r10d, [rsi + r9*8]
			Emit(0x45, 0x89, 0xC3);                                   // mov r11d, r8d
			Emit(0x45, 0x01, 0xCB);                                   // add r11d, r9d
			Emit(0x45, 0x39, 0xDA);                                   // cmp r10d, r11d
			EmitBranchToSlowPath(0x75);                               // jne slow: not consecutive ascending
			Emit(0x41, 0xFF, 0xC1);                                   // inc r9d
			Emit(0x41, 0x39, 0xD1);                                   // cmp r9d, edx
			EmitLoopBack(verify);                                     // jb verify
		}

		if (range)
		{
			Emit(0xC7, 0x00); EmitImm32(SharpEmu.Libs.Agc.AgcExports.RangePacketNopHeader);       // mov dword [rax], nop header
			Emit(0xC7, 0x40, 0x04); EmitImm32(SharpEmu.Libs.Agc.AgcExports.RangePacketMarker);    // mov dword [rax+4], marker
			Emit(0x41, 0x89, 0xCA);                                   // mov r10d, ecx
			Emit(0x41, 0xC1, 0xE2, 0x10);                             // shl r10d, 16
			Emit(0x41, 0x81, 0xCA); EmitImm32(SharpEmu.Libs.Agc.AgcExports.SetShRegHeaderWithoutCount); // or r10d, header
			Emit(0x44, 0x89, 0x50, 0x08);                             // mov [rax+8], r10d
			Emit(0x89, 0x70, 0x0C);                                   // mov [rax+12], esi        the register offset
			Emit(0x48, 0x85, 0xD2);                                   // test rdx, rdx
			var skipCopy = EmitShortForward(0x74);                    // jz copied: the payload stays the caller's
			Emit(0x45, 0x31, 0xC0);                                   // xor r8d, r8d
			var copy = code.Count;
			Emit(0x46, 0x8B, 0x14, 0x82);                             // mov r10d, [rdx + r8*4]
			Emit(0x46, 0x89, 0x54, 0x80, 0x10);                       // mov [rax + r8*4 + 16], r10d
			Emit(0x41, 0xFF, 0xC0);                                   // inc r8d
			Emit(0x41, 0x39, 0xC8);                                   // cmp r8d, ecx
			EmitLoopBack(copy);                                       // jb copy
			PatchShortForward(skipCopy);
			Emit(0x44, 0x8D, 0x49, 0x04);                             // lea r9d, [rcx+4]
		}
		else
		{
			Emit(0x41, 0x89, 0xD2);                                   // mov r10d, edx
			Emit(0x41, 0xC1, 0xE2, 0x10);                             // shl r10d, 16
			Emit(0x41, 0x81, 0xCA); EmitImm32(SharpEmu.Libs.Agc.AgcExports.SetShRegHeaderWithoutCount); // or r10d, header
			Emit(0x44, 0x89, 0x10);                                   // mov [rax], r10d
			Emit(0x45, 0x0F, 0xB7, 0xD0);                             // movzx r10d, r8w          first offset & 0xFFFF
			Emit(0x44, 0x89, 0x50, 0x04);                             // mov [rax+4], r10d
			Emit(0x45, 0x31, 0xC9);                                   // xor r9d, r9d
			var copy = code.Count;
			Emit(0x46, 0x8B, 0x54, 0xCE, 0x04);                       // mov r10d, [rsi + r9*8 + 4]
			Emit(0x46, 0x89, 0x54, 0x88, 0x08);                       // mov [rax + r9*4 + 8], r10d
			Emit(0x41, 0xFF, 0xC1);                                   // inc r9d
			Emit(0x41, 0x39, 0xD1);                                   // cmp r9d, edx
			EmitLoopBack(copy);                                       // jb copy
			Emit(0x44, 0x8D, 0x4A, 0x02);                             // lea r9d, [rdx+2]
		}

		Emit(0x4E, 0x8D, 0x1C, 0x88);                                 // lea r11, [rax + r9*4]    the new cursor
		Emit(0x4C, 0x89, 0x5F, CursorUpOffset);                       // mov [rdi+0x10], r11
		if (range)
		{
			Emit(0x48, 0x83, 0xC0, 0x08);                             // add rax, 8               the SET_SH_REG packet, after the marker
		}

		Emit(0xC3);

		foreach (var fixup in slowPathFixups)
		{
			var delta = BitConverter.GetBytes(code.Count - (fixup + 4));
			for (var i = 0; i < 4; i++)
			{
				code[fixup + i] = delta[i];
			}
		}

		Emit(0xFF, 0x25, 0x00, 0x00, 0x00, 0x00);
		code.AddRange(BitConverter.GetBytes((long)fallbackTrampoline));
		return code;
	}

	/// <summary>
	/// sceAgcGetDataPacketPayloadAddress(out, packet, type) as guest-side code, on the same terms as
	/// <see cref="EmitGuestAgcPacketStub"/>: it stores the payload address the export stores at
	/// <c>out</c> and returns 0, and declines (jumps to the import's trampoline with every argument
	/// register intact, nothing written) for every case in which the export would not just do that:
	/// <list type="bullet">
	/// <item>an <c>out</c> or <c>packet</c> pointer below 0x10000 (null included) or at or above 2^47;</item>
	/// <item>an 8-byte <c>out</c> that crosses a 4 KiB page, and for type 0 a 4-byte header that
	/// does, so the export's partial-write and unreadable-tail answers stay its own.</item>
	/// </list>
	/// The answer: for type (the low 32 bits of RDX) 0, 0 when the header's count field is all ones,
	/// else <c>packet + 4</c>; for any other type, <c>packet + 8</c>. A pointer in range whose page is
	/// not mapped faults here where the export would answer MEMORY_FAULT, as the builder and patcher
	/// stubs fault on such a pointer. Only RAX and the flags change.
	/// </summary>
	internal static List<byte> EmitGuestAgcPayloadAddressStub(nint fallbackTrampoline)
	{
		var code = new List<byte>(128);
		var slowPathFixups = new List<int>();
		void Emit(params byte[] bytes) => code.AddRange(bytes);
		void EmitImm32(uint value) => code.AddRange(BitConverter.GetBytes(value));
		void EmitBranchToSlowPath(byte shortOpcode)
		{
			Emit(0x0F, (byte)(shortOpcode + 0x10), 0, 0, 0, 0);
			slowPathFixups.Add(code.Count - 4);
		}

		int EmitShortForward(byte opcode)
		{
			Emit(opcode, 0);
			return code.Count - 1;
		}

		void PatchShortForward(int fixup) => code[fixup] = checked((byte)(code.Count - (fixup + 1)));

		Emit(0x48, 0x81, 0xFF); EmitImm32(0x10000);                   // cmp rdi, 0x10000
		EmitBranchToSlowPath(0x72);                                     // jb slow: null or a low address
		Emit(0x48, 0x89, 0xF8);                                         // mov rax, rdi
		Emit(0x48, 0xC1, 0xE8, 0x2F);                                   // shr rax, 47
		EmitBranchToSlowPath(0x75);                                     // jnz slow: not a user address
		Emit(0x48, 0x81, 0xFE); EmitImm32(0x10000);                   // cmp rsi, 0x10000
		EmitBranchToSlowPath(0x72);                                     // jb slow
		Emit(0x48, 0x89, 0xF0);                                         // mov rax, rsi
		Emit(0x48, 0xC1, 0xE8, 0x2F);                                   // shr rax, 47
		EmitBranchToSlowPath(0x75);                                     // jnz slow
		Emit(0x89, 0xF8);                                               // mov eax, edi
		Emit(0x25); EmitImm32(0xFFF);                                   // and eax, 0xFFF
		Emit(0x3D); EmitImm32(0x1000 - sizeof(ulong));                  // cmp eax, 0xFF8
		EmitBranchToSlowPath(0x77);                                     // ja slow: the answer crosses a page
		Emit(0x85, 0xD2);                                               // test edx, edx
		var otherType = EmitShortForward(0x75);                         // jnz other
		Emit(0x89, 0xF0);                                               // mov eax, esi
		Emit(0x25); EmitImm32(0xFFF);                                   // and eax, 0xFFF
		Emit(0x3D); EmitImm32(0x1000 - sizeof(uint));                   // cmp eax, 0xFFC
		EmitBranchToSlowPath(0x77);                                     // ja slow: the header crosses a page
		Emit(0x8B, 0x06);                                               // mov eax, [rsi]           header
		Emit(0x25); EmitImm32(SharpEmu.Libs.Agc.AgcExports.PayloadAddressCountMask);  // and eax, count field
		Emit(0x3D); EmitImm32(SharpEmu.Libs.Agc.AgcExports.PayloadAddressCountMask);  // cmp eax, all ones
		var countNotFull = EmitShortForward(0x75);                      // jne inline
		Emit(0x31, 0xC0);                                               // xor eax, eax             no payload
		var storeAfterNull = EmitShortForward(0xEB);                    // jmp store
		PatchShortForward(countNotFull);
		Emit(0x48, 0x8D, 0x46, 0x04);                                   // inline: lea rax, [rsi+4]
		var storeAfterInline = EmitShortForward(0xEB);                  // jmp store
		PatchShortForward(otherType);
		Emit(0x48, 0x8D, 0x46, 0x08);                                   // other: lea rax, [rsi+8]
		PatchShortForward(storeAfterNull);
		PatchShortForward(storeAfterInline);
		Emit(0x48, 0x89, 0x07);                                         // store: mov [rdi], rax
		Emit(0x31, 0xC0);                                               // xor eax, eax
		Emit(0xC3);                                                     // ret

		foreach (var fixup in slowPathFixups)
		{
			var delta = BitConverter.GetBytes(code.Count - (fixup + 4));
			for (var i = 0; i < 4; i++)
			{
				code[fixup + i] = delta[i];
			}
		}

		Emit(0xFF, 0x25, 0x00, 0x00, 0x00, 0x00);
		code.AddRange(BitConverter.GetBytes((long)fallbackTrampoline));
		return code;
	}

	/// <summary>
	/// A register-indirect patcher (sceAgcSet{Cx,Sh,Uc}RegIndirectPatch{SetAddress,SetNumRegisters,AddRegisters})
	/// as guest-side code, on the same terms as <see cref="EmitGuestAgcPacketStub"/>: with the packet in
	/// RDI and the argument in RSI it patches a SET_*_REG_INDIRECT packet of its space in place and returns
	/// 0, and declines (jumps to the import's trampoline with every argument register intact, nothing
	/// written) for every case in which the export would not just do that:
	/// <list type="bullet">
	/// <item>a packet pointer below 0x10000 (null included) or at or above 2^47;</item>
	/// <item>a packet whose 20 bytes cross a 4 KiB page, so the export's partial-write and
	/// unreadable-tail answers stay its own: the stub reads and writes only the page it read the
	/// header from;</item>
	/// <item>a header that, masked to its length and opcode, is not the space's 5-dword packet (another
	/// space, another length, the legacy NOP layout, anything else);</item>
	/// <item>SetAddress with a null address.</item>
	/// </list>
	/// A packet pointer in range whose page is not mapped faults here where the export would answer
	/// MEMORY_FAULT, as the builder stubs fault on such a buffer pointer. Only RAX, R10, R11 and the flags
	/// change, all caller-saved.
	/// </summary>
	internal static List<byte> EmitGuestAgcRegIndirectPatchStub(SharpEmu.Libs.Agc.AgcRegIndirectPatchStubSpec spec, nint fallbackTrampoline)
	{
		const byte AddressOffset = 4;
		const byte CountOffset = 16;
		const uint PacketBytes = 20;
		var code = new List<byte>(128);
		var slowPathFixups = new List<int>();
		void Emit(params byte[] bytes) => code.AddRange(bytes);
		void EmitImm32(uint value) => code.AddRange(BitConverter.GetBytes(value));
		void EmitBranchToSlowPath(byte shortOpcode)
		{
			Emit(0x0F, (byte)(shortOpcode + 0x10), 0, 0, 0, 0);
			slowPathFixups.Add(code.Count - 4);
		}

		Emit(0x48, 0x81, 0xFF); EmitImm32(0x10000);                   // cmp rdi, 0x10000
		EmitBranchToSlowPath(0x72);                                     // jb slow: null or a low address
		Emit(0x48, 0x89, 0xF8);                                         // mov rax, rdi
		Emit(0x48, 0xC1, 0xE8, 0x2F);                                   // shr rax, 47
		EmitBranchToSlowPath(0x75);                                     // jnz slow: not a user address
		Emit(0x89, 0xF8);                                               // mov eax, edi
		Emit(0x25); EmitImm32(0xFFF);                                   // and eax, 0xFFF
		Emit(0x3D); EmitImm32(0x1000 - PacketBytes);                    // cmp eax, 0x1000 - 20
		EmitBranchToSlowPath(0x77);                                     // ja slow: the packet crosses a page
		if (spec.Kind == SharpEmu.Libs.Agc.AgcRegIndirectPatchStub.SetAddress)
		{
			Emit(0x48, 0x85, 0xF6);                                     // test rsi, rsi
			EmitBranchToSlowPath(0x74);                                 // jz slow: a null address is the export's to refuse
		}

		Emit(0x8B, 0x07);                                               // mov eax, [rdi]           header
		Emit(0x25); EmitImm32(SharpEmu.Libs.Agc.AgcExports.RegIndirectPatchHeaderMask); // and eax, length|opcode
		Emit(0x3D); EmitImm32(spec.Header & SharpEmu.Libs.Agc.AgcExports.RegIndirectPatchHeaderMask); // cmp eax, the space's
		EmitBranchToSlowPath(0x75);                                     // jne slow: not this space's 5-dword packet

		switch (spec.Kind)
		{
			case SharpEmu.Libs.Agc.AgcRegIndirectPatchStub.SetAddress:
				// [+4] = ([+4] & 3) | (address & ~3), then [+8] = address >> 32.
				Emit(0x44, 0x8B, 0x57, AddressOffset);                  // mov r10d, [rdi+4]
				Emit(0x41, 0x83, 0xE2, 0x03);                           // and r10d, 3
				Emit(0x41, 0x89, 0xF3);                                 // mov r11d, esi
				Emit(0x41, 0x83, 0xE3, 0xFC);                           // and r11d, 0xFFFFFFFC
				Emit(0x45, 0x09, 0xDA);                                 // or r10d, r11d
				Emit(0x44, 0x89, 0x57, AddressOffset);                  // mov [rdi+4], r10d
				Emit(0x49, 0x89, 0xF3);                                 // mov r11, rsi
				Emit(0x49, 0xC1, 0xEB, 0x20);                           // shr r11, 32
				Emit(0x44, 0x89, 0x5F, AddressOffset + 4);              // mov [rdi+8], r11d
				break;

			case SharpEmu.Libs.Agc.AgcRegIndirectPatchStub.SetNumRegisters:
				// [+16] = ([+16] & ~mask) | (count & mask).
				Emit(0x44, 0x8B, 0x57, CountOffset);                    // mov r10d, [rdi+16]
				Emit(0x41, 0x81, 0xE2); EmitImm32(~SharpEmu.Libs.Agc.AgcExports.RegIndirectPatchCountMask); // and r10d, ~mask
				Emit(0x41, 0x89, 0xF3);                                 // mov r11d, esi
				Emit(0x41, 0x81, 0xE3); EmitImm32(SharpEmu.Libs.Agc.AgcExports.RegIndirectPatchCountMask);  // and r11d, mask
				Emit(0x45, 0x09, 0xDA);                                 // or r10d, r11d
				Emit(0x44, 0x89, 0x57, CountOffset);                    // mov [rdi+16], r10d
				break;

			case SharpEmu.Libs.Agc.AgcRegIndirectPatchStub.AddRegisters:
				// [+16] = ([+16] & ~mask) | (([+16] + count) & mask): the sum wraps inside the field.
				Emit(0x44, 0x8B, 0x57, CountOffset);                    // mov r10d, [rdi+16]
				Emit(0x45, 0x8D, 0x1C, 0x32);                           // lea r11d, [r10 + rsi]
				Emit(0x41, 0x81, 0xE3); EmitImm32(SharpEmu.Libs.Agc.AgcExports.RegIndirectPatchCountMask);  // and r11d, mask
				Emit(0x41, 0x81, 0xE2); EmitImm32(~SharpEmu.Libs.Agc.AgcExports.RegIndirectPatchCountMask); // and r10d, ~mask
				Emit(0x45, 0x09, 0xDA);                                 // or r10d, r11d
				Emit(0x44, 0x89, 0x57, CountOffset);                    // mov [rdi+16], r10d
				break;

			default:
				throw new ArgumentOutOfRangeException(nameof(spec), spec.Kind, "Unknown register-indirect patch stub.");
		}

		Emit(0x31, 0xC0);                                               // xor eax, eax
		Emit(0xC3);                                                     // ret

		foreach (var fixup in slowPathFixups)
		{
			var delta = BitConverter.GetBytes(code.Count - (fixup + 4));
			for (var i = 0; i < 4; i++)
			{
				code[fixup + i] = delta[i];
			}
		}

		// jmp qword [rip+0] with the absolute trampoline address after it.
		Emit(0xFF, 0x25, 0x00, 0x00, 0x00, 0x00);
		code.AddRange(BitConverter.GetBytes((long)fallbackTrampoline));
		return code;
	}
}
