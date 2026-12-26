// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;

namespace SharpEmu.Libs.Gpu.Pipelines;

// The static state of a stage as one word list; two draws with equal lists share a program entry.
public static class StageStaticKey
{
    public const int MaxWords = 15 + VertexInputInfo.MaxBuffers * 13;

    private static uint Bits(float value) => BitConverter.SingleToUInt32Bits(value);

    private static uint Bit(bool value) => value ? 1u : 0u;

    // The vertex key adds the required output count the paired pixel program declares.
    public static void Build(VertexInputInfo info, int requiredOutputCount, List<uint> key)
    {
        key.Clear();
        key.Add(Bit(info.FetchEmbedded));
        key.Add((uint)info.FetchAttributeRegister);
        key.Add((uint)info.FetchBufferRegister);
        key.Add((uint)info.Attributes.Length);
        key.Add(info.FloatMode.Packed);
        key.Add(info.ScratchDwords);
        key.Add(info.PositionExportControl);
        key.Add(Bit(info.ClipSpace.Enabled));
        if (info.ClipSpace.Enabled)
        {
            key.Add(Bits(info.ClipSpace.ScaleX));
            key.Add(Bits(info.ClipSpace.ScaleY));
            key.Add(Bits(info.ClipSpace.OffsetX));
            key.Add(Bits(info.ClipSpace.OffsetY));
            key.Add(Bits(info.ClipSpace.HalfExtentX));
            key.Add(Bits(info.ClipSpace.HalfExtentY));
        }

        key.Add((uint)requiredOutputCount);
        key.Add((uint)info.StartInstanceUserData);
        key.Add((uint)info.BaseVertexUserData);
        foreach (var attribute in info.Attributes)
        {
            var descriptor = attribute.Descriptor;
            key.Add((uint)attribute.RegisterStart);
            key.Add((uint)attribute.RegisterCount);
            key.Add(attribute.FetchIndex);
            key.Add((uint)attribute.AttributeId);
            key.Add(descriptor.Stride);
            key.Add(Bit(descriptor.SwizzleEnabled));
            key.Add(descriptor.DestinationSelectX);
            key.Add(descriptor.DestinationSelectY);
            key.Add(descriptor.DestinationSelectZ);
            key.Add(descriptor.DestinationSelectW);
            key.Add(descriptor.Format);
            key.Add(descriptor.OutOfBounds);
            key.Add(Bit(descriptor.AddThreadId));
        }
    }

    public static void Build(PixelInputInfo info, List<uint> key)
    {
        key.Clear();
        key.Add(info.FloatMode.Packed);
        key.Add(info.ScratchDwords);
        key.Add(info.InputCount);
        key.Add(info.SystemInputBase);
        key.Add(info.CustomInterpolationMask);
        key.Add(info.PerspectiveCenterRegister);
        key.Add(Bit(info.PositionX));
        key.Add(Bit(info.PositionY));
        key.Add(Bit(info.PositionZ));
        key.Add(Bit(info.PositionW));
        key.Add(info.FrontFaceFlags);
        key.Add(Bit(info.NoPerspective));
        key.Add(Bit(info.KillEnable));
        key.Add(info.DepthStencilExportFlags);
        key.Add(Bit(info.SampleMaskExportEnable));
        key.Add(Bit(info.EarlyDepth));
        for (var index = 0; index < info.TargetOutputModes.Length; index++)
        {
            key.Add(info.TargetOutputModes[index] | (uint)info.TargetExportFormats[index] << 8);
        }

        for (var first = 0; first < PixelInputInfo.TargetCount; first += 4)
        {
            var packed = 0u;
            for (var index = 0; index < 4; index++)
            {
                packed |= (uint)info.TargetExportMappings[first + index].Packed << (index * 8);
            }

            key.Add(packed);
        }

        for (var index = 0; index < info.InputCount; index++)
        {
            key.Add(info.InterpolatorSettings[index]);
        }
    }

    public static void Build(MeshDrawConfiguration info, int requiredOutputCount, List<uint> key)
    {
        key.Clear();
        key.Add(info.Geometry.ThreadsPerGroup);
        key.Add(info.Execution.DeviceSubgroupLaneCount);
        key.Add(Bit(info.Geometry.InputTriangleStrip));
        key.Add(Bit(info.Geometry.InputPointList));
        key.Add(Bit(info.Geometry.InputLineList));
        key.Add(info.Geometry.InputPrimitiveCountPerWorkgroup);
        key.Add(info.Geometry.InputVertexCountPerWorkgroup);
        key.Add(info.Geometry.OutputVertexCapacity);
        key.Add(info.Geometry.OutputPrimitiveCapacity);
        key.Add(info.Geometry.ProvokingVertex);
        key.Add(info.Geometry.WaveSize);
        key.Add(info.Geometry.FloatMode.Packed);
        key.Add(info.Geometry.ScratchDwords);
        key.Add(info.Geometry.LocalDataShareDwords);
        key.Add(info.Geometry.PositionExportControl);
        key.Add((uint)requiredOutputCount);
        key.Add(Bit(info.Geometry.ClipSpace.Enabled));
        if (info.Geometry.ClipSpace.Enabled)
        {
            key.Add(Bits(info.Geometry.ClipSpace.ScaleX));
            key.Add(Bits(info.Geometry.ClipSpace.ScaleY));
            key.Add(Bits(info.Geometry.ClipSpace.OffsetX));
            key.Add(Bits(info.Geometry.ClipSpace.OffsetY));
            key.Add(Bits(info.Geometry.ClipSpace.HalfExtentX));
            key.Add(Bits(info.Geometry.ClipSpace.HalfExtentY));
        }

        // A task-launched program is another translation; the keys of the others are unchanged.
        if (info.Geometry.TaskLaunched)
        {
            key.Add(info.Geometry.TaskIndexed ? TaskIndexedMark : TaskLaunchedMark);
        }

        if (info.Geometry.ExportRingItemSize is { } size && size != 4u)
        {
            key.Add(size);
        }

        if (info.Geometry.WaveSize == 64 && info.Execution.DeviceSubgroupLaneCount == 32)
        {
            key.Add(PairedMeshMark);
        }
    }

    private const uint TaskLaunchedMark = 0x7A5C1A0Du;
    private const uint TaskIndexedMark = 0x7A5C1A0Eu;
    private const uint PairedMeshMark = 0x4D4C3334u;

    // The dispatch mode is static; exact thread limits arrive with each dispatch.
    public static void Build(ComputeInputInfo info, List<uint> key)
    {
        key.Clear();
        key.Add((uint)info.WorkgroupRegister);
        key.Add(info.WaveSize);
        key.Add((uint)info.ThreadIdCount);
        key.Add(info.LocalDataShareDwords);
        key.Add(info.FloatMode.Packed);
        key.Add(info.ScratchDwords);
        key.Add(Bit(info.NeedsLocalDataShareBarriers));
        key.Add(Bit(info.DispatchThreadDimensions));
        key.Add(info.ThreadsX);
        key.Add(Bit(info.GroupIdX));
        key.Add(info.ThreadsY);
        key.Add(Bit(info.GroupIdY));
        key.Add(info.ThreadsZ);
        key.Add(Bit(info.GroupIdZ));
        key.Add(Bit(info.ThreadGroupSizeEnabled));
        // A program whose thread counts are in GPU memory keeps its shader data out of push data.
        if (info.IndirectThreadCounts)
        {
            key.Add(1);
        }
    }
}
