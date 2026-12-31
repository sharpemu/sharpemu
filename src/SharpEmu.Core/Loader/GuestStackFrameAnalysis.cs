// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Iced.Intel;

namespace SharpEmu.Core.Loader;

internal static class GuestStackFrameAnalysis
{
    private readonly record struct StackState(long? Stack, long? Frame);

    // The jump tables are asked for only when an access behind an indirect jump would lie below RSP.
    internal static bool UsesFrameRedZone(
        IReadOnlyList<Instruction> instructions, Func<IReadOnlyDictionary<int, List<ulong>>?>? resolveJumps = null)
    {
        if (instructions.Count == 0 || !instructions.Any(static instruction =>
                instruction.MemoryBase == Register.RBP && unchecked((long)instruction.MemoryDisplacement64) < 0))
            return false;

        var indices = new Dictionary<ulong, int>(instructions.Count);
        for (var index = 0; index < instructions.Count; index++) indices[instructions[index].IP] = index;
        var states = new StackState?[instructions.Count];
        var pending = new Queue<int>();
        var queued = new bool[instructions.Count];
        var entries = new int[instructions.Count];
        var callers = new HashSet<int>();
        var jumps = new Dictionary<int, StackState>();
        IReadOnlyDictionary<int, List<ulong>>? jumpTargets = null;
        var factory = new InstructionInfoFactory();
        for (var entry = 0; entry < instructions.Count; entry++)
        {
            // The range can hold more functions, and nothing in it needs to lead to them. The one that sets RBP to RSP
            // relates the two itself, whatever RSP was; it must not undo what the flow from an earlier entry proved.
            if (entry != 0 && (states[entry] is not null || !SetsFrame(instructions[entry]))) continue;
            Merge(entry, new StackState(0, null), entry);
            Follow();
        }

        if (ProvesAccess()) return true;
        if (resolveJumps is null || !jumps.Values.Distinct().Any(state =>
                instructions.Where((_, index) => states[index] is null).Any(instruction => IsBelowStack(instruction, state))))
            return false;
        jumpTargets = resolveJumps();
        foreach (var jump in jumps.Keys) pending.Enqueue(jump);
        Follow();
        return ProvesAccess();

        void Follow()
        {
            while (pending.TryDequeue(out var index))
            {
                queued[index] = false;
                var instruction = instructions[index];
                var entry = entries[index];
                var next = Transfer(states[index]!.Value, instruction, factory);
                switch (instruction.FlowControl)
                {
                    case FlowControl.Call:
                    case FlowControl.IndirectCall:
                        callers.Add(entry);
                        Merge(index + 1, next, entry);
                        break;
                    case FlowControl.Next:
                        Merge(index + 1, next, entry);
                        break;
                    case FlowControl.ConditionalBranch:
                        Merge(index + 1, next, entry);
                        if (indices.TryGetValue(instruction.NearBranchTarget, out var conditionalTarget)) Merge(conditionalTarget, next, entry);
                        break;
                    case FlowControl.UnconditionalBranch:
                        if (indices.TryGetValue(instruction.NearBranchTarget, out var target)) Merge(target, next, entry);
                        break;
                    case FlowControl.IndirectBranch:
                        // Unknown targets get no state: an access only they reach proves nothing, and the jump cannot undo
                        // a red-zone access that direct flow from the entry already proved.
                        jumps[index] = next;
                        if (jumpTargets is null || !jumpTargets.TryGetValue(index, out var cases)) break;
                        foreach (var address in cases) Merge(indices[address], next, entry);
                        break;
                }
            }
        }

        bool ProvesAccess()
        {
            for (var index = 0; index < instructions.Count; index++)
            {
                var instruction = instructions[index];
                if (states[index] is not { } state || !IsBelowStack(instruction, state)) continue;
                // An array shows only its address or an index. Such an address can also be the biased one of an array
                // above RSP, but a function that calls keeps nothing below it.
                if (instruction.MemoryIndex == Register.None && instruction.Mnemonic != Mnemonic.Lea ||
                    !callers.Contains(entries[index]) && (instruction.Mnemonic != Mnemonic.Lea || instructions.Any(other =>
                        other.MemoryBase == instruction.Op0Register || other.MemoryIndex == instruction.Op0Register)))
                    return true;
            }

            return false;
        }

        void Merge(int index, StackState incoming, int entry)
        {
            if (index >= instructions.Count || (states[index] is not null && entries[index] != entry)) return;
            entries[index] = entry;
            var merged = states[index] is { } previous
                ? new StackState(previous.Stack == incoming.Stack ? previous.Stack : null,
                    previous.Frame == incoming.Frame ? previous.Frame : null)
                : incoming;
            if (states[index] == merged) return;
            states[index] = merged;
            if (!queued[index])
            {
                queued[index] = true;
                pending.Enqueue(index);
            }
        }
    }

    private static bool IsBelowStack(in Instruction instruction, StackState state)
    {
        if (state is not { Stack: long stack, Frame: long frame } ||
            instruction.MemoryBase != Register.RBP || instruction.Mnemonic == Mnemonic.Nop)
            return false;
        var displacement = unchecked((long)instruction.MemoryDisplacement64);
        if (displacement < -0x100000 || displacement > 0x100000) return false;
        var relative = frame + displacement - stack;
        return relative < 0 && relative >= -128;
    }

    private static StackState Transfer(StackState state, in Instruction instruction, InstructionInfoFactory factory)
    {
        if (!MayMove(instruction)) return state;
        var stack = state.Stack;
        var frame = state.Frame;
        var information = factory.GetInfo(instruction);
        foreach (var register in information.GetUsedRegisters())
        {
            if (register.Access is not (OpAccess.Write or OpAccess.CondWrite or OpAccess.ReadWrite or OpAccess.ReadCondWrite)) continue;
            if (register.Register is Register.RSP or Register.ESP or Register.SP or Register.SPL) stack = null;
            if (register.Register is Register.RBP or Register.EBP or Register.BP or Register.BPL) frame = null;
        }

        if (instruction.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
            stack = state.Stack;
        else if (instruction.Mnemonic is Mnemonic.Push or Mnemonic.Pushfq or Mnemonic.Pop or Mnemonic.Popfq)
        {
            if (!(instruction.Mnemonic == Mnemonic.Pop && instruction.Op0Register == Register.RSP))
                stack = Add(state.Stack, instruction.StackPointerIncrement);
        }
        else if (instruction.Mnemonic == Mnemonic.Mov && instruction.Op1Kind == OpKind.Register)
        {
            if (SetsFrame(instruction)) frame = state.Stack;
            if (instruction.Op0Register == Register.RSP && instruction.Op1Register == Register.RBP) stack = state.Frame;
        }
        else if (instruction.Op0Register == Register.RSP && instruction.Mnemonic is Mnemonic.Add or Mnemonic.Sub &&
                 instruction.Op1Kind is OpKind.Immediate8to64 or OpKind.Immediate32to64)
        {
            var adjustment = instruction.Op1Kind == OpKind.Immediate8to64 ? instruction.Immediate8to64 : instruction.Immediate32to64;
            stack = Add(state.Stack, instruction.Mnemonic == Mnemonic.Sub ? -adjustment : adjustment);
        }
        else if (instruction.Mnemonic == Mnemonic.Leave)
        {
            stack = Add(state.Frame, 8);
            frame = null;
        }
        return new(stack, frame);
    }

    private static bool MayMove(in Instruction instruction)
    {
        if (instruction.IsStackInstruction) return true;
        for (var operand = 0; operand < instruction.OpCount; operand++)
        {
            if (instruction.GetOpKind(operand) == OpKind.Register &&
                instruction.GetOpRegister(operand).GetFullRegister() is Register.RSP or Register.RBP)
                return true;
        }

        return false;
    }

    private static bool SetsFrame(in Instruction instruction) =>
        instruction.Mnemonic == Mnemonic.Mov && instruction.Op1Kind == OpKind.Register &&
        instruction.Op0Register == Register.RBP && instruction.Op1Register == Register.RSP;

    private static long? Add(long? value, long adjustment)
    {
        if (value is not long offset || adjustment < -0x100000 || adjustment > 0x100000) return null;
        var result = offset + adjustment;
        return result is >= -0x100000 and <= 0x100000 ? result : null;
    }
}
