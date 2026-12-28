// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    // SHARPEMU_SHARED_DEVICE_LOADS (on by default; =0 turns it off): a compact program reads each device dword through
    // one function (page lookup, fault report, fallback load) instead of emitting that sequence at every
    // load. Inline, the sequences can make the driver's compiler take a minute or more for one large outlined call
    // body, which compiles in seconds this way, and they lengthen the program's GPU submissions. Tests may set it.
    public static bool SharedDeviceLoads { get; set; } =
        !string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_SHARED_DEVICE_LOADS"), "0", StringComparison.Ordinal);

    // SHARPEMU_SHARED_DEVICE_RANGES (on by default; =0 turns it off): with the shared function, a range of 2 to 16
    // consecutive device dwords (scalar loads, scalar buffer loads, buffer elements) goes through one
    // function per range length instead of one call per dword. The driver's compile time grows faster than linearly
    // with the call sites in a module, so a record of many outlined bodies can take minutes and gigabytes to compile;
    // one call per range leaves about a third of the call sites. Tests may set it.
    public static bool SharedDeviceRanges { get; set; } =
        !string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_SHARED_DEVICE_RANGES"), "0", StringComparison.Ordinal);

    private sealed partial class CompilationContext
    {
        private uint _deviceDwordFunction;

        // Let the driver inline helpers without guest calls because NVIDIA otherwise reads the lane mask from thread memory at every branch.
        private uint HelperFunctionControl => _linked ? DontInline : 0u;

        // Whether this program's compact device dword loads go through the shared function. A GLC load's dwords do not: the
        // function's loads are plain, and a volatile load must stay at the guest instruction.
        private bool UsesSharedDeviceLoads =>
            SharedDeviceLoads && _compactMemoryAccess && _pageTable != 0 && _deviceAddressFaultPage != 0 &&
            !_request.TraceDeviceAddressFaults && !_glcLoad;

        // One dword through the page table, in the shared function: allowed gates the load (a refused dword reads zero),
        // report gates the report of a missing page, as ResolveCompactDeviceAddress's reportFault does.
        private uint CallDeviceDword(uint address64, uint allowed, uint report)
        {
            if (_deviceDwordFunction == 0)
            {
                _deviceDwordFunction = _module.AllocateId();
            }

            return _module.AddInstruction(SpirvOp.FunctionCall, _uintType, _deviceDwordFunction, address64, allowed, report);
        }

        // Each range length's function holds the range's inline form (LoadDeviceDwordRange: the first and last dwords' page
        // lookups and fault reports, then each dword's load), which reads and reports as the calls per dword do.
        private readonly Dictionary<(int Count, bool Formatted), (uint Function, uint ArrayType)> _deviceRangeFunctions = [];
        private bool _emittingDeviceRange;

        private bool UsesSharedDeviceRanges => SharedDeviceRanges && UsesSharedDeviceLoads && !_emittingDeviceRange;

        private uint[] CallDeviceDwordRange(uint address, uint size, uint offset, int count, uint elementEnd)
        {
            var key = (count, elementEnd != 0);
            if (!_deviceRangeFunctions.TryGetValue(key, out var range))
            {
                range = (_module.AllocateId(), _module.TypeArrayDistinct(_uintType, (uint)count));
                _deviceRangeFunctions[key] = range;
            }

            var result = _module.AddInstruction(SpirvOp.FunctionCall, range.ArrayType, elementEnd == 0
                ? [range.Function, address, size, offset] : [range.Function, address, size, offset, elementEnd]);
            var values = new uint[count];
            for (var dword = 0; dword < count; dword++)
            {
                values[dword] = _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, result, (uint)dword);
            }

            return values;
        }

        // After every function that may call them.
        private void EmitDeviceRangeFunctions()
        {
            foreach (var ((count, formatted), range) in _deviceRangeFunctions.OrderBy(entry => entry.Key))
            {
                var functionType = _module.TypeFunction(range.ArrayType, formatted
                    ? [_ulongType, _ulongType, _uintType, _uintType] : [_ulongType, _ulongType, _uintType]);
                _module.BeginFunction(range.ArrayType, functionType, HelperFunctionControl, range.Function);
                _module.AddName(range.Function, $"loadDeviceDwords{count}");
                var address = _module.AddFunctionParameter(_ulongType);
                var size = _module.AddFunctionParameter(_ulongType);
                var offset = _module.AddFunctionParameter(_uintType);
                var end = formatted ? _module.AddFunctionParameter(_uintType) : 0;
                _module.AddLabel();
                InitializeDeviceAddressFallback();
                _emittingDeviceRange = true;
                try
                {
                    var values = LoadDeviceBufferWords(address, size, offset, count, end);
                    _module.AddStatement(SpirvOp.ReturnValue, _module.AddInstruction(SpirvOp.CompositeConstruct, range.ArrayType, values));
                }
                finally
                {
                    _emittingDeviceRange = false;
                }

                _module.EndFunction();
            }
        }

        private uint _deviceWriteMarkFunction;

        private void CallDeviceWriteMark(uint address64)
        {
            if (_deviceWriteMarkFunction == 0)
            {
                _deviceWriteMarkFunction = _module.AllocateId();
            }

            _module.AddInstruction(SpirvOp.FunctionCall, _voidType, _deviceWriteMarkFunction, address64);
        }

        // After every function that may call it: the write mark of a compact program's device-address stores and atomics.
        private void EmitDeviceWriteMarkFunction()
        {
            if (_deviceWriteMarkFunction == 0)
            {
                return;
            }

            var functionType = _module.TypeFunction(_voidType, _ulongType);
            _module.BeginFunction(_voidType, functionType, HelperFunctionControl, _deviceWriteMarkFunction);
            _module.AddName(_deviceWriteMarkFunction, "markDeviceWrite");
            var address = _module.AddFunctionParameter(_ulongType);
            _module.AddLabel();
            EmitDeviceWriteMark(address);
            _module.AddStatement(SpirvOp.Return);
            _module.EndFunction();
        }

        private uint _keepMissingStoreFunction;

        // A store to a page no buffer covers yet: the page is mapped only after the dispatch, so the store is kept in the list
        // between the write bitmap and the trace records (four counter words, then address, value and mask per store), and
        // BdaFaultProcessor puts it into guest memory before the page gets its buffer.
        private void KeepMissingStore(uint address64, uint value, uint mask)
        {
            if (_faultBuffer == 0)
            {
                return;
            }

            if (_keepMissingStoreFunction == 0)
            {
                _keepMissingStoreFunction = _module.AllocateId();
            }

            _module.AddInstruction(SpirvOp.FunctionCall, _voidType, _keepMissingStoreFunction, address64, value, mask);
        }

        // After every function that may call it.
        private void EmitKeepMissingStoreFunction()
        {
            if (_keepMissingStoreFunction == 0)
            {
                return;
            }

            const uint dontInline = 2;
            var functionType = _module.TypeFunction(_voidType, _ulongType, _uintType, _uintType);
            _module.BeginFunction(_voidType, functionType, dontInline, _keepMissingStoreFunction);
            _module.AddName(_keepMissingStoreFunction, "keepMissingStore");
            var address = _module.AddFunctionParameter(_ulongType);
            var value = _module.AddFunctionParameter(_uintType);
            var mask = _module.AddFunctionParameter(_uintType);
            _module.AddLabel();
            var masked = And64(address, ULong(DeviceAddressMask));
            var page = Narrow(_module.AddInstruction(SpirvOp.ShiftRightLogical, _ulongType, masked, ULong(DeviceAddressPageBits)));
            var tableLength = Narrow(DevicePageCount());
            var list = ShiftLeftLogical(FaultBitmapWords(), UInt(1));
            var end = _module.AddInstruction(SpirvOp.ISub, _uintType, _module.AddInstruction(SpirvOp.ArrayLength, _uintType, _faultBuffer, 0), UInt(32));
            // The null page and addresses past the table are no guest memory.
            var guest = LogicalAnd(_module.AddInstruction(SpirvOp.INotEqual, _boolType, page, UInt(0)),
                _module.AddInstruction(SpirvOp.ULessThan, _boolType, page, tableLength));
            EmitConditional(LogicalAnd(guest, _module.AddInstruction(SpirvOp.ULessThan, _boolType, IAdd(list, UInt(4)), end)), () =>
            {
                var index = _module.AddInstruction(SpirvOp.AtomicIAdd, _uintType, BlockWordPointer(_faultBuffer, list), UInt(1), UInt(0), UInt(1));
                var capacity = ShiftRightLogical(_module.AddInstruction(SpirvOp.ISub, _uintType, end, IAdd(list, UInt(4))), UInt(2));
                EmitConditional(_module.AddInstruction(SpirvOp.ULessThan, _boolType, index, capacity), () =>
                {
                    var record = IAdd(IAdd(list, UInt(4)), ShiftLeftLogical(index, UInt(2)));
                    uint[] words = [Narrow(masked), Narrow(_module.AddInstruction(SpirvOp.ShiftRightLogical, _ulongType, masked, ULong(32))), value, mask];
                    for (var word = 0; word < words.Length; word++)
                    {
                        Store(BlockWordPointer(_faultBuffer, IAdd(record, UInt((uint)word))), words[word]);
                    }
                });
            });
            _module.AddStatement(SpirvOp.Return);
            _module.EndFunction();
        }

        // After every function that may call it.
        private void EmitDeviceDwordFunction()
        {
            if (_deviceDwordFunction == 0)
            {
                return;
            }

            var functionType = _module.TypeFunction(_uintType, _ulongType, _boolType, _boolType);
            _module.BeginFunction(_uintType, functionType, HelperFunctionControl, _deviceDwordFunction);
            _module.AddName(_deviceDwordFunction, "loadDeviceDword");
            var address = _module.AddFunctionParameter(_ulongType);
            var allowed = _module.AddFunctionParameter(_boolType);
            var report = _module.AddFunctionParameter(_boolType);
            _module.AddLabel();
            InitializeDeviceAddressFallback();
            _module.AddStatement(SpirvOp.ReturnValue, LoadAllowedDeviceDword(ReadableDeviceBase(address, report), allowed));
            _module.EndFunction();
        }
    }
}
