// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Agc;

// A prefix scan over thread groups hands each group's sums on through a status word: the writer stores its sums GLC, waits
// for its stores (S_WAITCNT_VSCNT null, 0) and stores the status GLC; the reader polls the status GLC, waits for its loads
// (S_WAITCNT VMCNT(0)) and loads the sums GLC. The host program must keep each GLC access fresh and coherent and order the
// reader's loads at the wait, for a buffer bound by its V# and for one whose V# is read from memory (a device address).
// Only that hand-over gets the order and the Coherent words: other GLC traffic keeps its module as it was.
public sealed class Gen5SpirvMemoryOrderTests
{
    private const uint CoherentDecoration = 23;
    private const ushort MemberDecorateOp = 72;
    private const uint VsWait = 0xBBFD0000;
    private const uint VmWait = 0xBF8C3F70;

    // The V# of the bound buffer in s[4:7]; the run-time V# is put together in s[20:23] (Descriptor).
    private const uint Bound = 4;
    private const uint Loaded = 20;

    [Fact]
    public void GlcLoadsThroughARuntimeDescriptorAreVolatile()
    {
        var spirv = Compile(Reader(Loaded, glcSums: true));

        Assert.Contains(Parse(spirv), words => (SpirvOp)(ushort)words[0] == SpirvOp.ConvertUToPtr);
        // The status poll and the four dwords of the sums.
        Assert.Equal(5, VolatileLoads(spirv));
    }

    [Fact]
    public void LoadsThroughARuntimeDescriptorWithoutGlcAreNotVolatile()
    {
        var spirv = Compile(Program([
            .. Descriptor(),
            BufferAccess(40, "BufferLoadDword", Loaded, offsetEnabled: true, vectorAddress: 0, vectorData: 8),
            Wait(48, VmWait),
            BufferAccess(52, "BufferStoreDword", Loaded, offsetEnabled: true, vectorAddress: 0, vectorData: 8),
            EndProgram(60)]));

        Assert.Equal(0, VolatileLoads(spirv));
        Assert.Equal(0, Barriers(spirv));
    }

    [Theory]
    [InlineData("BufferLoadUshort")]
    [InlineData("BufferLoadShortD16")]
    [InlineData("BufferLoadSbyte")]
    public void GlcSubdwordLoadsThroughARuntimeDescriptorAreVolatile(string opcode)
    {
        var spirv = Compile(Program([
            .. Descriptor(),
            Glc(BufferAccess(40, opcode, Loaded, offsetEnabled: true, vectorAddress: 0, vectorData: 8)),
            Wait(48, VmWait),
            BufferAccess(52, "BufferStoreDword", Bound, offset: 64, offsetEnabled: true, vectorAddress: 0, vectorData: 8),
            EndProgram(60)]));

        Assert.True(VolatileLoads(spirv) > 0);
    }

    // The first poll that finds the status set falls through to the sums: the wait between them is the only order.
    [Theory]
    [InlineData(Bound)]
    [InlineData(Loaded)]
    public void AWaitAfterAPollOrdersTheSumsLoad(uint resource)
    {
        var instructions = Parse(Compile(Reader(resource, glcSums: true)));
        var loads = instructions.Select((words, index) => (words, index))
            .Where(entry => (SpirvOp)(ushort)entry.words[0] == SpirvOp.Load && IsVolatile(entry.words)).Select(entry => entry.index).ToList();
        var barrier = instructions.FindIndex(words => (SpirvOp)(ushort)words[0] == SpirvOp.MemoryBarrier);

        // The poll, then the four dwords of the sums; the barrier stands between them.
        Assert.Equal(5, loads.Count);
        Assert.True(barrier > loads[0] && barrier < loads[1], "no memory barrier between the status poll and the sums");
        Assert.Equal(1, instructions.Count(words => (SpirvOp)(ushort)words[0] == SpirvOp.MemoryBarrier));
    }

    [Fact]
    public void WaitsAfterPlainLoadsOrNoLaterLoadStayEmpty()
    {
        // A GLC load, a wait and a plain load: the guest may serve that load from the wave's cache, so the wait orders nothing.
        Assert.Equal(0, Barriers(Compile(Program(
            Glc(BufferAccess(0, "BufferLoadDword", Bound, offsetEnabled: true, vectorAddress: 0, vectorData: 8)),
            Wait(8, VmWait),
            BufferAccess(12, "BufferLoadDword", Bound, offset: 16, offsetEnabled: true, vectorAddress: 0, vectorData: 9),
            Vop2(20, "VAddU32", 8, Gen5Operand.Vector(8), Gen5Operand.Vector(9)),
            BufferAccess(24, "BufferStoreDword", Bound, offset: 64, offsetEnabled: true, vectorAddress: 0, vectorData: 8),
            EndProgram(32)))));

        // A plain load, a wait, a load: nothing another group publishes is read through the wait.
        Assert.Equal(0, Barriers(Compile(Program(
            BufferAccess(0, "BufferLoadDword", Bound, offsetEnabled: true, vectorAddress: 0, vectorData: 8),
            Wait(8, VmWait),
            BufferAccess(12, "BufferLoadDword", Bound, offset: 16, offsetEnabled: true, vectorAddress: 0, vectorData: 9),
            Vop2(20, "VAddU32", 8, Gen5Operand.Vector(8), Gen5Operand.Vector(9)),
            BufferAccess(24, "BufferStoreDword", Bound, offset: 64, offsetEnabled: true, vectorAddress: 0, vectorData: 8),
            EndProgram(32)))));

        // A GLC load and a wait with only a store after it: no read to order.
        Assert.Equal(0, Barriers(Compile(Program(
            Glc(BufferAccess(0, "BufferLoadDword", Bound, offsetEnabled: true, vectorAddress: 0, vectorData: 8)),
            Wait(8, VmWait),
            BufferAccess(12, "BufferStoreDword", Bound, offset: 64, offsetEnabled: true, vectorAddress: 0, vectorData: 8),
            EndProgram(20)))));
    }

    // A word read GLC, checked and written back, then read again: its value decides which lanes store, but no loop waits on
    // another group and no ticket picks the last one, so nothing is handed over and the wait stays free.
    [Fact]
    public void AWordCheckedAndWrittenBackGetsNoBarrier()
    {
        Assert.Equal(0, Barriers(Compile(Program(
            Glc(BufferAccess(0, "BufferLoadDword", Bound, offsetEnabled: true, vectorAddress: 0, vectorData: 8)),
            Wait(8, VmWait),
            Vopc(12, "VCmpxNeU32", Operand(0), 8),
            Branch(16, "SCbranchExecz", 2),
            Glc(BufferAccess(20, "BufferStoreDword", Bound, offsetEnabled: true, vectorAddress: 0, vectorData: 9)),
            Glc(BufferAccess(28, "BufferLoadDword", Bound, offsetEnabled: true, vectorAddress: 0, vectorData: 10)),
            Wait(36, VmWait),
            BufferAccess(40, "BufferStoreDword", Bound, offset: 64, offsetEnabled: true, vectorAddress: 0, vectorData: 10),
            EndProgram(48)))));
    }

    // GLC data loads in a loop that a counter ends (the cloth kernels' shape): their values feed arithmetic only.
    [Fact]
    public void GlcDataLoadsInACountedLoopGetNoBarrier()
    {
        Assert.Equal(0, Barriers(Compile(Program(
            MoveScalar(0, 10, 4),
            Glc(BufferAccess(4, "BufferLoadDwordx4", Bound, offsetEnabled: true, vectorAddress: 0, vectorData: 8, dwords: 4)),
            Wait(12, VmWait),
            Vop2(16, "VAddF32", 12, Gen5Operand.Vector(8), Gen5Operand.Vector(9)),
            BufferAccess(20, "BufferStoreDword", Bound, offset: 64, offsetEnabled: true, vectorAddress: 0, vectorData: 12),
            Sop2(28, "SSubU32", 10, Gen5Operand.Scalar(10), Operand(1)),
            Sopc(32, "SCmpLgU32", Gen5Operand.Scalar(10), Operand(0)),
            Branch(36, "SCbranchScc1", -9),
            EndProgram(40)))));
    }

    // The last group to take a ticket (a returning atomic) reads what the others published: the wait after the ticket
    // orders the reads behind the branch it decides.
    [Fact]
    public void ATicketOrdersTheReadsBehindItsBranch()
    {
        Assert.Equal(1, Barriers(Compile(Program(
            Glc(BufferAccess(0, "BufferAtomicAdd", Bound, offsetEnabled: true, vectorAddress: 0, vectorData: 8)),
            Wait(8, VmWait),
            ReadFirstLane(12, 30, 8),
            Sopc(16, "SCmpLgU32", Gen5Operand.Scalar(30), Operand(3)),
            Branch(20, "SCbranchScc1", 5),
            Glc(BufferAccess(24, "BufferLoadDwordx4", Bound, offset: 16, offsetEnabled: true, vectorAddress: 0, vectorData: 12, dwords: 4)),
            Wait(32, VmWait),
            BufferAccess(36, "BufferStoreDwordx4", Bound, offset: 64, offsetEnabled: true, vectorAddress: 0, vectorData: 12, dwords: 4),
            EndProgram(44)))));
    }

    // A program that hands data over between its groups reads and writes its device-address GLC words through a Coherent
    // member: under the GLSL450 memory model only Coherent memory is made available to other groups.
    [Fact]
    public void AHandOverProgramUsesCoherentDeviceWords()
    {
        Assert.Contains(Parse(Compile(Reader(Loaded, glcSums: true))), IsCoherentMember);
    }

    // A program without a hand-over keeps its plain device words and buffers, so its module (and its driver cache entry)
    // stays as it was.
    [Fact]
    public void AWriterWithoutAHandOverKeepsPlainWords()
    {
        var writer = Program([
            .. Descriptor(),
            Glc(BufferAccess(40, "BufferStoreDwordx2", Loaded, offsetEnabled: true, vectorAddress: 0, vectorData: 8, dwords: 2)),
            Wait(48, VsWait),
            Glc(BufferAccess(52, "BufferStoreDword", Bound, offset: 16, offsetEnabled: true, vectorAddress: 0, vectorData: 10)),
            EndProgram(60)]);
        var instructions = Parse(Compile(writer));

        Assert.DoesNotContain(instructions, IsCoherentMember);
        Assert.DoesNotContain(instructions, words => (SpirvOp)(ushort)words[0] == SpirvOp.Decorate && words[2] == CoherentDecoration);
    }

    // A compute program whose V# has record count 0xFFFFFFFF reads its buffers through a table block (device addresses).
    // Its words stay as Coherent as its bound buffers are: a poll over a table-block buffer must see the other groups'
    // stores. A program without buffer atomics or GLC loads keeps plain table words.
    [Fact]
    public void ATableBlockPollUsesCoherentWords()
    {
        var poll = Program(
            Glc(BufferAccess(0, "BufferLoadDword", Bound, offset: 16, offsetEnabled: true, vectorAddress: 0, vectorData: 8)),
            Wait(8, VmWait),
            ReadFirstLane(12, 30, 8),
            Sopc(16, "SCmpEqU32", Gen5Operand.Scalar(30), Operand(0)),
            Branch(20, "SCbranchScc1", -6),
            Glc(BufferAccess(24, "BufferLoadDwordx4", Bound, offsetEnabled: true, vectorAddress: 0, vectorData: 12, dwords: 4)),
            Wait(32, VmWait),
            BufferAccess(36, "BufferStoreDwordx4", Bound, offset: 64, offsetEnabled: true, vectorAddress: 0, vectorData: 12, dwords: 4),
            EndProgram(44));
        Assert.Contains(Parse(Compile(poll, tableBlock: true)), IsCoherentMember);

        var plain = Program(
            BufferAccess(0, "BufferLoadDword", Bound, offsetEnabled: true, vectorAddress: 0, vectorData: 8),
            Wait(8, VmWait),
            BufferAccess(12, "BufferStoreDword", Bound, offset: 64, offsetEnabled: true, vectorAddress: 0, vectorData: 8),
            EndProgram(20));
        Assert.DoesNotContain(Parse(Compile(plain, tableBlock: true)), IsCoherentMember);
    }

    // The two-group look-back of LookBackDeviceTests (32ACC45FB7017511's shape): the wait after the loop's GLC read of the
    // previous group's word is an acquire, a barrier after that read. The device test passes only where the driver loses
    // the order by itself, so the emitted module is checked here too (13433: without it the boss scene's large trees broke).
    [Fact]
    public void ALookBackLoopOrdersItsReadOfThePreviousWord()
    {
        var instructions = Parse(Compile(SharpEmu.Libs.Tests.Gpu.Vulkan.LookBackDeviceTests.LookBack()));
        var poll = instructions.FindIndex(words => (SpirvOp)(ushort)words[0] == SpirvOp.Load && IsVolatile(words));

        Assert.True(poll >= 0, "no volatile read of the previous word");
        Assert.Contains(instructions.Skip(poll + 1), words => (SpirvOp)(ushort)words[0] == SpirvOp.MemoryBarrier);
    }

    // OpMemberDecorate <word> 0 Coherent.
    private static bool IsCoherentMember(uint[] words) =>
        (ushort)words[0] == MemberDecorateOp && words.Length >= 4 && words[3] == CoherentDecoration;

    // poll: status GLC, wait VMCNT(0), compare, loop; then the sums (x4) and a store of what was read.
    private static Gen5ShaderProgram Reader(uint resource, bool glcSums)
    {
        var sums = BufferAccess(64, "BufferLoadDwordx4", resource, offsetEnabled: true, vectorAddress: 0, vectorData: 12, dwords: 4);
        return Program([
            .. Descriptor(),
            Glc(BufferAccess(40, "BufferLoadDword", resource, offset: 16, offsetEnabled: true, vectorAddress: 0, vectorData: 8)),
            Wait(48, VmWait),
            ReadFirstLane(52, 30, 8),
            Sopc(56, "SCmpEqU32", Gen5Operand.Scalar(30), Operand(0)),
            Branch(60, "SCbranchScc1", -6),
            glcSums ? Glc(sums) : sums,
            Wait(72, VmWait),
            BufferAccess(76, "BufferStoreDwordx4", Bound, offset: 64, offsetEnabled: true, vectorAddress: 0, vectorData: 12, dwords: 4),
            EndProgram(84)]);
    }

    // The V# put together in s[20:23] as the scan does: its address from user data, its record count from a buffer load,
    // made uniform by V_READFIRSTLANE. The plan cannot bind it, so its raw accesses go through the device-address page
    // table (pc 0-39).
    private static Gen5ShaderInstruction[] Descriptor() =>
    [
        BufferAccess(0, "BufferLoadDword", Bound, offset: 128, vectorData: 26),
        Wait(8, VmWait),
        MoveVectorFromScalar(12, 24, 0),
        MoveVectorFromScalar(16, 25, 1),
        ReadFirstLane(20, Loaded, 24),
        ReadFirstLane(24, Loaded + 1, 25),
        ReadFirstLane(28, Loaded + 2, 26),
        MoveScalarRegister(32, Loaded + 3, 3),
        Nop(36),
    ];

    private static Gen5ShaderInstruction Glc(Gen5ShaderInstruction instruction) =>
        instruction with { Control = ((Gen5BufferMemoryControl)instruction.Control!) with { Glc = true } };

    private static Gen5ShaderInstruction Wait(uint pc, uint word) =>
        new(pc, word == VsWait ? Gen5ShaderEncoding.Sopk : Gen5ShaderEncoding.Sopp, "SWaitcnt", [word], [], [], null);

    private static byte[] Compile(Gen5ShaderProgram program, bool tableBlock = false)
    {
        var (plan, resources, layout) = Prepare(program, tableBlock: tableBlock);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 32, ThreadCountX = 32, WaveSize = 32 };
        // The plan reads this V# through the device descriptor lowering; it marked the scan's (77E40B07A6A92A79, whose
        // record count comes from a buffer load through a longer chain) as a run-time V# of raw accesses, which go through
        // the page table (BufferLoweringStrategy.PhysicalStorageBuffer). Mark these accesses the same way.
        foreach (var instruction in program.Instructions)
        {
            if (instruction.Control is Gen5BufferMemoryControl { ScalarResource: Loaded } &&
                request.Memory.Find(instruction.Pc) is { DeviceDescriptor: true } memory)
            {
                memory.DeviceDescriptor = false;
                memory.BufferDescriptor = new GuestBufferDescriptor { Provenance = BufferDescriptorProvenance.Runtime };
            }
        }

        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }

    private static int VolatileLoads(byte[] spirv) =>
        Parse(spirv).Count(words => (SpirvOp)(ushort)words[0] == SpirvOp.Load && IsVolatile(words));

    private static int Barriers(byte[] spirv) => Parse(spirv).Count(words => (SpirvOp)(ushort)words[0] == SpirvOp.MemoryBarrier);

    // OpLoad <type> <id> <pointer> <access>: bit 0 of the access is Volatile.
    private static bool IsVolatile(uint[] words) => words.Length >= 5 && (words[4] & 1) != 0;

    private static List<uint[]> Parse(byte[] spirv)
    {
        var instructions = new List<uint[]>();
        for (var offset = 5 * sizeof(uint); offset + sizeof(uint) <= spirv.Length;)
        {
            var count = Math.Max((int)(BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset)) >> 16), 1);
            var words = new uint[count];
            for (var index = 0; index < count; index++)
                words[index] = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset + index * sizeof(uint)));
            instructions.Add(words);
            offset += count * sizeof(uint);
        }

        return instructions;
    }
}
