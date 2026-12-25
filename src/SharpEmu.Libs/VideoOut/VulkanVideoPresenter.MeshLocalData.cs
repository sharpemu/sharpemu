// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.ShaderCompiler;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    // Above this size NVIDIA runs far fewer mesh workgroups side by side.
    private const uint NvidiaFastMeshSharedMemoryBytes = 8 * 1024;

    private static readonly bool MeshLocalDataPools = Environment.GetEnvironmentVariable("SHARPEMU_MESH_LOCAL_DATA_POOL") != "0";

    private sealed partial class Presenter
    {
        internal GpuBuffer? _meshLocalDataPool;
    }

    private sealed partial class RecordingHost
    {
        public uint GetMeshLocalDataPool()
        {
            const ulong alignment = 1UL << MeshLocalDataPool.AddressShift;
            var pool = Volatile.Read(ref _presenter._meshLocalDataPool);
            if (pool is null)
            {
                if (_worker)
                {
                    throw Serial("mesh local data pool", resumable: true);
                }

                pool = new GpuBuffer(_deviceInfo, _scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AddressedFlags, MeshLocalDataPool.Size + alignment);
                pool.Fill(0, MeshLocalDataPool.DataOffset + alignment, 0);
                Volatile.Write(ref _presenter._meshLocalDataPool, pool);
            }

            return checked((uint)((pool.DeviceAddress + alignment - 1) >> MeshLocalDataPool.AddressShift));
        }
    }
}
