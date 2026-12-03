// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SharpEmu.Libs.Gpu.Rendering;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class RecordingHost
    {
        private static readonly HashSet<ulong> _traceComputeHashes = ParseHexList("SHARPEMU_DIAG_TRACE_COMPUTE");
        private static readonly List<ulong> _watchAddresses = [.. ParseHexList("SHARPEMU_DIAG_WATCH_ADDRESS").Order()];
        private static readonly (ulong Hash, int High, int Low) _watchUserData = ParseWatchUserData();

        private static (ulong Hash, int High, int Low) ParseWatchUserData()
        {
            var parts = (Environment.GetEnvironmentVariable("SHARPEMU_DIAG_WATCH_USER_DATA") ?? string.Empty).Split(',', StringSplitOptions.TrimEntries);
            return parts.Length == 3 &&
                ulong.TryParse(parts[0].Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hash) &&
                int.TryParse(parts[1], out var high) && int.TryParse(parts[2], out var low)
                ? (hash, high, low)
                : (0, 0, 0);
        }
        private readonly Dictionary<ulong, int> _traceComputeCounts = [];
        private readonly Dictionary<ulong, byte[]> _watchValues = [];
        private ulong _watchPreviousHash;
        private ulong _watchPreviousShader;
        private long _watchDispatches;

        private static HashSet<ulong> ParseHexList(string variable)
        {
            var values = new HashSet<ulong>();
            foreach (var entry in (Environment.GetEnvironmentVariable(variable) ?? string.Empty).Split([',', ';'],
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (ulong.TryParse(entry.Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out var value) && value != 0)
                {
                    values.Add(value);
                }
            }

            return values;
        }

        private void WatchAddresses(ShaderProgramInfo program, ulong shaderBase)
        {
            var dispatch = ++_watchDispatches;
            foreach (var address in _watchAddresses)
            {
                var gpuDirty = _bufferCache.HasGpuDirtyPages(address, 16);
                _bufferCache.TrySynchronizeCpuRead(address, 16);
                var bytes = new byte[16];
                if (!_guestBacking.TryReadBacking(address, bytes))
                {
                    continue;
                }

                if (_watchValues.TryGetValue(address, out var previous) && previous.AsSpan().SequenceEqual(bytes))
                {
                    continue;
                }

                Console.Error.WriteLine(
                    $"[GPU][DIAG] Watch 0x{address:X16} changed before dispatch #{dispatch} hash=0x{program.Hash:X16} shader=0x{shaderBase:X16} " +
                    $"(previous dispatch hash=0x{_watchPreviousHash:X16} shader=0x{_watchPreviousShader:X16}) tick={_scheduler.CurrentTick} " +
                    $"gpu_dirty={gpuDirty}: {(previous is null ? "first" : Convert.ToHexString(previous))} -> {Convert.ToHexString(bytes)}");
                _watchValues[address] = bytes;
            }

            _watchPreviousHash = program.Hash;
            _watchPreviousShader = shaderBase;
        }

        void IRenderHost.TraceComputeInputs(in ShaderStageResources stage, ulong indirectArguments, uint groupsX, uint groupsY, uint groupsZ)
        {
            var watching = _watchAddresses.Count != 0 || _watchUserData.Hash != 0;
            if (stage.Program is not { } program || (!watching && !_traceComputeHashes.Contains(program.Hash)))
            {
                return;
            }

            if (_worker)
            {
                throw Serial("compute input trace", resumable: true);
            }

            if (program.Hash == _watchUserData.Hash && stage.Resources.UserData is { } watchedUserData &&
                Math.Max(_watchUserData.High, _watchUserData.Low) < watchedUserData.Length && _watchAddresses.Count < 64)
            {
                var watched = ((ulong)watchedUserData[_watchUserData.High] << 32) | watchedUserData[_watchUserData.Low];
                if (!_watchAddresses.Contains(watched))
                {
                    _watchAddresses.Add(watched);
                    Console.Error.WriteLine($"[GPU][DIAG] Watch added 0x{watched:X16} from hash=0x{program.Hash:X16} user_data[{_watchUserData.High}]:[{_watchUserData.Low}]");
                }
            }

            if (_watchAddresses.Count != 0)
            {
                WatchAddresses(program, stage.ShaderBase);
            }

            var traced = _traceComputeCounts.GetValueOrDefault(program.Hash);
            if (!_traceComputeHashes.Contains(program.Hash) || traced >= 4)
            {
                return;
            }

            var sequence = _traceComputeCounts[program.Hash] = traced + 1;
            var resources = stage.Resources;
            var userData = resources.UserData;
            var prefix = $"[GPU][DIAG] ComputeInputs hash=0x{program.Hash:X16} sequence={sequence}";
            Console.Error.WriteLine($"{prefix} shader=0x{stage.ShaderBase:X16} tick={_scheduler.CurrentTick} completed={_scheduler.CompletedTick} " +
                $"groups={groupsX}x{groupsY}x{groupsZ} indirect=0x{indirectArguments:X16} " +
                $"user_data=[{string.Join(',', userData.Select(word => word.ToString("X8", CultureInfo.InvariantCulture)))}]");
            if (indirectArguments != 0)
            {
                TraceGpuRange(prefix, "indirect", indirectArguments, 16);
            }

            for (var index = 0; index + 1 < userData.Length; index++)
            {
                var pointer = userData[index] | ((ulong)(userData[index + 1] & 0xFFFF) << 32);
                if (pointer < 0x1_0000_0000 || (pointer & 3) != 0 || !_guestMemory.CanRead(pointer, 1))
                {
                    continue;
                }

                var table = TraceGpuRange(prefix, $"user_data[{index}] pointer", pointer, 128);
                for (var offset = 0; offset + 16 <= table.Length; offset += 16)
                {
                    var descriptor = BufferDescriptorWords.From(MemoryMarshal.Cast<byte, uint>(table.AsSpan(offset, 16)));
                    if (descriptor.Address < 0x1_0000_0000 || descriptor.Footprint() is not { } footprint || footprint == 0 ||
                        !_guestMemory.CanRead(descriptor.Address, 1))
                    {
                        continue;
                    }

                    TraceGpuRange(prefix,
                        $"user_data[{index}]+{offset} V# stride={descriptor.Stride} records={descriptor.RecordCount} footprint=0x{footprint:X} word3=0x{descriptor.Word3:X8}",
                        descriptor.Address, Math.Min(footprint, 512));
                }
            }

            for (var index = 0; index < resources.Buffers.Length; index++)
            {
                if (resources.Buffers[index] is not { Length: >= 4 } words)
                {
                    continue;
                }

                var descriptor = BufferDescriptorWords.From(words);
                var footprint = descriptor.Footprint() ?? 0;
                TraceGpuRange(prefix, $"buffer[{index}] stride={descriptor.Stride} records={descriptor.RecordCount} footprint=0x{footprint:X}",
                    descriptor.Address, Math.Min(footprint, 512));
            }

            for (var index = 0; index < resources.DeviceAddressRanges.Length; index++)
            {
                var range = resources.DeviceAddressRanges[index];
                TraceGpuRange(prefix, $"range[{index}] handle={range.Handle} planned={range.Planned} written={range.Written} size=0x{range.Size:X}",
                    range.Base, Math.Min(range.Size == 0 ? 256 : range.Size, 512));
            }
        }

        private byte[] TraceGpuRange(string prefix, string label, ulong address, ulong size)
        {
            size = (size + 3) & ~3ul;
            if (address == 0 || size == 0)
            {
                Console.Error.WriteLine($"{prefix} {label} address=0x{address:X16} empty");
                return [];
            }

            var gpuDirty = _bufferCache.HasGpuDirtyPages(address, size);
            var synchronized = _bufferCache.TrySynchronizeCpuRead(address, size);
            var bytes = new byte[size];
            var readable = _guestBacking.TryReadBacking(address, bytes);
            var builder = new StringBuilder();
            builder.Append(CultureInfo.InvariantCulture,
                $"{prefix} {label} address=0x{address:X16} bytes={size} gpu_dirty={gpuDirty} synchronized={synchronized} readable={readable}");
            if (readable)
            {
                for (var offset = 0; offset < bytes.Length; offset += 4)
                {
                    if (offset % 64 == 0)
                    {
                        builder.Append(CultureInfo.InvariantCulture, $"\n{prefix}   +{offset:X3}:");
                    }

                    builder.Append(' ').Append(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)).ToString("X8", CultureInfo.InvariantCulture));
                }
            }

            Console.Error.WriteLine(builder.ToString());
            return readable ? bytes : [];
        }
    }
}
