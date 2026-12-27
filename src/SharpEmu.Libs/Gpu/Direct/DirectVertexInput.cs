// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;

namespace SharpEmu.Libs.Gpu.Direct;

internal sealed unsafe class DirectVertexInput
{
    internal const int MaximumAttributes = 16;
    private const int MaximumSpan = 64;
    private const int LayoutWords = 4;
    private const int StreamWords = 4;
    private const int DescriptorBytes = 16;
    private const ulong AddressMask = 0x0000_FFFF_FFFF_FFFFul;

    private readonly int[] _semantics;
    private readonly uint _firstSemantic;
    private readonly int _span;
    private readonly int _attributeRegister;
    private readonly int _bufferRegister;
    private readonly int _vertexOffsetWord;
    private readonly int _instanceOffsetWord;

    internal readonly int WordOffset;

    internal DirectVertexInput(VertexInputInfo input, int wordOffset)
    {
        WordOffset = wordOffset;
        _semantics = SemanticsOf(input, out _firstSemantic, out _span);
        _attributeRegister = input.FetchAttributeRegister;
        _bufferRegister = input.FetchBufferRegister;
        var program = input.Stage.Program!;
        _vertexOffsetWord = UserDataWordOf(program, program.VertexOffsetScalarRegister);
        _instanceOffsetWord = UserDataWordOf(program, program.InstanceOffsetScalarRegister);
    }

    internal int AttributeCount => _semantics.Length;

    internal int WordCount => _semantics.Length * (LayoutWords + StreamWords);

    internal int StreamOffset => WordOffset + _semantics.Length * LayoutWords;

    internal static bool Supports(VertexInputInfo input)
    {
        if (!input.FetchEmbedded || input.Attributes.Length is 0 or > MaximumAttributes || input.Stage.Program is null) return false;
        SemanticsOf(input, out _, out var span);
        return span <= MaximumSpan;
    }

    internal static int UserDataWordsOf(VertexInputInfo input)
    {
        var program = input.Stage.Program!;
        var words = Math.Max(input.FetchAttributeRegister, input.FetchBufferRegister) + 2;
        words = Math.Max(words, UserDataWordOf(program, program.VertexOffsetScalarRegister) + 1);
        return Math.Max(words, UserDataWordOf(program, program.InstanceOffsetScalarRegister) + 1);
    }

    private static int UserDataWordOf(ShaderProgramInfo program, int register) => register < (int)program.UserDataBase ? -1 : register - (int)program.UserDataBase;

    private static int[] SemanticsOf(VertexInputInfo input, out uint first, out int span)
    {
        var lowest = input.Attributes.Min(static attribute => attribute.AttributeId);
        first = (uint)lowest;
        span = input.Attributes.Max(static attribute => attribute.AttributeId) - lowest + 1;
        return Array.ConvertAll(input.Attributes, attribute => attribute.AttributeId - lowest);
    }

    internal bool TryEvaluate<TMemory>(ref TMemory memory, uint* userData, uint* output) where TMemory : struct, IDirectTableMemory
    {
        var attributeTable = *(ulong*)(userData + _attributeRegister);
        var bufferTable = *(ulong*)(userData + _bufferRegister);
        if (attributeTable == 0 || bufferTable == 0) return false;
        var attributes = (uint*)memory.Resolve(attributeTable + (ulong)_firstSemantic * sizeof(uint), (uint)_span * sizeof(uint));
        if (attributes == null) return false;
        var layout = output + WordOffset;
        var streams = output + StreamOffset;
        var count = _semantics.Length;
        var first = 31u;
        var last = 0u;
        for (var index = 0; index < count; index++)
        {
            var attribute = attributes[_semantics[index]];
            layout[index * LayoutWords] = attribute;
            first = Math.Min(first, attribute & 0x1F);
            last = Math.Max(last, attribute & 0x1F);
        }

        var descriptors = (uint*)memory.Resolve(bufferTable + (ulong)first * DescriptorBytes, (last - first + 1) * DescriptorBytes);
        if (descriptors == null) return false;
        var rates = stackalloc uint[MaximumAttributes];
        var addresses = stackalloc ulong[MaximumAttributes];
        var used = 0;
        for (var index = 0; index < count; index++, layout += LayoutWords)
        {
            var attribute = layout[0];
            var descriptor = descriptors + ((attribute & 0x1F) - first) * StreamWords;
            var word3 = VertexInputResolver.ApplyAttributeFormat(descriptor[3], attribute);
            var address = ((descriptor[0] | ((ulong)descriptor[1] << 32)) + ((attribute >> 14) & 0xFFF)) & AddressMask;
            var stride = (descriptor[1] >> 16) & 0x3FFF;
            var records = descriptor[2];
            var rate = stride | ((attribute >> 26) & 1) << 16;
            var slot = 0;
            for (; slot < used; slot++)
            {
                if (rates[slot] != rate) continue;
                var lowest = Math.Min(address, *(ulong*)(streams + slot * StreamWords));
                if (address - lowest >= stride || *(ulong*)(streams + slot * StreamWords) - lowest >= stride) continue;
                if (streams[slot * StreamWords + 2] != records) return false;
                *(ulong*)(streams + slot * StreamWords) = lowest;
                break;
            }

            if (slot == used)
            {
                var size = stride == 0 ? records : (ulong)stride * records;
                if (stride == 0 && records != 0 && ((word3 >> 28) & 3) == 2)
                    size = Math.Max(size, VertexAttributeFormats.StorageByteSize(new BufferDescriptorWords(descriptor[0], descriptor[1], records, word3)));
                if (size > uint.MaxValue) return false;
                var stream = streams + slot * StreamWords;
                *(ulong*)stream = address;
                stream[2] = records;
                stream[3] = (uint)size;
                rates[slot] = rate;
                used++;
            }

            addresses[index] = address;
            layout[1] = word3;
            layout[2] = (descriptor[1] >> 16) | (uint)slot << 16;
        }

        layout = output + WordOffset;
        for (var index = 0; index < count; index++, layout += LayoutWords)
            layout[3] = (uint)(addresses[index] - *(ulong*)(streams + (layout[2] >> 16) * StreamWords));
        for (var slot = 0; slot < used; slot++)
            if (streams[slot * StreamWords + 3] != 0 && *(ulong*)(streams + slot * StreamWords) == 0) return false;
        new Span<uint>(streams + used * StreamWords, (count - used) * StreamWords).Clear();
        return true;
    }

    internal void AddLayout(uint* words, ref DirectDigest digest)
    {
        var layout = words + WordOffset;
        for (var index = 0; index < _semantics.Length; index++, layout += LayoutWords) digest.Add(*(ulong*)layout, *(ulong*)(layout + 2));
    }

    internal int StreamCount(uint* words)
    {
        var streams = 0u;
        for (var index = 0; index < _semantics.Length; index++) streams = Math.Max(streams, (words[WordOffset + index * LayoutWords + 2] >> 16) + 1);
        return (int)streams;
    }

    internal static ulong StreamAddress(uint* streams, int stream) => *(ulong*)(streams + stream * StreamWords);

    internal static uint StreamSize(uint* streams, int stream) => streams[stream * StreamWords + 3];

    internal uint VertexOffset(uint* userData) => _vertexOffsetWord < 0 ? 0 : userData[_vertexOffsetWord];

    internal uint InstanceOffset(uint* userData) => _instanceOffsetWord < 0 ? 0 : userData[_instanceOffsetWord];

    internal VertexInputBuffer[] BuffersOf(uint* words)
    {
        var buffers = new VertexInputBuffer[StreamCount(words)];
        var streams = words + StreamOffset;
        for (var index = _semantics.Length - 1; index >= 0; index--)
        {
            var layout = words + WordOffset + index * LayoutWords;
            var slot = (int)(layout[2] >> 16);
            buffers[slot] = new VertexInputBuffer(StreamAddress(streams, slot), layout[2] & 0x3FFF, streams[slot * StreamWords + 2], ((layout[0] >> 26) & 1) != 0);
        }

        return buffers;
    }

    internal VertexAttributeResource[] AttributesOf(uint* words, VertexAttributeResource[] template)
    {
        var attributes = new VertexAttributeResource[template.Length];
        var streams = words + StreamOffset;
        for (var index = 0; index < attributes.Length; index++)
        {
            var layout = words + WordOffset + index * LayoutWords;
            var slot = (int)(layout[2] >> 16);
            var address = StreamAddress(streams, slot) + layout[3];
            attributes[index] = template[index] with
            {
                Descriptor = new BufferDescriptorWords((uint)address, (layout[2] & 0xFFFF) << 16 | (uint)(address >> 32), streams[slot * StreamWords + 2], layout[1]),
                FetchIndex = (layout[0] >> 26) & 1,
                BufferIndex = slot,
                OffsetBytes = layout[3],
            };
        }

        return attributes;
    }

    internal bool Matches(uint* words, VertexInputInfo input) =>
        input.Attributes.Length == _semantics.Length && BuffersOf(words).AsSpan().SequenceEqual(input.Buffers) &&
        AttributesOf(words, input.Attributes).AsSpan().SequenceEqual(input.Attributes);
}
