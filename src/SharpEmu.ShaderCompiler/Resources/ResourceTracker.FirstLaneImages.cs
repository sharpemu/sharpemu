// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Resources;

public sealed partial class ResourceTracker
{
    // The first active lane supplies one whole descriptor. Bind both table entries and let
    // the image operation compare its actual SGPRs with the alternate entry's unmodified words.
    private bool TryMakeFirstLaneImage(ScalarValue handle, out IndirectImagePlan plan)
    {
        plan = null!;
        if (handle.Kind != ScalarValueKind.ImageHandle || handle.Operands.Length != 8) return false;
        var firstRead = Invariant(handle.Operands[0]);
        if (firstRead.Kind != ScalarValueKind.FirstLane) return false;
        var block = _graph.ControlFlow.BlockOf((uint)firstRead.Payload);
        var firstChoice = Invariant(firstRead.Operands[0]);
        if (block < 0 || firstChoice.Kind != ScalarValueKind.Select ||
            ValidateSource(new DescriptorSource { Dwords = handle.Operands }, out _)) return false;
        var predicate = firstChoice.Operands[0];
        var primary = new ScalarValue[8];
        var alternate = new ScalarValue[8];
        for (var i = 0; i < primary.Length; i++)
        {
            var read = Invariant(handle.Operands[i]);
            if (read.Kind != ScalarValueKind.FirstLane || read.Operands[1] != firstRead.Operands[1] ||
                _graph.ControlFlow.BlockOf((uint)read.Payload) != block) return false;
            var choice = Invariant(read.Operands[0]);
            primary[i] = SelectedWord(choice, predicate, false);
            alternate[i] = SelectedWord(choice, predicate, true);
            if (primary[i].Kind != ScalarValueKind.ResourceTableWord || alternate[i].Kind != ScalarValueKind.ResourceTableWord)
                return false;
        }

        // Graph predicates may contain unknown input VGPRs. Verify that each descriptor
        // copy actually shares one mask across all eight words before binding only two views.
        if (!CopiedAsWholeDescriptors(handle)) return false;

        var candidates = new[]
        {
            new DirectImageCandidate(0, InternSource(new DescriptorSource { Dwords = primary })),
            new DirectImageCandidate(1, InternSource(new DescriptorSource { Dwords = alternate })),
        };
        var image = new DescriptorSource
        {
            Dwords = primary,
            IndirectImage = new IndirectImageSelector(0, 0, 0, 0, 0) { DirectCandidates = candidates },
        };
        plan = new IndirectImagePlan
        {
            Handle = handle,
            Source = InternSource(image),
            Key = _plan.TableReads[(int)primary[0].Payload].Value,
            AlternateDescriptorSlots = alternate.Select(word => (uint)word.Payload).ToArray(),
            SuppressMemoryReads = false,
        };
        return true;
    }

    private bool CopiedAsWholeDescriptors(ScalarValue handle)
    {
        var ops = _graph.Program.Instructions;
        var first = FirstInstructionAt((uint)Invariant(handle.Operands[0]).Payload);
        if (first + 8 > ops.Count || ops[first].Sources is not [{ Kind: Gen5OperandKind.VectorRegister } start]) return false;
        for (var i = 0; i < 8; i++)
        {
            if (ops[first + i].Pc != Invariant(handle.Operands[i]).Payload ||
                ops[first + i].Sources is not [{ Kind: Gen5OperandKind.VectorRegister } source] || source.Value != start.Value + i)
                return false;
        }

        int copies = 0;
        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            if (op.Opcode is "VMovreldB32" or "VMovrelsdB32" or "VMovrelsd2B32") return false;
            if (!op.Destinations.Any(d => d.Kind == Gen5OperandKind.VectorRegister && d.Value - start.Value < 8)) continue;
            if (++copies > 2 || i + 8 > ops.Count || op.Opcode is not ("VMovB32" or "VCndmaskB32")) return false;
            for (uint word = 0; word < 8; word++)
            {
                var copy = ops[i + (int)word];
                if (copy.Opcode != op.Opcode || copy.Control != op.Control || _graph.ControlFlow.BlockOf(copy.Pc) != _graph.ControlFlow.BlockOf(op.Pc) ||
                    copy.Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } dst] || dst.Value != start.Value + word ||
                    copy.Sources.Count != op.Sources.Count ||
                    (copy.Opcode == "VCndmaskB32" && copy.Sources.Count > 2 && copy.Sources[2] != op.Sources[2])) return false;
            }
            i += 7;
        }
        return copies != 0;
    }

    // Complementary EXEC writes can leave the old VGPR on an unreachable arm.
    private ScalarValue SelectedWord(ScalarValue value, ScalarValue condition, bool when)
    {
        static (ScalarValue Term, bool Inverted) Term(ScalarValue value)
        {
            var inverted = false;
            while (value.Kind == ScalarValueKind.Operation)
            {
                if (value.Operation == ScalarOperation.LogicalNot)
                {
                    inverted = !inverted;
                    value = value.Operands[0];
                }
                else if (value.Operation is ScalarOperation.LogicalAnd or ScalarOperation.LogicalXor &&
                    value.Operands[0].IsConstant && value.Operands[0].ConstantBool)
                {
                    inverted ^= value.Operation == ScalarOperation.LogicalXor;
                    value = value.Operands[1];
                }
                else break;
            }
            return (value, inverted);
        }

        var expected = Term(condition);
        while (value.Kind == ScalarValueKind.Select)
        {
            var actual = Term(value.Operands[0]);
            if (actual.Term != expected.Term) break;
            value = Invariant(value.Operands[(when ^ actual.Inverted ^ expected.Inverted) ? 1 : 2]);
        }
        return value;
    }
}
