// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Resources;

// The descriptor heaps a bindless shader indexes at run time: buffers of records that hold 32-byte T#s or 16-byte S#s,
// each read at a record only the shader knows. Descriptor set 1 holds a sampled-image array and a sampler array.
// Each image class and sampler role has its own record-to-descriptor map and a bitset in which the shader marks
// the records it reads for the host to resolve. A program may read several heaps, and a record may hold more than a descriptor
// (a material or terrain record with its textures among other fields), so the elements a read takes are those of its
// heap view (HeapView): the host gives each view its own run of elements for every draw.
public static class BindlessHeap
{
    public const uint DescriptorSet = 1;
    // Every view of a draw has its own elements: a title that keeps two copies of a 46158-record texture heap beside its
    // tables needs more than twice that.
    public const uint Capacity = 131072;
    public const uint ImageRecordBytes = 32;
    // A T# an R128 image instruction reads is its first four words.
    public const uint R128RecordBytes = 16;
    public const uint SamplerRecordBytes = 16;
    public const uint FeedbackBinding = 63;
    // Call records have their own logical addresses. Both regions draw descriptors from the same native pool.
    public const uint LogicalElements = Capacity + 16384;
    public const uint FeedbackWordsPerArray = LogicalElements / 32;

    // After the mark bitsets the feedback buffer holds the numeric class of every image element (ClassCode, ClassBits
    // each), which the host writes with the element's view: the format of a record is unknown until the shader picks it.
    public const uint ClassBits = 2;
    public const uint ClassMask = (1u << (int)ClassBits) - 1;
    public const uint ClassesPerWord = 32 / ClassBits;
    public const uint ClassWordShift = 4;
    public const uint ClassWords = LogicalElements >> (int)ClassWordShift;

    // Each logical row ends with the descriptors assigned to call records and a permanent null entry.
    public const uint CallRecordFirstIndex = Capacity;
    public const uint CallRecordNullIndex = LogicalElements - 1;

    // The call records buffer of a dispatch (DescriptorBindingKind.CallRecords): word 0 holds the row count N, then N rows of
    // CallRecordKeyWords (argument low, argument high, callee slot) in ascending order, then each row's first field word,
    // then the rows' fields: one set-1 element for each field of the row's callee (CallRecordCallee.Fields).
    public const uint CallRecordKeyWords = 3;

    // The lookup reaches this many rows; the host gives a dispatch no more.
    public const uint CallRecordMaximumRows = 32767;

    // The buffer holds at least this many words, so the lookup of an empty table reads inside it.
    public const uint CallRecordMinimumWords = 8;

    // The image classes in feedback row order; the sampler roles follow them. A row holds float views and,
    // when its class has integer forms (HoldsIntegers), the views of integer textures, which a shader reads through an
    // unsigned or a signed declaration of the same binding: an element's numeric class says which declaration reads it.
    public static readonly HeapImageClass[] ImageClasses = BuildImageClasses();

    public static readonly DescriptorBindingKind[] ImageKinds = ImageClasses.Select(static heapClass => heapClass.Kind).ToArray();

    // A 3D or cube read of a record that holds a 2D texture reads it through the float 2D-array class (LayerSlot): the
    // hardware takes the third coordinate as the layer.
    public static readonly int VolumeSlot = Array.FindIndex(ImageClasses, static heapClass => heapClass.Dimension == ImageDimension.Dim3D);

    public static readonly int VolumeLayerSlot = Array.FindIndex(ImageClasses, static heapClass =>
        heapClass is { Dimension: ImageDimension.Dim2DArray, Cube: false, Compare: false });

    public static int LayerSlot(bool compare) => compare
        ? Array.FindIndex(ImageClasses, static heapClass => heapClass is { Dimension: ImageDimension.Dim2DArray, Compare: true })
        : VolumeLayerSlot;

    // A size query encoded 1D reads its record through the 2D-array class (VolumeLayerSlot) instead.
    public static readonly int OneDimensionalSlot = Array.FindIndex(ImageClasses, static heapClass => heapClass.Dimension == ImageDimension.Dim1D);

    public static int SamplerSlot => ImageKinds.Length;

    public static int CompareSamplerSlot => ImageKinds.Length + 1;

    public static int ArrayCount => ImageKinds.Length + 2;

    public static uint MarkWords => (uint)ArrayCount * FeedbackWordsPerArray;

    // Set by a shader that reported a request (below), right after the marks, so the host reads it back with them and copies
    // the request words only when there is one.
    public static uint RequestFlagWord => MarkWords;

    // The element classes (ClassCode), after the request flag.
    public static uint ClassWordBase => RequestFlagWord + 1;

    // Each logical array has a row of physical descriptor indices after the class words.
    // Physical element zero in both descriptor arrays stays null.
    public static uint DescriptorRow(int slot) => ClassWordBase + ClassWords + (uint)slot * LogicalElements;

    // After the descriptor rows the shader reports, for each heap view, how many records it needs: an atomic maximum of the
    // record past the view's end it read, in the word of the view's first element (the image views' words, then the sampler
    // views').
    public const uint RequestWords = 2 * Capacity;

    public static uint ImageRequestWordBase => DescriptorRow(ArrayCount);

    public static uint SamplerRequestWordBase => ImageRequestWordBase + Capacity;

    public static uint FeedbackWords => ImageRequestWordBase + RequestWords;

    public static uint DescriptorBinding(int slot) => slot < SamplerSlot ? 0u : (uint)SamplerSlot;

    // An integer texture is read by loads, which no cube or depth-compare class serves.
    public static bool HoldsIntegers(int slot) =>
        (uint)slot < (uint)ImageClasses.Length && ImageClasses[slot] is { Cube: false, Compare: false };

    public static uint ClassCode(ImageNumericClass numericClass) => numericClass switch
    {
        ImageNumericClass.Uint => 1,
        ImageNumericClass.Sint => 2,
        _ => 0,
    };

    // The feedback row of an image class, or -1 when the heap has no row for it.
    public static int ImageSlot(DescriptorBindingKind kind) => Array.IndexOf(ImageKinds, kind);

    private static HeapImageClass[] BuildImageClasses()
    {
        static HeapImageClass Class(ImageDimension dimension, bool cube = false, bool compare = false) =>
            new(ImageDescriptorBinding.ForImage(new ImageResource
            {
                ResourceClass = ImageResourceClass.Sampled,
                NumericClass = ImageNumericClass.Float,
                Dimension = dimension,
                Cube = cube,
                DepthCompare = compare,
            }) ?? throw new InvalidOperationException("A bindless heap image class has no binding kind."), dimension, cube, compare);

        return
        [
            Class(ImageDimension.Dim2D),
            Class(ImageDimension.Dim2DArray),
            Class(ImageDimension.Dim3D),
            Class(ImageDimension.Dim1D),
            Class(ImageDimension.Cube, cube: true),
            Class(ImageDimension.Dim2D, compare: true),
            Class(ImageDimension.Dim2DArray, compare: true),
            Class(ImageDimension.Cube, cube: true, compare: true),
        ];
    }
}

// One logical image row, identified by the binding kind and view shape its shader reads.
public readonly record struct HeapImageClass(DescriptorBindingKind Kind, ImageDimension Dimension, bool Cube, bool Compare);

// A descriptor the shader reads from a bindless heap at a record it picks at run time: the heap V# source, the scalar
// read of the record's first dword (whose dynamic offset the shader keeps), that read's immediate offset and the record
// size. A cube image is sampled through a cube view. An R128 image instruction reads a 16-byte T#: the words after it in
// the heap are not the descriptor's.
public sealed record HeapRecordSelector(uint HeapSource, int KeyMemoryIndex, uint Immediate, uint RecordBytes)
{
    public bool Cube { get; init; }

    public bool R128 { get; init; }

    // When set, the record's field at Immediate is a 64-bit pointer and the descriptor lies this many bytes from its target
    // (the signed immediate of the scalar load that reads it).
    public int? PointeeOffset { get; init; }
}

// One image access whose image or sampler is a heap record.
public sealed record HeapRecordAccess(int MemoryIndex, uint Source, bool Sampler);

// An image or sampler a linked callee reads through its record's run-time argument (ShaderCallEntryControl.RuntimeArgument),
// Immediate bytes past it. Every record of the callee has its own; the host resolves them into set 1 for the records of each
// dispatch. A cube image is sampled through a cube view.
public sealed record CallRecordSelector(uint Immediate, uint RecordBytes)
{
    public bool Cube { get; init; }
}

// One image access whose image or sampler a call record holds.
public sealed record CallRecordAccess(int MemoryIndex, uint Source, bool Sampler);

// A descriptor every record of one callee holds: its offset from the record's argument, whether it is a sampler, and the
// set-1 array it is read from.
public readonly record struct CallRecordField(uint Immediate, bool Sampler, int Slot);

// Where an access reads its call record descriptor: the field's number among its callee's fields, and the set-1 array.
public readonly record struct CallRecordFieldUse(int Field, int Slot);

// A buffer V# every record of one callee holds Immediate bytes past its argument, and whether the callee writes the buffer.
public readonly record struct CallRecordBuffer(uint Immediate, bool Written);

// What the plan finds a callee reads through each record's argument besides images and samplers: the buffers whose V#s the
// record holds, those whose V#s the callee computes from it (CallRecordBufferWords), and how many bytes past the argument its
// own scalar reads reach.
public sealed record CallRecordCalleePlan(CallRecordBuffer[] Buffers, CallRecordBufferWords[] BufferWords, uint ArgumentBytes);

// A buffer V# a callee computes from its record's argument (a V# read from memory a V# of the record names, say): its words
// with the argument as the call argument pair (ScalarValueGraph.CallArgumentRegisterBase), and whether the callee writes it.
public sealed record CallRecordBufferWords(ScalarValue[] Words, bool Written);

// What the host resolves for each record of one callee: its image and sampler fields in the order the module numbers them,
// its buffers, which the host makes resident through the device-address table, and the bytes past the argument the callee
// reads itself.
public sealed record CallRecordCallee(CallRecordField[] Fields, CallRecordBuffer[] Buffers, uint ArgumentBytes);

// A heap view of a program: the heap V# the plan evaluates for every draw, whether its records hold samplers, the
// immediate offset the program reads them at, whether it reads them as 16-byte T#s (R128), and the descriptor's offset past
// a pointer the records hold there (HeapRecordSelector.PointeeOffset).
public sealed record HeapRecordSource(uint Source, bool Sampler, uint Immediate = 0, bool R128 = false, int? PointeeOffset = null);

// One heap view of a draw: the heap V#'s base address, record count and stride, the immediate offset of the view's reads,
// whether its descriptors are 16-byte T#s, and, when its records hold pointers instead, the descriptor's offset past the
// pointer's target. Demand names the program's view (its program and view number, never 0 for a planned view): the records
// its shader reads past the view are its own, whatever address the guest puts the heap at.
public readonly record struct BindlessHeapDescriptor(bool Sampler, ulong Base, uint Records, uint Stride, uint Immediate = 0, bool R128 = false,
    ulong Demand = 0, int? PointeeOffset = null)
{
    // The stored fields only: the printed computed properties (ViewKey is another descriptor) would recurse without end.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"Sampler = {Sampler}, Base = 0x{Base:X}, Records = {Records}, Stride = {Stride}, Immediate = {Immediate}, R128 = {R128}, Demand = 0x{Demand:X}, PointeeOffset = {PointeeOffset}");
        return true;
    }

    public const uint PointerBytes = 8;

    // The size of the view's descriptor.
    public uint DescriptorBytes =>
        Sampler ? BindlessHeap.SamplerRecordBytes : R128 ? BindlessHeap.R128RecordBytes : BindlessHeap.ImageRecordBytes;

    // The size of the field a record holds for the view: the descriptor, or a pointer to it.
    public uint FieldBytes => PointeeOffset is null ? DescriptorBytes : PointerBytes;

    // Where the descriptor is that a record's pointer field (its two words) leads to; zero for a null pointer. The scalar
    // load adds its signed displacement to the pointer and reads the dword-aligned 48-bit address.
    public ulong PointeeAddress(ReadOnlySpan<uint> pointer)
    {
        var target = pointer[0] | ((ulong)pointer[1] << 32);
        return (target & DeviceAddressPaging.AddressMask) == 0
            ? 0
            : (target + unchecked((ulong)(long)(PointeeOffset ?? 0))) & DeviceAddressPaging.AddressMask & ~3ul;
    }

    // How many dwords of the pointer field at this byte offset in the heap the shader's scalar buffer load reads (0 to 2):
    // a dword past the V#'s range reads zero, as the translated s_buffer_load reads it (a raw V#, stride 0, counts bytes).
    public int PointerDwordsInRange(ulong offset)
    {
        var end = BufferBytes >> 2;
        var first = offset >> 2;
        return first >= end ? 0 : (int)Math.Min(PointerBytes / sizeof(uint), end - first);
    }

    private ulong BufferBytes => Stride == 0 ? Records : (ulong)Records * Stride;

    public static BindlessHeapDescriptor FromWords(bool sampler, ReadOnlySpan<uint> words, uint immediate = 0, bool r128 = false) =>
        new(sampler, words[0] | ((ulong)(words[1] & 0xFFFF) << 32), words[2], (words[1] >> 16) & 0x3FFF, immediate, r128);

    // The heap as its view sees it, which keys the view's run of elements (BindlessHeapViewTable). Packed descriptors
    // (a stride of the descriptor's size or less) are one view at whatever immediate the shader reads them in the same
    // descriptor step, since the read's whole offset picks the descriptor, and at whatever count: a texture heap the guest streams more textures into
    // grows from frame to frame and stays one view (ViewRecords is the count a draw names). A record view is keyed by the
    // descriptor's offset in a record. Whole pointer fields can also share a run across V# bounds. A partial pointer needs
    // its own run because its zero-filled high dword can name a different descriptor from the complete pointer.
    public BindlessHeapDescriptor ViewKey
    {
        get
        {
            var view = HeapView.Of(this, 0, 0);
            var records = Stride > FieldBytes ? Records : 0;
            if (PointeeOffset is not null)
            {
                var count = ViewRecords;
                records = count != 0 && PointerDwordsInRange((ulong)(count - 1) * view.Stride + view.FieldOffset) == 1 ? Records : 0;
            }

            return this with { Records = records, Immediate = view.FieldOffset, Demand = 0 };
        }
    }

    // How many records the view of this heap needs elements for: packed descriptors count the V#'s bytes over the
    // descriptor size (a raw V#, stride 0, counts bytes, a strided one records of its stride).
    public uint ViewRecords
    {
        get
        {
            if (PointeeOffset is not null)
            {
                // The high dword can read zero while the low dword still names a descriptor.
                var view = HeapView.Of(this, 0, 0);
                var bytes = BufferBytes & ~3ul;
                return bytes <= view.FieldOffset ? 0 : (uint)Math.Min((bytes - 1 - view.FieldOffset) / view.Stride + 1, uint.MaxValue);
            }

            if (Stride > FieldBytes)
            {
                return Records;
            }

            return (uint)Math.Min(BufferBytes / FieldBytes, uint.MaxValue);
        }
    }
}

// How the shader reads one heap record: the key read whose dynamic offset it kept, the immediate offset, the descriptor
// size and the program's heap view (its number among ShaderResourcePlan.HeapRecordSources).
public readonly record struct HeapRecordUse(int KeyMemoryIndex, uint Immediate, uint RecordBytes, int View = 0);

// Where the elements of one heap view are for one draw, as the shader reads it from two dwords of shader data
// (BindingLayout.HeapViewsDword): the view's first logical element, the heap's record stride, the offset of the view's
// descriptor in a record, and how many records the view has elements for. The read at byte offset (key + immediate) of
// the heap takes element First + offset / Stride when offset % Stride is FieldOffset and that record is below Records;
// any other read takes the null element.
public readonly record struct HeapView(uint First, uint Stride, uint FieldOffset, uint Records)
{
    public const uint DwordCount = 2;

    // The stride and field offset are V# strides (14 bits). The first element and record count fit in 18 bits.
    public const uint StrideMask = 0x3FFF;
    public const int ElementBits = 18;
    public const uint ElementMask = (1u << ElementBits) - 1;

    // No element: every read of the view takes the null element.
    public static HeapView None => new(0, 1, 0, 0);

    // The records of a heap V# are its elements when they can hold more than the descriptor: the shader's key picks the
    // record and its immediate the field. A V# whose stride is the descriptor's size or less (a byte buffer, say) is
    // read as packed descriptors a descriptor apart, starting where the immediate puts them in that step (a table of T#s
    // 16 bytes into a struct): the key picks the descriptor.
    public static HeapView Of(in BindlessHeapDescriptor heap, uint first, uint records)
    {
        var fieldBytes = heap.FieldBytes;
        return heap.Stride <= fieldBytes
            ? new HeapView(first, fieldBytes, heap.Immediate % fieldBytes, records)
            : new HeapView(first, heap.Stride, heap.Immediate % heap.Stride, records);
    }

    // The guest address of the descriptor a record of the heap holds for this view.
    public ulong DescriptorAddress(in BindlessHeapDescriptor heap, uint record) => heap.Base + (ulong)record * Stride + FieldOffset;

    // A run can hold more pointer records than this access's V# can read.
    public HeapView ForAccess(in BindlessHeapDescriptor heap) =>
        heap.PointeeOffset is null ? this : this with { Records = Math.Min(Records, heap.ViewRecords) };

    public uint Word0 => (First & ElementMask) | ((Stride & StrideMask) << ElementBits);

    public uint Word1 => (Records & ElementMask) | ((FieldOffset & StrideMask) << ElementBits);
}
