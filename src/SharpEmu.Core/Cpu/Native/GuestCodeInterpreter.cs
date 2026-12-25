// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Iced.Intel;

namespace SharpEmu.Core.Cpu.Native;

internal delegate bool GuestMemoryReader(ulong address, Span<byte> destination);

internal sealed class GuestMachineState
{
    internal const int LanesPerVector = 4;
    internal const uint AllLowHalvesKnown = 0x5555_5555;

    public readonly ulong[] Registers = new ulong[16];
    public readonly ulong[] Vectors = new ulong[16 * LanesPerVector];
    public uint KnownVectorHalves;
    public ulong InstructionPointer;
    public uint Flags;
    public ulong MemoryHash;

    public ulong StackPointer => Registers[4];

    public void CopyFrom(GuestMachineState other)
    {
        other.Registers.CopyTo(Registers, 0);
        other.Vectors.CopyTo(Vectors, 0);
        KnownVectorHalves = other.KnownVectorHalves;
        InstructionPointer = other.InstructionPointer;
        Flags = other.Flags;
        MemoryHash = other.MemoryHash;
    }

    public bool Matches(GuestMachineState other) =>
        InstructionPointer == other.InstructionPointer &&
        MemoryHash == other.MemoryHash &&
        Flags == other.Flags &&
        KnownVectorHalves == other.KnownVectorHalves &&
        Registers.AsSpan().SequenceEqual(other.Registers) &&
        Vectors.AsSpan().SequenceEqual(other.Vectors);
}

internal sealed class GuestCodeInterpreter
{
    internal const uint CarryFlag = 0x1;
    internal const uint ParityFlag = 0x4;
    internal const uint ZeroFlag = 0x40;
    internal const uint SignFlag = 0x80;
    internal const uint OverflowFlag = 0x800;
    internal const uint StatusFlags = CarryFlag | ParityFlag | ZeroFlag | SignFlag | OverflowFlag;

    private const int PageBytes = 4096;
    private const int WordBytes = sizeof(ulong);
    private const int MaximumInstructionBytes = 15;
    private const int StackPointerIndex = 4;

    private readonly record struct RegisterView(int Index, int Size, int Shift);

    private static readonly RegisterView[] _views = CreateViews();

    private readonly GuestMemoryReader _read;
    private readonly Func<ulong, bool> _isGuestCode;
    private readonly Func<ulong, ulong> _resolveCallTarget;
    private readonly ulong _threadPointer;
    private readonly ulong _threadPointerSlot;
    private readonly ulong _clock;
    private readonly Dictionary<ulong, byte[]> _pages = [];
    private readonly Dictionary<ulong, Instruction> _instructions = [];
    private readonly Dictionary<ulong, ulong> _initialWords = [];
    private ulong _recentPageAddress = ulong.MaxValue;
    private byte[] _recentPage = [];
    private bool _observing;
    private ulong _stackStart;
    private ulong _stackEnd;

    public GuestCodeInterpreter(
        GuestMachineState state,
        GuestMemoryReader read,
        Func<ulong, bool> isGuestCode,
        Func<ulong, ulong> resolveCallTarget,
        ulong threadPointer,
        ulong threadPointerSlot,
        ulong clock)
    {
        State = state;
        _read = read;
        _isGuestCode = isGuestCode;
        _resolveCallTarget = resolveCallTarget;
        _threadPointer = threadPointer;
        _threadPointerSlot = threadPointerSlot;
        _clock = clock;
        state.Flags &= StatusFlags;
    }

    public GuestMachineState State { get; }

    public string? Failure { get; private set; }

    public ulong StackPointer => State.StackPointer;

    public int ChangedWords { get; private set; }

    public ulong SharedMemoryHash { get; private set; }

    public bool ReadSharedMemory { get; private set; }

    public bool ReadClock { get; private set; }

    public void BeginObservation(ulong stackStart, ulong stackEnd)
    {
        _stackStart = stackStart;
        _stackEnd = stackEnd;
        _initialWords.Clear();
        ChangedWords = 0;
        SharedMemoryHash = 0;
        ReadSharedMemory = false;
        ReadClock = false;
        _observing = true;
    }

    public void RestoreSharedMemory()
    {
        foreach (var (address, value) in _initialWords.ToArray())
        {
            if (!IsStack(address)) StoreWord(address, ulong.MaxValue, value);
        }
    }

    public void Rewind(GuestMachineState start)
    {
        foreach (var (address, value) in _initialWords.ToArray())
        {
            StoreWord(address, ulong.MaxValue, value);
        }

        State.CopyFrom(start);
        Failure = null;
    }

    public bool TryDecode(ulong address, out Instruction instruction)
    {
        ref var cached = ref CollectionsMarshal.GetValueRefOrAddDefault(_instructions, address, out var known);
        if (!known)
        {
            cached = Decode(address);
        }

        instruction = cached;
        return !instruction.IsInvalid;
    }

    public bool Step()
    {
        var address = State.InstructionPointer;
        if (!TryDecode(address, out var instruction))
        {
            return Fail(_isGuestCode(address) ? $"unreadable code at 0x{address:X}" : $"left guest code to 0x{address:X}");
        }

        State.InstructionPointer = instruction.NextIP;
        Execute(instruction);
        return Failure is null;
    }

    internal byte[] CopyMemory(ulong address, int bytes)
    {
        var copy = new byte[bytes];
        for (var index = 0; index < bytes; index++)
        {
            copy[index] = (byte)Load(address + (ulong)index, 1);
        }

        return copy;
    }

    private Instruction Decode(ulong address)
    {
        Span<byte> bytes = stackalloc byte[MaximumInstructionBytes];
        var available = 0;
        if (_isGuestCode(address))
        {
            while (available < bytes.Length && TryGetPage(address + (ulong)available, out var page))
            {
                var offset = (int)((address + (ulong)available) % PageBytes);
                var count = Math.Min(bytes.Length - available, PageBytes - offset);
                page.AsSpan(offset, count).CopyTo(bytes[available..]);
                available += count;
            }
        }

        if (available == 0)
        {
            return default;
        }

        var decoder = Decoder.Create(64, new ByteArrayCodeReader(bytes[..available].ToArray()));
        decoder.IP = address;
        var instruction = decoder.Decode();
        if (instruction.Code == Code.Call_rel32_64)
        {
            instruction.NearBranch64 = _resolveCallTarget(instruction.NearBranch64);
        }

        return instruction;
    }

    private bool Fail(string reason)
    {
        Failure ??= reason;
        return false;
    }

    private void Unsupported(in Instruction instruction) =>
        Fail($"unsupported {instruction.Code} at 0x{instruction.IP:X}");

    private void Execute(in Instruction instruction)
    {
        var size = OperandSize(instruction);
        switch (instruction.Mnemonic)
        {
            case Mnemonic.Nop:
            case Mnemonic.Pause:
            case Mnemonic.Lfence:
            case Mnemonic.Mfence:
            case Mnemonic.Sfence:
            case Mnemonic.Endbr64:
            case Mnemonic.Prefetcht0:
            case Mnemonic.Prefetcht1:
            case Mnemonic.Prefetcht2:
            case Mnemonic.Prefetchnta:
            case Mnemonic.Prefetchw:
                break;
            case Mnemonic.Mov:
            case Mnemonic.Movzx:
                Write(instruction, 0, Read(instruction, 1), size);
                break;
            case Mnemonic.Movsx:
            case Mnemonic.Movsxd:
                Write(instruction, 0, SignExtend(Read(instruction, 1), SourceSize(instruction, 1)), size);
                break;
            case Mnemonic.Movbe:
                Write(instruction, 0, BinaryPrimitives.ReverseEndianness(Read(instruction, 1)) >> (64 - size * 8), size);
                break;
            case Mnemonic.Lea:
                Write(instruction, 0, Address(instruction), size);
                break;
            case Mnemonic.Push:
                Push(instruction.Op0Kind is OpKind.Register or OpKind.Memory ? Read(instruction, 0) : instruction.GetImmediate(0));
                if (instruction.StackPointerIncrement != -WordBytes) Unsupported(instruction);
                break;
            case Mnemonic.Pop:
                if (instruction.StackPointerIncrement != WordBytes) Unsupported(instruction);
                else Write(instruction, 0, Pop(), size);
                break;
            case Mnemonic.Leave:
                if (instruction.Code != Code.Leaveq)
                {
                    Unsupported(instruction);
                    break;
                }

                State.Registers[StackPointerIndex] = State.Registers[5];
                State.Registers[5] = Pop();
                break;
            case Mnemonic.Call:
                if (instruction.IsCallNear || instruction.IsCallNearIndirect)
                {
                    var target = instruction.IsCallNear ? instruction.NearBranchTarget : Read(instruction, 0);
                    Push(instruction.NextIP);
                    State.InstructionPointer = target;
                    break;
                }

                Unsupported(instruction);
                break;
            case Mnemonic.Ret:
                if (instruction.Code is Code.Retnq or Code.Retnq_imm16)
                {
                    State.InstructionPointer = Pop();
                    State.Registers[StackPointerIndex] += instruction.Code == Code.Retnq_imm16 ? instruction.Immediate16 : 0u;
                    break;
                }

                Unsupported(instruction);
                break;
            case Mnemonic.Jmp:
                if (instruction.IsJmpShortOrNear) State.InstructionPointer = instruction.NearBranchTarget;
                else if (instruction.IsJmpNearIndirect) State.InstructionPointer = Read(instruction, 0);
                else Unsupported(instruction);
                break;
            case Mnemonic.Jrcxz:
            case Mnemonic.Jecxz:
                if ((State.Registers[1] & (instruction.Mnemonic == Mnemonic.Jrcxz ? ulong.MaxValue : uint.MaxValue)) == 0)
                    State.InstructionPointer = instruction.NearBranchTarget;
                break;
            case Mnemonic.Rdtsc:
                ReadClock = true;
                State.Registers[0] = (uint)_clock;
                State.Registers[2] = _clock >> 32;
                break;
            case Mnemonic.Xchg:
                var previous = Read(instruction, 0);
                var replacement = Read(instruction, 1);
                Write(instruction, 0, replacement, size);
                Write(instruction, 1, previous, size);
                break;
            case Mnemonic.Bswap:
                Write(instruction, 0, BinaryPrimitives.ReverseEndianness(Read(instruction, 0)) >> (64 - size * 8), size);
                break;
            case Mnemonic.Cbw:
                WriteRegister(Register.AX, SignExtend(ReadRegister(Register.AL), 1));
                break;
            case Mnemonic.Cwde:
                WriteRegister(Register.EAX, SignExtend(ReadRegister(Register.AX), 2));
                break;
            case Mnemonic.Cdqe:
                WriteRegister(Register.RAX, SignExtend(ReadRegister(Register.EAX), 4));
                break;
            case Mnemonic.Cwd:
                WriteRegister(Register.DX, (ulong)((short)ReadRegister(Register.AX) >> 15));
                break;
            case Mnemonic.Cdq:
                WriteRegister(Register.EDX, (ulong)((int)ReadRegister(Register.EAX) >> 31));
                break;
            case Mnemonic.Cqo:
                WriteRegister(Register.RDX, (ulong)((long)State.Registers[0] >> 63));
                break;
            default:
                if (instruction.IsJccShortOrNear)
                {
                    if (Holds(instruction.ConditionCode)) State.InstructionPointer = instruction.NearBranchTarget;
                }
                else if (instruction.ConditionCode != ConditionCode.None && instruction.OpCount == 1 && size == 1)
                {
                    Write(instruction, 0, Holds(instruction.ConditionCode) ? 1u : 0u, size);
                }
                else if (instruction.ConditionCode != ConditionCode.None && instruction.OpCount == 2 && size is 2 or 4 or 8)
                {
                    var value = Read(instruction, 1);
                    Write(instruction, 0, Holds(instruction.ConditionCode) ? value : Read(instruction, 0), size);
                }
                else if (!TryExecuteArithmetic(instruction, size) && !TryExecuteVector(instruction))
                {
                    Unsupported(instruction);
                }

                break;
        }
    }

    private bool TryExecuteArithmetic(in Instruction instruction, int size)
    {
        var bits = size * 8;
        switch (instruction.Mnemonic)
        {
            case Mnemonic.Add:
                Write(instruction, 0, Add(Read(instruction, 0), Read(instruction, 1), 0, size), size);
                return true;
            case Mnemonic.Adc:
                Write(instruction, 0, Add(Read(instruction, 0), Read(instruction, 1), State.Flags & CarryFlag, size), size);
                return true;
            case Mnemonic.Sub:
                Write(instruction, 0, Subtract(Read(instruction, 0), Read(instruction, 1), 0, size), size);
                return true;
            case Mnemonic.Sbb:
                Write(instruction, 0, Subtract(Read(instruction, 0), Read(instruction, 1), State.Flags & CarryFlag, size), size);
                return true;
            case Mnemonic.Cmp:
                Subtract(Read(instruction, 0), Read(instruction, 1), 0, size);
                return true;
            case Mnemonic.Neg:
                Write(instruction, 0, Subtract(0, Read(instruction, 0), 0, size), size);
                return true;
            case Mnemonic.Inc:
            case Mnemonic.Dec:
                var carry = State.Flags & CarryFlag;
                var stepped = instruction.Mnemonic == Mnemonic.Inc
                    ? Add(Read(instruction, 0), 1, 0, size)
                    : Subtract(Read(instruction, 0), 1, 0, size);
                State.Flags = (State.Flags & ~CarryFlag) | carry;
                Write(instruction, 0, stepped, size);
                return true;
            case Mnemonic.And:
                Write(instruction, 0, SetLogicFlags(Read(instruction, 0) & Read(instruction, 1), size), size);
                return true;
            case Mnemonic.Or:
                Write(instruction, 0, SetLogicFlags(Read(instruction, 0) | Read(instruction, 1), size), size);
                return true;
            case Mnemonic.Xor:
                Write(instruction, 0, SetLogicFlags(Read(instruction, 0) ^ Read(instruction, 1), size), size);
                return true;
            case Mnemonic.Test:
                SetLogicFlags(Read(instruction, 0) & Read(instruction, 1), size);
                return true;
            case Mnemonic.Not:
                Write(instruction, 0, ~Read(instruction, 0), size);
                return true;
            case Mnemonic.Andn:
                Write(instruction, 0, SetLogicFlags(~Read(instruction, 1) & Mask(size) & Read(instruction, 2), size), size);
                return true;
            case Mnemonic.Blsr:
            case Mnemonic.Blsi:
            case Mnemonic.Blsmsk:
                ExecuteLowestBit(instruction, size);
                return true;
            case Mnemonic.Bzhi:
                ExecuteZeroHigh(instruction, size);
                return true;
            case Mnemonic.Bextr:
                var control = Read(instruction, 2);
                var start = (int)(control & 0xFF);
                var length = (int)((control >> 8) & 0xFF);
                var field = start >= bits ? 0 : Read(instruction, 1) >> start;
                field = length >= bits ? field : field & ((1UL << length) - 1);
                SetLogicFlags(field, size);
                Write(instruction, 0, field, size);
                return true;
            case Mnemonic.Shl:
            case Mnemonic.Shr:
            case Mnemonic.Sar:
                ExecuteShift(instruction, size);
                return true;
            case Mnemonic.Rol:
            case Mnemonic.Ror:
                ExecuteRotate(instruction, size);
                return true;
            case Mnemonic.Shld:
            case Mnemonic.Shrd:
                return TryExecuteDoubleShift(instruction, size);
            case Mnemonic.Shlx:
                Write(instruction, 0, Read(instruction, 1) << Count(Read(instruction, 2), size), size);
                return true;
            case Mnemonic.Shrx:
                Write(instruction, 0, Read(instruction, 1) >> Count(Read(instruction, 2), size), size);
                return true;
            case Mnemonic.Sarx:
                Write(instruction, 0, (ulong)((long)SignExtend(Read(instruction, 1), size) >> Count(Read(instruction, 2), size)), size);
                return true;
            case Mnemonic.Rorx:
                Write(instruction, 0, RotateRight(Read(instruction, 1), Count(instruction.GetImmediate(2), size), bits), size);
                return true;
            case Mnemonic.Bt:
            case Mnemonic.Bts:
            case Mnemonic.Btr:
            case Mnemonic.Btc:
                ExecuteBitTest(instruction, size);
                return true;
            case Mnemonic.Bsf:
            case Mnemonic.Bsr:
            case Mnemonic.Tzcnt:
            case Mnemonic.Lzcnt:
            case Mnemonic.Popcnt:
                ExecuteBitScan(instruction, size);
                return true;
            case Mnemonic.Imul:
            case Mnemonic.Mul:
                ExecuteMultiply(instruction, size);
                return true;
            case Mnemonic.Mulx:
                var product = (UInt128)ReadRegister(size == 8 ? Register.RDX : Register.EDX) * Read(instruction, 2);
                Write(instruction, 1, (ulong)product, size);
                Write(instruction, 0, (ulong)(product >> bits), size);
                return true;
            case Mnemonic.Div:
            case Mnemonic.Idiv:
                return TryExecuteDivide(instruction, size);
            case Mnemonic.Xadd:
                var target = Read(instruction, 0);
                var sum = Add(target, Read(instruction, 1), 0, size);
                Write(instruction, 1, target, size);
                Write(instruction, 0, sum, size);
                return true;
            case Mnemonic.Cmpxchg:
                ExecuteCompareExchange(instruction, size);
                return true;
            case Mnemonic.Cmpxchg16b:
                ExecuteWideCompareExchange(instruction);
                return true;
            default:
                return false;
        }
    }

    private void ExecuteLowestBit(in Instruction instruction, int size)
    {
        var source = Read(instruction, 1);
        var result = instruction.Mnemonic switch
        {
            Mnemonic.Blsr => source & (source - 1),
            Mnemonic.Blsi => source & (0 - source),
            _ => source ^ (source - 1),
        } & Mask(size);
        SetLogicFlags(result, size);
        if ((source == 0) != (instruction.Mnemonic == Mnemonic.Blsi)) State.Flags |= CarryFlag;
        Write(instruction, 0, result, size);
    }

    private void ExecuteZeroHigh(in Instruction instruction, int size)
    {
        var index = (int)(Read(instruction, 2) & 0xFF);
        var source = Read(instruction, 1);
        var result = index >= size * 8 ? source : source & ((1UL << index) - 1);
        SetLogicFlags(result, size);
        if (index > size * 8 - 1) State.Flags |= CarryFlag;
        Write(instruction, 0, result, size);
    }

    private void ExecuteShift(in Instruction instruction, int size)
    {
        var bits = size * 8;
        var count = Count(Read(instruction, 1), size);
        var value = Read(instruction, 0);
        if (count == 0)
        {
            Write(instruction, 0, value, size);
            return;
        }

        ulong result;
        bool carry;
        bool overflow;
        switch (instruction.Mnemonic)
        {
            case Mnemonic.Shl:
                result = (value << count) & Mask(size);
                carry = count <= bits && ((value >> (bits - count)) & 1) != 0;
                overflow = ((result >> (bits - 1)) & 1) != (carry ? 1u : 0u);
                break;
            case Mnemonic.Shr:
                result = value >> count;
                carry = ((value >> (count - 1)) & 1) != 0;
                overflow = ((value >> (bits - 1)) & 1) != 0;
                break;
            default:
                var signed = (long)SignExtend(value, size);
                result = (ulong)(signed >> count) & Mask(size);
                carry = ((signed >> (count - 1)) & 1) != 0;
                overflow = false;
                break;
        }

        SetLogicFlags(result, size);
        if (carry) State.Flags |= CarryFlag;
        if (overflow) State.Flags |= OverflowFlag;
        Write(instruction, 0, result, size);
    }

    private void ExecuteRotate(in Instruction instruction, int size)
    {
        var bits = size * 8;
        var masked = Count(Read(instruction, 1), size);
        var value = Read(instruction, 0);
        var count = masked % bits;
        var result = instruction.Mnemonic == Mnemonic.Rol
            ? RotateRight(value, (bits - count) % bits, bits)
            : RotateRight(value, count, bits);
        Write(instruction, 0, result, size);
        if (masked == 0) return;
        var top = (result >> (bits - 1)) & 1;
        var carry = instruction.Mnemonic == Mnemonic.Rol ? result & 1 : top;
        var overflow = instruction.Mnemonic == Mnemonic.Rol ? top ^ carry : top ^ ((result >> (bits - 2)) & 1);
        State.Flags = (State.Flags & ~(CarryFlag | OverflowFlag)) |
            (carry != 0 ? CarryFlag : 0) | (overflow != 0 ? OverflowFlag : 0);
    }

    private bool TryExecuteDoubleShift(in Instruction instruction, int size)
    {
        if (size == 2) return false;
        var bits = size * 8;
        var count = Count(Read(instruction, 2), size);
        var value = Read(instruction, 0);
        if (count == 0)
        {
            Write(instruction, 0, value, size);
            return true;
        }

        var filler = Read(instruction, 1);
        var left = instruction.Mnemonic == Mnemonic.Shld;
        var result = (left ? (value << count) | (filler >> (bits - count)) : (value >> count) | (filler << (bits - count))) & Mask(size);
        var carry = ((left ? value >> (bits - count) : value >> (count - 1)) & 1) != 0;
        SetLogicFlags(result, size);
        if (carry) State.Flags |= CarryFlag;
        if ((((result ^ value) >> (bits - 1)) & 1) != 0) State.Flags |= OverflowFlag;
        Write(instruction, 0, result, size);
        return true;
    }

    private void ExecuteBitTest(in Instruction instruction, int size)
    {
        var bits = size * 8;
        var index = Read(instruction, 1);
        var bit = (int)(index & (uint)(bits - 1));
        var inMemory = instruction.Op0Kind == OpKind.Memory;
        var address = inMemory ? DataAddress(instruction) : 0;
        if (inMemory && instruction.Op1Kind == OpKind.Register)
        {
            address += (ulong)(((long)SignExtend(index, size) >> BitOperations.Log2((uint)bits)) * size);
        }

        var value = inMemory ? Load(address, size) : ReadRegister(instruction.Op0Register);
        var flag = 1UL << bit;
        State.Flags = (State.Flags & ~CarryFlag) | ((value & flag) != 0 ? CarryFlag : 0);
        if (instruction.Mnemonic == Mnemonic.Bt) return;
        var result = instruction.Mnemonic switch
        {
            Mnemonic.Bts => value | flag,
            Mnemonic.Btr => value & ~flag,
            _ => value ^ flag,
        };
        if (inMemory) Store(address, result, size);
        else WriteRegister(instruction.Op0Register, result);
    }

    private void ExecuteBitScan(in Instruction instruction, int size)
    {
        var bits = size * 8;
        var source = Read(instruction, 1);
        if (instruction.Mnemonic is Mnemonic.Bsf or Mnemonic.Bsr)
        {
            State.Flags = (State.Flags & ~ZeroFlag) | (source == 0 ? ZeroFlag : 0);
            if (source != 0)
            {
                Write(instruction, 0, (ulong)(instruction.Mnemonic == Mnemonic.Bsf
                    ? BitOperations.TrailingZeroCount(source)
                    : 63 - BitOperations.LeadingZeroCount(source)), size);
            }

            return;
        }

        var result = instruction.Mnemonic switch
        {
            Mnemonic.Tzcnt => source == 0 ? bits : BitOperations.TrailingZeroCount(source),
            Mnemonic.Lzcnt => BitOperations.LeadingZeroCount(source) - (64 - bits),
            _ => BitOperations.PopCount(source),
        };
        var flags = instruction.Mnemonic == Mnemonic.Popcnt
            ? source == 0 ? ZeroFlag : 0
            : (source == 0 ? CarryFlag : 0) | (result == 0 ? ZeroFlag : 0);
        State.Flags = flags;
        Write(instruction, 0, (ulong)result, size);
    }

    private void ExecuteMultiply(in Instruction instruction, int size)
    {
        var bits = size * 8;
        var signed = instruction.Mnemonic == Mnemonic.Imul;
        if (instruction.OpCount > 1)
        {
            var left = (Int128)(long)SignExtend(Read(instruction, instruction.OpCount - 2), size);
            var right = (Int128)(long)SignExtend(Read(instruction, instruction.OpCount - 1), size);
            var full = left * right;
            var result = (ulong)full & Mask(size);
            SetMultiplyFlags(full != (long)SignExtend(result, size), result, size);
            Write(instruction, 0, result, size);
            return;
        }

        var factor = Read(instruction, 0);
        var accumulator = State.Registers[0] & Mask(size);
        var wide = signed
            ? (UInt128)((Int128)(long)SignExtend(accumulator, size) * (long)SignExtend(factor, size))
            : (UInt128)accumulator * factor;
        var low = (ulong)wide & Mask(size);
        var high = (ulong)(wide >> bits) & Mask(size);
        SetMultiplyFlags(signed ? (Int128)wide != (long)SignExtend(low, size) : high != 0, low, size);
        if (size == 1)
        {
            WriteRegister(Register.AX, low | (high << 8));
            return;
        }

        WriteRegister(SizedRegister(0, size), low);
        WriteRegister(SizedRegister(2, size), high);
    }

    private void SetMultiplyFlags(bool overflow, ulong result, int size)
    {
        SetLogicFlags(result, size);
        if (overflow) State.Flags |= CarryFlag | OverflowFlag;
    }

    private bool TryExecuteDivide(in Instruction instruction, int size)
    {
        if (size == 1) return false;
        var bits = size * 8;
        var divisor = Read(instruction, 0);
        var low = State.Registers[0] & Mask(size);
        var high = State.Registers[2] & Mask(size);
        var dividend = ((UInt128)high << bits) | low;
        if (divisor == 0) return Fail($"division by zero at 0x{instruction.IP:X}");
        if (instruction.Mnemonic == Mnemonic.Div)
        {
            var quotient = dividend / divisor;
            if (quotient > Mask(size)) return Fail($"division overflow at 0x{instruction.IP:X}");
            WriteRegister(SizedRegister(0, size), (ulong)quotient);
            WriteRegister(SizedRegister(2, size), (ulong)(dividend % divisor));
            return true;
        }

        var shift = 128 - 2 * bits;
        var signedDividend = (Int128)(dividend << shift) >> shift;
        var signedDivisor = (Int128)(long)SignExtend(divisor, size);
        if (signedDivisor == -1 && signedDividend == Int128.MinValue) return Fail($"division overflow at 0x{instruction.IP:X}");
        var signedQuotient = signedDividend / signedDivisor;
        if (signedQuotient != (long)SignExtend((ulong)signedQuotient & Mask(size), size)) return Fail($"division overflow at 0x{instruction.IP:X}");
        WriteRegister(SizedRegister(0, size), (ulong)signedQuotient);
        WriteRegister(SizedRegister(2, size), (ulong)(signedDividend % signedDivisor));
        return true;
    }

    private void ExecuteCompareExchange(in Instruction instruction, int size)
    {
        var accumulator = State.Registers[0] & Mask(size);
        var value = Read(instruction, 0);
        Subtract(accumulator, value, 0, size);
        if (accumulator == value) Write(instruction, 0, Read(instruction, 1), size);
        else WriteRegister(SizedRegister(0, size), value);
    }

    private void ExecuteWideCompareExchange(in Instruction instruction)
    {
        var address = DataAddress(instruction);
        var low = Load(address, WordBytes);
        var high = Load(address + WordBytes, WordBytes);
        if (low == State.Registers[0] && high == State.Registers[2])
        {
            State.Flags |= ZeroFlag;
            Store(address, State.Registers[3], WordBytes);
            Store(address + WordBytes, State.Registers[1], WordBytes);
            return;
        }

        State.Flags &= ~ZeroFlag;
        State.Registers[0] = low;
        State.Registers[2] = high;
    }

    private bool TryExecuteVector(in Instruction instruction)
    {
        Span<ulong> left = stackalloc ulong[GuestMachineState.LanesPerVector];
        Span<ulong> right = stackalloc ulong[GuestMachineState.LanesPerVector];
        var vex = instruction.Code.Encoding() == EncodingKind.VEX;
        if (!vex && instruction.Code.Encoding() != EncodingKind.Legacy) return false;
        switch (instruction.Mnemonic)
        {
            case Mnemonic.Vzeroupper:
                for (var register = 0; register < 16; register++)
                {
                    State.Vectors.AsSpan(register * GuestMachineState.LanesPerVector + 2, 2).Clear();
                    State.KnownVectorHalves |= 2u << (register * 2);
                }

                return true;
            case Mnemonic.Movups:
            case Mnemonic.Movaps:
            case Mnemonic.Movupd:
            case Mnemonic.Movapd:
            case Mnemonic.Movdqu:
            case Mnemonic.Movdqa:
            case Mnemonic.Lddqu:
            case Mnemonic.Movntps:
            case Mnemonic.Movntdq:
            case Mnemonic.Vmovups:
            case Mnemonic.Vmovaps:
            case Mnemonic.Vmovupd:
            case Mnemonic.Vmovapd:
            case Mnemonic.Vmovdqu:
            case Mnemonic.Vmovdqa:
            case Mnemonic.Vlddqu:
            case Mnemonic.Vmovntps:
            case Mnemonic.Vmovntdq:
                var width = VectorBytes(instruction);
                ReadVector(instruction, 1, width, left);
                WriteVector(instruction, 0, width, left, vex);
                return true;
            case Mnemonic.Movd:
            case Mnemonic.Movq:
            case Mnemonic.Vmovd:
            case Mnemonic.Vmovq:
                ExecuteScalarMove(instruction, left, vex);
                return true;
            case Mnemonic.Movss:
            case Mnemonic.Movsd:
            case Mnemonic.Vmovss:
            case Mnemonic.Vmovsd:
                return TryExecuteFloatMove(instruction, left, right, vex);
            case Mnemonic.Pxor:
            case Mnemonic.Xorps:
            case Mnemonic.Xorpd:
            case Mnemonic.Vpxor:
            case Mnemonic.Vxorps:
            case Mnemonic.Vxorpd:
            case Mnemonic.Por:
            case Mnemonic.Orps:
            case Mnemonic.Orpd:
            case Mnemonic.Vpor:
            case Mnemonic.Vorps:
            case Mnemonic.Vorpd:
            case Mnemonic.Pand:
            case Mnemonic.Andps:
            case Mnemonic.Andpd:
            case Mnemonic.Vpand:
            case Mnemonic.Vandps:
            case Mnemonic.Vandpd:
            case Mnemonic.Pandn:
            case Mnemonic.Andnps:
            case Mnemonic.Andnpd:
            case Mnemonic.Vpandn:
            case Mnemonic.Vandnps:
            case Mnemonic.Vandnpd:
            case Mnemonic.Pcmpeqb:
            case Mnemonic.Pcmpeqw:
            case Mnemonic.Pcmpeqd:
            case Mnemonic.Pcmpeqq:
            case Mnemonic.Vpcmpeqb:
            case Mnemonic.Vpcmpeqw:
            case Mnemonic.Vpcmpeqd:
            case Mnemonic.Vpcmpeqq:
            case Mnemonic.Punpcklqdq:
            case Mnemonic.Vpunpcklqdq:
                ExecuteVectorBinary(instruction, left, right, vex);
                return true;
            case Mnemonic.Ptest:
            case Mnemonic.Vptest:
                var tested = VectorBytes(instruction);
                ReadVector(instruction, 0, tested, left);
                ReadVector(instruction, 1, tested, right);
                var common = 0UL;
                var missing = 0UL;
                for (var lane = 0; lane < tested / WordBytes; lane++)
                {
                    common |= left[lane] & right[lane];
                    missing |= ~left[lane] & right[lane];
                }

                State.Flags = (common == 0 ? ZeroFlag : 0) | (missing == 0 ? CarryFlag : 0);
                return true;
            case Mnemonic.Pmovmskb:
            case Mnemonic.Vpmovmskb:
                var masked = instruction.Op1Register.GetSize();
                ReadVector(instruction, 1, masked, left);
                var mask = 0u;
                for (var index = 0; index < masked; index++)
                {
                    mask |= (uint)((left[index / WordBytes] >> (index % WordBytes * 8 + 7)) & 1) << index;
                }

                WriteRegister(instruction.Op0Register, mask);
                return true;
            case Mnemonic.Pextrd:
            case Mnemonic.Pextrq:
            case Mnemonic.Vpextrd:
            case Mnemonic.Vpextrq:
                var extracted = instruction.Mnemonic is Mnemonic.Pextrq or Mnemonic.Vpextrq ? 8 : 4;
                ReadVector(instruction, 1, 16, left);
                Write(instruction, 0, ReadElement(left, (int)instruction.GetImmediate(2) & (16 / extracted - 1), extracted), extracted);
                return true;
            case Mnemonic.Pinsrd:
            case Mnemonic.Pinsrq:
            case Mnemonic.Vpinsrd:
            case Mnemonic.Vpinsrq:
                var last = instruction.OpCount - 1;
                var inserted = instruction.Mnemonic is Mnemonic.Pinsrq or Mnemonic.Vpinsrq ? 8 : 4;
                ReadVector(instruction, last - 2, 16, left);
                WriteElement(left, (int)instruction.GetImmediate(last) & (16 / inserted - 1), inserted, Read(instruction, last - 1));
                WriteVector(instruction, 0, 16, left, vex);
                return true;
            case Mnemonic.Vextractf128:
            case Mnemonic.Vextracti128:
                ReadVectorHalf(instruction.Op1Register, (int)instruction.GetImmediate(2) & 1, left);
                WriteVector(instruction, 0, 16, left, vex);
                return true;
            case Mnemonic.Vinsertf128:
            case Mnemonic.Vinserti128:
                var kept = 1 - ((int)instruction.GetImmediate(3) & 1);
                ReadVectorHalf(instruction.Op1Register, kept, left[(kept * 2)..]);
                ReadVector(instruction, 2, 16, right);
                right[..2].CopyTo(left[((1 - kept) * 2)..]);
                WriteVector(instruction, 0, 32, left, vex);
                return true;
            default:
                return false;
        }
    }

    private void ExecuteScalarMove(in Instruction instruction, Span<ulong> lanes, bool vex)
    {
        var bytes = instruction.Mnemonic is Mnemonic.Movq or Mnemonic.Vmovq ? 8 : 4;
        if (instruction.Op1Kind == OpKind.Register && instruction.Op1Register.IsXMM())
        {
            ReadVectorHalf(instruction.Op1Register, 0, lanes);
            var value = lanes[0] & Mask(bytes);
            if (instruction.Op0Kind == OpKind.Memory || !instruction.Op0Register.IsXMM())
            {
                Write(instruction, 0, value, bytes);
                return;
            }

            lanes[0] = value;
        }
        else
        {
            lanes[0] = Read(instruction, 1) & Mask(bytes);
        }

        lanes[1] = 0;
        WriteVector(instruction, 0, 16, lanes, vex);
    }

    private bool TryExecuteFloatMove(in Instruction instruction, Span<ulong> left, Span<ulong> right, bool vex)
    {
        var bytes = instruction.Mnemonic is Mnemonic.Movsd or Mnemonic.Vmovsd ? 8 : 4;
        if (instruction.OpCount == 2 && instruction.Op1Kind == OpKind.Memory)
        {
            left[0] = Load(DataAddress(instruction), bytes);
            left[1] = 0;
            WriteVector(instruction, 0, 16, left, vex);
            return true;
        }

        if (instruction.OpCount == 2 && instruction.Op0Kind == OpKind.Memory)
        {
            ReadVectorHalf(instruction.Op1Register, 0, left);
            Store(DataAddress(instruction), left[0] & Mask(bytes), bytes);
            return true;
        }

        if (!instruction.Op0Register.IsXMM()) return false;
        ReadVectorHalf(vex ? instruction.Op1Register : instruction.Op0Register, 0, left);
        ReadVectorHalf(vex ? instruction.Op2Register : instruction.Op1Register, 0, right);
        left[0] = (left[0] & ~Mask(bytes)) | (right[0] & Mask(bytes));
        WriteVector(instruction, 0, 16, left, vex);
        return true;
    }

    private void ExecuteVectorBinary(in Instruction instruction, Span<ulong> left, Span<ulong> right, bool vex)
    {
        var bytes = instruction.Op0Register.GetSize();
        var first = instruction.OpCount - 2;
        var same = instruction.GetOpKind(first + 1) == OpKind.Register &&
            instruction.GetOpRegister(first) == instruction.GetOpRegister(first + 1);
        if (!same || !IsIndependentOfInput(instruction.Mnemonic))
        {
            ReadVector(instruction, first, bytes, left);
            ReadVector(instruction, first + 1, bytes, right);
        }

        for (var lane = 0; lane < bytes / WordBytes; lane++)
        {
            left[lane] = instruction.Mnemonic switch
            {
                Mnemonic.Pxor or Mnemonic.Xorps or Mnemonic.Xorpd or Mnemonic.Vpxor or Mnemonic.Vxorps or Mnemonic.Vxorpd =>
                    left[lane] ^ right[lane],
                Mnemonic.Por or Mnemonic.Orps or Mnemonic.Orpd or Mnemonic.Vpor or Mnemonic.Vorps or Mnemonic.Vorpd =>
                    left[lane] | right[lane],
                Mnemonic.Pand or Mnemonic.Andps or Mnemonic.Andpd or Mnemonic.Vpand or Mnemonic.Vandps or Mnemonic.Vandpd =>
                    left[lane] & right[lane],
                Mnemonic.Pandn or Mnemonic.Andnps or Mnemonic.Andnpd or Mnemonic.Vpandn or Mnemonic.Vandnps or Mnemonic.Vandnpd =>
                    ~left[lane] & right[lane],
                Mnemonic.Pcmpeqb or Mnemonic.Vpcmpeqb => CompareElements(left[lane], right[lane], 1),
                Mnemonic.Pcmpeqw or Mnemonic.Vpcmpeqw => CompareElements(left[lane], right[lane], 2),
                Mnemonic.Pcmpeqd or Mnemonic.Vpcmpeqd => CompareElements(left[lane], right[lane], 4),
                Mnemonic.Pcmpeqq or Mnemonic.Vpcmpeqq => CompareElements(left[lane], right[lane], 8),
                _ => (lane & 1) == 0 ? left[lane] : right[lane - 1],
            };
        }

        WriteVector(instruction, 0, bytes, left, vex);
    }

    private static bool IsIndependentOfInput(Mnemonic mnemonic) => mnemonic is
        Mnemonic.Pxor or Mnemonic.Xorps or Mnemonic.Xorpd or Mnemonic.Vpxor or Mnemonic.Vxorps or Mnemonic.Vxorpd or
        Mnemonic.Pcmpeqb or Mnemonic.Pcmpeqw or Mnemonic.Pcmpeqd or Mnemonic.Pcmpeqq or
        Mnemonic.Vpcmpeqb or Mnemonic.Vpcmpeqw or Mnemonic.Vpcmpeqd or Mnemonic.Vpcmpeqq;

    private static ulong CompareElements(ulong left, ulong right, int bytes)
    {
        var result = 0UL;
        for (var shift = 0; shift < 64; shift += bytes * 8)
        {
            if ((((left ^ right) >> shift) & Mask(bytes)) == 0) result |= Mask(bytes) << shift;
        }

        return result;
    }

    private static ulong ReadElement(ReadOnlySpan<ulong> lanes, int index, int bytes) =>
        (lanes[index * bytes / WordBytes] >> (index * bytes % WordBytes * 8)) & Mask(bytes);

    private static void WriteElement(Span<ulong> lanes, int index, int bytes, ulong value)
    {
        ref var lane = ref lanes[index * bytes / WordBytes];
        var shift = index * bytes % WordBytes * 8;
        lane = (lane & ~(Mask(bytes) << shift)) | ((value & Mask(bytes)) << shift);
    }

    private static int VectorBytes(in Instruction instruction)
    {
        var register = instruction.Op0Kind == OpKind.Register ? instruction.Op0Register : instruction.Op1Register;
        return register.GetSize();
    }

    private void ReadVector(in Instruction instruction, int operand, int bytes, Span<ulong> lanes)
    {
        if (instruction.GetOpKind(operand) == OpKind.Memory)
        {
            var address = DataAddress(instruction);
            for (var lane = 0; lane < bytes / WordBytes; lane++)
            {
                lanes[lane] = Load(address + (ulong)(lane * WordBytes), WordBytes);
            }

            return;
        }

        var register = instruction.GetOpRegister(operand);
        ReadVectorHalf(register, 0, lanes);
        if (bytes > 16) ReadVectorHalf(register, 1, lanes[2..]);
    }

    private void ReadVectorHalf(Register register, int half, Span<ulong> lanes)
    {
        var number = register.GetNumber();
        if (!register.IsVectorRegister() || number >= 16 || (State.KnownVectorHalves & (1u << (number * 2 + half))) == 0)
        {
            Fail($"unknown vector register {register}");
            return;
        }

        State.Vectors.AsSpan(number * GuestMachineState.LanesPerVector + half * 2, 2).CopyTo(lanes);
    }

    private void WriteVector(in Instruction instruction, int operand, int bytes, ReadOnlySpan<ulong> lanes, bool clearsUpper)
    {
        if (instruction.GetOpKind(operand) == OpKind.Memory)
        {
            var address = DataAddress(instruction);
            for (var lane = 0; lane < bytes / WordBytes; lane++)
            {
                Store(address + (ulong)(lane * WordBytes), lanes[lane], WordBytes);
            }

            return;
        }

        var register = instruction.GetOpRegister(operand);
        var number = register.GetNumber();
        if (!register.IsVectorRegister() || number >= 16)
        {
            Fail($"unknown vector register {register}");
            return;
        }

        var target = State.Vectors.AsSpan(number * GuestMachineState.LanesPerVector, GuestMachineState.LanesPerVector);
        lanes[..(bytes / WordBytes)].CopyTo(target);
        State.KnownVectorHalves |= 1u << (number * 2);
        if (bytes > 16 || clearsUpper)
        {
            if (bytes <= 16) target[2..].Clear();
            State.KnownVectorHalves |= 2u << (number * 2);
        }
    }

    private static int OperandSize(in Instruction instruction)
    {
        if (instruction.OpCount == 0) return WordBytes;
        if (instruction.Op0Kind == OpKind.Register) return instruction.Op0Register.GetSize();
        return instruction.Op0Kind == OpKind.Memory ? instruction.MemorySize.GetSize() : WordBytes;
    }

    private static int SourceSize(in Instruction instruction, int operand) =>
        instruction.GetOpKind(operand) == OpKind.Register
            ? instruction.GetOpRegister(operand).GetSize()
            : instruction.MemorySize.GetSize();

    private ulong Read(in Instruction instruction, int operand)
    {
        switch (instruction.GetOpKind(operand))
        {
            case OpKind.Register:
                return ReadRegister(instruction.GetOpRegister(operand));
            case OpKind.Memory:
                var size = instruction.MemorySize.GetSize();
                if (size is 1 or 2 or 4 or 8) return Load(DataAddress(instruction), size);
                Unsupported(instruction);
                return 0;
            default:
                return instruction.GetImmediate(operand) & Mask(OperandSize(instruction));
        }
    }

    private void Write(in Instruction instruction, int operand, ulong value, int size)
    {
        switch (instruction.GetOpKind(operand))
        {
            case OpKind.Register:
                WriteRegister(instruction.GetOpRegister(operand), value);
                break;
            case OpKind.Memory:
                Store(DataAddress(instruction), value, size);
                break;
            default:
                Unsupported(instruction);
                break;
        }
    }

    private ulong ReadRegister(Register register)
    {
        var view = _views[(int)register];
        if (view.Size == 0)
        {
            Fail($"unsupported register {register}");
            return 0;
        }

        return (State.Registers[view.Index] >> view.Shift) & Mask(view.Size);
    }

    private void WriteRegister(Register register, ulong value)
    {
        var view = _views[(int)register];
        ref var target = ref State.Registers[view.Index];
        switch (view.Size)
        {
            case 8:
                target = value;
                break;
            case 4:
                target = (uint)value;
                break;
            case 1:
            case 2:
                var mask = Mask(view.Size) << view.Shift;
                target = (target & ~mask) | ((value << view.Shift) & mask);
                break;
            default:
                Fail($"unsupported register {register}");
                break;
        }
    }

    private static Register SizedRegister(int index, int size) => size switch
    {
        1 => Register.AL + index,
        2 => Register.AX + index,
        4 => Register.EAX + index,
        _ => Register.RAX + index,
    };

    private ulong Address(in Instruction instruction)
    {
        if (instruction.IsIPRelativeMemoryOperand) return instruction.IPRelativeMemoryAddress;
        var address = instruction.MemoryDisplacement64;
        if (instruction.MemoryBase != Register.None) address += ReadRegister(instruction.MemoryBase);
        if (instruction.MemoryIndex != Register.None) address += ReadRegister(instruction.MemoryIndex) * (ulong)instruction.MemoryIndexScale;
        return instruction.MemoryBase.GetSize() == 4 || instruction.MemoryIndex.GetSize() == 4 ? (uint)address : address;
    }

    private ulong DataAddress(in Instruction instruction)
    {
        var address = Address(instruction);
        switch (instruction.MemorySegment)
        {
            case Register.FS:
                return address + _threadPointer;
            case Register.GS:
                if (address != _threadPointerSlot) Fail($"host thread block access at 0x{instruction.IP:X}");
                return HostSlotAddress;
            default:
                return address;
        }
    }

    private const ulong HostSlotAddress = ulong.MaxValue - 0xFFF;

    private ulong Load(ulong address, int size)
    {
        if (address == HostSlotAddress && size == WordBytes) return _threadPointer;
        var offset = (int)(address % PageBytes);
        if (offset + size > PageBytes)
        {
            var value = 0UL;
            for (var index = 0; index < size; index++)
            {
                value |= Load(address + (ulong)index, 1) << (index * 8);
            }

            return value;
        }

        if (!TryGetPage(address, out var page))
        {
            Fail($"unreadable memory at 0x{address:X}");
            return 0;
        }

        ReadSharedMemory |= !IsStack(address);
        var bytes = page.AsSpan(offset, size);
        return size switch
        {
            1 => bytes[0],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
            _ => BinaryPrimitives.ReadUInt64LittleEndian(bytes),
        };
    }

    private void Store(ulong address, ulong value, int size)
    {
        var offset = (int)(address % WordBytes);
        var word = address - (ulong)offset;
        value &= Mask(size);
        StoreWord(word, Mask(size) << (offset * 8), value << (offset * 8));
        if (offset + size > WordBytes)
        {
            var written = (WordBytes - offset) * 8;
            StoreWord(word + WordBytes, Mask(size) >> written, value >> written);
        }
    }

    private void StoreWord(ulong address, ulong mask, ulong bits)
    {
        if (!TryGetPage(address, out var page))
        {
            Fail($"unwritable memory at 0x{address:X}");
            return;
        }

        var bytes = page.AsSpan((int)(address % PageBytes), WordBytes);
        var previous = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        var value = (previous & ~mask) | bits;
        if (value == previous) return;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        State.MemoryHash ^= Mix(address, previous) ^ Mix(address, value);
        if (_observing) ObserveWrite(address, previous, value);
    }

    private void ObserveWrite(ulong address, ulong previous, ulong value)
    {
        ref var initial = ref CollectionsMarshal.GetValueRefOrAddDefault(_initialWords, address, out var known);
        if (!known) initial = previous;
        var change = (value != initial ? 1 : 0) - (previous != initial ? 1 : 0);
        ChangedWords += change;
        if (!IsStack(address)) SharedMemoryHash ^= Mix(address, previous) ^ Mix(address, value);
    }

    private bool IsStack(ulong address) => address >= _stackStart && address < _stackEnd;

    private bool TryGetPage(ulong address, out byte[] page)
    {
        var start = address - address % PageBytes;
        if (start == _recentPageAddress)
        {
            page = _recentPage;
            return true;
        }

        if (!_pages.TryGetValue(start, out page!))
        {
            page = GC.AllocateUninitializedArray<byte>(PageBytes);
            if (!_read(start, page)) return false;
            _pages.Add(start, page);
        }

        _recentPageAddress = start;
        _recentPage = page;
        return true;
    }

    private void Push(ulong value)
    {
        State.Registers[StackPointerIndex] -= WordBytes;
        Store(State.Registers[StackPointerIndex], value, WordBytes);
    }

    private ulong Pop()
    {
        var value = Load(State.Registers[StackPointerIndex], WordBytes);
        State.Registers[StackPointerIndex] += WordBytes;
        return value;
    }

    private ulong Add(ulong left, ulong right, ulong carry, int size)
    {
        var sum = (UInt128)left + right + carry;
        var result = (ulong)sum & Mask(size);
        SetLogicFlags(result, size);
        if (sum > Mask(size)) State.Flags |= CarryFlag;
        if ((((left ^ result) & (right ^ result)) >> (size * 8 - 1) & 1) != 0) State.Flags |= OverflowFlag;
        return result;
    }

    private ulong Subtract(ulong left, ulong right, ulong borrow, int size)
    {
        var result = (left - right - borrow) & Mask(size);
        SetLogicFlags(result, size);
        if ((UInt128)right + borrow > left) State.Flags |= CarryFlag;
        if ((((left ^ right) & (left ^ result)) >> (size * 8 - 1) & 1) != 0) State.Flags |= OverflowFlag;
        return result;
    }

    private ulong SetLogicFlags(ulong result, int size)
    {
        State.Flags = (result == 0 ? ZeroFlag : 0) |
            ((result >> (size * 8 - 1) & 1) != 0 ? SignFlag : 0) |
            ((BitOperations.PopCount(result & 0xFF) & 1) == 0 ? ParityFlag : 0);
        return result;
    }

    private bool Holds(ConditionCode condition)
    {
        var flags = State.Flags;
        var less = (flags & SignFlag) != 0 != ((flags & OverflowFlag) != 0);
        return condition switch
        {
            ConditionCode.o => (flags & OverflowFlag) != 0,
            ConditionCode.no => (flags & OverflowFlag) == 0,
            ConditionCode.b => (flags & CarryFlag) != 0,
            ConditionCode.ae => (flags & CarryFlag) == 0,
            ConditionCode.e => (flags & ZeroFlag) != 0,
            ConditionCode.ne => (flags & ZeroFlag) == 0,
            ConditionCode.be => (flags & (CarryFlag | ZeroFlag)) != 0,
            ConditionCode.a => (flags & (CarryFlag | ZeroFlag)) == 0,
            ConditionCode.s => (flags & SignFlag) != 0,
            ConditionCode.ns => (flags & SignFlag) == 0,
            ConditionCode.p => (flags & ParityFlag) != 0,
            ConditionCode.np => (flags & ParityFlag) == 0,
            ConditionCode.l => less,
            ConditionCode.ge => !less,
            ConditionCode.le => less || (flags & ZeroFlag) != 0,
            _ => !less && (flags & ZeroFlag) == 0,
        };
    }

    private static int Count(ulong value, int size) => (int)(value & (size == WordBytes ? 63u : 31u));

    private static ulong RotateRight(ulong value, int count, int bits) =>
        count == 0 ? value : (value >> count) | (value << (bits - count));

    private static ulong SignExtend(ulong value, int size)
    {
        var shift = 64 - size * 8;
        return (ulong)((long)(value << shift) >> shift);
    }

    private static ulong Mask(int size) => size >= WordBytes ? ulong.MaxValue : (1UL << (size * 8)) - 1;

    private static ulong Mix(ulong address, ulong value)
    {
        var mixed = (address ^ BitOperations.RotateLeft(value, 29)) * 0x9E37_79B9_7F4A_7C15 + value;
        mixed = (mixed ^ (mixed >> 32)) * 0xD6E8_FEB8_6659_FD93;
        return mixed ^ (mixed >> 29);
    }

    private static RegisterView[] CreateViews()
    {
        var views = new RegisterView[Enum.GetValues<Register>().Max(static register => (int)register) + 1];
        foreach (var register in Enum.GetValues<Register>())
        {
            if (register.IsGPR())
            {
                var high = register is Register.AH or Register.CH or Register.DH or Register.BH;
                views[(int)register] = new RegisterView(
                    high ? register - Register.AH : register.GetFullRegister() - Register.RAX, register.GetSize(), high ? 8 : 0);
            }
        }

        return views;
    }
}
