// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed unsafe class BindlessHeapDeviceTests
{
    // Fetch one texel through the row selected by feedback[0]. Red and green produce 1 and 2. With the offset of a heap view
    // in the push data the view selects the row, and the first guest buffer takes the result.
    private static byte[] CreateTextureReadShader(uint? viewOffset = null)
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        module.AddCapability(SpirvCapability.RuntimeDescriptorArray);
        module.AddCapability(SpirvCapability.ShaderNonUniform);
        module.AddCapability(SpirvCapability.SampledImageArrayNonUniformIndexing);
        module.AddExtension("SPV_EXT_descriptor_indexing");
        module.SetLogicalGlsl450MemoryModel();
        var uintType = module.TypeInt(32, false);
        var floatType = module.TypeFloat(32);
        var coordinate = module.TypeVector(uintType, 2);
        var pixel = module.TypeVector(floatType, 4);
        var image = module.TypeImage(floatType, SpirvImageDim.Dim2D, false, false, false, 1, SpirvImageFormat.Unknown);
        var heapSet = viewOffset is null ? 0 : BindlessHeap.DescriptorSet;
        uint Variable(SpirvStorageClass storage, uint type, uint binding, uint set)
        {
            var variable = module.AddGlobalVariable(module.TypePointer(storage, type), storage);
            module.AddDecoration(variable, SpirvDecoration.DescriptorSet, set);
            module.AddDecoration(variable, SpirvDecoration.Binding, binding);
            return variable;
        }
        var images = Variable(SpirvStorageClass.UniformConstant, module.TypeRuntimeArray(image), 0, heapSet);
        var words = module.TypeRuntimeArray(uintType);
        module.AddDecoration(words, SpirvDecoration.ArrayStride, 4);
        var block = module.TypeStruct(words);
        module.AddDecoration(block, SpirvDecoration.Block);
        module.AddMemberDecoration(block, 0, SpirvDecoration.Offset, 0);
        var feedback = Variable(SpirvStorageClass.StorageBuffer, block, BindlessHeap.FeedbackBinding, heapSet);
        List<uint> variables = [images, feedback];
        if (viewOffset is { } offset)
        {
            var push = module.TypeStruct(uintType);
            module.AddDecoration(push, SpirvDecoration.Block);
            module.AddMemberDecoration(push, 0, SpirvDecoration.Offset, offset);
            variables.Add(module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.PushConstant, push), SpirvStorageClass.PushConstant));
            variables.Add(Variable(SpirvStorageClass.StorageBuffer, block,
                BindingLayout.NativeBindingIndex(ShaderStage.Compute, DescriptorBindingKind.Buffers), 0));
        }

        var zero = module.Constant(uintType, 0);
        var one = module.Constant(uintType, 1);
        var wordPointer = module.TypePointer(SpirvStorageClass.StorageBuffer, uintType);
        var main = module.BeginFunction(module.TypeVoid(), module.TypeFunction(module.TypeVoid()));
        module.AddLabel();
        uint Word(uint at) => module.AddInstruction(SpirvOp.AccessChain, wordPointer, feedback, zero, at);
        var row = viewOffset is null
            ? module.AddInstruction(SpirvOp.Load, uintType, Word(zero))
            : module.AddInstruction(SpirvOp.IAdd, uintType, module.Constant(uintType, BindlessHeap.DescriptorRow(0)),
                module.AddInstruction(SpirvOp.BitwiseAnd, uintType, module.AddInstruction(SpirvOp.Load, uintType,
                    module.AddInstruction(SpirvOp.AccessChain, module.TypePointer(SpirvStorageClass.PushConstant, uintType), variables[2], zero)),
                    module.Constant(uintType, HeapView.ElementMask)));
        var descriptor = module.AddInstruction(SpirvOp.Load, uintType, Word(row));
        var pointer = module.AddInstruction(SpirvOp.AccessChain, module.TypePointer(SpirvStorageClass.UniformConstant, image), images, descriptor);
        var view = module.AddInstruction(SpirvOp.Load, image, pointer);
        module.AddDecoration(descriptor, SpirvDecoration.NonUniform);
        module.AddDecoration(pointer, SpirvDecoration.NonUniform);
        module.AddDecoration(view, SpirvDecoration.NonUniform);
        var texel = module.AddInstruction(SpirvOp.ImageFetch, pixel, view, module.ConstantComposite(coordinate, zero, zero), 2, zero);
        var red = module.AddInstruction(SpirvOp.CompositeExtract, floatType, texel, 0);
        var green = module.AddInstruction(SpirvOp.CompositeExtract, floatType, texel, 1);
        var value = module.AddInstruction(SpirvOp.FAdd, floatType, red, module.AddInstruction(SpirvOp.FAdd, floatType, green, green));
        var result = viewOffset is null ? Word(one) : module.AddInstruction(SpirvOp.AccessChain, wordPointer, variables[3], zero, zero);
        module.AddStatement(SpirvOp.Store, result, module.AddInstruction(SpirvOp.ConvertFToU, uintType, value));
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", [.. variables]);
        module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 1, 1, 1);
        return module.Build();
    }

    internal static bool CreateHeap(PresenterUnderTest presenter)
    {
        presenter.LoadRenderingCommands();
        presenter.SetField("_bindlessHeapSupported", true);
        foreach (var name in new[] { "_heapEntriesByImage", "_heapEntries", "_heapRegionEntries", "_heapChangedImages", "_heapGuestWrittenImages", "_callRecordEntries" })
        {
            presenter.SetField(name, Activator.CreateInstance(PresenterUnderTest.PresenterType.GetField(name, PresenterUnderTest.InstanceMembers)!.FieldType)!);
        }
        presenter.SetField("_heapImageViews", new SharpEmu.Libs.VideoOut.BindlessHeapViewTable(BindlessHeap.CallRecordFirstIndex));
        presenter.SetField("_heapSamplerViews", new SharpEmu.Libs.VideoOut.BindlessHeapViewTable(BindlessHeap.CallRecordFirstIndex));
        presenter.SetField("_callRecordNext", new uint[BindlessHeap.ArrayCount]);
        presenter.InvokeMethod("CreateBindlessHeapLayout");
        if (!presenter.GetField<bool>("_bindlessHeapSupported"))
        {
            Assert.False(GatePrerequisites.DeviceRequired, "The device cannot hold the bindless heap.");
            return false;
        }
        presenter.InvokeMethod("EnsureBindlessHeap");
        return true;
    }

    // A worker records dispatches that sample the one record of a heap, red (1) or green (2), and the join brings the heap
    // up to date for them. It is refused, and the render thread runs the first ones, when the heap's elements have moved since, or when a store
    // between the dispatches rewrites the record. Each dispatch binds a storage image of its own. The heap does not hold them, so none
    // of them needs a barrier, unless a record names one of them before the join. The dispatches mark calls too, and the
    // join takes the marks once. A write of the GPU to their call record sends them to the render thread as well.
    [Theory]
    [InlineData("record", false, 2u, 2u)]
    [InlineData("run", true, 1u, 1u)]
    [InlineData("store", true, 1u, 2u)]
    [InlineData("image", true, 0u, 0u)]
    [InlineData("call", true, 1u, 1u)]
    public void AWorkerRecordsDispatchesThatReadTheHeap(string changes, bool refused, uint first, uint last)
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var (table, output, images) = (harness.MapBacked(0x10000, access), harness.MapBacked(0x10000, access), harness.MapBacked(0x10000, access));
        byte[] Record(uint texel)
        {
            var texture = harness.MapBacked(0x10000, access);
            harness.Write(texture, MemoryMarshal.AsBytes(Enumerable.Repeat(texel, 0x400).ToArray().AsSpan()).ToArray());
            return MemoryMarshal.AsBytes(RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray();
        }

        var (red, green) = (Record(0xFF0000FF), Record(0xFF00FF00));
        harness.Write(table, red);
        // A buffer descriptor is all the callee's record holds.
        var call = harness.MapBacked(0x10000, access);
        harness.Write(call, [.. BitConverter.GetBytes(output), .. BitConverter.GetBytes((ulong)sizeof(uint))]);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            var host = (ICommandStreamHost)presenter.Instance;
            var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
            presenter.SetField("_translation", translation);
            var heap = new BindlessHeapDescriptor(false, table, 1, BindlessHeap.ImageRecordBytes, Demand: 1);
            var resources = new ShaderResourceInfo
            {
                UsesBindlessHeap = true, HeapViewCount = 1, UsesCallMarks = true,
                Buffers = [new BufferResource { Written = true, MaxByteExtent = sizeof(uint) }],
                Images = [new ImageResource
                {
                    ResourceClass = SharpEmu.ShaderCompiler.Resources.ImageResourceClass.Storage, NumericClass = ImageNumericClass.Uint,
                    Dimension = ImageDimension.Dim2D, Written = true,
                }],
            };
            var layout = BindingLayout.Allocate(resources, [], false, false, false);
            var info = new ShaderProgramInfo
            {
                Stage = ShaderStageKind.Compute, Hash = 0x8AC0, Resources = new SpecializedResourceInfo { Info = resources }, Bindings = layout,
                Buffers = [new BufferResourceInfo(false, true, false, false, false, sizeof(uint))],
                CallRecordCallees = [new CallRecordCallee([], [new CallRecordBuffer(0, false)], 16)],
            };
            var program = new ShaderProgram(1, ((IShaderPipelineHost)presenter.Instance).CreateShaderModule(new VulkanCompiledGuestShader(
                CreateTextureReadShader(sizeof(uint) * (layout.PushDataStartDword + layout.HeapViewsDword))), ShaderStage.Compute, info.Hash, 1));
            var work = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDispatchWork", BindingFlags.NonPublic)!;
            _ = harness.Cache.ObtainBuffer(output, 0x10000, isWritten: true);
            var (inline, sequence) = (0, 0);
            using var cutter = new ShortSliceTests.Cutter(presenter, record: item =>
            {
                inline++;
                translation.RunDeferred(item);
            });
            cutter.BindToPresenter();
            void Dispatch(int index) => cutter.Add((AgcExports.DeferredWork)Activator.CreateInstance(work, new ResolvedDispatch
            {
                Sequence = ++sequence, GroupsX = 1, GroupsY = 1, GroupsZ = 1, HasStorageWrites = true,
                Program = new ComputeProgram
                {
                    Program = program,
                    Input = new ComputeInputInfo
                    {
                        ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1,
                        Stage = new ShaderStageResources(info, new ResourceSnapshot
                        {
                            Heaps = [heap], Buffers = [[(uint)output + ((uint)index * 256), (uint)(output >> 32), sizeof(uint), 0]],
                            Images = [RegisterWords.Texture(images + ((ulong)index * 0x1000), GuestPixelFormat.Bits32UInt, 4, 4)],
                        }) { CallTargets = [0x5000], CallRecords = [(0x5000, call)] },
                    },
                },
            })!);
            uint Result(int index)
            {
                Assert.True(harness.Cache.TrySynchronizeCpuRead(output, 0x10000));
                return BitConverter.ToUInt32(harness.ReadBacking(output + ((ulong)index * 256), sizeof(uint)));
            }

            try
            {
                // The render thread gives the heap its run and makes the images.
                for (var index = 0; index < 16; index++) Dispatch(index);
                cutter.Run();
                Assert.Equal(1u, Result(0));
                harness.Scheduler.Finish();
                inline = 0;
                var barriers = ImageAccessState.Barriers.Total;
                for (var index = 0; index < 16; index++)
                {
                    if (changes == "store" && index == 8) cutter.Write(table, green);
                    Dispatch(index);
                }

                cutter.AsProducer(host.FlushSlice);
                Assert.True(Assert.Single(cutter.Cut()).Done.Wait(TimeSpan.FromSeconds(10)));
                Assert.Equal(0, ImageAccessState.Barriers.Total - barriers);
                if (changes == "record") harness.Write(table, green);
                if (changes == "image") harness.Write(table, MemoryMarshal.AsBytes(RegisterWords.Texture(images, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray());
                if (changes == "call")
                {
                    var (buffer, offset) = harness.Cache.ObtainBuffer(call, 16, isWritten: true);
                    buffer.Fill(offset + 8, 4, 8);
                }

                if (changes == "run") presenter.GetField<BindlessHeapViewTable>("_heapImageViews").Request(heap.Demand, 100);
                presenter.InvokeMethod("NoteHeapMemoryChanged");
                cutter.Run();
                Assert.Equal((refused, first, last), (inline != 0, Result(0), Result(15)));
                harness.Scheduler.Finish();
                Assert.Equal(2L, presenter.GetField<long>("_callMarkSnapshots"));
            }
            finally
            {
                presenter.SetField("_commandThread", null!);
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
                presenter.InvokeMethod("DestroyCallMarks");
            }
        });
    }

    [Fact]
    public void FrameScanRebindsAndClearsAnExistingTextureRecord()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var tableAddress = harness.MapBacked(0x10000, access);
        var first = harness.MapBacked(0x10000, access);
        var second = harness.MapBacked(0x10000, access);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var table = presenter.GetField<BindlessHeapViewTable>("_heapImageViews");
                var region = table.Acquire(new(false, tableAddress, 1, 32), harness.Scheduler.CurrentTick,
                    harness.Scheduler.CompletedTick, _ => { }, out _)!;
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                void Scan(ulong address, long frame)
                {
                    var words = RegisterWords.Texture(address, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
                    harness.Write(tableAddress, MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
                    presenter.InvokeMethod("ScanWrittenRecords", region, frame);
                }

                Scan(first, 1);
                Assert.Equal(first, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);
                Scan(second, 2);
                Assert.Equal(second, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);
                Scan(0, 3);
                Assert.Empty(held);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // The records of a pointer view hold a pointer, and the T# lies past its target (a cull's per-object records). The frame
    // scan reads each record as revalidation does, through the pointer: the other bytes of a record are no T#, so a record
    // whose other fields change keeps its image, a pointer the guest moves rebinds the element, and a null pointer clears it.
    [Theory]
    [InlineData(8u)]
    [InlineData(10u)]
    public void FrameScanReadsThePointerRecordsDescriptorBehindItsPointer(uint field)
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const uint stride = 0x40;
        const int pointee = 0x20;
        var tableAddress = harness.MapBacked(0x10000, access);
        var objects = harness.MapBacked(0x10000, access);
        var first = harness.MapBacked(0x10000, access);
        var second = harness.MapBacked(0x10000, access);
        harness.Write(objects + pointee, MemoryMarshal.AsBytes(RegisterWords.Texture(first, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray());
        harness.Write(objects + 0x100 + pointee, MemoryMarshal.AsBytes(RegisterWords.Texture(second, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray());
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var table = presenter.GetField<BindlessHeapViewTable>("_heapImageViews");
                var region = table.Acquire(new BindlessHeapDescriptor(false, tableAddress, 1, stride, field) with { PointeeOffset = pointee },
                    harness.Scheduler.CurrentTick, harness.Scheduler.CompletedTick, _ => { }, out _)!;
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                void Scan(long frame) => presenter.InvokeMethod("ScanWrittenRecords", region, frame);
                void Point(ulong target) => harness.Write(tableAddress + (field & ~3u), BitConverter.GetBytes(target));

                Point(objects);
                Scan(1);
                Assert.Equal(first, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);
                harness.Write(tableAddress + field + 8, Enumerable.Repeat((byte)0xA5, 24).ToArray());
                Scan(2);
                Assert.Equal(first, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);
                Point(objects + 0x100);
                Scan(3);
                Assert.Equal(second, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);
                Point(0);
                Scan(4);
                Assert.Empty(held);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // A record the guest writes after the frame scan first saw its view, in memory no image holds (a streamed texture), resolves
    // at once, before any shader marks it, and so does one that names another texture's memory at another extent (a texture
    // streamed over an unloaded one). A record whose memory an image the GPU writes holds at another extent (a render target's
    // other resolution) gets no element from the scan: looking it up would replace or copy that image. It waits for a shader's
    // mark, and the image stays.
    [Theory]
    [InlineData("fresh")]
    [InlineData("over-texture")]
    [InlineData("over-gpu-written")]
    public void FrameScanResolvesOnlyRecordsWhoseLookupLeavesGpuWrittenImages(string memory)
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var tableAddress = harness.MapBacked(0x10000, access);
        var target = harness.MapBacked(0x10000, access);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var table = presenter.GetField<BindlessHeapViewTable>("_heapImageViews");
                var region = table.Acquire(new(false, tableAddress, 2, 32), harness.Scheduler.CurrentTick,
                    harness.Scheduler.CompletedTick, _ => { }, out _)!;
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                var entries = presenter.GetField<System.Collections.IDictionary>("_heapEntries");
                void Write(int record, uint width, uint height)
                {
                    var words = RegisterWords.Texture(target, GuestPixelFormat.Bits8_8_8_8UNorm, width, height);
                    harness.Write(tableAddress + (ulong)record * 32, MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
                }

                // The scan first sees the view before the guest fills its records.
                presenter.InvokeMethod("ScanWrittenRecords", region, 0L);
                Assert.Empty(entries);
                Write(0, 64, 64);
                presenter.InvokeMethod("ScanWrittenRecords", region, 1L);
                var image = Assert.Single(held.Keys.Cast<CachedImage>());
                if (memory == "fresh")
                {
                    return;
                }

                if (memory == "over-gpu-written")
                {
                    // The GPU writes the image, as it renders a target.
                    var element = Assert.Single(((System.Collections.IList)held[image]!).Cast<object>());
                    presenter.InvokeMethod("BeginBatchedGuestCommands");
                    harness.Images.MarkGpuWritten((ResourceSlotIdentifier)element.GetType().GetField("ImageIdentifier")!.GetValue(element)!);
                }

                // The second record names the same memory at another extent.
                Write(1, 32, 32);
                presenter.InvokeMethod("ScanWrittenRecords", region, 2L);
                if (memory == "over-texture")
                {
                    Assert.Equal(2, entries.Count);
                    Assert.Contains(held.Keys.Cast<CachedImage>(), kept => kept.Description.Extent.Width == 32);
                    return;
                }

                Assert.Same(image, Assert.Single(held.Keys.Cast<CachedImage>()));
                Assert.True(image.Registered);
                Assert.True(image.IsGpuModified);
                Assert.Single(entries);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // A record no shader has marked whose words enable DCC with metadata in unmapped memory is no T# a sample could read:
    // the scan gives it no element, as it gives none to a record whose texels are unmapped, and makes no image there.
    [Fact]
    public void FrameScanSkipsARecordWhoseCompressionMetadataIsUnmapped()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var tableAddress = harness.MapBacked(0x10000, access);
        var texture = harness.MapBacked(0x10000, access);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var table = presenter.GetField<BindlessHeapViewTable>("_heapImageViews");
                var region = table.Acquire(new(false, tableAddress, 1, 32), harness.Scheduler.CurrentTick,
                    harness.Scheduler.CompletedTick, _ => { }, out _)!;
                var words = RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 64, 64, tile: GuestTileMode.RenderTarget);
                // Write and metadata compression, with metadata at 0x1A00.
                words[6] = 0x1A000000u | (1u << 21) | (1u << 20);
                harness.Write(tableAddress, MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
                presenter.InvokeMethod("ScanWrittenRecords", region, 1L);
                Assert.Empty(presenter.GetField<System.Collections.IDictionary>("_heapEntries"));
                Assert.Empty(presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage"));
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // A texture only the heap holds moves to a new backing (the budget moving an image placed in system memory to device
    // memory). No draw rebinds it, so the next heap preparation writes the element again with a view of the new backing,
    // and the retired backing, whose view the old descriptor names, is freed only after that.
    [Fact]
    public void HeapElementTakesTheNewBackingBeforeTheRetiredOneIsFreed()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var tableAddress = harness.MapBacked(0x10000, access);
        var texture = harness.MapBacked(0x10000, access);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var table = presenter.GetField<BindlessHeapViewTable>("_heapImageViews");
                var region = table.Acquire(new(false, tableAddress, 1, 32), harness.Scheduler.CurrentTick,
                    harness.Scheduler.CompletedTick, _ => { }, out _)!;
                var words = RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
                harness.Write(tableAddress, MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
                presenter.InvokeMethod("ScanWrittenRecords", region, 1L);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                var image = Assert.Single(held.Keys.Cast<CachedImage>());
                object Entry() => Assert.Single(((System.Collections.IList)held[image]!).Cast<object>());
                var entryType = Entry().GetType();
                ulong NativeHandle() => (ulong)entryType.GetField("NativeHandle")!.GetValue(Entry())!;
                var retiredView = NativeHandle();
                Assert.NotEqual(0UL, retiredView);
                var identifier = (ResourceSlotIdentifier)entryType.GetField("ImageIdentifier")!.GetValue(Entry())!;

                presenter.InvokeMethod("BeginBatchedGuestCommands");
                var generation = image.BackingGeneration;
                harness.Images.MoveToDeviceMemoryForTest(identifier);
                Assert.Equal(generation + 1, image.BackingGeneration);
                Assert.NotNull(image.DeferredBackingRelease);

                presenter.InvokeMethod("RefreshChangedHeapImages");
                Assert.Null(image.DeferredBackingRelease);
                Assert.NotEqual(0UL, NativeHandle());
                Assert.NotEqual(retiredView, NativeHandle());
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // A replaced heap image's elements are written again together (Ghost of Yotei's village: a depth/R32 pair with ~1.5k
    // elements, ~4.8 replacements a frame). Their new descriptor indices go to the queue as one write of the adjacent words,
    // not as one fill and two barriers per element, and the rows hold every element's new descriptor.
    [Fact]
    public void RewrittenElementsOfAReplacedImagePublishTheirIndicesInOneWrite()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const int records = 8;
        var tableAddress = harness.MapBacked(0x10000, access);
        var texture = harness.MapBacked(0x10000, access);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var table = presenter.GetField<BindlessHeapViewTable>("_heapImageViews");
                var region = table.Acquire(new(false, tableAddress, records, 32), harness.Scheduler.CurrentTick,
                    harness.Scheduler.CompletedTick, _ => { }, out _)!;
                presenter.InvokeMethod("ScanWrittenRecords", region, 1L);
                var words = RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
                for (var i = 0; i < records; i++)
                {
                    harness.Write(tableAddress + (ulong)(i * 32), MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
                }

                presenter.InvokeMethod("ScanWrittenRecords", region, 2L);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                var image = Assert.Single(held.Keys.Cast<CachedImage>());
                var entries = ((System.Collections.IList)held[image]!).Cast<object>().ToArray();
                Assert.Equal(records, entries.Length);
                var entryType = entries[0].GetType();
                foreach (var entry in entries) entryType.GetField("Written")!.SetValue(entry, false);
                uint Descriptor(object entry) => (uint)entryType.GetField("Descriptor")!.GetValue(entry)!;
                var before = entries.Select(Descriptor).ToArray();
                var identifier = (ResourceSlotIdentifier)entryType.GetField("ImageIdentifier")!.GetValue(entries[0])!;

                presenter.InvokeMethod("BeginBatchedGuestCommands");
                harness.Images.MoveToDeviceMemoryForTest(identifier);
                var publishes = 0;
                presenter.SetField("HeapIndexPublishForTest", (Action)(() => publishes++));
                presenter.InvokeMethod("RefreshChangedHeapImages");

                Assert.Equal(1, publishes);
                var after = entries.Select(Descriptor).ToArray();
                Assert.All(after, descriptor => Assert.NotEqual(0u, descriptor));
                Assert.Empty(after.Intersect(before));
                var slot = (int)entryType.GetField("Slot")!.GetValue(entries[0])!;
                var first = entries.Min(entry => (uint)entryType.GetField("Index")!.GetValue(entry)!);
                using var readback = new GpuBuffer(device.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags,
                    records * 4);
                var feedback = presenter.GetField<GpuBuffer>("_heapFeedback");
                readback.CopyFrom(harness.Scheduler.Current, feedback, ((ulong)BindlessHeap.DescriptorRow(slot) + first) * 4, 0,
                    records * 4, destinationAfter: AccessFlags.HostReadBit);
                harness.Scheduler.Finish();
                readback.Invalidate(0, records * 4);
                var rows = MemoryMarshal.Cast<byte, uint>(readback.Mapped[..(records * 4)]).ToArray();
                foreach (var entry in entries)
                {
                    var index = (uint)entryType.GetField("Index")!.GetValue(entry)!;
                    Assert.Equal(Descriptor(entry), rows[index - first]);
                }
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // The elements of a replaced image that repeat one record (Ghost of Yotei's village: a depth/R32 pair, ~1.5k elements,
    // ~4.8 replacements a frame) take one view of the new backing: one descriptor holds it for all of them, instead of one
    // descriptor write each. A second move of the backing gives them one new descriptor again, and each descriptor goes back
    // to the heap once, after the commands that could read it.
    [Fact]
    public void AlikeElementsOfARebindShareOneDescriptor()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const int records = 8;
        var tableAddress = harness.MapBacked(0x10000, access);
        var texture = harness.MapBacked(0x10000, access);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var (image, entries, entryType) = RepeatedRecords(presenter, records, tableAddress, texture);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                uint Descriptor(object entry) => (uint)entryType.GetField("Descriptor")!.GetValue(entry)!;
                var slots = presenter.GetField<object>("_imageDescriptors");
                long Reserved() => (long)slots.GetType().GetField("_reserved", PresenterUnderTest.InstanceMembers)!.GetValue(slots)!;
                int Released(uint descriptor) => ((System.Collections.Concurrent.ConcurrentStack<uint>)slots.GetType()
                    .GetField("_available", PresenterUnderTest.InstanceMembers)!.GetValue(slots)!).Count(free => free == descriptor);
                var before = entries.Select(Descriptor).Distinct().ToArray();
                Assert.All(before, descriptor => Assert.Equal(0, Released(descriptor)));
                var identifier = (ResourceSlotIdentifier)entryType.GetField("ImageIdentifier")!.GetValue(entries[0])!;

                presenter.InvokeMethod("BeginBatchedGuestCommands");
                harness.Images.MoveToDeviceMemoryForTest(identifier);
                presenter.InvokeMethod("RefreshChangedHeapImages");

                var shared = Descriptor(entries[0]);
                Assert.NotEqual(0u, shared);
                Assert.DoesNotContain(shared, before);
                Assert.All(entries, entry => Assert.Equal(shared, Descriptor(entry)));
                Assert.Equal(0, Reserved());
                Assert.Equal(Enumerable.Repeat(shared, records), DescriptorRows(presenter, entries, entryType));
                // Each element knows its place in its image's elements, so it leaves them without a search or a shift.
                var list = (System.Collections.IList)held[image]!;
                for (var position = 0; position < list.Count; position++)
                {
                    Assert.Equal(position, (int)entryType.GetField("ImagePosition")!.GetValue(list[position])!);
                }

                harness.Scheduler.Finish();
                harness.Scheduler.RunCompletedOperations();
                Assert.All(before, descriptor => Assert.Equal(1, Released(descriptor)));

                presenter.InvokeMethod("BeginBatchedGuestCommands");
                harness.Images.MoveToDeviceMemoryForTest(identifier);
                presenter.InvokeMethod("RefreshChangedHeapImages");

                var next = Descriptor(entries[0]);
                Assert.NotEqual(shared, next);
                Assert.All(entries, entry => Assert.Equal(next, Descriptor(entry)));
                Assert.Equal(0, Reserved());
                Assert.Equal(0, Released(shared));
                harness.Scheduler.Finish();
                harness.Scheduler.RunCompletedOperations();
                Assert.Equal(1, Released(shared));
                Assert.Equal(0, Released(next));
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // One element of a shared descriptor takes another texture: it gets its own descriptor, and the shared one stays
    // with the others until the last of them changes too; only then does it go back to the heap, once.
    [Fact]
    public void ASharedDescriptorIsReleasedAfterItsLastHolderChanges()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const int records = 4;
        var tableAddress = harness.MapBacked(0x10000, access);
        var texture = harness.MapBacked(0x10000, access);
        var otherTexture = harness.MapBacked(0x10000, access);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var (_, entries, entryType) = RepeatedRecords(presenter, records, tableAddress, texture);
                uint Descriptor(object entry) => (uint)entryType.GetField("Descriptor")!.GetValue(entry)!;
                var slots = presenter.GetField<object>("_imageDescriptors");
                int Released(uint descriptor) => ((System.Collections.Concurrent.ConcurrentStack<uint>)slots.GetType()
                    .GetField("_available", PresenterUnderTest.InstanceMembers)!.GetValue(slots)!).Count(free => free == descriptor);
                var identifier = (ResourceSlotIdentifier)entryType.GetField("ImageIdentifier")!.GetValue(entries[0])!;
                presenter.InvokeMethod("BeginBatchedGuestCommands");
                harness.Images.MoveToDeviceMemoryForTest(identifier);
                presenter.InvokeMethod("RefreshChangedHeapImages");
                var shared = Descriptor(entries[0]);
                Assert.All(entries, entry => Assert.Equal(shared, Descriptor(entry)));

                // The guest writes another texture's T# into one record; its element resolves again.
                var words = RegisterWords.Texture(otherTexture, GuestPixelFormat.Bits8_8_8_8UNorm, 8, 8);
                void Change(object entry)
                {
                    entryType.GetField("Words")!.SetValue(entry, words);
                    presenter.InvokeMethod("ResolveHeapEntry", entry);
                }

                Change(entries[1]);
                var own = Descriptor(entries[1]);
                Assert.NotEqual(0u, own);
                Assert.NotEqual(shared, own);
                Assert.All(entries.Where((_, i) => i != 1), entry => Assert.Equal(shared, Descriptor(entry)));
                Assert.Equal(new[] { shared, own, shared, shared }, DescriptorRows(presenter, entries, entryType));
                Assert.Equal(0, Released(shared));

                foreach (var entry in entries.Where((_, i) => i != 1))
                {
                    harness.Scheduler.Finish();
                    harness.Scheduler.RunCompletedOperations();
                    Assert.Equal(0, Released(shared));
                    Change(entry);
                }

                harness.Scheduler.Finish();
                harness.Scheduler.RunCompletedOperations();
                Assert.Equal(1, Released(shared));
                Assert.Equal(0, Released(own));
                Assert.Empty((System.Collections.IDictionary)slots.GetType().GetField("_sharers", PresenterUnderTest.InstanceMembers)!
                    .GetValue(slots)!);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // records elements of one table that hold one T#, the shaders' (not only the scan's), ordered by index.
    private static (CachedImage Image, object[] Entries, Type EntryType) RepeatedRecords(PresenterUnderTest presenter, int records,
        ulong tableAddress, ulong texture)
    {
        var harness = presenter.Harness;
        var table = presenter.GetField<BindlessHeapViewTable>("_heapImageViews");
        var region = table.Acquire(new(false, tableAddress, (uint)records, 32), harness.Scheduler.CurrentTick,
            harness.Scheduler.CompletedTick, _ => { }, out _)!;
        presenter.InvokeMethod("ScanWrittenRecords", region, 1L);
        var words = RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
        for (var i = 0; i < records; i++)
        {
            harness.Write(tableAddress + (ulong)(i * 32), MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
        }

        presenter.InvokeMethod("ScanWrittenRecords", region, 2L);
        var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
        var image = Assert.Single(held.Keys.Cast<CachedImage>());
        var entries = ((System.Collections.IList)held[image]!).Cast<object>().ToArray();
        Assert.Equal(records, entries.Length);
        var entryType = entries[0].GetType();
        foreach (var entry in entries) entryType.GetField("Written")!.SetValue(entry, false);
        return (image, entries.OrderBy(entry => (uint)entryType.GetField("Index")!.GetValue(entry)!).ToArray(), entryType);
    }

    // The descriptor rows of the elements (ordered by index, adjacent) as the GPU holds them after the queue's writes.
    private static uint[] DescriptorRows(PresenterUnderTest presenter, object[] entries, Type entryType)
    {
        var harness = presenter.Harness;
        var slot = (int)entryType.GetField("Slot")!.GetValue(entries[0])!;
        var first = (uint)entryType.GetField("Index")!.GetValue(entries[0])!;
        var bytes = entries.Length * 4;
        using var readback = new GpuBuffer(presenter.Harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0,
            GpuBuffer.AllFlags, (ulong)bytes);
        var feedback = presenter.GetField<GpuBuffer>("_heapFeedback");
        readback.CopyFrom(harness.Scheduler.Current, feedback, ((ulong)BindlessHeap.DescriptorRow(slot) + first) * 4, 0,
            (ulong)bytes, destinationAfter: AccessFlags.HostReadBit);
        harness.Scheduler.Finish();
        readback.Invalidate(0, (ulong)bytes);
        return MemoryMarshal.Cast<byte, uint>(readback.Mapped[..bytes]).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RebindOfElementsThatRepeatOneRecordLooksTheImageUpOnce(bool marked)
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const int records = 8;
        var tableAddress = harness.MapBacked(0x10000, access);
        var texture = harness.MapBacked(0x10000, access);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var table = presenter.GetField<BindlessHeapViewTable>("_heapImageViews");
                var region = table.Acquire(new(false, tableAddress, records, 32), harness.Scheduler.CurrentTick,
                    harness.Scheduler.CompletedTick, _ => { }, out _)!;
                // A new view of several records takes its records as the baseline; the ones written after it resolve.
                presenter.InvokeMethod("ScanWrittenRecords", region, 1L);
                var words = RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
                for (var i = 0; i < records; i++)
                {
                    harness.Write(tableAddress + (ulong)(i * 32), MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
                }

                presenter.InvokeMethod("ScanWrittenRecords", region, 2L);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                var image = Assert.Single(held.Keys.Cast<CachedImage>());
                var entries = ((System.Collections.IList)held[image]!).Cast<object>().ToArray();
                Assert.Equal(records, entries.Length);
                var entryType = entries[0].GetType();
                if (marked)
                {
                    foreach (var entry in entries) entryType.GetField("Written")!.SetValue(entry, false);
                }
                ulong NativeHandle(object entry) => (ulong)entryType.GetField("NativeHandle")!.GetValue(entry)!;
                var retiredView = NativeHandle(entries[0]);
                var identifier = (ResourceSlotIdentifier)entryType.GetField("ImageIdentifier")!.GetValue(entries[0])!;

                presenter.InvokeMethod("BeginBatchedGuestCommands");
                harness.Images.MoveToDeviceMemoryForTest(identifier);
                var lookups = 0;
                presenter.SetField("HeapImageLookupForTest", (Action)(() => lookups++));
                presenter.InvokeMethod("RefreshChangedHeapImages");

                Assert.Equal(1, lookups);
                Assert.Null(image.DeferredBackingRelease);
                var view = NativeHandle(entries[0]);
                Assert.NotEqual(0UL, view);
                Assert.NotEqual(retiredView, view);
                Assert.All(entries, entry => Assert.Equal(view, NativeHandle(entry)));
                Assert.Equal(records, ((System.Collections.IList)held[image]!).Count);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // When an image changes, the elements that only the scan made are looked up again, until a shader has marked their records.
    [Fact]
    public void AChangedImageIsLookedUpAgainForElementsNoShaderHasMarked()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const int records = 8;
        var tableAddress = harness.MapBacked(0x10000, access);
        var words = RegisterWords.Texture(harness.MapBacked(0x10000, access), GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var region = presenter.GetField<BindlessHeapViewTable>("_heapImageViews").Acquire(new(false, tableAddress, records, 32),
                    harness.Scheduler.CurrentTick, harness.Scheduler.CompletedTick, _ => { }, out _)!;
                presenter.InvokeMethod("ScanWrittenRecords", region, 1L);
                for (var record = 0; record < records; record++)
                    harness.Write(tableAddress + (ulong)(record * 32), MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
                presenter.InvokeMethod("ScanWrittenRecords", region, 2L);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                var image = Assert.Single(held.Keys.Cast<CachedImage>());
                var lookups = 0;
                presenter.SetField("HeapImageLookupForTest", (Action)(() => lookups++));
                int Lookups()
                {
                    lookups = 0;
                    image.HeapChanged!(image);
                    presenter.InvokeMethod("RefreshChangedHeapImages");
                    return lookups;
                }

                Assert.Equal(1, Lookups());
                Assert.Equal(1, Lookups());

                var feedback = PresenterUnderTest.PresenterType.GetMethod("ResolveMarkedRecords", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapFeedbackReader>(presenter.Instance);
                var first = region.View.First + (uint)VulkanVideoPresenter.WrittenRecordSlot(words) * BindlessHeap.FeedbackWordsPerArray * 32;
                var marks = new uint[BindlessHeap.MarkWords];
                for (var index = first; index < first + records - 1; index++) marks[index >> 5] |= 1u << (int)(index & 31);
                feedback(marks);
                Assert.Equal(1, Lookups());
                marks[(first + records - 1) >> 5] |= 1u << (int)((first + records - 1) & 31);
                feedback(marks);
                Assert.Equal(0, Lookups());
                Assert.Equal(records, ((System.Collections.IList)held[image]!).Count);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // Two elements hold one T# of two layers and a third, between them, one of three layers of the same memory. When their
    // image is gone, the first lookup makes a two-layer image and the second replaces it with a three-layer one: the last
    // element must find that one, not take the replaced image the first lookup returned.
    [Fact]
    public void ARepeatedRecordIsLookedUpAgainAfterALookupInBetweenReplacedItsImage()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const int records = 3;
        var tableAddress = harness.MapBacked(0x10000, access);
        var texture = harness.MapBacked(0x10000, access);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var table = presenter.GetField<BindlessHeapViewTable>("_heapImageViews");
                var region = table.Acquire(new(false, tableAddress, records, 32), harness.Scheduler.CurrentTick,
                    harness.Scheduler.CompletedTick, _ => { }, out _)!;
                presenter.InvokeMethod("ScanWrittenRecords", region, 1L);
                for (var i = 0; i < records; i++)
                {
                    var words = RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4, GuestImageType.Color2DArray,
                        layers: i == 1 ? 3u : 2u);
                    harness.Write(tableAddress + (ulong)(i * 32), MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
                }

                presenter.InvokeMethod("ScanWrittenRecords", region, 2L);
                presenter.InvokeMethod("RefreshChangedHeapImages");
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                var image = Assert.Single(held.Keys.Cast<CachedImage>(), candidate => ((System.Collections.IList)held[candidate]!).Count != 0);
                var list = (System.Collections.IList)held[image]!;
                Assert.Equal(records, list.Count);
                var entryType = list[0]!.GetType();
                var entries = list.Cast<object>().OrderBy(entry => (uint)entryType.GetField("Index")!.GetValue(entry)!).ToArray();
                for (var i = 0; i < records; i++)
                {
                    list[i] = entries[i];
                    entryType.GetField("Written")!.SetValue(entries[i], false);
                }

                CachedImage? Held(object entry) => (CachedImage?)entryType.GetField("Image")!.GetValue(entry);
                presenter.InvokeMethod("BeginBatchedGuestCommands");
                harness.Images.DeleteImageForTest((ResourceSlotIdentifier)entryType.GetField("ImageIdentifier")!.GetValue(entries[0])!);
                Assert.False(image.Registered);
                presenter.InvokeMethod("RefreshChangedHeapImages");

                Assert.True(Held(entries[1])!.Registered);
                Assert.False(Held(entries[0])!.Registered); // Replaced by the second lookup; the next refresh finds it again.
                Assert.Same(Held(entries[1]), Held(entries[2]));
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // The image descriptors the heap holds back for the rewrite of elements whose image's backing moves.
    private static long ReservedImageDescriptors(PresenterUnderTest presenter)
    {
        var slots = presenter.GetField<object>("_imageDescriptors");
        return (long)slots.GetType().GetField("_reserved", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(slots)!;
    }

    // After a move, a shader can mark a record of another view first, whose element takes a view of the new backing, and
    // only then the old view goes idle with the last element that names the retired backing. The retired backing is freed
    // after that tick, though an element still names the image.
    [Fact]
    public void RetiredBackingIsFreedWhenNoElementNamesItWhileAnElementOfTheNewOneStays()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var oldTable = harness.MapBacked(0x10000, access);
        var newTable = harness.MapBacked(0x10000, access);
        var texture = harness.MapBacked(0x10000, access);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                // Two views in use at once, each of a heap whose record names the texture.
                var table = presenter.GetField<BindlessHeapViewTable>("_heapImageViews");
                BindlessHeapViewTable.Region Acquire(ulong tableAddress) => table.Acquire(new(false, tableAddress, 1, 32),
                    harness.Scheduler.CurrentTick, harness.Scheduler.CompletedTick, _ => { }, out _)!;
                var oldRegion = Acquire(oldTable);
                var newRegion = Acquire(newTable);
                Assert.NotSame(oldRegion, newRegion);
                var words = MemoryMarshal.AsBytes(RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray();
                void Scan(BindlessHeapViewTable.Region region, ulong tableAddress)
                {
                    harness.Write(tableAddress, words);
                    presenter.InvokeMethod("ScanWrittenRecords", region, 1L);
                }

                Scan(oldRegion, oldTable);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                var image = Assert.Single(held.Keys.Cast<CachedImage>());
                System.Collections.IList Elements() => (System.Collections.IList)held[image]!;
                var entryType = Elements()[0]!.GetType();
                var identifier = (ResourceSlotIdentifier)entryType.GetField("ImageIdentifier")!.GetValue(Elements()[0])!;
                harness.Scheduler.Finish();
                var live = device.DeviceInfo.LiveAllocations;

                presenter.InvokeMethod("BeginBatchedGuestCommands");
                harness.Images.MoveToDeviceMemoryForTest(identifier);
                Assert.NotNull(image.DeferredBackingRelease);
                Scan(newRegion, newTable);
                Assert.Equal(2, Elements().Count);
                harness.Scheduler.Finish();
                Assert.Equal(live + 1, device.DeviceInfo.LiveAllocations);

                // The old view goes idle before the heap refreshes the moved image.
                presenter.InvokeMethod("ReleaseHeapRegion", oldRegion);
                presenter.InvokeMethod("RefreshChangedHeapImages");
                Assert.Null(image.DeferredBackingRelease);
                var survivor = Assert.Single(Elements().Cast<object>());
                var view = (ulong)entryType.GetField("NativeHandle")!.GetValue(survivor)!;
                Assert.Contains(image.Views, candidate => candidate.View.Handle == view);
                Assert.Equal(0L, ReservedImageDescriptors(presenter));
                harness.Scheduler.Finish();
                Assert.Equal(live, device.DeviceInfo.LiveAllocations);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // A title can use every descriptor the heap has (a large scene can name about a million sampled images). Moving
    // the backing of an image the heap holds needs a new descriptor for each element that names it, so with none free
    // the move waits, and the element keeps its descriptor and its view of the backing the image still has. Once a
    // descriptor is free the move goes ahead, and its rewrite takes the descriptor reserved for it instead of failing
    // halfway.
    [Fact]
    public void MoveOfAHeldImageWaitsWhileTheHeapHasNoDescriptorForItsRewrite()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var tableAddress = harness.MapBacked(0x10000, access);
        var texture = harness.MapBacked(0x10000, access);
        // A heap out of descriptors is a fatal error: here it fails the test instead of the process.
        using var fatal = new FatalScope();
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                // Descriptors 1 and 2 (0 is the null element's): the record's element and one other take both.
                var slotsType = PresenterUnderTest.PresenterType.GetNestedType("DescriptorSlots", BindingFlags.NonPublic)!;
                var slots = Activator.CreateInstance(slotsType, PresenterUnderTest.InstanceMembers, null, [3u], null)!;
                presenter.SetField("_imageDescriptors", slots);
                var table = presenter.GetField<BindlessHeapViewTable>("_heapImageViews");
                var region = table.Acquire(new(false, tableAddress, 1, 32), harness.Scheduler.CurrentTick,
                    harness.Scheduler.CompletedTick, _ => { }, out _)!;
                var words = RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
                harness.Write(tableAddress, MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
                presenter.InvokeMethod("ScanWrittenRecords", region, 1L);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                var image = Assert.Single(held.Keys.Cast<CachedImage>());
                object Entry() => Assert.Single(((System.Collections.IList)held[image]!).Cast<object>());
                var entryType = Entry().GetType();
                T Field<T>(string name) => (T)entryType.GetField(name)!.GetValue(Entry())!;
                var identifier = Field<ResourceSlotIdentifier>("ImageIdentifier");
                var view = Field<ulong>("NativeHandle");
                var descriptor = Field<uint>("Descriptor");
                Assert.Equal(1u, descriptor);
                var other = (uint)slotsType.GetMethod("Allocate")!.Invoke(slots, [false])!;
                harness.Scheduler.Finish();
                var live = device.DeviceInfo.LiveAllocations;
                var generation = image.BackingGeneration;

                presenter.InvokeMethod("BeginBatchedGuestCommands");
                harness.Images.MoveToDeviceMemoryForTest(identifier);
                presenter.InvokeMethod("RefreshChangedHeapImages");
                Assert.Equal(generation, image.BackingGeneration);
                Assert.Null(image.DeferredBackingRelease);
                Assert.Equal(1, harness.Images.SystemMemoryImageCount);
                Assert.Equal(view, Field<ulong>("NativeHandle"));
                Assert.Equal(descriptor, Field<uint>("Descriptor"));
                Assert.Contains(image.Views, candidate => candidate.View.Handle == view);
                Assert.Equal(0L, ReservedImageDescriptors(presenter));
                harness.Scheduler.Finish();
                Assert.Equal(live, device.DeviceInfo.LiveAllocations);

                // A descriptor comes free: the move goes ahead, and the rewrite takes the descriptor reserved for it.
                slotsType.GetMethod("Release")!.Invoke(slots, [other]);
                presenter.InvokeMethod("BeginBatchedGuestCommands");
                harness.Images.MoveToDeviceMemoryForTest(identifier);
                Assert.Equal(generation + 1, image.BackingGeneration);
                Assert.Equal(1L, ReservedImageDescriptors(presenter));
                presenter.InvokeMethod("RefreshChangedHeapImages");
                Assert.Null(image.DeferredBackingRelease);
                Assert.Equal(other, Field<uint>("Descriptor"));
                Assert.NotEqual(view, Field<ulong>("NativeHandle"));
                Assert.Equal(0L, ReservedImageDescriptors(presenter));
                Assert.Equal(0, harness.Images.SystemMemoryImageCount);
                harness.Scheduler.Finish();
                Assert.Equal(live, device.DeviceInfo.LiveAllocations);
                Assert.Empty(fatal.Messages);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // The guest rewrites a record between two draws of one frame. The next draw after guest memory may have changed under
    // the heap (a command write on it, or a new submission or guest-label wait) reads the new texture. So does one behind a command
    // write that has yet to land behind another queue's label.
    [Fact]
    public void RecordRewrittenWithinAFrameResolvesAfterGuestMemoryMayHaveChanged()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var tableAddress = harness.MapBacked(0x10000, access);
        var first = harness.MapBacked(0x10000, access);
        var second = harness.MapBacked(0x10000, access);
        var elsewhere = harness.MapBacked(0x10000, access);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                var heap = new BindlessHeapDescriptor(false, tableAddress, 1, 32);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                void Record(ulong address) => harness.Write(tableAddress, MemoryMarshal.AsBytes(
                    RegisterWords.Texture(address, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray());
                ulong Draw()
                {
                    Span<uint> view = stackalloc uint[2];
                    write([heap], view);
                    return Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address;
                }

                Record(first);
                Assert.Equal(first, Draw());
                Record(second);
                Assert.Equal(first, Draw());
                // A command write that misses the heap changes none of its records.
                presenter.InvokeMethod("NoteStreamWrite", elsewhere, 4UL);
                Assert.Equal(first, Draw());
                presenter.InvokeMethod("NoteStreamWrite", tableAddress + 8, 4UL);
                Assert.Equal(second, Draw());
                Record(first);
                presenter.InvokeMethod("NoteHeapMemoryChanged");
                Assert.Equal(first, Draw());

                var words = MemoryMarshal.AsBytes(RegisterWords.Texture(second, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray();
                var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
                var store = pending.AddWrite(33, tableAddress, (ulong)words.Length, words, pending.Add(34, elsewhere, 4));
                presenter.InvokeMethod("RecordDeferredWrite", store);
                Assert.Equal((second, false), (Draw(), store.Completed));
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // Reading a view uses all of its images. Without a point where guest memory may have changed, no record is read again.
    [Fact]
    public void ReadingAViewKeepsItsImagesInUse()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var heap = new BindlessHeapDescriptor(false, harness.MapBacked(0x10000, access), 16, 32);
        var textures = harness.MapBacked(0x10000, access);
        var memory = new ReadCountingMemory(harness.Memory);
        presenter.SetField("_guestMemory", memory);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                var used = typeof(GuestImageCache).GetMethod("UsedThisFrameForOverlap", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<Func<CachedImage, bool>>(harness.Images);
                var recency = (RecencyQueue<ResourceSlotIdentifier>)typeof(GuestImageCache).GetField("_recencyQueue", PresenterUnderTest.InstanceMembers)!
                    .GetValue(harness.Images)!;
                int Reads()
                {
                    var before = memory.Reads;
                    write([heap], stackalloc uint[2]);
                    return memory.Reads - before;
                }

                Reads();
                for (var record = 0u; record < heap.Records; record++)
                    harness.Write(heap.Base + record * 32, MemoryMarshal.AsBytes(
                        RegisterWords.Texture(textures + record * 0x1000, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray());
                presenter.InvokeMethod("NoteHeapMemoryChanged");
                Reads();
                var images = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage").Keys.Cast<CachedImage>().ToArray();
                Assert.Equal((int)heap.Records, images.Length);
                for (var frame = 0; frame < 20; frame++)
                {
                    harness.Images.RunGarbageCollector();
                    Assert.All(images, image => Assert.True(used(image)));
                    Assert.Equal(0, Reads());
                    harness.Scheduler.Flush();
                    Assert.Equal(0, Reads());
                }

                Assert.All(images, image => Assert.InRange(harness.Images.CollectionTick - recency.GetLastUseTick(image.RecencyEntryIndex), 0UL, 8UL));
                for (var idle = 0; idle < 9; idle++) harness.Images.RunGarbageCollector();
                Assert.All(images, image => Assert.False(used(image)));
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // A large table is read again only after a store into it: by the guest, or by the command stream, which lands without a fault.
    [Fact]
    public void AnUnchangedLargeTableIsNotReadAgain()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var heap = new BindlessHeapDescriptor(false, harness.MapBacked(0x10000, access), 0x10000 / 32, 32);
        ulong[] textures = [harness.MapBacked(0x10000, access), harness.MapBacked(0x10000, access)];
        var memory = new ReadCountingMemory(harness.Memory);
        presenter.SetField("_guestMemory", memory);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                bool Reads()
                {
                    presenter.SetField("_heapMemoryEpoch", presenter.GetField<long>("_heapMemoryEpoch") + 1);
                    var before = memory.Reads;
                    write([heap], stackalloc uint[2]);
                    return memory.Reads != before;
                }

                var words = Array.ConvertAll(textures, texture =>
                    MemoryMarshal.AsBytes(RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray());
                Assert.True(Reads() && Reads());
                Assert.False(Reads());
                Assert.True(harness.WriteFault(heap.Base + 0x8000));
                harness.Write(heap.Base + 0x8000, words[0]);
                Assert.True(Reads());
                Assert.Equal(textures[0], Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);
                for (var i = 0; i < 16; i++) harness.Scheduler.Flush();
                Assert.False(Reads());
                var kept = Assert.Single(held.Keys.Cast<CachedImage>());
                var used = typeof(GuestImageCache).GetMethod("UsedThisFrameForOverlap", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<Func<CachedImage, bool>>(harness.Images);
                for (uint row = 0; row < 10; row++)
                {
                    harness.Images.RunGarbageCollector();
                    var address = heap.Base + row * 32;
                    harness.Write(address, words[1]);
                    presenter.InvokeMethod("NoteStreamWrite", address, 32UL);
                    Reads();
                    Assert.True(used(kept));
                }
                harness.Write(heap.Base + 0x8000, words[1]);
                presenter.InvokeMethod("NoteStreamWrite", heap.Base + 0x8000, 32UL);
                Assert.True(Reads());
                Assert.Equal(textures[1], Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);

                write([heap with { Base = SharpEmu.HLE.GpuMemory.TrackerLayout.SpaceBytes }], stackalloc uint[2]);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // A store of the guest, of the stream, of the emulator or of the GPU has a scan read only the part of a large table around it.
    [Theory]
    [InlineData("guest")]
    [InlineData("stream")]
    [InlineData("emulator")]
    [InlineData("gpu")]
    public void ALargeTableIsReadAgainOnlyAroundAStore(string writer)
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const int part = 0x10000;
        // Record 2047 lies across the first two parts.
        var heap = new BindlessHeapDescriptor(false, harness.MapBacked(5 * part, access) + 16, 4 * part / 32, 32);
        ulong[] textures = [.. Enumerable.Range(0, 4).Select(_ => harness.MapBacked(0x10000, access))];
        var memory = new ReadCountingMemory(harness.Memory);
        presenter.SetField("_guestMemory", memory);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            using var cutter = new ShortSliceTests.Cutter(presenter);
            cutter.BindToPresenter();
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                int BytesRead()
                {
                    presenter.SetField("_heapMemoryEpoch", presenter.GetField<long>("_heapMemoryEpoch") + 1);
                    var before = memory.Bytes;
                    write([heap], stackalloc uint[2]);
                    return memory.Bytes - before;
                }

                void Store(uint record, ulong texture)
                {
                    var address = heap.Base + record * 32;
                    if (writer == "guest")
                    {
                        Assert.True(harness.WriteFault(address));
                        if ((address & 0xFFF) > 0xFE0) Assert.True(harness.WriteFault(address + 31));
                    }
                    else if (writer == "gpu") _ = harness.Cache.ObtainBuffer(address, 32, isWritten: true, allowStream: false);

                    var words = MemoryMarshal.AsBytes(RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray();
                    if (writer == "emulator") harness.Cache.WriteHostMemory(address, words);
                    else harness.Write(address, words);
                    if (writer == "stream") presenter.InvokeMethod("NoteStreamWrite", address, 32UL);
                }

                ulong[] Held() => [.. held.Keys.Cast<CachedImage>().Select(image => image.Description.Data.Address).Order()];
                for (var scan = 0; scan < 3; scan++) BytesRead();
                Assert.Equal(0, BytesRead());

                Store(5000, textures[0]);
                Assert.InRange(BytesRead(), 32, part + 64);
                Assert.Equal([textures[0]], Held());
                Assert.InRange(BytesRead(), writer == "gpu" ? 32 : 0, writer == "gpu" ? part + 64 : 0);

                Store(2047, textures[1]);
                Assert.InRange(BytesRead(), 32, (writer == "gpu" ? 3 : 2) * part + 64);
                Assert.Equal([textures[0], textures[1]], Held());

                // Both ends, and what lies between them stays unread.
                Store(0, textures[2]);
                Store(4 * part / 32 - 1, textures[3]);
                Assert.InRange(BytesRead(), 64, 4 * part);
                Assert.Equal(textures, Held());
            }
            finally
            {
                presenter.SetField("_commandThread", null!);
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    [Fact]
    public void PointeeOnlyStreamWriteRefreshesALargeViewInTheSameFrame()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var table = harness.MapBacked(0x20000, access);
        var pointee = harness.MapBacked(0x10000, access);
        var first = harness.MapBacked(0x10000, access);
        var second = harness.MapBacked(0x10000, access);
        var heap = new BindlessHeapDescriptor(false, table, 2600, 8, PointeeOffset: 0);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                void Draw()
                {
                    Span<uint> view = stackalloc uint[2];
                    write([heap], view);
                }

                void WritePointee(ulong descriptorAddress, ulong texture)
                {
                    harness.Write(descriptorAddress, MemoryMarshal.AsBytes(
                        RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray());
                    presenter.InvokeMethod("NoteStreamWrite", descriptorAddress, 32UL);
                }

                var record = table + 2400 * 8;
                void PointTo(ulong address)
                {
                    harness.Write(record, BitConverter.GetBytes(address));
                    presenter.InvokeMethod("NoteStreamWrite", record, 8UL);
                }

                Draw();
                WritePointee(pointee, first);
                PointTo(pointee);
                Draw();
                Assert.Equal(first, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);

                WritePointee(pointee, second);
                Draw();
                Assert.Equal(second, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);

                var newPointee = pointee + 0x100;
                WritePointee(newPointee, first);
                PointTo(newPointee);
                Draw();
                Assert.Equal(first, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);
                var epoch = presenter.GetField<long>("_heapMemoryEpoch");
                WritePointee(pointee, first);
                Assert.Equal(epoch, presenter.GetField<long>("_heapMemoryEpoch"));
                WritePointee(newPointee, second);
                Draw();
                Assert.Equal(second, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    [Fact]
    public void ALongPointerTableThatRepeatsOneTextureHasEveryRecordInItsFirstCommand()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const uint records = 1700;
        var firstTable = harness.MapBacked(0x10000, access);
        var secondTable = harness.MapBacked(0x10000, access);
        var descriptor = harness.MapBacked(0x10000, access);
        var texture = harness.MapBacked(0x10000, access);
        harness.Write(descriptor, MemoryMarshal.AsBytes(RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray());
        foreach (var table in new[] { firstTable, secondTable })
        {
            harness.Write(table, MemoryMarshal.AsBytes(Enumerable.Repeat(descriptor, (int)records).ToArray().AsSpan()).ToArray());
        }

        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                Span<uint> view = stackalloc uint[(int)HeapView.DwordCount];
                var heap = new BindlessHeapDescriptor(false, firstTable, records, 8, PointeeOffset: 0);
                write([heap], view);
                var first = view[0] & HeapView.ElementMask;
                var region = presenter.GetField<BindlessHeapViewTable>("_heapImageViews").Find(first)!;
                var slot = VulkanVideoPresenter.WrittenRecordSlot(RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4));
                // The shader marked one record of the first table: the image array it reads is known from now on.
                presenter.InvokeMethod("AddHeapEntry", slot, first + 7, region, false, null);

                var lookups = 0;
                presenter.SetField("HeapImageLookupForTest", (Action)(() => lookups++));
                // The next frame's table is elsewhere while the first one's run is still read: it gets a new run.
                write([heap with { Base = secondTable }], view);
                var second = view[0] & HeapView.ElementMask;
                Assert.NotEqual(first, second);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntries");
                for (var record = 0u; record < records; record++)
                {
                    Assert.True(held.Contains((slot, second + record)), $"record {record} reads null");
                }

                Assert.Equal(1, lookups);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // A table with one pointer per object names the picture of its frame in every record (Ghost of Yotei: the depth pyramid). The next frame's table names
    // another one, at the same address or elsewhere: one lookup and one write of the indices, not one of each per record.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATableThatNamesAnotherTextureInEveryRecordIsLookedUpAndPublishedOnce(bool inPlace)
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const uint records = 300;
        var tables = new[] { harness.MapBacked(0x10000, access), harness.MapBacked(0x10000, access) };
        var descriptors = new[] { harness.MapBacked(0x10000, access), harness.MapBacked(0x10000, access) };
        var words = Enumerable.Range(0, 2).Select(_ => RegisterWords.Texture(harness.MapBacked(0x10000, access), GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4)).ToArray();
        void Fill(int table, int frame) =>
            harness.Write(tables[table], MemoryMarshal.AsBytes(Enumerable.Repeat(descriptors[frame], (int)records).ToArray().AsSpan()).ToArray());
        for (var frame = 0; frame < 2; frame++)
        {
            harness.Write(descriptors[frame], MemoryMarshal.AsBytes(words[frame].AsSpan()).ToArray());
            Fill(frame, frame);
        }

        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                Span<uint> view = stackalloc uint[(int)HeapView.DwordCount];
                var heap = new BindlessHeapDescriptor(false, tables[0], records, 8, PointeeOffset: 0);
                write([heap], view);
                var first = view[0] & HeapView.ElementMask;
                var region = presenter.GetField<BindlessHeapViewTable>("_heapImageViews").Find(first)!;
                var slot = VulkanVideoPresenter.WrittenRecordSlot(words[0]);
                presenter.InvokeMethod("AddHeapEntry", slot, first + 7, region, false, null);
                presenter.InvokeMethod("NoteHeapMemoryChanged");
                write([heap], view);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntries");
                Assert.Equal((int)records, held.Count);
                uint[] Descriptors() => held.Values.Cast<object>().Select(entry => (uint)entry.GetType().GetField("Descriptor")!.GetValue(entry)!).Distinct().ToArray();
                var before = Descriptors();
                harness.Scheduler.Finish();

                var (lookups, publishes) = (0, 0);
                presenter.SetField("HeapImageLookupForTest", (Action)(() => lookups++));
                presenter.SetField("HeapIndexPublishForTest", (Action)(() => publishes++));
                if (inPlace) Fill(0, 1);
                presenter.InvokeMethod("NoteHeapMemoryChanged");
                presenter.InvokeMethod("BeginBatchedGuestCommands");
                write([heap with { Base = tables[inPlace ? 0 : 1] }], view);

                // The run of the table before serves the next one.
                Assert.Equal(first, view[0] & HeapView.ElementMask);
                Assert.Equal((1, 1), (lookups, publishes));
                var after = Assert.Single(Descriptors());
                Assert.NotEqual(0u, after);
                Assert.DoesNotContain(after, before);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    [Fact]
    public void ALongPointerTableThatRepeatsOneSamplerHasEveryRecordInItsFirstCommand()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const uint records = 1700;
        var firstTable = harness.MapBacked(0x10000, access);
        var secondTable = harness.MapBacked(0x10000, access);
        var descriptor = harness.MapBacked(0x10000, access);
        harness.Write(descriptor, MemoryMarshal.AsBytes<uint>([0x92, 0x00FFF000, 0x05000000, 0]).ToArray());
        foreach (var table in new[] { firstTable, secondTable })
        {
            harness.Write(table, MemoryMarshal.AsBytes(Enumerable.Repeat(descriptor, (int)records).ToArray().AsSpan()).ToArray());
        }

        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                Span<uint> view = stackalloc uint[(int)HeapView.DwordCount];
                var heap = new BindlessHeapDescriptor(true, firstTable, records, 8, PointeeOffset: 0);
                write([heap], view);
                var first = view[0] & HeapView.ElementMask;
                var region = presenter.GetField<BindlessHeapViewTable>("_heapSamplerViews").Find(first)!;
                presenter.InvokeMethod("AddHeapEntry", BindlessHeap.SamplerSlot, first + 7, region, false, null);

                write([heap with { Base = secondTable }], view);
                var second = view[0] & HeapView.ElementMask;
                Assert.NotEqual(first, second);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntries");
                for (var record = 0u; record < records; record++)
                {
                    Assert.True(held.Contains((BindlessHeap.SamplerSlot, second + record)), $"record {record} has no sampler");
                }

                // They share one native descriptor: a device may offer few samplers.
                Assert.Single(held.Values.Cast<object>().Where(entry => (uint)entry.GetType().GetField("Index")!.GetValue(entry)! >= second)
                    .Select(entry => (uint)entry.GetType().GetField("Descriptor")!.GetValue(entry)!).Distinct());
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    [Fact]
    public void AShortPointerViewResolvesItsPrefixBeforeFeedbackWhileTheSharedTailStaysLive()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var tableAddress = harness.MapBacked(0x10000, access);
        var descriptors = harness.MapBacked(0x10000, access);
        var prefixTexture = harness.MapBacked(0x10000, access);
        var tailTexture = harness.MapBacked(0x10000, access);
        var longer = new BindlessHeapDescriptor(false, tableAddress, 2600, 8, PointeeOffset: 0);
        var shorter = longer with { Records = 2 };
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                void PointTo(uint record, ulong destination, ulong texture)
                {
                    var descriptor = RegisterWords.Texture(texture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
                    harness.Write(destination, MemoryMarshal.AsBytes(descriptor.AsSpan()).ToArray());
                    harness.Write(tableAddress + record * 8, BitConverter.GetBytes(destination));
                }

                PointTo(1, descriptors, prefixTexture);
                PointTo(2400, descriptors + 32, tailTexture);
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                Span<uint> view = stackalloc uint[(int)HeapView.DwordCount];
                write([longer], view);
                var first = view[0] & HeapView.ElementMask;
                var table = presenter.GetField<BindlessHeapViewTable>("_heapImageViews");
                var region = table.Find(first)!;
                var slot = VulkanVideoPresenter.WrittenRecordSlot(RegisterWords.Texture(tailTexture, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4));
                presenter.InvokeMethod("AddHeapEntry", slot, first + 2400, region, false, null);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                Assert.Equal(tailTexture, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);

                write([shorter], view);
                Assert.Equal(first, view[0] & HeapView.ElementMask);
                Assert.Equal(2u, view[1] & HeapView.ElementMask);
                Assert.Equal(2600u, region.View.Records);
                Assert.Equal(new[] { prefixTexture, tailTexture }.Order(), held.Keys.Cast<CachedImage>().Select(image => image.Description.Data.Address).Order());
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    [Fact]
    public void PointerScanCountsGuestReadsForPointeeOnlyAndTableWrites()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const int records = 2600;
        var table = harness.MapBacked(0x20000, access);
        var pointee = harness.MapBacked(0x10000, access);
        var heap = new BindlessHeapDescriptor(false, table, records, 8, PointeeOffset: 0);
        harness.Write(table, MemoryMarshal.AsBytes(Enumerable.Repeat(pointee, records).ToArray().AsSpan()).ToArray());
        var memory = new ReadCountingMemory(harness.Memory);
        presenter.SetField("_guestMemory", memory);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                int Draw()
                {
                    var before = memory.Reads;
                    Span<uint> view = stackalloc uint[2];
                    write([heap], view);
                    return memory.Reads - before;
                }

                // One read of the table's pointers and one of the T# they all name.
                Assert.Equal(2, Draw());
                presenter.InvokeMethod("NoteStreamWrite", pointee + 32, 4UL);
                Assert.Equal(0, Draw());

                presenter.InvokeMethod("NoteStreamWrite", pointee, 32UL);
                Assert.Equal(1, Draw());
                Assert.Equal(3, memory.Reads);

                presenter.InvokeMethod("NoteStreamWrite", table, 8UL);
                Assert.Equal(2, Draw());
                presenter.InvokeMethod("NoteHeapMemoryChanged");
                Assert.Equal(2, Draw());

                var region = Assert.Single(presenter.GetField<BindlessHeapViewTable>("_heapImageViews").Regions);
                var before = memory.Reads;
                presenter.InvokeMethod("ScanWrittenRecords", region, long.MaxValue);
                Assert.Equal(2, memory.Reads - before);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // The scan reads records a stride apart in runs. It sees what one read per record sees: null and repeated pointers, more
    // records than one run holds, and records past the end of the mapping.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AScanInRunsSeesTheRecordsThatSingleReadsSee(bool pointers)
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const uint stride = 48;
        const uint field = 16;
        const uint tableBytes = 0x20000;
        const uint records = tableBytes / stride + 40;
        var table = harness.MapBacked(tableBytes, access);
        var pointees = harness.MapBacked(0x10000, access);
        var words = new byte[tableBytes];
        for (var index = 0; index < words.Length; index++)
        {
            words[index] = (byte)(index * 7 + index / 251);
        }

        harness.Write(pointees, words.AsSpan(0, 0x1000).ToArray());
        if (pointers)
        {
            for (var record = 0; record * stride + field + 8 <= tableBytes; record++)
            {
                BitConverter.TryWriteBytes(words.AsSpan(record * (int)stride + (int)field),
                    record % 5 == 0 ? 0 : pointees + (ulong)(record / 3 % 100) * 32);
            }
        }

        harness.Write(table, words);
        var heap = new BindlessHeapDescriptor(false, table, records, stride, field, PointeeOffset: pointers ? 0 : null);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                (byte[] Words, ulong[] Pointees) Scan(bool runs)
                {
                    VulkanVideoPresenter.HeapBulkReadsOverride = runs;
                    presenter.GetField<System.Collections.IDictionary>("_heapRecordScans")?.Clear();
                    Span<uint> view = stackalloc uint[2];
                    write([heap], view);
                    var scan = Assert.Single(presenter.GetField<System.Collections.IDictionary>("_heapRecordScans").Values.Cast<object>());
                    return ((byte[])scan.GetType().GetField("Words")!.GetValue(scan)!, (ulong[])scan.GetType().GetField("Pointees")!.GetValue(scan)!);
                }

                var single = Scan(runs: false);
                var inRuns = Scan(runs: true);
                Assert.Equal((int)records * 32, single.Words.Length);
                Assert.Contains(single.Words, value => value != 0);
                Assert.Equal(single.Words, inRuns.Words);
                Assert.Equal(single.Pointees, inRuns.Pointees);
            }
            finally
            {
                VulkanVideoPresenter.HeapBulkReadsOverride = null;
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    private sealed class ReadCountingMemory(ICpuMemory memory) : ICpuMemory
    {
        public int Reads { get; private set; }

        public int Bytes { get; private set; }

        // Reads of this many bytes fail, as those of a table with an unmapped page.
        public int Unreadable { get; set; }

        public bool CanRead(ulong address, ulong size) => memory.CanRead(address, size);

        public bool TryRead(ulong virtualAddress, Span<byte> destination)
        {
            Reads++;
            Bytes += destination.Length;
            return destination.Length != Unreadable && memory.TryRead(virtualAddress, destination);
        }

        public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source) => memory.TryWrite(virtualAddress, source);
    }

    [Theory]
    [InlineData("release images")]
    [InlineData("release samplers")]
    [InlineData("move images")]
    [InlineData("destroy")]
    public void StreamWritesOnlyAdvanceTheEpochForLiveHeapSpans(string change)
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        var table = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var image = new BindlessHeapDescriptor(false, table, 64, 0);
        // The sampler overlaps the end of the raw image heap's watched span.
        var sampler = new BindlessHeapDescriptor(true, table + 64 * 32 - 16, 4, 16);
        var moved = image with { Base = table + 0x2000 };
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                Span<uint> views = stackalloc uint[4];
                write([image, sampler], views);
                harness.Scheduler.Finish();

                void CheckWrite(ulong address, bool live)
                {
                    var epoch = presenter.GetField<long>("_heapMemoryEpoch");
                    presenter.InvokeMethod("NoteStreamWrite", address, 1UL);
                    Assert.Equal(live ? epoch + 1 : epoch, presenter.GetField<long>("_heapMemoryEpoch"));
                }

                CheckWrite(image.Base, true);
                CheckWrite(sampler.Base, true);
                // Its shader has asked for more records than the V# names.
                var longer = image with { Base = table + 0x4000, Records = 1, Stride = 32, Demand = 1 };
                presenter.GetField<BindlessHeapViewTable>("_heapImageViews").Request(longer.Demand, 9);
                write([longer], views);
                CheckWrite(longer.Base + 8 * 32, true);
                CheckWrite(longer.Base + 9 * 32, false);
                if (change == "destroy")
                    presenter.InvokeMethod("DestroyBindlessHeap");
                else if (change == "move images")
                    write([moved], views);
                else
                {
                    var tableField = change == "release images" ? "_heapImageViews" : "_heapSamplerViews";
                    presenter.GetField<BindlessHeapViewTable>(tableField).ReleaseIdle(ulong.MaxValue,
                        harness.Scheduler.CompletedTick, presenter.GetField<Action<BindlessHeapViewTable.Region>>("_heapRegionReleased"));
                }

                CheckWrite(image.Base, change == "release samplers");
                CheckWrite(sampler.Base, change != "destroy");
                CheckWrite(sampler.Base + 16, change is "release images" or "move images");
                CheckWrite(moved.Base, change == "move images");
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    [Fact]
    public void GrowingAHeapWithinAFrameResolvesTheNewRecords()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var tableAddress = harness.MapBacked(0x10000, access);
        var imageAddress = harness.MapBacked(0x10000, access);
        var texture = RegisterWords.Texture(imageAddress, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
        harness.Write(tableAddress + 32, MemoryMarshal.AsBytes(texture.AsSpan()).ToArray());
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                var heap = new BindlessHeapDescriptor(false, tableAddress, 1, 32);
                Span<uint> view = stackalloc uint[2];
                write([heap], view);
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                Assert.Empty(held);
                write([heap with { Records = 2 }], view);
                Assert.Equal(imageAddress, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    [Fact]
    public void InitialHeapSnapshotKeepsFeedbackAndWrittenRecordsIndependent()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var table = harness.MapBacked(0x10000, access);
        var original = harness.MapBacked(0x10000, access);
        var unused = harness.MapBacked(0x10000, access);
        var replacement = harness.MapBacked(0x10000, access);
        void Record(int row, ulong image) => harness.Write(table + (uint)row * 32,
            MemoryMarshal.AsBytes(RegisterWords.Texture(image, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray());

        Record(0, original);
        Record(1, unused);
        Record(2, original);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                var feedback = PresenterUnderTest.PresenterType.GetMethod("ResolveMarkedRecords", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapFeedbackReader>(presenter.Instance);
                // The marked group starting at row 32 contains a rejected mip range.
                var invalid = RegisterWords.Texture(original, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4, baseLevel: 1, maxMip: 1);
                harness.Write(table + 32 * 32, MemoryMarshal.AsBytes(invalid.AsSpan()).ToArray());

                // Past the records of a small view, which is resolved whole.
                var heap = new BindlessHeapDescriptor(false, table, 1025, 32);
                Span<uint> view = stackalloc uint[2];
                write([heap], view);
                var entries = presenter.GetField<System.Collections.IDictionary>("_heapEntries");
                var held = presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage");
                Assert.Empty(entries);
                Assert.Empty(held);

                var slot = VulkanVideoPresenter.WrittenRecordSlot(RegisterWords.Texture(original, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4));
                var first = view[0] & HeapView.ElementMask;
                var marks = new uint[BindlessHeap.MarkWords];
                marks[slot * (int)BindlessHeap.FeedbackWordsPerArray + (first >> 5)] = 1u << (int)(first & 31);
                Record(0, replacement);
                feedback(marks);
                Assert.True(entries.Contains((slot, first)));
                Assert.Equal(replacement, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);
                Record(0, original);
                presenter.InvokeMethod("NoteStreamWrite", table, 32UL);
                write([heap], view);
                Assert.Equal(original, Assert.Single(held.Keys.Cast<CachedImage>()).Description.Data.Address);

                Record(2, replacement);
                Record(3, replacement);
                // The guest rewrites the next record while the first lookup is in progress.
                presenter.SetField("HeapImageLookupForTest", (Action)(() => Record(3, unused)));
                presenter.InvokeMethod("NoteStreamWrite", table + 64, 64UL);
                write([heap], view);
                Assert.True(entries.Contains((slot, first + 2)));
                Assert.True(entries.Contains((slot, first + 3)));
                Assert.False(entries.Contains((slot, first + 1)));
                Assert.DoesNotContain(held.Keys.Cast<CachedImage>(), image => image.Description.Data.Address == unused);
                Assert.Contains(held.Keys.Cast<CachedImage>(), image => image.Description.Data.Address == replacement);
                presenter.InvokeMethod("NoteStreamWrite", table + 96, 32UL);
                write([heap], view);
                Assert.Contains(held.Keys.Cast<CachedImage>(), image => image.Description.Data.Address == unused);

                // Adding feedback must not make an unrelated rewrite copy all held entries.
                marks[slot * (int)BindlessHeap.FeedbackWordsPerArray + 1] = uint.MaxValue;
                feedback(marks);
                harness.Write(table + 0x8000, [1]);
                presenter.InvokeMethod("NoteStreamWrite", table + 0x8000, 1UL);
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                write([heap], view);
                Assert.True(GC.GetAllocatedBytesForCurrentThread() - allocated < 32 * IntPtr.Size);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // The elements are compared with the records themselves when a table changes places, and while a part of it cannot be read. They follow what the
    // guest writes meanwhile and afterwards.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ElementsFollowTheRecordsTheyWereComparedWith(bool moves)
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var table = harness.MapBacked(0x20000, access);
        ulong[] textures = [harness.MapBacked(0x10000, access), harness.MapBacked(0x10000, access)];
        void Record(ulong at, int texture) => harness.Write(at,
            MemoryMarshal.AsBytes(RegisterWords.Texture(textures[texture], GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray());

        var memory = new ReadCountingMemory(harness.Memory);
        presenter.SetField("_guestMemory", memory);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                var feedback = PresenterUnderTest.PresenterType.GetMethod("ResolveMarkedRecords", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapFeedbackReader>(presenter.Instance);
                var heap = new BindlessHeapDescriptor(false, table, moves ? 1025u : 8, 32);
                Span<uint> view = stackalloc uint[2];
                void Next(Span<uint> words)
                {
                    harness.Scheduler.Finish();
                    presenter.SetField("_heapMemoryEpoch", presenter.GetField<long>("_heapMemoryEpoch") + 1);
                    write([heap], words);
                }

                Record(table, 0);
                Record(table + 32, 0);
                Next(view);
                var slot = VulkanVideoPresenter.WrittenRecordSlot(RegisterWords.Texture(textures[0], GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4));
                var first = view[0] & HeapView.ElementMask;
                var marks = new uint[BindlessHeap.MarkWords];
                for (var index = first; index < first + 2; index++)
                    marks[slot * (int)BindlessHeap.FeedbackWordsPerArray + (index >> 5)] |= 1u << (int)(index & 31);
                feedback(marks);
                Next(view);

                var entries = presenter.GetField<System.Collections.IDictionary>("_heapEntries");
                ulong Held()
                {
                    var entry = entries[(slot, first)]!;
                    return ((CachedImage)entry.GetType().GetField("Image")!.GetValue(entry)!).Description.Data.Address;
                }

                if (moves)
                {
                    // The lookup for the second record lets the guest write the first one.
                    heap = heap with { Base = table + 0x10000 };
                    Record(heap.Base, 0);
                    Record(heap.Base + 32, 1);
                    presenter.SetField("HeapImageLookupForTest", (Action)(() => Record(heap.Base, 1)));
                    Next(view);
                    Assert.Equal(first, view[0] & HeapView.ElementMask);
                    Next(view);
                    Assert.Equal(textures[1], Held());
                }
                else
                {
                    memory.Unreadable = 8 * 32;
                    Record(table, 1);
                    Next(view);
                    Assert.Equal(textures[1], Held());
                    memory.Unreadable = 0;
                    Record(table, 0);
                    Next(view);
                    Assert.Equal(textures[0], Held());
                }
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // A table the guest builds at another place each frame, with some of its records changed, more or fewer of them and some that name no texture: each
    // element holds the texture its record names, and the textures stay in use. The guest's memory is read once for it, by the scan.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMovedTableIsReadOnceAndItsElementsFollowItsRecords(bool pointers)
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const int capacity = 48;
        var random = new System.Random(48);
        var tables = harness.MapBacked(0x10000, access);
        var pointees = harness.MapBacked(0x10000, access);
        ulong[] textures = [.. Enumerable.Range(0, 7).Select(_ => harness.MapBacked(0x10000, access))];
        byte[] Words(int texture) => texture < 0 ? new byte[32] :
            MemoryMarshal.AsBytes(RegisterWords.Texture(textures[texture], GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4).AsSpan()).ToArray();
        for (var texture = 0; texture < textures.Length; texture++) harness.Write(pointees + (ulong)texture * 32, Words(texture));
        // Two neighbours of a table never name one texture, so that the scan reads each pointee.
        var named = Enumerable.Range(0, capacity).Select(record => record % textures.Length).ToArray();
        var memory = new ReadCountingMemory(harness.Memory);
        presenter.SetField("_guestMemory", memory);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var write = PresenterUnderTest.PresenterType.GetMethod("WriteHeapViews", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapViewWriter>(presenter.Instance);
                var feedback = PresenterUnderTest.PresenterType.GetMethod("ResolveMarkedRecords", PresenterUnderTest.InstanceMembers)!
                    .CreateDelegate<HeapFeedbackReader>(presenter.Instance);
                var recency = (RecencyQueue<ResourceSlotIdentifier>)typeof(GuestImageCache).GetField("_recencyQueue", PresenterUnderTest.InstanceMembers)!
                    .GetValue(harness.Images)!;
                var slot = VulkanVideoPresenter.WrittenRecordSlot(RegisterWords.Texture(textures[0], GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4));
                Span<uint> view = stackalloc uint[2];
                for (var frame = 0; frame < 40; frame++)
                {
                    // Some frames do not read the table.
                    for (var passed = random.Next(6) == 0 ? 12 : 1; passed > 0; passed--) harness.Images.RunGarbageCollector();
                    var records = frame < 2 ? capacity : random.Next(capacity - 9, capacity + 1);
                    if (frame > 1)
                    {
                        for (var change = random.Next(5); change > 0; change--)
                        {
                            var at = random.Next(1, capacity - 1);
                            var texture = random.Next(-1, textures.Length);
                            if (texture < 0 ? named[at - 1] >= 0 && named[at + 1] >= 0 : texture != named[at - 1] && texture != named[at + 1]) named[at] = texture;
                        }
                    }

                    // The second frame reads the table of the first one again, with the marks of its shader.
                    var table = tables + (ulong)(frame < 2 ? 0 : frame % 5) * 0x1000;
                    for (var record = 0; record < records; record++)
                    {
                        if (pointers) harness.Write(table + (ulong)record * 8, BitConverter.GetBytes(named[record] < 0 ? 0 : pointees + (ulong)named[record] * 32));
                        else harness.Write(table + (ulong)record * 32, Words(named[record]));
                    }

                    var heap = new BindlessHeapDescriptor(false, table, (uint)records, pointers ? 8u : 32, PointeeOffset: pointers ? 0 : null);
                    harness.Scheduler.Finish();
                    presenter.InvokeMethod("NoteHeapMemoryChanged");
                    var before = memory.Reads;
                    write([heap], view);
                    var first = view[0] & HeapView.ElementMask;
                    if (frame == 0)
                    {
                        var marks = new uint[BindlessHeap.MarkWords];
                        for (var index = first; index < first + capacity; index++)
                            marks[slot * (int)BindlessHeap.FeedbackWordsPerArray + (index >> 5)] |= 1u << (int)(index & 31);
                        feedback(marks);
                    }
                    else if (frame > 1)
                    {
                        Assert.Equal(1 + (pointers ? named[..records].Count(static texture => texture >= 0) : 0), memory.Reads - before);
                    }

                    var entries = presenter.GetField<System.Collections.IDictionary>("_heapEntries");
                    for (var record = 0; record < records; record++)
                    {
                        var entry = entries[(slot, first + (uint)record)]!;
                        var image = (CachedImage?)entry.GetType().GetField("Image")!.GetValue(entry);
                        Assert.Equal(named[record] < 0 ? null : textures[named[record]], image?.Description.Data.Address);
                        if (image is not null) Assert.InRange(harness.Images.CollectionTick - recency.GetLastUseTick(image.RecencyEntryIndex), 0UL, 8UL);
                    }
                }
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    private delegate void HeapFeedbackReader(ReadOnlySpan<uint> marks);
    private delegate void HeapViewWriter(ReadOnlySpan<BindlessHeapDescriptor> heaps, Span<uint> words);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EquivalentCallRecordDescriptorsShareOneElement(bool sampler)
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var argument = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var field = new CallRecordField(0, sampler, sampler ? BindlessHeap.SamplerSlot : 0);
                var resolve = PresenterUnderTest.PresenterType.GetMethod("CallRecordElement", PresenterUnderTest.InstanceMembers,
                    [typeof(CallRecordField), typeof(ulong)])!.CreateDelegate<Func<CallRecordField, ulong, uint>>(presenter.Instance);
                uint Element(uint[] words)
                {
                    Assert.True(harness.Memory.TryWrite(argument, MemoryMarshal.AsBytes(words.AsSpan())));
                    return resolve(field, argument);
                }

                uint[] words = sampler ? [(uint)SamplerClampMode.ClampLastTexel, 0, 0, 0]
                    : RegisterWords.Texture(address, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
                var first = Element(words);
                Assert.Equal(BindlessHeap.CallRecordFirstIndex, first);
                if (sampler)
                {
                    words[0] |= 5u << 12; // Depth comparison is disabled in this sampler array.
                    words[1] = 0xffffff; // No mip filter.
                    words[3] = 42; // Predefined border color.
                }
                else
                {
                    words[5] |= 0x345u << 8; // LOD warning threshold with mip statistics disabled.
                    words[6] |= 42; // Inactive statistics slot.
                }
                Assert.Equal(first, Element(words));
                if (sampler)
                    words[2] |= 1u << 20; // Linear magnification.
                else
                    words[3] ^= 1; // A different R swizzle.
                Assert.Equal(first + 1, Element(words));

                // Read the two descriptor indices that the shader will use from this row.
                using var readback = new GpuBuffer(device.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, 8);
                var feedback = presenter.GetField<GpuBuffer>("_heapFeedback");
                readback.CopyFrom(harness.Scheduler.Current, feedback, ((ulong)BindlessHeap.DescriptorRow(field.Slot) + first) * 4,
                    0, 8, destinationAfter: AccessFlags.HostReadBit);
                harness.Scheduler.Finish();
                readback.Invalidate(0, 8);
                var indices = MemoryMarshal.Cast<byte, uint>(readback.Mapped[..8]);
                Assert.NotEqual(0u, indices[0]);
                Assert.NotEqual(0u, indices[1]);
                Assert.NotEqual(indices[0], indices[1]);
                if (sampler)
                {
                    field = field with { Slot = BindlessHeap.CompareSamplerSlot };
                    var comparison = Element(words);
                    words[0] ^= 1u << 12;
                    Assert.NotEqual(comparison, Element(words));
                    Assert.Equal(BindlessHeap.CallRecordNullIndex, Element([0xFEFEFEFE, 0xFEFEFEFE, 0, 0]));
                }
            }
            finally
            {
                presenter.Harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    [Fact]
    public void CallRecordImageResolvesWhenItsBackingBecomesAvailable()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        var granule = harness.Granularity;
        var argument = harness.MapBackedPrefix(2 * granule, granule);
        var address = argument + granule;
        var words = RegisterWords.Texture(address, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
        Assert.True(harness.Memory.TryWrite(argument, MemoryMarshal.AsBytes(words.AsSpan())));
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            try
            {
                var field = new CallRecordField(0, false, 0);
                var resolve = PresenterUnderTest.PresenterType.GetMethod("CallRecordElement", PresenterUnderTest.InstanceMembers,
                    [typeof(CallRecordField), typeof(ulong)])!.CreateDelegate<Func<CallRecordField, ulong, uint>>(presenter.Instance);
                var element = resolve(field, argument);
                Assert.Equal(BindlessHeap.CallRecordFirstIndex, element);
                var row = ((ulong)BindlessHeap.DescriptorRow(field.Slot) + element) * 4;
                var feedback = presenter.GetField<GpuBuffer>("_heapFeedback");
                using var readback = new GpuBuffer(device.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, 8);
                readback.CopyFrom(harness.Scheduler.Current, feedback, row, 0, 4, destinationAfter: AccessFlags.HostReadBit);

                const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
                Assert.True(harness.Memory.TryMapBacked(address, granule, granule, access, out _));
                harness.Gpu.Register(address, granule, access);
                Assert.Equal(element, resolve(field, argument));
                readback.CopyFrom(harness.Scheduler.Current, feedback, row, 4, 4, destinationAfter: AccessFlags.HostReadBit);
                harness.Scheduler.Finish();
                readback.Invalidate(0, 8);
                var indices = MemoryMarshal.Cast<byte, uint>(readback.Mapped[..8]);
                Assert.Equal(0u, indices[0]);
                Assert.NotEqual(0u, indices[1]);
            }
            finally
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }

    // The heap uploads again only images a CPU write changed. A GPU buffer write over a heap image leaves the image its upload and
    // its buffer-modified mark until a binding acquires it: transient memory that other passes rewrite every frame (a volume
    // the next pass overwrites, metadata over an aliased target) would otherwise be uploaded whole after each rewrite.
    [Fact]
    public void HeapRefreshUploadsNoImageAGpuBufferWroteOver()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var address = harness.MapBacked(0x10000, access);
        var argument = harness.MapBacked(0x10000, access);
        var words = RegisterWords.Texture(address, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
        Assert.True(harness.Memory.TryWrite(argument, MemoryMarshal.AsBytes(words.AsSpan())));
        uint[] initial = [0x11223344u, 0x55667788u];
        Assert.True(harness.Memory.TryWrite(address, MemoryMarshal.AsBytes(initial.AsSpan())));
        if (!presenter.Run(() => CreateHeap(presenter))) return;
        try
        {
            var image = presenter.Run(() =>
            {
                var resolve = PresenterUnderTest.PresenterType.GetMethod("CallRecordElement", PresenterUnderTest.InstanceMembers,
                    [typeof(CallRecordField), typeof(ulong)])!.CreateDelegate<Func<CallRecordField, ulong, uint>>(presenter.Instance);
                Assert.Equal(BindlessHeap.CallRecordFirstIndex, resolve(new CallRecordField(0, false, 0), argument));
                var cached = Assert.Single(presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage").Keys.Cast<CachedImage>());
                presenter.InvokeMethod("RefreshChangedHeapImages");
                harness.Images.InvalidateMemoryFromGpu(address + 4, 4);
                var (buffer, offset) = harness.Cache.ObtainBuffer(address + 4, 4, isWritten: true, isTexelBuffer: true);
                buffer.Fill(offset, 4, 0xaabbccddu);
                presenter.InvokeMethod("RefreshChangedHeapImages");
                return cached;
            });
            // Refreshing a still registered image needs no lookup under the cache lock.
            using var done = new ManualResetEventSlim();
            bool refreshed;
            using (harness.Images.HoldLockForTest())
            {
                image.HeapChanged!(image);
                harness.Worker.Post(() => { presenter.InvokeMethod("RefreshChangedHeapImages"); done.Set(); });
                refreshed = done.Wait(5000);
            }
            presenter.Run(() => { });
            Assert.True(refreshed);
            // An upload takes the buffer's bytes and clears the mark.
            Assert.True(image.IsBufferModified);
            var texels = MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(image).AsSpan());
            Assert.Equal(initial, texels[..2].ToArray());
        }
        finally
        {
            presenter.Run(() =>
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            });
        }
    }

    // A title can write a texture's view before its streaming read fills the memory. The heap image is watched from its
    // first upload, so the later write marks it changed and the heap uploads it again before the next command that
    // reads the heap; a heap that kept the first upload would show the texture as zeros for the rest of the run.
    [Fact]
    public void HeapTextureTakesBytesWrittenAfterItsFirstUpload()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var address = harness.MapBacked(0x10000, access);
        var argument = harness.MapBacked(0x10000, access);
        var words = RegisterWords.Texture(address, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 4);
        Assert.True(harness.Memory.TryWrite(argument, MemoryMarshal.AsBytes(words.AsSpan())));
        if (!presenter.Run(() => CreateHeap(presenter))) return;
        try
        {
            var image = presenter.Run(() =>
            {
                var resolve = PresenterUnderTest.PresenterType.GetMethod("CallRecordElement", PresenterUnderTest.InstanceMembers,
                    [typeof(CallRecordField), typeof(ulong)])!.CreateDelegate<Func<CallRecordField, ulong, uint>>(presenter.Instance);
                Assert.Equal(BindlessHeap.CallRecordFirstIndex, resolve(new CallRecordField(0, false, 0), argument));
                var cached = Assert.Single(presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage").Keys.Cast<CachedImage>());
                presenter.InvokeMethod("RefreshChangedHeapImages");
                return cached;
            });
            Assert.All(MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(image).AsSpan()).ToArray(), texel => Assert.Equal(0u, texel));

            // The streaming read lands through the guest-memory writer that file and streaming reads use; it tells the
            // attached stores.
            uint[] streamed = [0x11223344u, 0x55667788u];
            SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Attach(harness.Gpu);
            try
            {
                Assert.True(harness.Memory.TryWrite(address, MemoryMarshal.AsBytes(streamed.AsSpan())));
            }
            finally
            {
                SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Attach(null);
            }

            Assert.True(image.IsCpuDirty);
            presenter.Run(() => presenter.InvokeMethod("RefreshChangedHeapImages"));

            var texels = MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(image).AsSpan());
            Assert.Equal(streamed[0], texels[0]);
            Assert.Equal(streamed[1], texels[1]);
            Assert.Equal(0u, texels[2]);

            // What a guest thread writes is uploaded behind the next order point, however often it writes.
            for (var write = 0; write < 2; write++)
            {
                var previous = GuestThreadExecution.EnterGuestThread(1);
                harness.Images.InvalidateMemory(address, 4);
                GuestThreadExecution.RestoreGuestThread(previous);
                presenter.Run(() => presenter.InvokeMethod("RefreshChangedHeapImages"));
                Assert.True(image.IsCpuDirty);
                presenter.Run(() =>
                {
                    presenter.InvokeMethod("NoteHeapMemoryChanged");
                    presenter.InvokeMethod("RefreshChangedHeapImages");
                });
                Assert.False(image.IsCpuDirty);
            }
        }
        finally
        {
            presenter.Run(() =>
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            });
        }
    }

    // A colour target and a depth target over one memory are kept apart (GuestImageCache.KeepsTargetAliasApart), and a read of
    // the memory sees the one the GPU wrote last. A heap element of an R32 texture over the memory follows each switch: a
    // write that makes one target the newer tells the heap about both, which resolves the element again.
    [Fact]
    public void AHeapElementOverAKeptTargetPairFollowsTheNewerTarget()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var harness = presenter.Harness;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var address = harness.MapBacked(0x20000, access);
        var argument = harness.MapBacked(0x10000, access);
        var words = RegisterWords.Texture(address, GuestPixelFormat.Bits32Float, 64, 1);
        // X001: a depth view has one channel (ViewFormatRules.IsSupportedSampledDepthView).
        words[3] = (words[3] & ~0xFFFu) | 0x204u;
        Assert.True(harness.Memory.TryWrite(argument, MemoryMarshal.AsBytes(words.AsSpan())));
        var color = ImageCacheTestSupport.AsColorTarget(ImageCacheTestSupport.LinearRequest(address, 256, Format.A2B10G10R10UnormPack32,
            GuestPixelFormat.Bits10_10_10_2UNorm, GuestImageType.Color2D, new Extent3D(64, 1, 1), 1, 4, 1));
        var depth = ImageCacheTestSupport.AsDepthTarget(ImageCacheTestSupport.LinearRequest(address, 256, Format.R32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(64, 1, 1), 1, 4, 1), Format.D32SfloatS8Uint);
        depth.Description.Stencil = new SharpEmu.HLE.GpuMemory.GuestSpan(address + 0x10000, 64);
        depth.View = depth.View with { Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        void Draw(ImageRequest request)
        {
            var images = harness.Images;
            var local = request;
            var image = images.FindImage(ref local);
            _ = local.Role == ImageRole.ColorTarget ? images.AcquireColorTargetView(image, local) : images.AcquireDepthTargetView(image, local);
            images.MarkGpuWritten(image);
        }

        CachedImage Element() =>
            Assert.Single(presenter.GetField<System.Collections.IDictionary>("_heapEntriesByImage").Keys.Cast<CachedImage>());
        if (!presenter.Run(() => CreateHeap(presenter))) return;
        try
        {
            var (afterDepth, afterColor) = presenter.Run(() =>
            {
                Draw(color);
                Draw(depth);
                var resolve = PresenterUnderTest.PresenterType.GetMethod("CallRecordElement", PresenterUnderTest.InstanceMembers,
                    [typeof(CallRecordField), typeof(ulong)])!.CreateDelegate<Func<CallRecordField, ulong, uint>>(presenter.Instance);
                Assert.Equal(BindlessHeap.CallRecordFirstIndex, resolve(new CallRecordField(0, false, 0), argument));
                presenter.InvokeMethod("RefreshChangedHeapImages");
                var first = Element();
                Draw(color);
                presenter.InvokeMethod("RefreshChangedHeapImages");
                return (first, Element());
            });
            Assert.True(afterDepth.Description.IsDepth);
            Assert.False(afterColor.Description.IsDepth);
            Assert.Same(afterDepth.KeptAlias, afterColor);
        }
        finally
        {
            presenter.Run(() =>
            {
                harness.Scheduler.Finish();
                presenter.InvokeMethod("DestroyBindlessHeap");
            });
        }
    }

    [Fact]
    public void AChangedRecordKeepsTheImageOfEachRecordedDispatch()
    {
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        var code = CreateTextureReadShader();
        presenter.Run(() =>
        {
            if (!CreateHeap(presenter)) return;
            var vk = device.Vk;
            var scheduler = presenter.Harness.Scheduler;
            var setLayout = presenter.GetField<DescriptorSetLayout>("_heapSetLayout");
            var set = presenter.GetField<DescriptorSet>("_heapSet");
            var feedback = presenter.GetField<GpuBuffer>("_heapFeedback");
            const uint records = 131072;
            const uint record = records - 1;
            var heap = new BindlessHeapDescriptor(false, 0x400000, records, BindlessHeap.ImageRecordBytes);
            var table = presenter.GetField<SharpEmu.Libs.VideoOut.BindlessHeapViewTable>("_heapImageViews");
            var region = table.Acquire(heap, scheduler.CurrentTick, scheduler.CompletedTick, _ => { }, out _);
            Assert.True(region!.Holds(record));
            var row = BindlessHeap.DescriptorRow(0) + region.View.First + record;
            feedback.Fill(0, 4, row);
            var entryType = PresenterUnderTest.PresenterType.GetNestedType("HeapEntry", BindingFlags.NonPublic)!;
            var entry = Activator.CreateInstance(entryType)!;
            entryType.GetField("Index")!.SetValue(entry, region.View.First + record);
            var viewDescription = ImageViewDescription.Default with { Format = Format.R8G8B8A8Unorm };
            using var first = new CachedImage(device.DeviceInfo, scheduler, presenter.Harness.Memory, CachedImageTests.Color2D(4, 4));
            using var second = new CachedImage(device.DeviceInfo, scheduler, presenter.Harness.Memory, CachedImageTests.Color2D(16, 16));
            using var output = new GpuBuffer(device.DeviceInfo, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, 8);
            var layoutInfo = new PipelineLayoutCreateInfo { SType = StructureType.PipelineLayoutCreateInfo, SetLayoutCount = 1, PSetLayouts = &setLayout };
            Assert.Equal(Result.Success, vk.CreatePipelineLayout(device.Device, &layoutInfo, null, out var layout));
            ShaderModule module;
            fixed (byte* bytes = code)
            {
                var info = new ShaderModuleCreateInfo { SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)code.Length, PCode = (uint*)bytes };
                Assert.Equal(Result.Success, vk.CreateShaderModule(device.Device, &info, null, out module));
            }
            Pipeline pipeline;
            fixed (byte* main = "main\0"u8)
            {
                var stage = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.ComputeBit, Module = module, PName = main };
                var create = new ComputePipelineCreateInfo { SType = StructureType.ComputePipelineCreateInfo, Stage = stage, Layout = layout };
                Assert.Equal(Result.Success, vk.CreateComputePipelines(device.Device, default, 1, &create, null, out pipeline));
            }
            try
            {
                // Both textures are ready for sampling before either dispatch, and both dispatches
                // stay in the same unsubmitted command buffer while the run changes hands.
                var tick = scheduler.CurrentTick;
                for (var i = 0; i < 2; i++)
                {
                    var image = i == 0 ? first : second;
                    image.Transition(AccessFlags.TransferWriteBit, null, presenter.Command);
                    var clear = new ClearColorValue { Float32_0 = i == 0 ? 1f : 0f, Float32_1 = i == 1 ? 1f : 0f, Float32_3 = 1f };
                    var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
                    vk.CmdClearColorImage(presenter.Command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
                    image.Transition(AccessFlags.ShaderReadBit, null, presenter.Command);
                }
                for (var i = 0; i < 2; i++)
                {
                    if (i == 1)
                    {
                        var nextHeap = heap with { Base = 0x800000 };
                        Assert.Same(region, table.Acquire(nextHeap, tick, scheduler.CompletedTick, _ => { }, out var moved));
                        Assert.True(moved);
                    }
                    var image = i == 0 ? first : second;
                    var view = image.GetOrCreateView(viewDescription);
                    presenter.InvokeMethod("WriteHeapImage", entry, view);
                    Assert.Equal(tick, scheduler.CurrentTick);
                    var command = presenter.Command;
                    vk.CmdBindPipeline(command, PipelineBindPoint.Compute, pipeline);
                    vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, layout, 0, 1, &set, 0, null);
                    vk.CmdDispatch(command, 1, 1, 1);
                    output.CopyFrom(scheduler.Current, feedback, 4, (ulong)i * 4, 4, destinationAfter: AccessFlags.HostReadBit);
                }
                scheduler.Finish();
                output.Invalidate(0, 8);
                Assert.Equal(new uint[] { 1, 2 }, MemoryMarshal.Cast<byte, uint>(output.Mapped[..8]).ToArray());
            }
            finally
            {
                scheduler.Finish();
                vk.DestroyPipeline(device.Device, pipeline, null);
                vk.DestroyShaderModule(device.Device, module, null);
                vk.DestroyPipelineLayout(device.Device, layout, null);
                presenter.InvokeMethod("DestroyBindlessHeap");
            }
        });
    }
}
