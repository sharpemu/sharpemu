<!--
Copyright (C) 2026 SharpEmu Emulator Project
SPDX-License-Identifier: GPL-2.0-or-later
-->

# Guest GPU labels

A developer tool for GPU work. It is off by default and costs nothing then.

Set `SHARPEMU_VK_DEBUG_LABELS=1`. Capture a frame with RenderDoc or Nsight Graphics, or combine it with
`SHARPEMU_VK_VALIDATION=1` to get guest pass and per-command labels in validation messages (`SHARPEMU_VK_VALIDATION=1`
and `SHARPEMU_TRACE_DRAW_INDEX_COUNT` enable Vulkan object names and [indexed draw trace](indexed-draw-tracing.md)
markers on their own without turning on per-command guest labels or the marker census).

- **Guest passes.** The debug markers a title writes (`sceAgcDcbPushMarker`, `sceAgcDcbPopMarker`,
  `sceAgcAcbPushMarker`, `sceAgcAcbPopMarker`) become nested labels (orange in RenderDoc's event browser) around
  the commands they enclose. `sceAgcDcbSetMarker` becomes an inserted point label before the next command.
- **Every command.** Each recorded draw, dispatch, clear, resolve and depth copy gets its own label (blue):

  ```
  draw vs=0x1111222233334444 ps=0x5555666677778888 #12884 sub 812
  dispatch cs=0x9999AAAABBBBCCCC #13021 sub 812
  ```

  `vs`, `ps` and `cs` are the guest shader hashes (the same hashes as the `SharpEmu Pixel 0x...` shader module names
  and the `hash=0x...` log lines). `#` is the command's position in the guest command stream, `sub` its submission.
  Search the event browser for a hash to find every draw of that shader.

A guest pass can span several command buffers (the command stream is recorded by several threads). Each command
buffer opens the guest labels its commands run under and closes them before it ends, so every buffer is balanced; a
long pass therefore shows once per command buffer.

While labels are on, stderr also lists which markers the title writes: `guest_marker.first` once for each new name,
then every 30 s `guest_marker.census` with the counts and the most frequent names.

Cost: with `SHARPEMU_PROFILE_RENDER=1`, the render thread's share is the `CommandLabels` phase of the phase report.
