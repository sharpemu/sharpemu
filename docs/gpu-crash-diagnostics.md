<!--
Copyright (C) 2026 SharpEmu Emulator Project
SPDX-License-Identifier: GPL-2.0-or-later
-->

# GPU crash diagnostics

What to switch on when a game loses the Vulkan device (`ErrorDeviceLost`), and how to read the result.

| Switch | What it adds |
| --- | --- |
| `SHARPEMU_DEVICE_FAULT_REPORT=1` | On a lost device, prints the driver's fault report (`VK_EXT_device_fault`): the faulting addresses, the buffers that hold or precede them, when and why each of those buffers was released, and the device-address table entries that pointed at the faulting page. On NVIDIA it also writes the vendor binary (an Aftermath GPU crash dump) and prints its path (`vendor binary written: ...`). NVIDIA resource tracking and shader debug info are enabled for the dump when the driver offers `VK_NV_device_diagnostics_config`. |
| `SHARPEMU_VK_CHECKPOINTS=1` | Writes a checkpoint marker per recorded draw, dispatch, clear and copy (needs `VK_NV_device_diagnostic_checkpoints`). On a lost device the report names the last command the GPU finished and the ones in flight, with their guest shader hashes, and lists the compute dispatches recorded before the last finished checkpoint. |

Both are off by default. The checkpoints cost one marker per recorded command: use them to find a hang, not for timing.

```
SHARPEMU_DEVICE_FAULT_REPORT=1 SHARPEMU_VK_CHECKPOINTS=1 SharpEmu <game>/eboot.bin 2> run.log
sharpemu-dev crash summary run.log [--sdk path/to/GFSDK_Aftermath_Lib.x64.dll]
sharpemu-dev crash group run.log run2.log run3.log
sharpemu-dev crash decode path/to/sharpemu-device-fault-1234.bin --sdk path/to/GFSDK_Aftermath_Lib.x64.dll
```

`sharpemu-dev run --preset crash -- <command>` sets both switches for one command. `crash summary` prints what one
crashed run recorded: the failing call, tick, last finished checkpoint of each queue, fault addresses, the decoded dump (device
state, access, fault address, shaders active at the fault) and up to 10 fault report lines about the buffers at the
fault address. It reports observations, not a cause. `crash group` prints one line per run that lost the device or
failed fast and then counts the runs per signature, so a crash that comes back in many runs shows as one group.
`crash decode` turns the vendor binary into the device state (`PageFault`, `Hung`, ...), the access type and fault
address, and the hash of every active shader. It needs NVIDIA's Aftermath SDK library (`GFSDK_Aftermath_Lib.x64.dll`,
from the Aftermath SDK or the Nsight Graphics install, `lib/x64`); the library is not part of this repository.
`--spirv DIR` hashes the SPIR-V modules in a folder (`SHARPEMU_DUMP_SPIRV=1` writes them) the same way and names the
module of every active shader that matches. Decode writes a `.summary.json` beside the dump. Grouping and the summary
read it; the signature is then the device state and the whole set of active shaders, such as
`pagefault-read/<shader hash>+<shader hash>`. If you move the logs, keep the summaries beside their logs with the
original filenames.

See also [Windows crash capture](windows-crash-capture.md) (`SHARPEMU_CRASH_CAPTURE=1`) for Windows host CPU crash dumps, and `SHARPEMU_TRACE_GPU_MEMORY_ADDRESS=auto` for per-page GPU memory history around the first device-address fault.
