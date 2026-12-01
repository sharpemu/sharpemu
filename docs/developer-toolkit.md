<!--
Copyright (C) 2026 SharpEmu Emulator Project
SPDX-License-Identifier: GPL-2.0-or-later
-->

# Developer toolkit

Switches inside the emulator that find rendering and crash bugs from a log or a capture instead of from a long chase, and
a `sharpemu-dev` command that reads their output. Everything is off unless its variable is set; with it off each hook is
one static readonly check.

## Which tool for which problem

| Problem | Start with |
| --- | --- |
| GPU hang or lost device (`ErrorDeviceLost`) | [Crash diagnostics](gpu-crash-diagnostics.md): `run --preset crash`, then `crash summary` |
| Missing or black objects, missing effects | [Skip report](skip-report.md): `run --preset skips`, then `skips` |
| Finding a pass or draw in RenderDoc | [GPU labels](gpu-labels.md): `run --preset render` |
| The same crash again and again | `crash group` over the logs of several runs |

| Tool | Switch | Command | Answers |
| --- | --- | --- | --- |
| [Skip report](skip-report.md) | `SHARPEMU_SKIP_REPORT=1` | `sharpemu-dev skips A.json [B.json]` | What did the game ask for that the emulator ignored, dropped or approximated, and did a change remove it? |
| [Crash diagnostics](gpu-crash-diagnostics.md) | `SHARPEMU_DEVICE_FAULT_REPORT=1`, `SHARPEMU_VK_CHECKPOINTS=1` | `sharpemu-dev crash group LOG...`, `crash summary LOG`, `crash decode DUMP --sdk DLL` | Which shader and command was running when the device was lost, and do these crashes share a signature? |
| [GPU labels](gpu-labels.md) | `SHARPEMU_VK_DEBUG_LABELS=1` | (RenderDoc, Nsight) | Which guest pass and shader hashes does this draw belong to? |

## One command each

```
# Windows: tools\SharpEmu.DevTools\sharpemu-dev.cmd ...   Linux/macOS: tools/SharpEmu.DevTools/sharpemu-dev ...
SHARPEMU_SKIP_REPORT=1 SharpEmu <game>/eboot.bin                     # writes user/logs/skip-report-<time>.json
sharpemu-dev skips before/skip-report.json after/skip-report.json     # entries only before, only after, in both

sharpemu-dev run --preset crash -- SharpEmu <game>/eboot.bin 2> run.log   # crash, render, skips or full
sharpemu-dev crash summary run.log                                    # what the crashed run recorded
sharpemu-dev crash group run1.log run2.log run3.log                   # crashed runs, clustered by signature
sharpemu-dev crash decode sharpemu-device-fault-1234.bin --sdk GFSDK_Aftermath_Lib.x64.dll
```

Windows PowerShell, from the folder with `SharpEmu.exe` (`<repo>` is the SharpEmu checkout; a `$env:` value stays set
until the window is closed, a preset only for the one command):

```powershell
$env:SHARPEMU_SKIP_REPORT = "1"; .\SharpEmu.exe C:\path\to\game\eboot.bin
<repo>\tools\SharpEmu.DevTools\sharpemu-dev.cmd run --preset crash -- .\SharpEmu.exe C:\path\to\game\eboot.bin 2> run.log
<repo>\tools\SharpEmu.DevTools\sharpemu-dev.cmd crash summary run.log
```

`sharpemu-dev` needs Python 3.10+ (standard library only).
Run the tests with `python -I -m unittest discover -s tools/SharpEmu.DevTools/tests` (synthetic data only).

Skip reports and crash logs hold shader hashes, addresses and counts only.

See also [debugger server](debugger-server.md) for live CPU/memory inspection, [Windows crash capture](windows-crash-capture.md)
for Windows host CPU dumps, [compute rejection diagnostics](compute-rejection-diagnostics.md), and
[indexed draw tracing](indexed-draw-tracing.md).
