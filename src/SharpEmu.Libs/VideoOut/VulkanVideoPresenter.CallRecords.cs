// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.VideoOut;

// The call records of a program linked with run-time record arguments (CallRecordSelector). For every record of a dispatch's
// tables, the host reads each image and sampler its callee reads through the record's argument, gives each distinct
// descriptor an element of set 1 from BindlessHeap.CallRecordFirstIndex on, and writes the table the shader's call entries
// search (BindlessHeap.CallRecordKeyWords). The memory a callee reads through its record, its own reads and its buffers, is
// made resident through the device-address table as a planned range would be.
internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private readonly record struct CallRecordWords(ulong First, ulong Second, ulong Third, ulong Fourth)
        {
            private static ulong Pair(uint low, uint high) => low | ((ulong)high << 32);

            public static CallRecordWords From(CallRecordField field, ReadOnlySpan<uint> words)
            {
                if (field.Sampler)
                {
                    // WriteHeapSampler disables comparison for the ordinary sampler array.
                    var sampler = new SamplerDescriptorWords(words);
                    var modes = words[0] & (field.Slot == BindlessHeap.CompareSamplerSlot ? 0xffffu : 0x8fffu);
                    if (sampler.MagnifyFilter < (uint)SamplerFilter.AnisotropicPoint && sampler.MinifyFilter < (uint)SamplerFilter.AnisotropicPoint)
                        modes &= ~(7u << 9);
                    var lod = sampler.MipFilter == (uint)SamplerMipFilter.None ? 0 : words[1] & 0xffffffu;
                    var filters = words[2] & 0xFFFFFu | sampler.MagnifyFilter << 20 | sampler.MinifyFilter << 22 | sampler.MipFilter << 26;
                    var border = sampler.BorderColorType << 30;
                    if (sampler.BorderColorType == (uint)SamplerBorderColor.FromTable)
                        border |= sampler.BorderColorIndex;
                    return new(Pair(modes, lod), Pair(filters, border), 0, 0);
                }

                var word5 = words[5];
                var word6 = words[6];
                if ((word5 & ResourceSnapshot.MipStatisticsEnableWordMask) == 0)
                {
                    word5 &= ~(0xfffu << 8); // Inactive LOD warning threshold.
                    word6 &= ~ResourceSnapshot.MipStatisticsSlotWordMask;
                }
                return new(Pair(words[0], words[1]), Pair(words[2], words[3]), Pair(words[4], word5), Pair(word6, words[7]));
            }
        }

        private readonly Dictionary<(int Slot, CallRecordWords Words), HeapEntry> _callRecordEntries = new();
        private readonly uint[] _callRecordNext = new uint[BindlessHeap.ArrayCount];
        private int _callRecordReports;

        // The preparation without call record spans (VulkanVideoPresenter.CallRecordSpans.cs), which is also their reference.
        private (uint[] Words, DeviceAddressRange[] Ranges) PrepareCallRecordsOriginal(ShaderProgramInfo program, ShaderStageResources stage)
        {
            var callees = program.CallRecordCallees;
            var targets = stage.CallTargets ?? [];
            var slotOf = new Dictionary<ulong, int>(targets.Length);
            for (var slot = 0; slot < targets.Length; slot++)
            {
                slotOf.TryAdd(targets[slot], slot);
            }

            var rows = new List<(uint Low, uint High, uint Callee, ulong Argument)>(stage.CallRecords?.Length ?? 0);
            foreach (var (target, argument) in stage.CallRecords ?? [])
            {
                if (slotOf.TryGetValue(target, out var slot) && slot < callees.Count &&
                    !LeavesRecordOut(callees[slot], target, argument, program.Hash))
                {
                    rows.Add(((uint)argument, (uint)(argument >> 32), (uint)slot, argument));
                }
            }

            rows.Sort(static (left, right) =>
                left.High != right.High ? left.High.CompareTo(right.High) :
                left.Low != right.Low ? left.Low.CompareTo(right.Low) : left.Callee.CompareTo(right.Callee));
            if (rows.Count > BindlessHeap.CallRecordMaximumRows)
            {
                if (_callRecordReports++ < 8)
                {
                    Console.Error.WriteLine(
                        $"[GPU][WARN] A dispatch has more call records than the shader searches: records={rows.Count} " +
                        $"searched={BindlessHeap.CallRecordMaximumRows} hash=0x{program.Hash:X16}.");
                }

                rows.RemoveRange((int)BindlessHeap.CallRecordMaximumRows, rows.Count - (int)BindlessHeap.CallRecordMaximumRows);
            }

            var fieldWords = 0;
            foreach (var row in rows)
            {
                fieldWords += callees[(int)row.Callee].Fields.Length;
            }

            var keyWords = (int)BindlessHeap.CallRecordKeyWords;
            var rowStarts = 1 + rows.Count * keyWords;
            var words = new uint[Math.Max(rowStarts + rows.Count + fieldWords, (int)BindlessHeap.CallRecordMinimumWords)];
            words[0] = (uint)rows.Count;
            var cursor = rowStarts + rows.Count;
            var ranges = new List<DeviceAddressRange>();
            Span<uint> buffer = stackalloc uint[4];
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                words[1 + index * keyWords] = row.Low;
                words[2 + index * keyWords] = row.High;
                words[3 + index * keyWords] = row.Callee;
                words[rowStarts + index] = (uint)cursor;
                var callee = callees[(int)row.Callee];
                foreach (var field in callee.Fields)
                {
                    words[cursor++] = CallRecordElement(field, row.Argument);
                }

                if (callee.ArgumentBytes != 0)
                {
                    ranges.Add(new DeviceAddressRange(uint.MaxValue, row.Argument, callee.ArgumentBytes, true, false));
                }

                foreach (var field in callee.Buffers)
                {
                    if (!HeapMemory.TryRead(row.Argument + field.Immediate, MemoryMarshal.AsBytes(buffer)))
                    {
                        continue;
                    }

                    var address = buffer[0] | ((ulong)(buffer[1] & 0xFFFF) << 32);
                    var stride = (buffer[1] >> 16) & 0x3FFF;
                    var size = (ulong)buffer[2] * Math.Max(stride, 1u);
                    if (Gpu.Pipelines.ShaderProgramCache.ClassifyRecordBuffer(address, size, field.Written) ==
                        Gpu.Pipelines.ShaderProgramCache.RecordBuffer.Resident)
                    {
                        ranges.Add(new DeviceAddressRange(uint.MaxValue, address, size, true, field.Written));
                    }
                }
            }

            ranges.AddRange(stage.CallRecordRanges ?? []);
            return (words, MergeCallRecordRanges(ranges));
        }

        // Whether a record is left out because a buffer its callee writes holds no buffer descriptor
        // (ShaderProgramCache.ClassifyRecordBuffer): its call returns at once instead of storing through it.
        private bool LeavesRecordOut(CallRecordCallee callee, ulong target, ulong argument, ulong hash)
        {
            Span<uint> buffer = stackalloc uint[4];
            foreach (var field in callee.Buffers)
            {
                if (!HeapMemory.TryRead(argument + field.Immediate, MemoryMarshal.AsBytes(buffer)))
                {
                    continue;
                }

                var address = buffer[0] | ((ulong)(buffer[1] & 0xFFFF) << 32);
                var size = (ulong)buffer[2] * Math.Max((buffer[1] >> 16) & 0x3FFF, 1u);
                if (Gpu.Pipelines.ShaderProgramCache.ClassifyRecordBuffer(address, size, field.Written) ==
                    Gpu.Pipelines.ShaderProgramCache.RecordBuffer.LeaveRecordOut)
                {
                    if (_callRecordReports++ < 8)
                    {
                        Console.Error.WriteLine($"[GPU][WARN][LINKED_PROGRAM] A call record's buffer describes no buffer; its call returns at once: " +
                            $"hash=0x{hash:X16} target=0x{target:X} argument=0x{argument:X} base=0x{address:X} size=0x{size:X}.");
                    }

                    return true;
                }
            }

            return false;
        }

        // The element of set 1 that holds the descriptor a record's callee reads Immediate bytes past its argument: one per
        // distinct descriptor and array, resolved when it is first seen.
        private uint CallRecordElement(CallRecordField field, ulong argument)
        {
            Span<uint> words = stackalloc uint[8];
            var count = field.Sampler ? 4 : 8;
            if (!HeapMemory.TryRead(argument + field.Immediate, MemoryMarshal.AsBytes(words[..count])))
            {
                return BindlessHeap.CallRecordNullIndex;
            }

            return CallRecordElement(field, words);
        }

        // The element of a field whose descriptor words were read: eight words, a sampler's last four zero.
        private uint CallRecordElement(CallRecordField field, ReadOnlySpan<uint> words)
        {
            var count = field.Sampler ? 4 : 8;
            if (CallRecordElementForTests is { } element)
            {
                return element(field.Slot, words.ToArray());
            }

            if (field.Sampler && IsUninitializedHeapSampler(words))
                return BindlessHeap.CallRecordNullIndex;

            var key = (field.Slot, CallRecordWords.From(field, words));
            if (_callRecordEntries.TryGetValue(key, out var entry))
            {
                if (!entry.Resolved && _imageCache.HoldsMappedTexels(entry.Request is { } request ? request.Value.Description : default))
                {
                    ResolveHeapEntry(entry);
                }

                return entry.Index;
            }

            var next = _callRecordNext[field.Slot];
            if (BindlessHeap.CallRecordFirstIndex + next >= BindlessHeap.CallRecordNullIndex)
            {
                if (_callRecordReports++ < 8)
                {
                    Console.Error.WriteLine($"[GPU][WARN] The call record elements of a bindless heap array are used up: slot={field.Slot}.");
                }

                return BindlessHeap.CallRecordNullIndex;
            }

            _callRecordNext[field.Slot] = next + 1;
            entry = new HeapEntry { Slot = field.Slot, Index = BindlessHeap.CallRecordFirstIndex + next, Words = words[..count].ToArray() };
            _callRecordEntries.Add(key, entry);
            ResolveHeapEntry(entry);
            return entry.Index;
        }

        // Ranges that overlap or meet, or lie apart only by readable memory within a page, become one, so a dispatch makes few
        // ranges resident for many records.
        private DeviceAddressRange[] MergeCallRecordRanges(List<DeviceAddressRange> ranges)
        {
            if (ranges.Count == 0)
            {
                return [];
            }

            ranges.Sort(static (left, right) => left.Written != right.Written ? left.Written.CompareTo(right.Written) : left.Base.CompareTo(right.Base));
            var merged = new List<DeviceAddressRange>(ranges.Count);
            var current = ranges[0];
            for (var index = 1; index < ranges.Count; index++)
            {
                var range = ranges[index];
                var end = current.Base + current.Size;
                if (range.Written == current.Written &&
                    (range.Base <= end || (range.Base - end <= 4096 && _guestMemory.CanRead(end, range.Base - end))))
                {
                    current = current with { Size = Math.Max(end, range.Base + range.Size) - current.Base };
                    continue;
                }

                merged.Add(current);
                current = range;
            }

            merged.Add(current);
            return [.. merged];
        }
    }
}
