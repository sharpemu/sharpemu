<!--
Copyright (C) 2026 SharpEmu Emulator Project
SPDX-License-Identifier: GPL-2.0-or-later
-->

# Skip report

The skip report lists, for one run, the guest work that the emulator ignored, refused,
dropped or approximated. Each entry is a candidate rendering bug: the game asked for
something and SharpEmu did something else without failing.

```
SHARPEMU_SKIP_REPORT=1 SharpEmu <game>/eboot.bin
```

With `1`, the report is written to `user/logs/skip-report-<time>.json` and `.txt` under the
SharpEmu data root (`SHARPEMU_USER_DIR` when set). Any other value except `0` is the
output folder. Both files are rewritten every 10 seconds and at exit, so a run that is
killed still leaves a report. The text summary is also printed to the error stream at
exit. The report is off by default.

## Reading the report

Events are merged by kind, reason and shader hash. The text file lists the 20 entries
with the most events, then the 10 earliest of the remaining entries:

```
       count   frames    first  kind                  shader              resource                    reason
         612      612      310  MetadataWriteIgnored  0x0123456789ABCDEF  0x200730000+0x8000          HTile rewritten in place over part of the surface by a dispatch; no clear or state change taken
```

| Column | Meaning |
| --- | --- |
| `count` | Events in the run. A dropped draw counts once per draw. |
| `frames` | Presented frames with at least one event. `count` close to `frames` is once per frame. |
| `first` | The presented frame of the first event. Frame 0 is before the first present. |
| `shader` | The shader hash (`-` when the operation has no compiled program). |
| `resource` | The first guest address and size the operation touched, `(+n)` for up to three more distinct addresses, `(+more)` past that. |

The JSON file has the same entries in the same order, with `lastFrame`, `firstSeconds` and
all sampled resources. Up to 4096 entries are kept; later new entries are counted in
`overflowEvents`.

## Kinds

| Kind | Meaning |
| --- | --- |
| `MetadataWriteIgnored` | A compute dispatch wrote a registered HTile, CMask, FMask or DCC range and the image cache took no clear or state change from it. The host image keeps contents that the guest meant to clear or change. A write that only rebuilds metadata from the surface (for example an HTile resummarize) is listed too and is harmless. |
| `DispatchDropped` | A compute dispatch did not run: shader rejected by the program cache, ray tracing skipped (`SHARPEMU_SKIP_RT`) or a linked module still compiling. |
| `DrawDropped` | A draw did not run: shader rejected, image type that cannot back the view, mesh, geometry or tessellation configuration not supported. |
| `Unsupported` | Guest state that the emulator ignores or approximates: dispatch initiator bits, clip rectangle rules and depth overlap copies that are not converted. |

Counts are taken where the decision is made. With resolve workers on, an operation that a
worker resolves and the command thread resolves again can count twice.

## Cost

When the variable is unset, every event site reads one static flag. When it is set, each
event costs one dictionary lookup. The metadata check also searches the registered metadata
ranges for each buffer that a dispatch writes and that no clear path consumed.

## Adding an event

Call `SkipReport.Note(kind, reason, shader, address, size)` where the emulator decides not
to perform guest work. Use a short constant reason, because the reason groups the events.
Guard a reason that formats values with `if (SkipReport.Enabled)`. Add a `SkipKind` member
only for a new class of decision.

## Deeper per-event tracers

Use the skip report to locate which shader or operation was dropped or ignored, then follow up with the targeted tracers:

- [Compute rejection diagnostics](compute-rejection-diagnostics.md) (`SHARPEMU_STRICT_COMPUTE=0`) for rejected shaders and compute dispatches.
- [Image clear tracing](image-clear-tracing.md) (`SHARPEMU_TRACE_IMAGE_CLEARS=1`) for clear and metadata decisions.
- [Indexed draw tracing](indexed-draw-tracing.md) (`SHARPEMU_TRACE_DRAW_INDEX_COUNT`) for per-draw index hashes and RenderDoc markers.
