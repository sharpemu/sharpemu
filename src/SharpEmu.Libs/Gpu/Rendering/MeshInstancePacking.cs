// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Rendering;

internal static class MeshInstancePacking
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("SHARPEMU_PACK_MESH_INSTANCES") != "0";

    internal static uint PrimitiveCount(in GuestGeometryConfiguration geometry, uint vertexCount) =>
        geometry.InputPointList ? vertexCount
        : geometry.InputLineList ? vertexCount / 2
        : geometry.InputTriangleStrip ? (vertexCount >= 3 ? vertexCount - 2 : 0)
        : vertexCount / 3;

    internal static uint InstancesPerGroup(in GuestGeometryConfiguration geometry, uint vertexCount, uint instanceCount)
    {
        var primitives = PrimitiveCount(in geometry, vertexCount);
        if (!Enabled || instanceCount < 2 || primitives == 0 || primitives > geometry.InputPrimitiveCountPerWorkgroup)
        {
            return 1;
        }

        var vertices = geometry.InputPointList ? primitives
            : geometry.InputLineList ? primitives * 2
            : geometry.InputTriangleStrip ? primitives + 2
            : primitives * 3;
        return Math.Max(1, Math.Min(geometry.InputPrimitiveCountPerWorkgroup / primitives, geometry.InputVertexCountPerWorkgroup / vertices));
    }
}
