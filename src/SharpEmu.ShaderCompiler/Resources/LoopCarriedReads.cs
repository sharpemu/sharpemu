// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Resources;

// Whether a value depends on a loop that recomputes it from memory it read on an earlier iteration (a pointer walk):
// such a value differs per iteration even when its phis look structurally invariant. A phi's answer does not depend on
// the value asked about, and the graph does not change while one instance answers, so both a phi's answer and each
// value's answer are kept. A large program asks for every dword of every handle, and walking the whole graph once per
// phi for each question made planning one program take seconds.
internal sealed class LoopCarriedReads(Func<ScalarValue, ScalarValue[]> dependencies)
{
    private readonly Dictionary<ScalarValue, bool> _phis = [];
    private readonly Dictionary<ScalarValue, bool> _values = [];

    public bool DependsOn(ScalarValue value)
    {
        if (_values.TryGetValue(value, out var known))
            return known;

        var result = false;
        var pending = new Stack<ScalarValue>();
        var visited = new HashSet<ScalarValue>();
        pending.Push(value);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
                continue;
            // A value answered before stands for everything it depends on.
            if (!ReferenceEquals(current, value) && _values.TryGetValue(current, out var answered))
            {
                if (answered)
                {
                    result = true;
                    break;
                }

                continue;
            }

            if (current.Kind == ScalarValueKind.Phi && IsLoopCarried(current))
            {
                result = true;
                break;
            }

            foreach (var operand in dependencies(current))
                pending.Push(operand);
        }

        // A search that finds no loop-carried phi walked everything each value it visited depends on, so none of them
        // depends on one either: kept for all, a later question stops where it meets them.
        if (result)
            _values[value] = true;
        else
            foreach (var current in visited)
                _values[current] = false;

        return result;
    }

    private readonly Stack<(ScalarValue Value, bool ThroughRead)> _stack = new();
    private readonly HashSet<(ScalarValue, bool)> _seen = [];

    // Whether the phi is reached again below a memory read reached from its own operands.
    private bool IsLoopCarried(ScalarValue phi)
    {
        if (_phis.TryGetValue(phi, out var known))
            return known;

        var result = false;
        _stack.Clear();
        _seen.Clear();
        foreach (var operand in phi.Operands)
            _stack.Push((operand, false));
        while (_stack.TryPop(out var entry))
        {
            if (!_seen.Add(entry))
                continue;
            if (ReferenceEquals(entry.Value, phi) && entry.ThroughRead)
            {
                result = true;
                break;
            }

            if (ReferenceEquals(entry.Value, phi))
                continue;
            var throughRead = entry.ThroughRead ||
                entry.Value.Kind is ScalarValueKind.ScalarAddressWord or ScalarValueKind.ScalarBufferWord or
                    ScalarValueKind.ResourceTableWord;
            foreach (var operand in dependencies(entry.Value))
                _stack.Push((operand, throughRead));
        }

        _phis[phi] = result;
        return result;
    }
}
