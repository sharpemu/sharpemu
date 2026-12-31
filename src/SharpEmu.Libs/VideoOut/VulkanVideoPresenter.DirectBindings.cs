// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class RecordingHost
    {
        private readonly record struct DirectView(BufferView View, uint Adjustment);
        private BufferBinding _directMesh;
        private ulong _directParameters;
        private uint _directObjectId;
        private DirectView[] _directViews = [];

        private static int DirectSlot(uint* descriptor) =>
            (int)((*(ulong*)descriptor * 0x9E37_79B9_7F4A_7C15ul ^ *(ulong*)(descriptor + 2) * 0xC2B2_AE3D_27D4_EB4Ful) >> (64 - DirectBufferBits));

        private DirectView DirectViewOf(GpuBuffer buffer, ulong offset, ulong size)
        {
            var maximum = _deviceInfo.MaxStorageBufferRange;
            var adjustment = offset % Math.Max(1, _presenter._minStorageBufferOffsetAlignment);
            if (adjustment >= MaxMemoryOffsetAdjustment || size + adjustment > maximum) return new DirectView(default, uint.MaxValue);
            var range = StorageBufferViewRange(size + adjustment, buffer.RangeEndOffset - offset + adjustment, maximum);
            return new DirectView(new BufferView(buffer.Handle, offset - adjustment, range), (uint)adjustment);
        }

        private uint* ReserveDirectData(uint bytes, WriteDescriptorSet* write)
        {
            var block = ReserveDirectTable(bytes, out var address, (uint)(write->DescriptorType == DescriptorType.UniformBuffer
                ? _deviceInfo.MinUniformBufferOffsetAlignment : _presenter._minStorageBufferOffsetAlignment));
            if (block != null) *write->PBufferInfo = new DescriptorBufferInfo(_directRing!.Handle, address - _directRing.DeviceAddress, bytes);
            return (uint*)block;
        }

        private uint* FillDirectData(DirectRecipeStage stage, uint* words, ulong table, uint* data)
        {
            if (stage.Layout.UsesPushData) data = _directPush + stage.Layout.PushDataStartDword;
            else if (data == null) return null;
            else stage.Data.CopyTo(new Span<uint>(data, stage.Data.Length));
            foreach (var (target, source) in stage.UserData) data[target] = words[source];
            if (stage.Layout.UsesObjectId) data[stage.Layout.ObjectIdDword] = _directObjectId;
            if (stage.Layout.UsesMeshDrawParameters)
            {
                var parameters = data + stage.Layout.MeshDrawParametersDword;
                if (parameters[3] == uint.MaxValue) Unsafe.WriteUnaligned(parameters + 4, _directParameters);
                else
                {
                    Unsafe.CopyBlock(parameters, _directArguments, 3 * sizeof(uint));
                    parameters[6] = _directArguments[5];
                }
            }
            if (stage.TableDword >= 0) Unsafe.WriteUnaligned(data + stage.TableDword, table);
            return data;
        }

        private bool TryBindDirectStage(DirectRecipeStage stage, uint* words, ulong table, WriteDescriptorSet* writes)
        {
            uint* data = null;
            if (stage.ShaderData >= 0)
            {
                data = ReserveDirectData((uint)stage.Data.Length * sizeof(uint), writes + stage.ShaderData);
                if (data == null) return MissDirect(DirectMiss.Table);
            }

            data = FillDirectData(stage, words, table, data);
            if (stage.Flattened >= 0)
            {
                var bytes = (uint)stage.FlattenedWords * sizeof(uint);
                var flat = ReserveDirectData(bytes, writes + stage.Flattened);
                if (flat == null) return MissDirect(DirectMiss.Table);
                Unsafe.CopyBlock(flat, words + stage.FlattenedSource, bytes);
            }

            words += stage.WordOffset;
            if (stage.Buffers >= 0)
            {
                var offsets = (byte*)(data + stage.Layout.MemoryOffsetDword);
                var infos = writes[stage.Buffers].PBufferInfo;
                for (var index = 0; index < stage.BufferCount; index++)
                {
                    var descriptor = words + index * 4;
                    var slot = DirectSlot(descriptor);
                    var key = Vector128.Load(descriptor);
                    var entry = _directBuffers + slot;
                    if (((entry->Epoch != _directBufferEpoch && entry->Epoch != _directTransientEpoch) || entry->Key != key) &&
                        !TryResolveDirectBuffer(entry, slot, key, descriptor, stage, index, out _)) return false;
                    var (view, adjustment) = _directViews[slot];
                    if (adjustment >= MaxMemoryOffsetAdjustment) return MissDirect(DirectMiss.Footprint);
                    offsets[index] = (byte)adjustment;
                    infos[index] = new DescriptorBufferInfo(view.Buffer, view.Offset, view.Range);
                }
            }

            for (var index = 0; index < stage.Layout.HeapViewCount; index++)
            {
                var heap = stage.Source.HeapOf(index, words);
                if (_presenter.ViewOfHeap(heap) is not { } view) return MissDirect(DirectMiss.Table);
                WriteHeapView(stage, index, view, data);
            }
            return true;
        }

        private static void WriteHeapView(DirectRecipeStage stage, int index, HeapView view, uint* data)
        {
            var target = data + stage.Layout.HeapViewsDword + index * HeapView.DwordCount;
            (target[0], target[1]) = (view.Word0, view.Word1);
        }

        // The ranges of device addresses made ready since the draws last saw other memory or used an image anew.
        private readonly HashSet<DirectKey> _directAddresses = [];
        private (ulong Uses, long Epoch, long Writes) _directAddressState;

        // What the ranges of the draw depend on, and which of their pages its programs can read.
        private static DirectKey AddressKeyOf(DirectRecipe recipe, uint* words)
        {
            var digest = new DirectDigest(new DirectKey(recipe.Vertex.Source.Hash, recipe.Pixel?.Source.Hash ?? 0));
            Add(recipe.Vertex, words, ref digest);
            if (recipe.Pixel is { } pixel) Add(pixel, words, ref digest);
            return digest.Key;

            static void Add(DirectRecipeStage stage, uint* words, ref DirectDigest digest)
            {
                if (!stage.Program.UsesDeviceAddresses) return;
                digest.Add((byte*)(words + stage.WordOffset + stage.Source.Table.RangeOffset), stage.Source.RangeCount * 2 * sizeof(uint));
                if (stage.Program.DeviceAddressReadsBounded) return;
                if (stage.Layout.UsesShaderBase) digest.Add(stage.Layout.ShaderBaseDword, stage.Source.ShaderBase);
                digest.Add((byte*)(words + stage.FlattenedSource), stage.Source.Table.TableWords * sizeof(uint));
                foreach (var (target, source) in stage.UserData) digest.Add((ulong)target, words[source]);
            }
        }

        // The ranges of this draw go the way that those of any other draw go. Those of an earlier draw of the group are ready.
        private void PrepareDirectAddresses(DirectRecipe recipe, GraphicsPrograms programs, uint* words)
        {
            var state = (_directImageUses, _directTransientEpoch, CachedImage.CurrentGpuWriteSequence);
            if (_directAddressState != state)
            {
                _directAddressState = state;
                _directAddresses.Clear();
            }

            if (!_directAddresses.Add(AddressKeyOf(recipe, words))) return;
            var stages = RequirePreparation().Stages;
            AddAddressReader(recipe.Vertex, words, programs.VertexInput.Stage);
            if (recipe.Pixel is { } pixel) AddAddressReader(pixel, words, programs.PixelInput.Stage);
            PrepareDeviceAddresses();
            foreach (var stage in stages) ObtainDeviceAddressRanges(stage);
            foreach (var stage in stages) ReturnStageScratch(stage);
            stages.Clear();
            _directSlow = true;
            _directCommandValid = false;

            void AddAddressReader(DirectRecipeStage stage, uint* words, in ShaderStageResources template)
            {
                if (!stage.Program.UsesDeviceAddresses) return;
                var ranges = new DeviceAddressRange[stage.Source.RangeCount];
                for (var index = 0; index < ranges.Length; index++) ranges[index] = stage.Source.RangeOf(index, words + stage.WordOffset);
                var table = new ReadOnlySpan<uint>(words + stage.FlattenedSource, stage.Source.Table.TableWords).ToArray();
                var prepared = RentStage(template with { Resources = new ResourceSnapshot { DeviceAddressRanges = ranges, FlattenedResourceTable = table } }, stage.Program);
                prepared.ShaderData = Scratch.ShaderData.Rent((int)stage.Layout.ShaderDataDwordCount);
                foreach (var (target, source) in stage.UserData) prepared.ShaderData[target] = words[source];
                if (stage.Layout.UsesShaderBase)
                {
                    prepared.ShaderData[stage.Layout.ShaderBaseDword] = (uint)stage.Source.ShaderBase;
                    prepared.ShaderData[stage.Layout.ShaderBaseDword + 1] = (uint)(stage.Source.ShaderBase >> 32);
                }
                FindDeviceAddressBuffers(prepared);
                stages.Add(prepared);
            }
        }

        // The heaps made ready since the draws last used an image anew, and the state they were made ready in.
        private readonly List<BindlessHeapDescriptor> _directHeaps = [];
        private (ulong Uses, ulong Tick, (long, long) Heap) _directHeapState;
        private readonly List<BindlessHeapDescriptor> _drawHeaps = [];

        private ReadOnlySpan<BindlessHeapDescriptor> FindDrawHeaps(DirectRecipe recipe, uint* words)
        {
            _drawHeaps.Clear();
            AddDrawHeaps(recipe.Vertex, words);
            if (recipe.Pixel is { } pixel) AddDrawHeaps(pixel, words);
            return CollectionsMarshal.AsSpan(_drawHeaps);
        }

        private void AddDrawHeaps(DirectRecipeStage stage, uint* words)
        {
            for (var index = 0; index < stage.Layout.HeapViewCount; index++) _drawHeaps.Add(stage.Source.HeapOf(index, words + stage.WordOffset));
        }

        private bool HoldsDirectHeaps(ReadOnlySpan<BindlessHeapDescriptor> heaps)
        {
            if (_directHeapState != (_directImageUses, _scheduler.CurrentTick, _presenter.HeapState)) return false;
            foreach (ref readonly var heap in heaps)
                if (!_directHeaps.Contains(heap)) return false;
            return true;
        }

        // Runs before the targets are acquired: a record that names one of them leaves its image ready to be read.
        private void PrepareDirectHeap(DirectRecipe recipe, ReadOnlySpan<BindlessHeapDescriptor> heaps, bool opening)
        {
            var state = (_directImageUses, _scheduler.CurrentTick, _presenter.HeapState);
            if (_directHeapState != state)
            {
                _directHeapState = state;
                _directHeaps.Clear();
            }

            if (!opening)
            {
                foreach (ref readonly var target in recipe.Remembered.AsSpan(recipe.TextureCount))
                    if (HoldsImage(target.Image)) BindRenderTarget(target.Image);
            }

            var preparation = RequirePreparation();
            _presenter.ForgetHeapPreparation(preparation);
            _presenter.PrepareBindlessHeap(preparation);
            _directSlow = true;
            _directCommandValid = false;
            Span<uint> scratch = stackalloc uint[(int)HeapView.DwordCount];
            foreach (ref readonly var heap in heaps)
            {
                _presenter.WriteHeapViews([heap], scratch);
                if (!_directHeaps.Contains(heap)) _directHeaps.Add(heap);
            }

            if (!opening) ResetBindings();
        }

        private void CompleteDirectPublications(ulong address, ulong bytes)
        {
            if (_presenter.HasOverlappingPublications(address, bytes, includeLabels: true))
            {
                // It can submit the recording this draw was prepared for.
                CompleteOverlappingPublications(address, bytes, includeLabels: true);
                _directSlow = true;
                _directCommandValid = false;
            }
        }

        private bool TryDirectLaunch(in IndirectMeshDrawRequest request)
        {
            var address = request.ArgumentsAddress;
            const ulong bytes = RenderExecutor.AutoIndirectArgumentsSize;
            if ((address & 3) != 0 || !_guestMemory.CanRead(address, bytes)) return false;
            CompleteDirectPublications(address, bytes);
            var (buffer, offset) = ObtainDirectIndices(address, bytes);
            if (!request.TaskLaunched)
            {
                _directCommandValid = false;
                _directSlow = true;
                return buffer.HasDeviceAddress && TryBatchMesh(in request, buffer.DeviceAddress + offset, out _directMesh, out _directParameters);
            }

            _directMesh = default;
            _directParameters = 0;
            new Span<uint>(_directArguments, (int)SpirvMeshTask.PushWordCount).Clear();
            if (buffer.HasDeviceAddress) *(ulong*)_directArguments = buffer.DeviceAddress + offset;
            else if ((ulong)buffer.Mapped.Length >= offset + bytes)
                buffer.Mapped.Slice((int)offset, (int)bytes).CopyTo(new Span<byte>(_directArguments + 4, (int)bytes));
            else return false;
            return true;
        }

        private void LaunchDirectMesh(CommandBuffer command, PipelineLayout layout, in DirectDraw draw)
        {
            if (draw.Arguments == 0)
            {
                _presenter._cmdDrawMeshTasks(command, _directArguments[3], _directArguments[4], 1);
                return;
            }
            if (_directMesh.Handle != 0)
            {
                _presenter._cmdDrawMeshTasksIndirect(command, new Silk.NET.Vulkan.Buffer(_directMesh.Handle), _directMesh.Offset, 1, 12);
                return;
            }
            _vk.CmdPushConstants(command, layout, ShaderStageFlags.TaskBitExt, SpirvMeshTask.PushOffsetBytes, SpirvMeshTask.PushWordCount * sizeof(uint), _directArguments);
            _presenter._cmdDrawMeshTasks(command, 1, 1, 1);
        }
    }
}
