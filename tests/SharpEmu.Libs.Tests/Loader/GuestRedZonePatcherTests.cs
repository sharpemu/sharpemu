// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Iced.Intel;
using SharpEmu.Core.Cpu.Emulation;
using SharpEmu.Core.Loader;
using SharpEmu.Core.Memory;
using SharpEmu.HLE;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Libs.Tests.Loader;

[CollectionDefinition(GuestRedZonePatcherCollection.Name, DisableParallelization = true)]
public sealed class GuestRedZonePatcherCollection
{
    public const string Name = "GuestRedZonePatcher";
}

[Collection(GuestRedZonePatcherCollection.Name)]
public sealed class GuestRedZonePatcherTests
{
    [Theory]
    [InlineData("554889E5415741564155415453488B45C0C3", true)]
    [InlineData("554889E54883EC40488B45C0C3", false)]
    [InlineData("554889E54883EC20488B45C0C3", true)]
    [InlineData("554889E54889C4488B45F8C3", false)]
    [InlineData("554889E574044883EC20488B45F8C3", false)]
    [InlineData("554889E54883EC0875FA488B45F8C3", false)]
    [InlineData("554889E5FFE0488B45F8C3", false)]
    [InlineData("554889E55353535353488945D0FFE0C3", true)]
    [InlineData("554889E5488D45F8C3", false)]
    [InlineData("554889E5904883EC40488B45F8C3", false)]
    [InlineData("554889E55353535353488945D0C3", true)]
    [InlineData("554889E55353535353488945D8C3", false)]
    [InlineData("554889E5535353535348898550FFFFFFC3", false)]
    [InlineData("488945D0C3", false)]
    [InlineData("554889E5535353535348894424D0C3", false)]
    [InlineData("554889E5535353535348898558FFFFFFC3", true)]
    [InlineData("554889E5535353535348898557FFFFFFC3", false)]
    [InlineData("C3554889E553488945E85B5DC3", true)]                 // a function nothing in the range leads to
    [InlineData("C3554889E54883EC20488945E8C9C3", false)]
    [InlineData("554889E5488945F85DC3554889E54883EC20EBF0", true)]   // its jump into the first function undoes nothing
    [InlineData("554889E5488D45F84889305DC3", true)]                 // lea rax, [rbp-8]; mov [rax], rsi
    [InlineData("554889E5488D45F8488930E8000000005DC3", false)]
    [InlineData("554889E548894C85C05DC3", true)]                     // mov [rbp+rax*4-0x40], rcx
    [InlineData("554889E548894C85C0E8000000005DC3", false)]
    public void FrameAnalysisRequiresAProvenRedZoneAccess(string bytes, bool expected)
    {
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(Convert.FromHexString(bytes)));
        var instructions = new List<Instruction>();
        var length = (ulong)(bytes.Length / 2);
        while (decoder.IP < length) instructions.Add(decoder.Decode());
        Assert.Equal(expected, GuestStackFrameAnalysis.UsesFrameRedZone(instructions));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 1000)]
    public void GroupingPreservesIncomingBranchFromAnotherFunction(bool separateSegment, int count)
    {
        if (!OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        using var memory = new PhysicalVirtualMemory();
        var jumps = 0x40UL * (ulong)count;
        const ulong Table = 0x20000;
        var imageBase = memory.AllocateAt(0, 0x30000);
        byte[] function = [0x48, 0x89, 0x44, 0x24, 0xF8,
            0x8B, 0x81, 0, 1, 0, 0, 0xB8, 0x2A, 0, 0, 0, 0xC3];
        var jump = new byte[5];
        Assert.True(GuestRedZonePatcher.TryWriteRelativeJump(jump, imageBase + jumps, imageBase + 11));
        var header = new byte[16 + 32 * count];
        header[0] = 1;
        header[2] = 3;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), 2 * count);
        for (var index = 0; index < 2 * count; index++)
        {
            var start = imageBase + 0x40UL * (ulong)index;
            Assert.True(memory.TryWrite(start, index < count ? function : jump));
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16 + 16 * index), start);
        }

        Assert.True(memory.TryWrite(imageBase + Table, header));
        var headers = new List<ProgramHeader>
        {
            CreateProgramHeader(ProgramHeaderType.Load, ProgramHeaderFlags.Read | ProgramHeaderFlags.Execute,
                0, separateSegment ? (ulong)function.Length : 2 * jumps - 0x40 + 5),
            CreateProgramHeader(ProgramHeaderType.GnuEhFrame, ProgramHeaderFlags.Read, Table, (ulong)header.Length),
        };
        if (separateSegment)
            headers.Add(CreateProgramHeader(ProgramHeaderType.Load, ProgramHeaderFlags.Read | ProgramHeaderFlags.Execute, jumps, 5));
        var result = GuestRedZonePatcher.Patch(memory, memory, headers, imageBase, 0x30000);
        Assert.Equal((2 * count, 0), (result.Functions, result.FailedSites));
        Span<byte> target = stackalloc byte[1];
        for (var index = 0; index < count; index++)
        {
            Assert.True(memory.TryRead(imageBase + 0x40UL * (ulong)index + 11, target));
            Assert.Equal(0xB8, target[0]);
        }
    }

    [Theory]
    [InlineData(new byte[] { 0x48, 0x8B, 0x44, 0x24, 0x80 }, true)]
    [InlineData(new byte[] { 0x48, 0x8B, 0x44, 0x24, 0xF8 }, true)]
    [InlineData(new byte[] { 0x48, 0x8B, 0x44, 0x24, 0x08 }, false)]
    [InlineData(new byte[] { 0x48, 0x8B, 0x84, 0x24, 0x7F, 0xFF, 0xFF, 0xFF }, false)]
    public void RecognizesOnlyTheSystemVRedZone(byte[] instructionBytes, bool expected)
    {
        var instruction = Decode(instructionBytes);

        Assert.Equal(expected, GuestRedZonePatcher.UsesRedZone(instruction));
    }

    [Fact]
    public void RelocatesOnlyOrdinaryNonStackMemoryInstructions()
    {
        var ordinaryLoad = Decode([0x8B, 0x01]);
        var addressCalculation = Decode([0x48, 0x8D, 0x01]);
        var stackLoad = Decode([0x48, 0x8B, 0x44, 0x24, 0xF8]);

        Assert.True(GuestRedZonePatcher.IsFaultableGuestMemoryInstruction(ordinaryLoad));
        Assert.False(GuestRedZonePatcher.IsFaultableGuestMemoryInstruction(addressCalculation));
        Assert.False(GuestRedZonePatcher.IsFaultableGuestMemoryInstruction(stackLoad));
    }

    [Fact]
    public void EncodesAReachableRelativeJump()
    {
        Span<byte> destination = stackalloc byte[5];

        Assert.True(GuestRedZonePatcher.TryWriteRelativeJump(
            destination,
            instructionAddress: 0x1000,
            targetAddress: 0x1800));
        Assert.Equal(0xE9, destination[0]);
        Assert.Equal(0x7FB, BinaryPrimitives.ReadInt32LittleEndian(destination[1..]));
    }

    [Fact]
    public void RejectsAnUnreachableRelativeJump()
    {
        Span<byte> destination = stackalloc byte[5];

        Assert.False(GuestRedZonePatcher.TryWriteRelativeJump(
            destination,
            instructionAddress: 0x1000,
            targetAddress: 0x1_0000_1000));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public unsafe void PatchesWindowsLeafFunctionWhileLeavingLinuxUnchanged(bool framePointer)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        using var memory = new PhysicalVirtualMemory();
        const ulong imageSize = 0x10000;
        // Put the image at the start of a large free hole so the trampoline range beside it
        // is free too: the runtime's heaps around an arbitrary address can leave none in reach.
        const ulong holeSize = 0x4000000;
        var hole = (ulong)HostMemory.Alloc(null, (nuint)holeSize, HostMemory.MEM_RESERVE, HostMemory.PAGE_NOACCESS);
        Assert.NotEqual(0UL, hole);
        Assert.True(HostMemory.Free((void*)hole, 0, HostMemory.MEM_RELEASE));
        var imageBase = memory.AllocateAt(hole, imageSize);
        const ulong expected = 0x1122_3344_5566_7788;
        // Save a value in the red zone before the memory read.
        // Read the saved value after the memory read and return it.
        byte[] function =
        [
            0x48, 0xB8, 0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11,
            0x48, 0x89, 0x44, 0x24, 0xF8,
            0x8B, OperatingSystem.IsWindows() ? (byte)0x81 : (byte)0x87,
            0x00, 0x01, 0x00, 0x00,
            0x48, 0x8B, 0x44, 0x24, 0xF8,
            0xC3,
        ];
        if (framePointer)
        {
            function = [0x55, 0x48, 0x89, 0xE5,
                0x48, 0xB8, 0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11,
                0x48, 0x89, 0x45, 0xF8,
                0x8B, OperatingSystem.IsWindows() ? (byte)0x81 : (byte)0x87, 0, 1, 0, 0,
                0x48, 0x8B, 0x45, 0xF8, 0x5D, 0xC3];
        }
        Assert.True(memory.TryWrite(imageBase, function));

        // Define one function with absolute 64-bit pointers in the exception frame header.
        var exceptionFrameHeader = new byte[32];
        exceptionFrameHeader[0] = 1;
        exceptionFrameHeader[2] = 3;
        BinaryPrimitives.WriteUInt32LittleEndian(exceptionFrameHeader.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(exceptionFrameHeader.AsSpan(16), imageBase);
        Assert.True(memory.TryWrite(imageBase + 0x1000, exceptionFrameHeader));
        ProgramHeader[] headers =
        [
            CreateProgramHeader(ProgramHeaderType.Load, ProgramHeaderFlags.Read | ProgramHeaderFlags.Execute,
                0, (ulong)function.Length),
            CreateProgramHeader(ProgramHeaderType.GnuEhFrame, ProgramHeaderFlags.Read, 0x1000, (ulong)exceptionFrameHeader.Length),
        ];

        var result = GuestRedZonePatcher.Patch(memory, memory, headers, imageBase, imageSize);
        var patched = new byte[function.Length];
        Assert.True(memory.TryRead(imageBase, patched));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(1, result.RedZoneFunctions);
            Assert.Equal(1, result.PatchedSites);
            Assert.Equal(0, result.FailedSites);
            if (framePointer)
            {
                Assert.Equal(0xE9, patched[14]);
            }
            else
            {
                Assert.Equal(0xE9, patched[15]);
                var trampolineAddress = (ulong)((long)imageBase + 20 +
                    BinaryPrimitives.ReadInt32LittleEndian(patched.AsSpan(16)));
                var trampoline = new byte[24];
                Assert.True(memory.TryRead(trampolineAddress, trampoline));
                Assert.Equal(new byte[] { 0x48, 0x8D, 0x64, 0x24, 0x80 }, trampoline[..5]);
                Assert.Equal(function[15..21], trampoline[5..11]);
                Assert.Equal(new byte[] { 0x48, 0x8D, 0xA4, 0x24, 0x80, 0, 0, 0 }, trampoline[11..19]);
                Assert.Equal(0xE9, trampoline[19]);
                Assert.Equal(imageBase + 21, (ulong)((long)trampolineAddress + 24 +
                    BinaryPrimitives.ReadInt32LittleEndian(trampoline.AsSpan(20))));
            }
        }
        else
        {
            Assert.Equal(0, result.PatchedSites);
            Assert.Equal(function, patched);
        }

        // Run the relocated code and compare the saved red zone value.
        // The code must restore the stack pointer before it returns.
        Assert.Equal(expected, ((delegate* unmanaged<ulong, ulong>)imageBase)(imageBase));
    }

    // Only a pointer leads to the second function, so no table names it. Behind padding it is a function of its own and its
    // neighbour keeps its code, without padding the two are patched as one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public unsafe void ProtectsAFunctionThatOnlyAPointerLeadsTo(bool padded)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        byte[] neighbour = [0x8B, 0x81, 0x00, 0x01, 0x00, 0x00, 0xC3];   // mov eax, [rcx+0x100]; ret
        var start = padded ? 16 : neighbour.Length;
        byte[] code =
        [
            .. neighbour, .. Enumerable.Repeat((byte)0xCC, start - neighbour.Length),
            0x55, 0x48, 0x89, 0xE5, 0x53,                                // push rbp; mov rbp, rsp; push rbx
            0x48, 0x89, 0x4D, 0xE8,                                      // mov [rbp-0x18], rcx
            0x8B, 0x81, 0x00, 0x01, 0x00, 0x00,                          // mov eax, [rcx+0x100]
            0x48, 0x8B, 0x45, 0xE8,                                      // mov rax, [rbp-0x18]
            0x5B, 0x5D, 0xC3,                                            // pop rbx; pop rbp; ret
        ];

        using var image = PatchedImage.Create(code, []);

        Assert.Equal(1, image.Result.RedZoneFunctions);
        Assert.Equal(padded ? 2 : 1, image.Result.Functions);
        Assert.Equal((0, 0), (image.Result.FailedSites, image.Result.UnrelocatableSites));
        Assert.Equal(0xE9, image.ReadByte((ulong)start + 5));
        Assert.Equal(padded ? 0x8B : 0xE9, image.ReadByte(0));
        Assert.Equal(image.Base, ((delegate* unmanaged<ulong, ulong>)(image.Base + (ulong)start))(image.Base));
    }

    [Theory]
    [InlineData(0xC3, 2)]
    [InlineData(0x90, 1)]
    public void OnlyPaddingBehindTheEndOfAFunctionStartsAnother(byte beforeBreakpoint, int functions)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        using var image = PatchedImage.Create([.. Enumerable.Repeat((byte)0x90, 14), beforeBreakpoint, 0xCC, 0x31, 0xC0, 0xC3], []);

        Assert.Equal(functions, image.Result.Functions);
    }

    // switch (ecx) { case 0..3: return *rdx + ecx + 1; default: return 0; } where the cases alone keep data below RSP: only
    // the table shows that the frame leads into them. The sites are the load of the entry and one group for each case.
    [Fact]
    public unsafe void ProtectsRedZoneDataThatOnlyTheCasesOfASwitchUse()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var code = new List<byte>
        {
            0x55, 0x48, 0x89, 0xE5,                                      // push rbp; mov rbp, rsp
            0x83, 0xF9, 0x03, 0x77, 0,                                   // cmp ecx, 3; ja default
            0x4C, 0x8D, 0x0D, 0, 0, 0, 0,                                // lea r9, [rip + table]
            0x49, 0x63, 0x04, 0x89, 0x4C, 0x01, 0xC8, 0xFF, 0xE0,        // movsxd rax, [r9 + rcx*4]; add rax, r9; jmp rax
        };
        BinaryPrimitives.WriteInt32LittleEndian(CollectionsMarshal.AsSpan(code)[12..], SwitchTableOffset - 16);
        var table = new byte[4 * sizeof(int)];
        for (var index = 0; index < 4; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(index * sizeof(int)), code.Count - SwitchTableOffset);
            code.AddRange([
                0x48, 0x89, 0x55, 0xF8,                                  // mov [rbp-8], rdx
                0x8B, 0x02, 0x48, 0x8B, 0x4D, 0xF8,                      // mov eax, [rdx]; mov rcx, [rbp-8]
                0x83, 0xC0, (byte)(index + 1), 0x5D, 0xC3]);             // add eax, index + 1; pop rbp; ret
        }

        code.AddRange([0x31, 0xC0, 0x5D, 0xC3]);                         // default: xor eax, eax; pop rbp; ret
        code[8] = (byte)(code.Count - 4 - 9);
        using var image = PatchedImage.Create([.. code], [(0x2100, 100u)], (SwitchTableOffset, table));

        Assert.Equal((1, 0, 0), (image.Result.RedZoneFunctions, image.Result.FailedSites, image.Result.UnrelocatableSites));
        Assert.Equal(5, image.Result.PatchedSites);
        var call = (delegate* unmanaged<ulong, ulong, ulong>)image.Base;
        for (var selector = 0UL; selector < 4; selector++)
            Assert.Equal(101UL + selector, call(selector, image.Base + 0x2100));
        Assert.Equal(0UL, call(7, image.Base + 0x2100));
    }

    // Only a pointer leads to the callback right behind the function that names it, and no padding is between them. As the first
    // entry of a table its 'mov eax, -1' (B8 FF FF FF) would be the distance -72, which leads back into that function.
    [Theory]
    [InlineData(0xFF)]
    [InlineData(0xF0)]
    public unsafe void ACallbackThatBeginsWithANegativeNumberIsNoJumpTable(int low)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        const int Callback = 96;
        byte[] head =
        [
            0x48, 0x89, 0x4C, 0x24, 0xF8,                                // mov [rsp-8], rcx
            0x48, 0x8D, 0x05, Callback - 12, 0, 0, 0,                    // lea rax, [rip + callback]
        ];
        byte[] tail = [0x48, 0x8B, 0x4C, 0x24, 0xF8, 0xC3];              // mov rcx, [rsp-8]; ret
        byte[] callback =
        [
            0xB8, (byte)low, 0xFF, 0xFF, 0xFF,                           // mov eax, -1 (or -16)
            0xF0, 0x0F, 0xC1, 0x41, 0x08,                                // lock xadd [rcx+8], eax
            0x83, 0xE8, 0x01, 0xC3,                                      // sub eax, 1; ret
        ];
        using var image = PatchedImage.Create(
            [.. head, .. Enumerable.Repeat((byte)0x90, Callback - head.Length - tail.Length), .. tail, .. callback], [(0x2008, 5u)]);

        var bytes = string.Join(' ', Enumerable.Range(Callback, callback.Length).Select(offset => $"{image.ReadByte((ulong)offset):X2}"));
        Assert.False(image.ReadByte(Callback + 5) == 0xF0 && image.ReadByte(Callback + 6) == 0xE9, "a jump lies inside 'lock xadd': " + bytes);
        Assert.Equal(4UL, ((delegate* unmanaged<ulong, ulong>)(image.Base + Callback))(image.Base + 0x2000));
    }

    // With enough code in front of it, 'mov rdx, 0xFFFFFFFFFFFF' looks like two entries: the distances -17848 and -1.
    [Fact]
    public unsafe void ACallbackThatBeginsWithAWideConstantIsNoJumpTable()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        const int Callback = 0x5000;
        byte[] head =
        [
            0x48, 0x89, 0x4C, 0x24, 0xF8,                                // mov [rsp-8], rcx
            0x48, 0x8D, 0x05, 0xF4, 0x4F, 0, 0,                          // lea rax, [rip + callback]
        ];
        byte[] tail = [0x48, 0x8B, 0x4C, 0x24, 0xF8, 0xC3];              // mov rcx, [rsp-8]; ret
        byte[] callback =
        [
            0x48, 0xBA, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0,        // mov rdx, 0xFFFFFFFFFFFF
            0x48, 0x23, 0x11, 0x48, 0x89, 0xD0, 0xC3,                    // and rdx, [rcx]; mov rax, rdx; ret
        ];
        using var memory = new PhysicalVirtualMemory();
        var imageBase = memory.AllocateAt(0, 0x10000);
        PatchFunction(memory, imageBase,
            [.. head, .. Enumerable.Repeat((byte)0x90, Callback - head.Length - tail.Length), .. tail, .. callback]);

        Assert.Equal(0xFFFF_FFFF_FFFFUL, *(ulong*)(imageBase + Callback + 2));
        *(ulong*)(imageBase + 0x9000) = 0x1234_5678_9ABC_DEF0;
        Assert.Equal(0x5678_9ABC_DEF0UL, ((delegate* unmanaged<ulong, ulong>)(imageBase + Callback))(imageBase + 0x9000));
    }

    // Old toolchains put the table of a switch behind its code, where the first two entries decode as 'sar eax, 255' and
    // 'inc dword ptr [rcx - ...]'.
    [Fact]
    public unsafe void KeepsAJumpTableBehindTheCode()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        const int Table = 0x800;
        int[] entries = [unchecked((int)0xFFFFF8C1), unchecked((int)0xFFFFF981), unchecked((int)0xFFFFFA41), unchecked((int)0xFFFFFB01)];
        var code = Enumerable.Repeat((byte)0x90, Table + 24).ToArray();
        byte[] dispatch =
        [
            0x48, 0x89, 0x54, 0x24, 0xF8,                                // mov [rsp-8], rdx
            0x83, 0xE1, 0x03,                                            // and ecx, 3
            0x4C, 0x8D, 0x0D, 0, 0, 0, 0,                                // lea r9, [rip + table]
            0x49, 0x63, 0x04, 0x89, 0x4C, 0x01, 0xC8, 0xFF, 0xE0,        // movsxd rax, [r9 + rcx*4]; add rax, r9; jmp rax
        ];
        BinaryPrimitives.WriteInt32LittleEndian(dispatch.AsSpan(11), Table - 15);
        dispatch.CopyTo(code, 0);
        for (var index = 0; index < entries.Length; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(Table + index * sizeof(int)), entries[index]);
            byte[] body =
            [
                0x8B, 0x82, 0x00, 0x01, 0x00, 0x00,                      // mov eax, [rdx+0x100]
                0x03, 0x82, 0x04, 0x01, 0x00, 0x00,                      // add eax, [rdx+0x104]
                0x83, 0xC0, (byte)index,                                 // add eax, index
                0x48, 0x8B, 0x54, 0x24, 0xF8, 0xC3,                      // mov rdx, [rsp-8]; ret
            ];
            body.CopyTo(code, Table + entries[index]);
        }

        using var image = PatchedImage.Create(code, [(0x2100, 100u), (0x2104, 20u)]);

        Assert.Equal((0, 0), (image.Result.FailedSites, image.Result.UnrelocatableSites));
        for (var index = 0; index < entries.Length; index++)
            Assert.Equal(unchecked((uint)entries[index]), image.ReadUInt32((ulong)(Table + index * sizeof(int))));
        var call = (delegate* unmanaged<ulong, ulong, ulong>)image.Base;
        for (var index = 0UL; index < 4; index++)
            Assert.Equal(120UL + index, call(index, image.Base + 0x2000));
    }

    // A pointer that the function jumps to behind the end of its frame is another function's; an offset added to a base can
    // be a case of a switch, anywhere in this one.
    [Theory]
    [InlineData("4889D0", 0)] // mov rax, rdx
    [InlineData("4801D0", 1)] // add rax, rdx
    public unsafe void OnlyAPointerJumpBehindTheEndOfTheFrameLeavesTheFunction(string pointer, int refused)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        byte[] code =
        [
            0x48, 0x89, 0x4C, 0x24, 0xF8,                                // mov [rsp-8], rcx
            0x48, 0x85, 0xD2, 0x75, 0x0B,                                // test rdx, rdx; jne tail
            0x8B, 0x01, 0x83, 0xC0, 0x01,                                // mov eax, [rcx]; add eax, 1
            0x48, 0x8B, 0x4C, 0x24, 0xF8, 0xC3,                          // mov rcx, [rsp-8]; ret
            0x53, .. Convert.FromHexString(pointer), 0x5B, 0xFF, 0xE0,   // tail: push rbx; ...; pop rbx; jmp rax
        ];
        using var image = PatchedImage.Create(code, [(0x100, 41u), (0x200, 0xC3C88948u)]); // mov rax, rcx; ret

        Assert.Equal((1 - refused, refused), (image.Result.PatchedSites, image.Result.IndirectBranchRefusals));
        var call = (delegate* unmanaged<ulong, ulong, ulong>)image.Base;
        Assert.Equal(42UL, call(image.Base + 0x100, 0));
        if (refused == 0)
            Assert.Equal(image.Base + 0x100, call(image.Base + 0x100, image.Base + 0x200));
    }

    [Fact]
    public unsafe void AShortAccessBetweenInstructionsThatStayTakesARelay()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var code = GuestRedZoneCacheTests.ShortLoadFunction();
        using var image = PatchedImage.Create(code, [(0x100, 1u)]);

        Assert.Equal((2, 0, 0), (image.Result.PatchedSites, image.Result.FailedSites, image.Result.UnrelocatableSites));
        // The span at 5 needs its first five bytes for its own jump.
        Assert.Equal((0xE9, 0xE9, 0xEB, 0xF0), (image.ReadByte(5), image.ReadByte(10), image.ReadByte(24), image.ReadByte(25)));
        Assert.Equal(image.Base + image.ReadUInt32(0), ((delegate* unmanaged<ulong, ulong>)image.Base)(image.Base));
    }

    // The second load has no room of its own, but the span that the third one builds backwards covers it.
    [Fact]
    public unsafe void AnAccessInsideALaterSpanTakesNoRelay()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        byte[] code =
        [
            0x48, 0x89, 0x4C, 0x24, 0xF8,                                // mov [rsp-8], rcx
            0x8B, 0x81, 0x00, 0x01, 0x00, 0x00,                          // mov eax, [rcx+0x100]
            0x8B, 0x91, 0x00, 0x01, 0x00, 0x00,                          // mov edx, [rcx+0x100]
            0x85, 0xC0, 0x74, 0x00,                                      // test eax, eax; je first
            0x89, 0xC2, 0x03, 0x01, 0x03, 0x11,                          // first: mov edx, eax; add eax, [rcx]; add edx, [rcx]
            0x48, 0x8B, 0x4C, 0x24, 0xF8, 0x01, 0xD0, 0xC3,              // mov rcx, [rsp-8]; add eax, edx; ret
        ];
        using var image = PatchedImage.Create(code, [(0x100, 5u)]);

        Assert.Equal((2, 0, 0), (image.Result.PatchedSites, image.Result.FailedSites, image.Result.UnrelocatableSites));
        Assert.Equal((0xE9, 0x90), (image.ReadByte(21), image.ReadByte(26)));
        Assert.Equal(unchecked(2 * (5 + image.ReadUInt32(0))),
            (uint)((delegate* unmanaged<ulong, ulong>)image.Base)(image.Base));
    }

    // No freed bytes in reach, or an instruction of one byte: the access stays as it is and is counted.
    [Theory]
    [InlineData(200, 0x8B)]
    [InlineData(3, 0xAC)]
    public void AShortAccessThatNoRelayServesIsReported(int distance, byte opcode)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        byte[] code =
        [
            0x48, 0x89, 0x4C, 0x24, 0xF8,                                // mov [rsp-8], rcx
            0x8B, 0x81, 0x00, 0x01, 0x00, 0x00,                          // mov eax, [rcx+0x100]
            0x8B, 0x91, 0x00, 0x01, 0x00, 0x00,                          // mov edx, [rcx+0x100]
            0xE9, 0, 0, 0, 0, .. Enumerable.Repeat((byte)0xCC, distance), // jmp load
            .. opcode == 0xAC ? new byte[] { 0xAC } : [0x8B, 0x11],      // load: lodsb, or mov edx, [rcx]
            0x48, 0x8B, 0x4C, 0x24, 0xF8, 0xC3,                          // mov rcx, [rsp-8]; ret
        ];
        code[18] = (byte)distance;
        using var image = PatchedImage.Create(code, []);

        Assert.Equal((1, 1, 1), (image.Result.PatchedSites, image.Result.UnrelocatableSites, image.Result.StackRefusals));
        Assert.Equal(opcode, image.ReadByte((ulong)(22 + distance)));
    }

    // Windows saves the vector registers of a faulting thread right below its stack pointer.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public unsafe void AFaultKeepsTheRedZoneOfAFunctionThatOnlyAPointerLeadsTo(bool relayed)
    {
        if (!OperatingSystem.IsWindows() || !Avx2.IsSupported)
            return;

        using var memory = new PhysicalVirtualMemory();
        var imageBase = memory.AllocateAt(0, 0x10000);
        var guardedAddress = imageBase + 0x4000;
        const int Start = 16;
        const int Slots = 16;
        var assembler = new Assembler(64);
        assembler.push(rbp);
        assembler.mov(rbp, rsp);
        assembler.vpcmpeqd(xmm0, xmm0, xmm0);
        // The caller owns the lower halves.
        foreach (var register in new[] { ymm6, ymm7, ymm8, ymm9, ymm10, ymm11, ymm12, ymm13, ymm14, ymm15 })
            assembler.vinserti128(register, register, xmm0, 1);
        if (Avx512F.IsSupported)
        {
            foreach (var register in new[] { zmm16, zmm17, zmm24, zmm25, zmm28, zmm29, zmm30, zmm31 })
                assembler.vpternlogd(register, register, register, 0xFF);
        }

        for (var slot = 1; slot <= Slots; slot++) assembler.mov(__qword_ptr[rbp - 8 * slot], rcx);
        var load = assembler.CreateLabel();
        if (relayed) assembler.jmp(load);
        assembler.Label(ref load);
        assembler.mov(rax, __qword_ptr[rcx]);
        if (relayed) assembler.mov(rdx, __qword_ptr[rsp - 8]);
        for (var slot = 1; slot <= Slots; slot++)
        {
            assembler.mov(rdx, __qword_ptr[rbp - 8 * slot]);
            assembler.xor(rdx, rcx);
            assembler.or(rax, rdx);
        }

        assembler.vzeroupper();
        assembler.pop(rbp);
        assembler.ret();
        using var function = new MemoryStream();
        assembler.Assemble(new StreamCodeWriter(function), imageBase + Start);
        var result = PatchFunction(memory, imageBase, [0xC3, .. Enumerable.Repeat((byte)0xCC, Start - 1), .. function.ToArray()]);
        Assert.Equal((1, 0, 0), (result.RedZoneFunctions, result.FailedSites, result.UnrelocatableSites));

        using var page = new GuardedPage(memory, guardedAddress, imageBase + 0x6000);
        Assert.Equal(0UL, ((delegate* unmanaged<ulong, ulong>)(imageBase + Start))(guardedAddress));
    }

    // Demon's Souls FUN_800ad8fe0: a four-byte compare followed by JZ had no room
    // for the jump, so a fault there let Windows overwrite the saved red-zone pointer.
    [Theory]
    [InlineData(1u, 0x1122_3344_5566_7788UL)]
    [InlineData(0u, 0UL)]
    public unsafe void PatchesShortAccessFollowedByConditionalBranch(uint value, ulong expected)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var argument = OperatingSystem.IsWindows() ? (byte)0x79 : (byte)0x7F;
        byte[] function =
        [
            0x48, 0xB8, 0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11, // mov rax, value
            0x48, 0x89, 0x44, 0x24, 0xF8,                               // mov [rsp-8], rax
            0x83, argument, 0x40, 0x00,                                 // cmp dword [arg+0x40], 0
            0x74, 0x06,                                                 // jz zero
            0x48, 0x8B, 0x44, 0x24, 0xF8,                               // mov rax, [rsp-8]
            0xC3,                                                       // ret
            0x31, 0xC0,                                                 // zero: xor eax, eax
            0xC3,                                                       // ret
        ];

        using var image = PatchedImage.Create(function, [(0x40, value)]);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(1, image.Result.PatchedSites);
            Assert.Equal(0xE9, image.ReadByte(15));
        }

        Assert.Equal(expected, ((delegate* unmanaged<ulong, ulong>)image.Base)(image.Base));
    }

    [Fact]
    public unsafe void PatchesShortAccessBeforeBranchTargetFromThePreviousInstruction()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var argument = OperatingSystem.IsWindows() ? (byte)0x91 : (byte)0x97;
        byte[] function =
        [
            0x48, 0xB8, 0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11,
            0x48, 0x89, 0x44, 0x24, 0xF8,
            0x48, 0x8D, argument, 0x00, 0x20, 0x00, 0x00,
            0xB8, 0xFE, 0xFF, 0xFF, 0xFF,
            0x21, 0x02,
            0x48, 0x8B, 0x44, 0x24, 0xF8,
            0xC3,
            0xEB, 0xF8,
        ];

        using var image = PatchedImage.Create(function, [(0x2000, 7u)]);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(1, image.Result.PatchedSites);
            Assert.Equal(0xE9, image.ReadByte(22));
        }

        Assert.Equal(0x1122_3344_5566_7788UL, ((delegate* unmanaged<ulong, ulong>)image.Base)(image.Base));
        Assert.Equal(6u, image.ReadUInt32(0x2000));
    }

    [Fact]
    public unsafe void LeavesShortAccessBeforeBranchTargetUnchangedWhenAnIndirectBranchIsUnresolved()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var argument = OperatingSystem.IsWindows() ? (byte)0x91 : (byte)0x97;
        byte[] function =
        [
            0x48, 0xB8, 0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11,
            0x48, 0x89, 0x44, 0x24, 0xF8,
            0x48, 0x8D, argument, 0x00, 0x20, 0x00, 0x00,
            0xB8, 0xFE, 0xFF, 0xFF, 0xFF,
            0x21, 0x02,
            0x48, 0x8B, 0x44, 0x24, 0xF8,
            0xC3,
            0xEB, 0xF8,
            0xFF, 0xE0,
        ];

        using var image = PatchedImage.Create(function, [(0x2000, 7u)]);
        Assert.Equal(0, image.Result.PatchedSites);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(1, image.Result.RedZoneFunctions);
            Assert.Equal(1, image.Result.UnrelocatableSites);
            Assert.Equal(1, image.Result.IndirectBranchRefusals);
        }

        for (var index = 0; index < function.Length; index++)
        {
            Assert.Equal(function[index], image.ReadByte((ulong)index));
        }

        Assert.Equal(0x1122_3344_5566_7788UL, ((delegate* unmanaged<ulong, ulong>)image.Base)(image.Base));
        Assert.Equal(6u, image.ReadUInt32(0x2000));
    }

    [Theory]
    [InlineData(8, 4)]
    [InlineData(0, 63)]
    public unsafe void ExtractRewriteRunsRelocatedWithoutAFault(int length, int index)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !Sse4aRewrite.IsRequired) return;
        var loadDestination = OperatingSystem.IsWindows() ? (byte)0x91 : (byte)0x97;
        var loadControl = OperatingSystem.IsWindows() ? (byte)0xA9 : (byte)0xAF;
        byte[] function =
        [
            0xF3, 0x0F, 0x6F, loadDestination, 0x00, 0x20, 0x00, 0x00,
            0xF3, 0x0F, 0x6F, loadControl, 0x10, 0x20, 0x00, 0x00,
            0x66, 0x0F, 0x79, 0xD5,                         // extrq xmm2,xmm5
            0x66, 0x48, 0x0F, 0x7E, 0xD0,                   // movq rax,xmm2
            0xF3, 0x0F, 0x7F, loadDestination, 0x20, 0x20, 0x00, 0x00,
            0xC3,
        ];
        const ulong low = 0xA00E_8965_2C7A_6E65;
        const ulong high = 0xEB14_B4C0_0000_0000;
        var control = (uint)length | ((uint)index << 8);
        using var image = PatchedImage.Create(function,
            [(0x2000, unchecked((uint)low)), (0x2004, (uint)(low >> 32)), (0x2008, unchecked((uint)high)), (0x200C, (uint)(high >> 32)),
             (0x2010, control), (0x2028, 0xFFFF_FFFFu)]);
        if (Sse4aRewrite.IsRequired)
        {
            Assert.Equal(1, image.Result.Sse4aRewrites);
            Assert.Equal(1, image.Result.Sse4aCandidates);
            Assert.Equal(0, image.Result.ShaInstructionCount);
            Assert.Equal(0xE9, image.ReadByte(16));
        }

        var expected = Sse4aBitFieldEmulator.ExtractBitField(low, length, index);
        Assert.Equal(expected, ((delegate* unmanaged<ulong, ulong>)image.Base)(image.Base));
        Assert.Equal(0u, image.ReadUInt32(0x2028));
    }

    [Theory]
    [InlineData(8, 8)]
    [InlineData(0, 0)]
    [InlineData(20, 50)]
    public unsafe void InsertRewriteRunsRelocatedWithoutAFault(int length, int index)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !Sse4aRewrite.IsRequired) return;
        var loadDestination = OperatingSystem.IsWindows() ? (byte)0x91 : (byte)0x97;
        var loadSource = OperatingSystem.IsWindows() ? (byte)0xA9 : (byte)0xAF;
        byte[] function =
        [
            0xF3, 0x0F, 0x6F, loadDestination, 0x00, 0x20, 0x00, 0x00,
            0xF3, 0x0F, 0x6F, loadSource, 0x10, 0x20, 0x00, 0x00,
            0xF2, 0x0F, 0x78, 0xD5, (byte)length, (byte)index, // insertq xmm2,xmm5,length,index
            0x66, 0x48, 0x0F, 0x7E, 0xD0,                   // movq rax,xmm2
            0xF3, 0x0F, 0x7F, loadDestination, 0x20, 0x20, 0x00, 0x00,
            0xC3,
        ];
        const ulong low = 0xA00E_8965_2C7A_6E65;
        const ulong high = 0xEB14_B4C0_0000_0000;
        const ulong source = 0x0123_4567_89AB_CDEF;
        using var image = PatchedImage.Create(function,
            [(0x2000, unchecked((uint)low)), (0x2004, (uint)(low >> 32)), (0x2008, unchecked((uint)high)), (0x200C, (uint)(high >> 32)),
             (0x2010, unchecked((uint)source)), (0x2014, (uint)(source >> 32)), (0x2028, 0xFFFF_FFFFu)]);
        Assert.Equal(1, image.Result.Sse4aRewrites);
        Assert.Equal(1, image.Result.Sse4aCandidates);
        Assert.Equal(0, image.Result.ShaInstructionCount);
        Assert.Equal(0xE9, image.ReadByte(16));

        var expected = Sse4aBitFieldEmulator.InsertBitField(low, source, length, index);
        Assert.Equal(expected, ((delegate* unmanaged<ulong, ulong>)image.Base)(image.Base));
        Assert.Equal(0u, image.ReadUInt32(0x2028));
    }

    [Fact]
    public void ExtractCountersIncludeEveryInstructionInAGroupedSpan()
    {
        if (!Sse4aRewrite.IsRequired) return;
        byte[] function = [0x66, 0x0F, 0x79, 0xD5, 0x66, 0x0F, 0x79, 0xD5, 0xC3];
        using var image = PatchedImage.Create(function, []);
        Assert.Equal(2, image.Result.Sse4aCandidates);
        Assert.Equal(2, image.Result.Sse4aRewrites);
        Assert.Equal(0, image.Result.ShaInstructionCount);
        Assert.Equal(1, image.Result.PatchedSites);
    }

    // A switch compiled as 'cmp; ja; lea table; movsxd; add; jmp' often has the spills of its arguments between the bounds check and the table
    // load. The table and its four targets are still known, so the short accesses of the cases can borrow the instructions that follow them.
    [Theory]
    [InlineData(null)]
    [InlineData("4989C1")] // mov r9, rax before overwriting rax with the offset
    public unsafe void PatchesShortAccessesInASwitchWhoseSetupSpillsRegisters(string? saveBase)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var function = BuildSwitchFunction([0x48, 0x89, 0x4C, 0x24, 0xD0],
            saveBase is null ? null : Convert.FromHexString(saveBase));
        using var image = PatchedImage.Create(function.Code, [(0x2100, 100u)], (SwitchTableOffset, function.Table));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(1, image.Result.RedZoneFunctions);
            Assert.Equal(0, image.Result.UnrelocatableSites);
            Assert.Equal(0, image.Result.IndirectBranchRefusals);
            Assert.Equal(0, image.Result.FailedSites);
            Assert.True(image.Result.PatchedSites >= 4);
        }

        if (OperatingSystem.IsWindows())
        {
            var call = (delegate* unmanaged<ulong, ulong, ulong>)image.Base;
            for (var selector = 0UL; selector < 4; selector++)
            {
                Assert.Equal(101UL + selector, call(selector, image.Base + 0x2100));
            }

            Assert.Equal(0UL, call(7, image.Base + 0x2100));
        }
    }

    [Theory]
    [InlineData(null)]           // changed selector
    [InlineData("4989D1")]       // unrelated base
    [InlineData("4189C1")]       // truncated base
    [InlineData("4989C148FFC0")] // base changed after the copy
    public void KeepsRefusingASwitchWithAnUnprovenSelectorOrBase(string? saveBase)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var function = saveBase is null ? BuildSwitchFunction([0x48, 0x89, 0xD1])
            : BuildSwitchFunction([0x48, 0x89, 0x4C, 0x24, 0xD0], Convert.FromHexString(saveBase));
        using var image = PatchedImage.Create(function.Code, [(0x2100, 100u)], (SwitchTableOffset, function.Table));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(0, image.Result.PatchedSites);
            Assert.True(image.Result.IndirectBranchRefusals >= 4);
        }
    }

    // A switch inside a loop loads its table address once, before the loop. Each case's short store borrows the jump
    // that follows it, which needs the table's targets: the base is the one LEA that reaches the table load.
    [Fact]
    public unsafe void PatchesShortAccessesInASwitchWhoseTableAddressIsLoadedBeforeTheLoop()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var function = BuildLoopSwitchFunction(clobberBase: false);
        using var image = PatchedImage.Create(function.Code, [(0x2100, 0x0302_0100u), (0x2200, 0u)], (SwitchTableOffset, function.Table));
        if (!OperatingSystem.IsWindows())
            return;

        Assert.Equal(1, image.Result.RedZoneFunctions);
        Assert.Equal(0, image.Result.UnrelocatableSites);
        Assert.Equal(0, image.Result.FailedSites);
        Assert.Equal(6, image.Result.PatchedSites);
        var call = (delegate* unmanaged<ulong, ulong, ulong>)image.Base;
        Assert.Equal(image.Base + 0x2100, call(image.Base + 0x2100, image.Base + 0x2200));
        Assert.Equal(15u, image.ReadUInt32(0x2200));
    }

    // A case that writes the base register gives the load a second definition, so the table stays unresolved.
    [Fact]
    public void KeepsRefusingALoopSwitchWhoseCaseWritesTheTableRegister()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var function = BuildLoopSwitchFunction(clobberBase: true);
        using var image = PatchedImage.Create(function.Code, [(0x2100, 0x0302_0100u), (0x2200, 0u)], (SwitchTableOffset, function.Table));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(1, image.Result.PatchedSites);
            Assert.Equal(4, image.Result.IndirectBranchRefusals);
        }
    }

    // A compiler copies the bounded selector into the register that indexes the table; the copy is as bounded as its source, and the
    // table address, loaded far above the switch, is the one LEA that reaches it.
    [Theory]
    [InlineData(SelectorShape.Copy32)]
    [InlineData(SelectorShape.SelfCopy32)]
    [InlineData(SelectorShape.StackReload)]
    [InlineData(SelectorShape.MoveBeforeTheBranch)]
    [InlineData(SelectorShape.Widened)]
    [InlineData(SelectorShape.WidenedBeforeCompare)]
    public unsafe void ResolvesASwitchWhoseSelectorIsCopiedAfterTheBoundsCheck(SelectorShape shape)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var function = BuildFarBaseSwitchFunction(shape, TableBase.Single);
        using var image = PatchedImage.Create(function.Code, [(0x2100, 100u)], (SwitchTableOffset, function.Table));
        if (!OperatingSystem.IsWindows())
            return;

        Assert.Equal(1, image.Result.RedZoneFunctions);
        Assert.Equal(0, image.Result.IndirectBranchRefusals);
        Assert.Equal(0, image.Result.UnrelocatableSites);
        Assert.Equal(0, image.Result.FailedSites);
        var call = (delegate* unmanaged<ulong, ulong, ulong>)image.Base;
        for (var selector = 0UL; selector < 4; selector++)
        {
            Assert.Equal(101UL + selector, call(selector, image.Base + 0x2100));
        }

        Assert.Equal(0UL, call(7, image.Base + 0x2100));
    }

    // A 64-bit copy keeps the upper half of the selector, which a 32-bit compare did not bound, and a reload from another slot
    // than the one stored before the compare reads an unbounded value.
    [Theory]
    [InlineData(SelectorShape.Copy64UnderCompare32)]
    [InlineData(SelectorShape.ReloadOtherSlot)]
    [InlineData(SelectorShape.SelectorWrittenBeforeTheBranch)]
    [InlineData(SelectorShape.Copy32UnderCompare8)]
    [InlineData(SelectorShape.WidenedOtherByte)]
    [InlineData(SelectorShape.ChangedAfterWidening)]
    public void KeepsRefusingASwitchWhoseCopiedSelectorIsNotBounded(SelectorShape shape)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var function = BuildFarBaseSwitchFunction(shape, TableBase.Single);
        using var image = PatchedImage.Create(function.Code, [(0x2100, 100u)], (SwitchTableOffset, function.Table));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(image.Result.IndirectBranchRefusals >= 4);
        }
    }

    // The same table address loaded on two paths is one definition, so the function's switch still has a single table.
    [Fact]
    public unsafe void ResolvesASwitchWhoseTableAddressIsLoadedOnTwoPaths()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var function = BuildFarBaseSwitchFunction(SelectorShape.Copy32, TableBase.RepeatedSameAddress);
        using var image = PatchedImage.Create(function.Code, [(0x2100, 100u)], (SwitchTableOffset, function.Table));
        if (!OperatingSystem.IsWindows())
            return;

        Assert.Equal(1, image.Result.RedZoneFunctions);
        Assert.Equal(0, image.Result.IndirectBranchRefusals);
        Assert.Equal(0, image.Result.UnrelocatableSites);
        Assert.Equal(0, image.Result.FailedSites);
        var call = (delegate* unmanaged<ulong, ulong, ulong>)image.Base;
        for (var selector = 0UL; selector < 4; selector++)
        {
            Assert.Equal(101UL + selector, call(selector, image.Base + 0x2100));
        }
    }

    // Two different addresses reach the load: the targets depend on the path, so the switch stays unresolved.
    [Fact]
    public void KeepsRefusingASwitchWhoseTableAddressDiffersBetweenPaths()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var function = BuildFarBaseSwitchFunction(SelectorShape.Copy32, TableBase.RepeatedOtherAddress);
        using var image = PatchedImage.Create(function.Code, [(0x2100, 100u)], (SwitchTableOffset, function.Table));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(image.Result.IndirectBranchRefusals >= 4);
        }
    }

    // The table address reaches the load through a register copy of the one LEA that defines the copied register.
    [Theory]
    [InlineData(TableBase.CopiedFromOneLea)]
    [InlineData(TableBase.CopiedNextToTheLoad)]
    public unsafe void ResolvesASwitchWhoseTableAddressIsCopiedFromAnotherRegister(TableBase tableBase)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var function = BuildFarBaseSwitchFunction(SelectorShape.Copy32, tableBase);
        using var image = PatchedImage.Create(function.Code, [(0x2100, 100u)], (SwitchTableOffset, function.Table));
        if (!OperatingSystem.IsWindows())
            return;

        Assert.Equal(1, image.Result.RedZoneFunctions);
        Assert.Equal(0, image.Result.IndirectBranchRefusals);
        Assert.Equal(0, image.Result.UnrelocatableSites);
        Assert.Equal(0, image.Result.FailedSites);
        var call = (delegate* unmanaged<ulong, ulong, ulong>)image.Base;
        for (var selector = 0UL; selector < 4; selector++)
        {
            Assert.Equal(101UL + selector, call(selector, image.Base + 0x2100));
        }

        Assert.Equal(0UL, call(7, image.Base + 0x2100));
    }

    // A copy of a register that two LEAs of different addresses reach, or that holds an unknown value, names no table.
    [Theory]
    [InlineData(TableBase.CopiedFromTwoOtherLeas)]
    [InlineData(TableBase.CopiedFromUnknown)]
    public void KeepsRefusingASwitchWhoseCopiedTableAddressIsNotOneKnownAddress(TableBase tableBase)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var function = BuildFarBaseSwitchFunction(SelectorShape.Copy32, tableBase);
        using var image = PatchedImage.Create(function.Code, [(0x2100, 100u)], (SwitchTableOffset, function.Table));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(image.Result.IndirectBranchRefusals >= 4);
        }
    }

    public enum SelectorShape
    {
        Copy32,
        SelfCopy32,
        StackReload,
        Copy64UnderCompare32,
        ReloadOtherSlot,
        MoveBeforeTheBranch,
        SelectorWrittenBeforeTheBranch,
        Widened,
        WidenedBeforeCompare,
        Copy32UnderCompare8,
        WidenedOtherByte,
        ChangedAfterWidening,
    }

    public enum TableBase
    {
        Single,
        RepeatedSameAddress,
        RepeatedOtherAddress,
        CopiedFromOneLea,
        CopiedFromTwoOtherLeas,
        CopiedFromUnknown,
        CopiedNextToTheLoad,
    }

    // switch (ecx) { case 0..3: return *rdx + ecx + 1; default: return 0; } with the table address in r8 loaded more than sixteen
    // instructions above the jump, and the selector handed to the table load through 'shape' (Windows argument registers).
    private static (byte[] Code, byte[] Table) BuildFarBaseSwitchFunction(SelectorShape shape, TableBase tableBase)
    {
        var code = new List<byte>();
        var leaOffsets = new List<int>();
        // 'destination' 0 is r8, 1 is r11 (the register a later 'mov r8, r11' copies from).
        void AddLea(int tableDelta, int destination = 0)
        {
            leaOffsets.Add(code.Count);
            code.AddRange(destination == 0 ? [0x4C, 0x8D, 0x05, 0, 0, 0, 0] : [0x4C, 0x8D, 0x1D, 0, 0, 0, 0]); // lea r8/r11, [rip + table]
            BinaryPrimitives.WriteInt32LittleEndian(
                CollectionsMarshal.AsSpan(code).Slice(code.Count - 4),
                SwitchTableOffset + tableDelta - code.Count);
        }

        if (tableBase == TableBase.Single)
        {
            AddLea(0);
        }
        else if (tableBase == TableBase.CopiedFromOneLea)
        {
            AddLea(0, 1);
            code.AddRange([0x4D, 0x89, 0xD8]);                      // mov r8, r11
        }
        else if (tableBase == TableBase.CopiedFromTwoOtherLeas)
        {
            code.AddRange([0x48, 0x85, 0xD2]);                      // test rdx, rdx
            code.AddRange([0x74, 0x09]);                            // je second
            AddLea(0, 1);
            code.AddRange([0xEB, 0x07]);                            // jmp join
            AddLea(16, 1);
            code.AddRange([0x4D, 0x89, 0xD8]);                      // join: mov r8, r11
        }
        else if (tableBase == TableBase.CopiedFromUnknown)
        {
            code.AddRange([0x49, 0x89, 0xD3]);                      // mov r11, rdx
            code.AddRange([0x4D, 0x89, 0xD8]);                      // mov r8, r11
        }
        else if (tableBase != TableBase.CopiedNextToTheLoad)
        {
            code.AddRange([0x48, 0x85, 0xD2]);                      // test rdx, rdx
            code.AddRange([0x74, 0x09]);                            // je second
            AddLea(0);
            code.AddRange([0xEB, 0x07]);                            // jmp join
            AddLea(tableBase == TableBase.RepeatedOtherAddress ? 16 : 0);
        }

        code.AddRange(Enumerable.Repeat((byte)0x90, 20));           // join: nop x 20
        code.AddRange([0x48, 0x89, 0x54, 0x24, 0xD8]);              // mov [rsp-0x28], rdx
        if (shape is SelectorShape.StackReload or SelectorShape.ReloadOtherSlot)
        {
            code.AddRange([0x89, 0x4C, 0x24, 0xC8]);                // mov [rsp-0x38], ecx
        }

        if (shape is SelectorShape.WidenedBeforeCompare or SelectorShape.ChangedAfterWidening)
        {
            code.AddRange([0x44, 0x0F, 0xB6, 0xC9]);                // movzx r9d, cl
        }

        if (shape == SelectorShape.ChangedAfterWidening)
        {
            code.AddRange([0xFF, 0xC1]);                            // inc ecx
        }

        code.AddRange(shape switch
        {
            SelectorShape.Widened or SelectorShape.WidenedBeforeCompare or SelectorShape.Copy32UnderCompare8 or
                SelectorShape.ChangedAfterWidening => [0x80, 0xF9, 0x03], // cmp cl, 3
            SelectorShape.WidenedOtherByte => [0x80, 0xFD, 0x03],   // cmp ch, 3
            _ => (byte[])[0x83, 0xF9, 0x03],                        // cmp ecx, 3
        });
        if (shape == SelectorShape.MoveBeforeTheBranch)
        {
            code.AddRange([0x41, 0x89, 0xD2]);                      // mov r10d, edx
        }
        else if (shape == SelectorShape.SelectorWrittenBeforeTheBranch)
        {
            code.AddRange([0x89, 0xD1]);                            // mov ecx, edx
        }

        var boundsBranch = code.Count;
        code.AddRange([0x77, 0x00]);                                // ja default
        if (tableBase == TableBase.CopiedNextToTheLoad)
        {
            AddLea(0, 1);
            code.AddRange([0x4D, 0x89, 0xD8]);                      // mov r8, r11
        }

        switch (shape)
        {
            case SelectorShape.Widened:
            case SelectorShape.WidenedOtherByte:
                code.AddRange([0x44, 0x0F, 0xB6, 0xC9]);            // movzx r9d, cl
                code.AddRange([0x4B, 0x63, 0x04, 0x88]);            // movsxd rax, [r8 + r9*4]
                break;
            case SelectorShape.WidenedBeforeCompare:
            case SelectorShape.ChangedAfterWidening:
                code.AddRange([0x4B, 0x63, 0x04, 0x88]);            // movsxd rax, [r8 + r9*4]
                break;
            case SelectorShape.Copy32UnderCompare8:
            case SelectorShape.Copy32:
            case SelectorShape.MoveBeforeTheBranch:
            case SelectorShape.SelectorWrittenBeforeTheBranch:
                code.AddRange([0x41, 0x89, 0xC9]);                  // mov r9d, ecx
                code.AddRange([0x4B, 0x63, 0x04, 0x88]);            // movsxd rax, [r8 + r9*4]
                break;
            case SelectorShape.Copy64UnderCompare32:
                code.AddRange([0x49, 0x89, 0xC9]);                  // mov r9, rcx
                code.AddRange([0x4B, 0x63, 0x04, 0x88]);            // movsxd rax, [r8 + r9*4]
                break;
            case SelectorShape.SelfCopy32:
                code.AddRange([0x89, 0xC9]);                        // mov ecx, ecx
                code.AddRange([0x49, 0x63, 0x04, 0x88]);            // movsxd rax, [r8 + rcx*4]
                break;
            case SelectorShape.StackReload:
                code.AddRange([0x8B, 0x4C, 0x24, 0xC8]);            // mov ecx, [rsp-0x38]
                code.AddRange([0x49, 0x63, 0x04, 0x88]);            // movsxd rax, [r8 + rcx*4]
                break;
            case SelectorShape.ReloadOtherSlot:
                code.AddRange([0x8B, 0x4C, 0x24, 0xC4]);            // mov ecx, [rsp-0x3C]
                code.AddRange([0x49, 0x63, 0x04, 0x88]);            // movsxd rax, [r8 + rcx*4]
                break;
        }

        code.AddRange([0x4C, 0x01, 0xC0]);                          // add rax, r8
        code.AddRange([0xFF, 0xE0]);                                // jmp rax
        var caseOffsets = new int[4];
        for (var index = 0; index < caseOffsets.Length; index++)
        {
            caseOffsets[index] = code.Count;
            code.AddRange([0x8B, 0x02]);                            // mov eax, [rdx]
            code.AddRange([0x83, 0xC0, (byte)(index + 1)]);         // add eax, index + 1
            code.AddRange([0x48, 0x8B, 0x4C, 0x24, 0xD0]);          // mov rcx, [rsp-0x30]
            code.Add(0xC3);                                         // ret
        }

        var defaultOffset = code.Count;
        code.AddRange([0x31, 0xC0, 0xC3]);                          // xor eax, eax; ret
        code[boundsBranch + 1] = (byte)(defaultOffset - (boundsBranch + 2));

        var table = new byte[caseOffsets.Length * sizeof(int)];
        for (var index = 0; index < caseOffsets.Length; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(index * sizeof(int)), caseOffsets[index] - SwitchTableOffset);
        }

        return (code.ToArray(), table);
    }

    // Two switches alternate over the selector bytes: the cases of each one run into the other's dispatch. The base of each table is
    // the one LEA before the loop only if the other switch's targets are known, so the two have to be resolved together.
    [Fact]
    public unsafe void ResolvesTwoSwitchesWhoseCasesReachEachOther()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var function = BuildMutualSwitchFunction(clobberBase: false);
        using var image = PatchedImage.Create(function.Code, [(0x2100, 0x0001_0100u), (0x2200, 0u)], (SwitchTableOffset, function.Table));
        if (!OperatingSystem.IsWindows())
            return;

        Assert.Equal(1, image.Result.RedZoneFunctions);
        Assert.Equal(0, image.Result.IndirectBranchRefusals);
        Assert.Equal(0, image.Result.UnrelocatableSites);
        Assert.Equal(0, image.Result.FailedSites);
        var call = (delegate* unmanaged<ulong, ulong, ulong>)image.Base;
        Assert.Equal(image.Base + 0x2100, call(image.Base + 0x2100, image.Base + 0x2200));
        Assert.Equal(15u, image.ReadUInt32(0x2200));
    }

    // A case of one switch that overwrites the other table's base gives its load a second definition: neither switch is resolved.
    [Fact]
    public void KeepsRefusingTwoMutualSwitchesWhenACaseWritesATableRegister()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        var function = BuildMutualSwitchFunction(clobberBase: true);
        using var image = PatchedImage.Create(function.Code, [(0x2100, 0x0001_0100u), (0x2200, 0u)], (SwitchTableOffset, function.Table));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(image.Result.IndirectBranchRefusals >= 2);
        }
    }

    // for (i = 0; i < 4; i += 1) { switch A (table r9) on sel[i]; i++; switch B (table r10) on sel[i]; i++ }: the cases of A fall into B's
    // step and the cases of B into A's. Returns sel. Windows argument registers; with 'clobberBase' B's second case writes r9.
    private static (byte[] Code, byte[] Table) BuildMutualSwitchFunction(bool clobberBase)
    {
        var code = new List<byte>();
        var fixups = new List<(int Position, string Label)>();
        var labels = new Dictionary<string, int>();
        void Label(string name) => labels[name] = code.Count;
        void Branch(byte opcode, string label)
        {
            code.AddRange([opcode, 0]);
            fixups.Add((code.Count - 1, label));
        }

        var leaTableA = 0;
        var leaTableB = 0;
        code.AddRange([0x48, 0x89, 0x4C, 0x24, 0xF8]);              // mov [rsp-8], rcx
        leaTableA = code.Count;
        code.AddRange([0x4C, 0x8D, 0x0D, 0, 0, 0, 0]);              // lea r9, [rip + table A]
        leaTableB = code.Count;
        code.AddRange([0x4C, 0x8D, 0x15, 0, 0, 0, 0]);              // lea r10, [rip + table B]
        code.AddRange([0x45, 0x31, 0xC0]);                          // xor r8d, r8d
        Label("A");
        code.AddRange([0x42, 0x0F, 0xB6, 0x04, 0x01]);              // movzx eax, byte [rcx + r8]
        code.AddRange([0x48, 0x83, 0xF8, 0x01]);                    // cmp rax, 1
        Branch(0x77, "done");                                       // ja done
        code.AddRange([0x49, 0x63, 0x04, 0x81]);                    // movsxd rax, dword [r9 + rax*4]
        code.AddRange([0x4C, 0x01, 0xC8]);                          // add rax, r9
        code.AddRange([0xFF, 0xE0]);                                // jmp rax
        Label("A0");
        code.AddRange([0x83, 0x02, 0x01]);                          // add dword [rdx], 1
        Branch(0xEB, "stepB");
        Label("A1");
        code.AddRange([0x83, 0x02, 0x02]);                          // add dword [rdx], 2
        Branch(0xEB, "stepB");
        Label("stepB");
        code.AddRange([0x49, 0xFF, 0xC0]);                          // inc r8
        code.AddRange([0x49, 0x83, 0xF8, 0x04]);                    // cmp r8, 4
        Branch(0x73, "done");                                       // jae done
        code.AddRange([0x42, 0x0F, 0xB6, 0x04, 0x01]);              // movzx eax, byte [rcx + r8]
        code.AddRange([0x48, 0x83, 0xF8, 0x01]);                    // cmp rax, 1
        Branch(0x77, "done");                                       // ja done
        code.AddRange([0x49, 0x63, 0x04, 0x82]);                    // movsxd rax, dword [r10 + rax*4]
        code.AddRange([0x4C, 0x01, 0xD0]);                          // add rax, r10
        code.AddRange([0xFF, 0xE0]);                                // jmp rax
        Label("B0");
        code.AddRange([0x83, 0x02, 0x04]);                          // add dword [rdx], 4
        Branch(0xEB, "stepA");
        Label("B1");
        code.AddRange(clobberBase ? [0x4D, 0x89, 0xC1] : [0x83, 0x02, 0x08]); // add dword [rdx], 8 (or mov r9, r8)
        Branch(0xEB, "stepA");
        Label("stepA");
        code.AddRange([0x49, 0xFF, 0xC0]);                          // inc r8
        code.AddRange([0x49, 0x83, 0xF8, 0x04]);                    // cmp r8, 4
        Branch(0x73, "done");                                       // jae done
        Branch(0xEB, "A");
        Label("done");
        code.AddRange([0x48, 0x8B, 0x44, 0x24, 0xF8]);              // mov rax, [rsp-8]
        code.Add(0xC3);                                             // ret
        var bytes = code.ToArray();
        foreach (var (position, label) in fixups)
        {
            bytes[position] = unchecked((byte)(sbyte)(labels[label] - (position + 1)));
        }

        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(leaTableA + 3), SwitchTableOffset - (leaTableA + 7));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(leaTableB + 3), SwitchTableOffset + 16 - (leaTableB + 7));
        var table = new byte[16 + 2 * sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(0), labels["A0"] - SwitchTableOffset);
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(4), labels["A1"] - SwitchTableOffset);
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(16), labels["B0"] - (SwitchTableOffset + 16));
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(20), labels["B1"] - (SwitchTableOffset + 16));
        return (bytes, table);
    }

    // for (i = 0; i < 4; i++) switch (sel[i]) { case n: *acc += 1 << n; } with the table address in r9 from before the loop;
    // returns sel. Windows argument registers; with 'clobberBase' the last case writes r9 instead of its store.
    private static (byte[] Code, byte[] Table) BuildLoopSwitchFunction(bool clobberBase)
    {
        byte[] code =
        [
            0x48, 0x89, 0x4C, 0x24, 0xF8,                           // 0x00 mov [rsp-8], rcx
            0x4C, 0x8D, 0x0D, 0, 0, 0, 0,                           // 0x05 lea r9, [rip + table]
            0x45, 0x31, 0xC0,                                       // 0x0C xor r8d, r8d
            0x42, 0x0F, 0xB6, 0x04, 0x01,                           // 0x0F loop: movzx eax, byte [rcx + r8]
            0x48, 0x83, 0xF8, 0x03,                                 // 0x14 cmp rax, 3
            0x77, 0x1D,                                             // 0x18 ja next
            0x49, 0x63, 0x04, 0x81,                                 // 0x1A movsxd rax, dword [r9 + rax*4]
            0x4C, 0x01, 0xC8,                                       // 0x1E add rax, r9
            0xFF, 0xE0,                                             // 0x21 jmp rax
            0x83, 0x02, 0x01, 0xEB, 0x0F,                           // 0x23 add dword [rdx], 1; jmp next
            0x83, 0x02, 0x02, 0xEB, 0x0A,                           // 0x28 add dword [rdx], 2; jmp next
            0x83, 0x02, 0x04, 0xEB, 0x05,                           // 0x2D add dword [rdx], 4; jmp next
            0x83, 0x02, 0x08, 0xEB, 0x00,                           // 0x32 add dword [rdx], 8; jmp next
            0x49, 0xFF, 0xC0,                                       // 0x37 next: inc r8
            0x49, 0x83, 0xF8, 0x04,                                 // 0x3A cmp r8, 4
            0x72, 0xCF,                                             // 0x3E jb loop
            0x48, 0x8B, 0x44, 0x24, 0xF8,                           // 0x40 mov rax, [rsp-8]
            0xC3,                                                   // 0x45 ret
        ];
        if (clobberBase)
        {
            code[0x32] = 0x4D;                                      // 0x32 mov r9, r8 replaces the last case's store
            code[0x33] = 0x89;
            code[0x34] = 0xC1;
        }

        BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(0x05 + 3), SwitchTableOffset - (0x05 + 7));
        var table = new byte[4 * sizeof(int)];
        int[] cases = [0x23, 0x28, 0x2D, 0x32];
        for (var index = 0; index < cases.Length; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(index * sizeof(int)), cases[index] - SwitchTableOffset);
        }

        return (code, table);
    }

    private const int SwitchTableOffset = 0x2000;

    // switch (ecx) { case 0..3: return *rdx + ecx + 1; default: return 0; } as a jump table, for the Windows argument registers.
    private static (byte[] Code, byte[] Table) BuildSwitchFunction(byte[] spill, byte[]? saveBase = null)
    {
        var code = new List<byte>();
        code.AddRange([0x83, 0xF9, 0x03]);                          // cmp ecx, 3
        var boundsBranch = code.Count;
        code.AddRange([0x77, 0x00]);                                // ja default
        var tableLoad = code.Count;
        code.AddRange(saveBase is null
            ? [0x4C, 0x8D, 0x0D, 0, 0, 0, 0]  // lea r9, [rip + table]
            : [0x48, 0x8D, 0x05, 0, 0, 0, 0]); // lea rax, [rip + table]
        code.AddRange([0x48, 0x89, 0x54, 0x24, 0xD8]);              // mov [rsp-0x28], rdx
        code.AddRange(spill);                                       // mov [rsp-0x30], rcx (or a register write)
        if (saveBase is not null) code.AddRange(saveBase);
        code.AddRange(saveBase is null
            ? [0x49, 0x63, 0x04, 0x89]         // movsxd rax, [r9 + rcx*4]
            : [0x48, 0x63, 0x04, 0x88]);       // movsxd rax, [rax + rcx*4]
        code.AddRange([0x4C, 0x01, 0xC8]);                          // add rax, r9
        code.AddRange([0xFF, 0xE0]);                                // jmp rax
        var caseOffsets = new int[4];
        for (var index = 0; index < caseOffsets.Length; index++)
        {
            caseOffsets[index] = code.Count;
            code.AddRange([0x8B, 0x02]);                            // mov eax, [rdx]
            code.AddRange([0x83, 0xC0, (byte)(index + 1)]);         // add eax, index + 1
            code.AddRange([0x48, 0x8B, 0x4C, 0x24, 0xD0]);          // mov rcx, [rsp-0x30]
            code.Add(0xC3);                                         // ret
        }

        var defaultOffset = code.Count;
        code.AddRange([0x31, 0xC0, 0xC3]);                          // xor eax, eax; ret
        code[boundsBranch + 1] = (byte)(defaultOffset - (boundsBranch + 2));
        var displacement = SwitchTableOffset - (tableLoad + 7);
        var bytes = code.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(tableLoad + 3), displacement);

        var table = new byte[caseOffsets.Length * sizeof(int)];
        for (var index = 0; index < caseOffsets.Length; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(index * sizeof(int)), caseOffsets[index] - SwitchTableOffset);
        }

        return (bytes, table);
    }

    private sealed unsafe class PatchedImage : IDisposable
    {
        private const ulong ImageSize = 0x10000;
        private readonly PhysicalVirtualMemory _memory;

        private PatchedImage(PhysicalVirtualMemory memory, ulong imageBase, GuestRedZonePatcher.PatchResult result)
        {
            _memory = memory;
            Base = imageBase;
            Result = result;
        }

        public ulong Base { get; }

        public GuestRedZonePatcher.PatchResult Result { get; }

        public static PatchedImage Create(byte[] function, (ulong Offset, uint Value)[] data, (ulong Offset, byte[] Bytes)? readOnlyData = null)
        {
            var memory = new PhysicalVirtualMemory();
            const ulong holeSize = 0x4000000;
            var hole = (ulong)HostMemory.Alloc(null, (nuint)holeSize, HostMemory.MEM_RESERVE, HostMemory.PAGE_NOACCESS);
            Assert.NotEqual(0UL, hole);
            Assert.True(HostMemory.Free((void*)hole, 0, HostMemory.MEM_RELEASE));
            var imageBase = memory.AllocateAt(hole, ImageSize);
            Assert.True(memory.TryWrite(imageBase, function));
            Span<byte> word = stackalloc byte[sizeof(uint)];
            foreach (var (offset, value) in data)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(word, value);
                Assert.True(memory.TryWrite(imageBase + offset, word));
            }

            var exceptionFrameHeader = new byte[32];
            exceptionFrameHeader[0] = 1;
            exceptionFrameHeader[2] = 3;
            BinaryPrimitives.WriteUInt32LittleEndian(exceptionFrameHeader.AsSpan(12), 1);
            BinaryPrimitives.WriteUInt64LittleEndian(exceptionFrameHeader.AsSpan(16), imageBase);
            Assert.True(memory.TryWrite(imageBase + 0x1000, exceptionFrameHeader));
            var headers = new List<ProgramHeader>
            {
                CreateProgramHeader(ProgramHeaderType.Load, ProgramHeaderFlags.Read | ProgramHeaderFlags.Execute,
                    0, (ulong)function.Length),
                CreateProgramHeader(ProgramHeaderType.GnuEhFrame, ProgramHeaderFlags.Read, 0x1000, (ulong)exceptionFrameHeader.Length),
            };
            if (readOnlyData is { } table)
            {
                Assert.True(memory.TryWrite(imageBase + table.Offset, table.Bytes));
                headers.Add(CreateProgramHeader(ProgramHeaderType.Load, ProgramHeaderFlags.Read, table.Offset, (ulong)table.Bytes.Length));
            }

            var result = GuestRedZonePatcher.Patch(memory, memory, headers, imageBase, ImageSize);
            return new PatchedImage(memory, imageBase, result);
        }

        public byte ReadByte(ulong offset)
        {
            Span<byte> value = stackalloc byte[1];
            Assert.True(_memory.TryRead(Base + offset, value));
            return value[0];
        }

        public uint ReadUInt32(ulong offset)
        {
            Span<byte> value = stackalloc byte[sizeof(uint)];
            Assert.True(_memory.TryRead(Base + offset, value));
            return BinaryPrimitives.ReadUInt32LittleEndian(value);
        }

        public void Dispose() => _memory.Dispose();
    }

    [Theory]
    [InlineData(1u, 0x1122_3344_5566_7788UL)]
    [InlineData(0u, 0UL)]
    public unsafe void GroupedAccessesRestoreTheStackAndFlagsBeforeAConditionalBranch(uint value, ulong expected)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        var argument = OperatingSystem.IsWindows() ? (byte)0x81 : (byte)0x87;
        var compareArgument = OperatingSystem.IsWindows() ? (byte)0x79 : (byte)0x7F;
        byte[] function =
        [
            0x48, 0xB8, 0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11,
            0x48, 0x89, 0x44, 0x24, 0xF8,
            0x8B, argument, 0x00, 0x01, 0x00, 0x00,
            0x83, compareArgument, 0x40, 0x00,
            0x74, 0x06,
            0x48, 0x8B, 0x44, 0x24, 0xF8,
            0xC3,
            0x31, 0xC0,
            0xC3,
        ];
        using var image = PatchedImage.Create(function, [(0x40, value)]);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(1, image.Result.PatchedSites);
            Assert.Equal(0, image.Result.FailedSites);
            Assert.Equal(0xE9, image.ReadByte(15));
            Assert.Equal(0x90, image.ReadByte(21));
            Assert.Equal(0x74, image.ReadByte(25));
        }
        Assert.Equal(expected, ((delegate* unmanaged<ulong, ulong>)image.Base)(image.Base));
    }

    [Theory]
    [InlineData(new byte[] { 0x90 }, 1)]
    [InlineData(new byte[] { 0x48, 0x8B, 0x44, 0x24, 0xF8 }, 2)]
    [InlineData(new byte[] { 0x9C, 0x9D }, 2)]
    [InlineData(new byte[] { 0xEB, 0x00 }, 2)]
    public void GroupingStopsAtStackAndControlFlowBoundaries(byte[] separator, int expectedSites)
    {
        if (!OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        using var memory = new PhysicalVirtualMemory();
        var imageBase = memory.AllocateAt(0, 0x10000);
        byte[] function = [0x48, 0x89, 0x44, 0x24, 0xF8,
            0x8B, 0x81, 0x00, 0x01, 0x00, 0x00, .. separator,
            0x8B, 0x81, 0x00, 0x01, 0x00, 0x00, 0xC3];

        var result = PatchFunction(memory, imageBase, function);

        Assert.Equal(expectedSites, result.PatchedSites);
        Assert.Equal(0, result.FailedSites);
    }

    [Fact]
    public void GroupingPreservesBranchTargetsAndDisablesExpansionForIndirectJumps()
    {
        if (!OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        Span<byte> target = stackalloc byte[1];
        foreach (var indirectJump in new[] { false, true })
        {
            using var memory = new PhysicalVirtualMemory();
            var imageBase = memory.AllocateAt(0, 0x10000);
            byte[] function = [0x48, 0x89, 0x44, 0x24, 0xF8,
                0x74, 0x06,
                0x8B, 0x81, 0x00, 0x01, 0x00, 0x00,
                0x8B, 0x81, 0x00, 0x01, 0x00, 0x00,
                0x8B, 0x81, 0x00, 0x01, 0x00, 0x00,
                .. (indirectJump ? new byte[] { 0xFF, 0xE0 } : new byte[] { 0xC3 })];

            var result = PatchFunction(memory, imageBase, function);

            Assert.Equal(indirectJump ? 3 : 2, result.PatchedSites);
            Assert.Equal(0, result.FailedSites);
            Assert.True(memory.TryRead(imageBase + 13, target));
            Assert.Equal(0xE9, target[0]);
        }
    }

    [Fact]
    public unsafe void GroupedRelocationPreservesRipRelativeDataFlagsAndRedZone()
    {
        if (!OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        using var memory = new PhysicalVirtualMemory();
        var imageBase = memory.AllocateAt(0, 0x10000);
        byte[] function = [
            0x48, 0xC7, 0x44, 0x24, 0xF8, 0x2A, 0, 0, 0,
            0x8B, 0x05, 0xF1, 0x01, 0, 0,
            0x83, 0xC0, 0x01,
            0x0F, 0x94, 0xC2,
            0x88, 0x15, 0xED, 0x01, 0, 0,
            0x48, 0x8B, 0x44, 0x24, 0xF8, 0xC3];
        Assert.True(memory.TryWrite(imageBase + 0x200, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }));

        var result = PatchFunction(memory, imageBase, function);

        Assert.Equal(1, result.PatchedSites);
        Assert.Equal(0, result.FailedSites);
        Assert.Equal(42UL, ((delegate* unmanaged<ulong>)imageBase)());
        Span<byte> zeroFlag = stackalloc byte[1];
        Assert.True(memory.TryRead(imageBase + 0x208, zeroFlag));
        Assert.Equal(1, zeroFlag[0]);
    }

    [Fact]
    public void LargeGroupsHaveEnoughTrampolineSpace()
    {
        if (!OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        using var memory = new PhysicalVirtualMemory();
        var imageBase = memory.AllocateAt(0, 0x10000);
        var function = new List<byte> { 0x48, 0x89, 0x44, 0x24, 0xF8 };
        for (var index = 0; index < 1000; index++)
            function.AddRange(new byte[] { 0x8B, 0x81, 0, 1, 0, 0 });
        function.Add(0xC3);

        var result = PatchFunction(memory, imageBase, function.ToArray());

        Assert.Equal(48, result.PatchedSites);
        Assert.Equal(0, result.FailedSites);
        Assert.True(result.TrampolineBytes > 6000);
    }

    [Fact]
    public void BackwardSpanDoesNotOverwriteAnEarlierPatch()
    {
        if (!OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64) return;

        using var memory = new PhysicalVirtualMemory();
        var imageBase = memory.AllocateAt(0, 0x10000);
        byte[] function = [0x48, 0x89, 0x44, 0x24, 0xF8,
            0x8B, 0x81, 0, 1, 0, 0,
            0x8B, 0x01, 0xFF, 0xE0];

        var result = PatchFunction(memory, imageBase, function);

        Assert.Equal(1, result.PatchedSites);
        Assert.Equal(1, result.UnrelocatableSites);
        Assert.Equal(0, result.FailedSites);
        Span<byte> retained = stackalloc byte[2];
        Assert.True(memory.TryRead(imageBase + 11, retained));
        Assert.Equal(new byte[] { 0x8B, 0x01 }, retained.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public unsafe void GroupedFaultResumesWithoutRepeatingWrites(bool framePointer)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        using var memory = new PhysicalVirtualMemory();
        var imageBase = memory.AllocateAt(0, 0x10000);
        var guardedAddress = imageBase + 0x4000;
        byte[] function = [
            0x48, 0xC7, 0x44, 0x24, 0xF8, 0x2A, 0, 0, 0,
            0x48, 0x8B, 0x02,
            0x49, 0xFF, 0x00,
            0x48, 0x8B, 0x01,
            0x48, 0x89, 0x02,
            0x48, 0x8B, 0x44, 0x24, 0xF8, 0xC3];
        if (framePointer)
            function = [0x55, 0x48, 0x89, 0xE5,
                0x48, 0xC7, 0x45, 0xF8, 0x2A, 0, 0, 0,
                0x48, 0x8B, 0x02, 0x49, 0xFF, 0x00,
                0x48, 0x8B, 0x01, 0x48, 0x89, 0x02,
                0x48, 0x8B, 0x45, 0xF8, 0x5D, 0xC3];
        var result = PatchFunction(memory, imageBase, function);
        Assert.Equal(1, result.PatchedSites);
        Assert.Equal(0, result.FailedSites);
        *(ulong*)guardedAddress = 0x123456789ABCDEF0;

        using var page = new GuardedPage(memory, guardedAddress, imageBase + 0x6000);
        ulong writeCount = 0, output = 0;
        var sentinel = ((delegate* unmanaged<ulong, ulong*, ulong*, ulong>)imageBase)(guardedAddress, &output, &writeCount);
        Assert.Equal(42UL, sentinel);
        Assert.Equal(1UL, writeCount);
        Assert.Equal(0x123456789ABCDEF0UL, output);
    }

    // A page without access. The first access faults, a handler opens the page and the access runs again.
    private sealed unsafe class GuardedPage : IDisposable
    {
        private readonly nint _kernelModule = NativeLibrary.Load("kernel32.dll");
        private readonly delegate* unmanaged<ulong, nuint, uint, uint*, int> _protect;
        private readonly delegate* unmanaged<nint, uint> _removeHandler;
        private readonly ulong _address;
        private readonly nint _handler;

        public GuardedPage(PhysicalVirtualMemory memory, ulong address, ulong handlerAddress)
        {
            _address = address;
            _protect = (delegate* unmanaged<ulong, nuint, uint, uint*, int>)NativeLibrary.GetExport(_kernelModule, "VirtualProtect");
            _removeHandler = (delegate* unmanaged<nint, uint>)NativeLibrary.GetExport(_kernelModule, "RemoveVectoredExceptionHandler");
            var addHandler = (delegate* unmanaged<uint, ulong, nint>)NativeLibrary.GetExport(_kernelModule, "AddVectoredExceptionHandler");
            var assembler = new Assembler(64);
            var reject = assembler.CreateLabel();
            assembler.mov(rax, __qword_ptr[rcx]);
            assembler.cmp(__dword_ptr[rax], unchecked((int)0xC0000005));
            assembler.jne(reject);
            assembler.mov(rdx, address);
            assembler.cmp(__qword_ptr[rax + 40], rdx);
            assembler.jne(reject);
            assembler.mov(rcx, rdx);
            assembler.sub(rsp, 40);
            assembler.mov(edx, 4096);
            assembler.mov(r8d, 4);
            assembler.lea(r9, __[rsp + 32]);
            assembler.mov(rax, (ulong)_protect);
            assembler.call(rax);
            assembler.neg(eax);
            assembler.add(rsp, 40);
            assembler.ret();
            assembler.Label(ref reject);
            assembler.xor(eax, eax);
            assembler.ret();
            using var handlerBytes = new MemoryStream();
            assembler.Assemble(new StreamCodeWriter(handlerBytes), handlerAddress);
            Assert.True(memory.TryWrite(handlerAddress, handlerBytes.ToArray()));
            _handler = addHandler(1, handlerAddress);
            Assert.NotEqual(0, _handler);
            uint previousProtection;
            Assert.NotEqual(0, _protect(address, 4096, 1, &previousProtection));
        }

        public void Dispose()
        {
            uint previousProtection;
            _protect(_address, 4096, 4, &previousProtection);
            if (_handler != 0)
                _removeHandler(_handler);
            NativeLibrary.Free(_kernelModule);
        }
    }

    private static GuestRedZonePatcher.PatchResult PatchFunction(
        PhysicalVirtualMemory memory, ulong imageBase, byte[] function)
    {
        Assert.True(memory.TryWrite(imageBase, function));
        var exceptionFrameHeader = new byte[32];
        exceptionFrameHeader[0] = 1;
        exceptionFrameHeader[2] = 3;
        BinaryPrimitives.WriteUInt32LittleEndian(exceptionFrameHeader.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(exceptionFrameHeader.AsSpan(16), imageBase);
        Assert.True(memory.TryWrite(imageBase + 0x8000, exceptionFrameHeader));
        ProgramHeader[] headers = [
            CreateProgramHeader(ProgramHeaderType.Load, ProgramHeaderFlags.Read | ProgramHeaderFlags.Execute,
                0, (ulong)function.Length),
            CreateProgramHeader(ProgramHeaderType.GnuEhFrame, ProgramHeaderFlags.Read, 0x8000, 32)];
        return GuestRedZonePatcher.Patch(memory, memory, headers, imageBase, 0x10000);
    }

    private static ProgramHeader CreateProgramHeader(
        ProgramHeaderType type, ProgramHeaderFlags flags, ulong address, ulong size)
    {
        Span<byte> bytes = stackalloc byte[56];
        bytes.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)type);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[4..], (uint)flags);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[16..], address);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[32..], size);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[40..], size);
        return MemoryMarshal.Read<ProgramHeader>(bytes);
    }

    private static Instruction Decode(byte[] instructionBytes)
    {
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(instructionBytes));
        decoder.Decode(out var instruction);
        Assert.NotEqual(Code.INVALID, instruction.Code);
        return instruction;
    }
}
