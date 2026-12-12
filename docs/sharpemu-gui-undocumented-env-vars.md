<!--
Copyright (C) 2026 SharpEmu Emulator Project
SPDX-License-Identifier: GPL-2.0-or-later
-->

# SharpEmu: environment variables that are not on the GUI options pages

## Scope

This list contains each `SHARPEMU_*` environment variable in the repository that the GUI does not show.
A few exposed variables keep a row in the tables below because the row explains more than the
GUI does; those rows say "exposed in GUI".
The GUI exposes these variables on its **Game options** page:
`SHARPEMU_AUDIO_LATENCY_MS`, `SHARPEMU_BINK_MODE`, `SHARPEMU_BTHID_UNAVAILABLE`, `SHARPEMU_CRASH_CAPTURE` (Windows x64 only),
`SHARPEMU_DISABLE_IMPORT_LOOP_GUARD`, `SHARPEMU_DUMP_SPIRV`, `SHARPEMU_GNM_TESSELLATION`,
`SHARPEMU_GPU_READBACKS`, `SHARPEMU_IGNORE_GUEST_EXCEPTIONS`, `SHARPEMU_LOG_DIRECT_MEMORY`, `SHARPEMU_LOG_IO`,
`SHARPEMU_LOG_NP`, `SHARPEMU_LOG_VIDEOOUT_FPS`, `SHARPEMU_MOVIE_CLOCK`, `SHARPEMU_NO_FLIP_PACING`,
`SHARPEMU_PROFILE_PERFORMANCE`, `SHARPEMU_PROFILE_PERFORMANCE_FRAME_TRACE`, `SHARPEMU_RENDERDOC`,
`SHARPEMU_SHADER_PREWARM`, `SHARPEMU_SHADER_PREWARM_WAIT`, `SHARPEMU_SKIP_RT`, `SHARPEMU_STRICT_COMPUTE`,
`SHARPEMU_VK_DISABLE_IMPLICITS`, `SHARPEMU_VK_PIPELINE_CACHE`, `SHARPEMU_VK_VALIDATION`, `SHARPEMU_WRITABLE_APP0`.
The **Options** page sets `SHARPEMU_DEFAULT_PROFILE` and `SHARPEMU_GNM_TROPHY_KEY` for every game.

The initial inventory contained 269 variables, examined on 2026-09-19, branch `dev`.
The GnmMode section was updated from source on 2026-10-26.
The descriptions come from the code that reads each variable. The emulator was not started for this list.

## Launch settings and overrides

The GUI and CLI resolve the same per-game settings file in `user/custom_configs`
under the user data root (`SHARPEMU_USER_DIR`, the executable's folder in portable
mode, `~/.local/share/SharpEmu` on Linux or `%APPDATA%\SharpEmu` on Windows).
The file name is the title ID when metadata provides one. Otherwise it is `PATH-`
followed by the first 32 hexadecimal characters of SHA-256 of the full executable
or archive path. Relative paths are normalized; only Windows paths are folded to
uppercase, so distinct files on case-sensitive Linux volumes remain distinct.
Moving a game without a title ID changes its settings key.

**Options → General, Logging, Graphics and Environment** edit the settings every
game starts from, saved in `user/game_defaults.json`. A game's file stores changes from those shared settings.
Inherited rows show **Global**; a changed row has a reset button that restores the
shared value. Values matching the inherited value are removed from the game's file.

The GUI sends each exposed switch's resolved state to the child process, including
off values. Custom variables for every game (`user/custom_envs.json`) apply next,
then the game's own custom variables. **Launch with variables** applies a final,
launch-only layer; **Save to this game** stores those entries instead of launching.
The launcher's own environment is restored after creating the child, including
when process creation fails.

`SHARPEMU_DEFAULT_PROFILE` (the on-screen keyboard's default text) and
`SHARPEMU_GNM_TROPHY_KEY` come from the launcher-wide **Options** page rather than
from the game's file.

A terminal launch applies logging, strict loading, import tracing, video options,
Bink playback, environment switches and custom variables from the same file.
Variables already supplied by a script override file settings; explicit command
line arguments override both. `--strict=off`, `--trace-imports=0` and
`--no-log-file` can disable corresponding file settings. Log file naming follows
the launcher's shared log-path preference.

The first start of a launcher with this layout moves game settings out of
`gui-settings.json` into each known game's file and keeps a copy of the old file
as `gui-settings.json.bak-pre-split`.

## Vulkan pipeline cache (GUI Performance option)

`SHARPEMU_VK_PIPELINE_CACHE` controls the on-disk pipeline caches in
`user/pipeline_cache/<TITLE ID>/`. Unset (the GUI's **Automatic**) keeps the
driver's pipeline cache file on Linux only; `1` also keeps it on Windows; `0`
turns every on-disk pipeline cache off. **Compiled shader files** in Options opens
that folder. **Clear** deletes it, the `*.graph` files of the shader-analysis cache
(`SHARPEMU_SHADER_ANALYSIS_CACHE_PATH`) and the old
`vulkan-pipeline-cache.bin` in the local application data folder, which a launch
would otherwise import again. Clearing only makes the next launch of each game
analyse and compile its shaders again.

## Ray-tracing compute skip (GUI Debug option)

`SHARPEMU_SKIP_RT` is off by default. Set it to `1` to skip ray-tracing compute.
Unset it or set it to `0` to run those shaders. The Debug section exposes this
switch in Game options. Restart the game after a change.
Compute shaders with `ImageBvhIntersectRay` or `ImageBvh64IntersectRay` are
skipped before resource planning and compilation. The entire dispatch is skipped.
This compatibility workaround applies with either strict-compute setting.
It does not skip ordinary shader calls or graphics draws.
A `RAY_TRACING_SKIPPED` warning identifies each skipped shader by hash.
Ray-traced effects can be missing or incorrect.

## How to use a variable

See [Import results and diagnostic logging](import-result-logging.md) for expected
result filters, mutex warning sampling, and diagnostic selection.

1. Set the variable in the shell before you start the emulator or the GUI.
2. In the GUI, **Options → Environment → Variables for every game** sets variables for all games (saved in `user/custom_envs.json`), and a game's **Game settings → Environment variables** sets them for that game only. A game's own variable wins over the same name in the list for every game.
3. The per-game settings file in `user/custom_configs` also accepts a variable in its `EnvironmentToggles` list. Write `NAME` or `NAME=value`. An entry without a value gets the value `1`.
4. The emulator reads most variables one time, when it starts. Start the game again after a change.
5. If the **Value** column shows `1`, only the value `1` turns the function on, unless the row gives other values.

## Number of variables in each group

| Group | Variables |
| --- | --- |
| Behavior switches | 21 |
| GPU and Vulkan | 65 |
| GnmMode | 5 (plus 2 shared switches listed below; trophy key also exposed in GUI) |
| Audio and video | 6 |
| Input | 5 |
| Memory and CPU | 26 |
| Loader | 12 |
| Debugger | 1 |
| Log channels | 76 |
| Traces | 34 |
| Data dumps | 15 |
| Performance measurement | 20 |
| Internal | 1 |
| Tests and tools | 11 |

## Behavior switches

These variables change how the emulator operates.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_AGC_VERSION13_DEFAULTS` | text (`legacy`, `generic` or `0`) | Selects the register defaults for AGC version 13 requests. The default uses the version 11 compact tables. The values `legacy`, `generic` and `0` use the older generic layout. | `AgcExports.Init.cs` |
| `SHARPEMU_APR_ASYNC` | `0` | APR submissions run on their queue worker by default. File reads, writes and completion events execute in queue order. Set to `0` to let an idle APR queue execute on the submitting thread until a wait is unmet. | `AmprExports.Queues.cs` |
| `SHARPEMU_DIAG_SKIP_COMPUTE` | list of hex shader hashes or hex `start-end` shader address ranges | Skips each compute dispatch whose shader hash is in the list or whose shader address is in a range. A range includes the start and excludes the end. Separate entries with a comma or a semicolon. At start the emulator writes a `[GPU][DIAG] Compute skip filter` line, and then one `[GPU][DIAG] Skipping compute dispatches` line for each skipped hash. Use it only to find a faulty shader by bisection: the work of the skipped dispatches is missing. Default is off. | `DiagnosticComputeSkip.cs`, `RenderRecorder.Compute.cs` |
| `SHARPEMU_DISABLE_LLE_LIBC` | `1` | Stops the use of the guest libc module for libc exports. The emulator then uses its HLE handlers for these exports. | `DirectExecutionBackend.cs` |
| `SHARPEMU_HOLD_FIRST_FLIP_MS` | number | Stops the thread that submits the flip for this number of milliseconds on one guest flip. The range is 0 to 60000 and the default is 0 (off). `SHARPEMU_HOLD_FLIP_NUMBER` selects the flip. | `VideoOutExports.cs` |
| `SHARPEMU_HOLD_FLIP_NUMBER` | number | Selects the guest flip that `SHARPEMU_HOLD_FIRST_FLIP_MS` holds. The minimum is 1 and the default is 1 (the first flip). | `VideoOutExports.cs` |
| `SHARPEMU_IGNORE_GUEST_EXCEPTIONS` (exposed in GUI) | `1` | `sceKernelRaiseException` returns OK and does not call the installed guest exception handler. Default is off. | `KernelExceptionCompatExports.cs` |
| `SHARPEMU_IMPORT_LOOP_GUARD_SECONDS` | number | When `SHARPEMU_DISABLE_IMPORT_LOOP_GUARD=0` enables the guard, sets how long an import call pattern can repeat before a guest exit. The default is 5 seconds; 0 turns the guard off. | `DirectExecutionBackend.Imports.cs`, `DirectExecutionBackend.cs` |
| `SHARPEMU_MIN_GUEST_FPS` | `0` | After 250 ms without a flip, hold guest time while the command stream or its outstanding GPU work is producing the frame. Blocking audio waits during the hold. A flip or a lapse in production releases it. Slow scenes can play in slow motion. Set to `0` to disable frame pacing. | `GuestFramePacer.cs`, `VulkanVideoPresenter.CommandStream.cs` |
| `SHARPEMU_NET_REDIRECT` | IP address | Sends guest `connect` and `sendto` traffic to this host IP address. When unset, the emulator permits outbound guest traffic only to loopback addresses. If the value is not a valid IP address, the emulator keeps the original destination and permits the traffic. | `KernelSocketCompatExports.cs` |
| `SHARPEMU_NO_FLIP_PACING` (exposed in GUI) | `1` | Stops flip pacing. The emulator completes each flip immediately and does not wait for the display refresh time. The default is off. | `VideoOutExports.cs`, `VideoOutExports.FlipRequests.cs` |
| `SHARPEMU_OVERLAY` | `0` | Hides the performance overlay at start, even when the video options have the overlay on. All other values use the video options. | `PerfOverlay.cs`, `PerformanceOverlayState.cs` |
| `SHARPEMU_PAUSE_ON_COMPILE` | `0` | `0` turns off the guest clock hold during shader preparation. By default the process time and the monotonic clocks stand still while the GPU command stream waits for a shader program to be planned, translated or built. Guest sleeps then last until the guest time they asked for has passed, and blocking audio outputs wait. The wall clock and the TSC keep running: guest code reads the TSC without the kernel, so it follows the host on every path, and holding those native reads too is left for later. `SHARPEMU_MIN_GUEST_FPS` still holds the clock when this is `0`. `SHARPEMU_HOLD_SLEEPS_DURING_COMPILES` holds long guest sleeps on its own; a sleep that both hold returns when the later of the two releases it. | `GuestClockHold.cs` |
| `SHARPEMU_POSIX_GPU_FAULT_FAST_PATH` | `0` | Set to `0` to stop the POSIX fault bridge from offering GPU-tracked page faults to the GPU memory tracker before it builds the Win64 exception context. The fault then takes the full handler order again. | `DirectExecutionBackend.PosixSignals.cs` |
| `SHARPEMU_RETAIN_SUBMITTED_INDEX_DATA` | `0` | The default is on. The emulator keeps a copy of submitted index data until the translated draws run. Set to `0` to stop this copy. Use `0` only for a comparison test. | `AgcExports.SubmittedGeometry.cs` |
| `SHARPEMU_RETAIN_SUBMITTED_VERTEX_DATA` | `0` | The default is on. The emulator keeps a copy of submitted vertex data until the translated draws run. Set to `0` to stop this copy. Use `0` only for a comparison test. | `AgcExports.SubmittedGeometry.cs` |
| `SHARPEMU_SAVEDATA_DIR` | path | Set the root directory for save data. The default is `user/savedata` next to the executable. When this variable is set, the emulator does not move save data from the old layout. | `SaveDataStorage.cs`, `SaveDataExports.cs` |
| `SHARPEMU_STALL_WATCHDOG_SECONDS` | number (seconds) | Sets the time without import progress before the stall watchdog operates. The default is 20. The watchdog writes a snapshot and stops the process with exit code 4. It does not operate when a guest thread is ready or a known wait is in progress. `0` stops the watchdog. | `DirectExecutionBackend.cs` |
| `SHARPEMU_STRICT_RWLOCK_WRITER_PREFERENCE` | `1` | Set to `1` to make a guest thread take a free pthread rwlock as the exclusive writer. By default, the thread gets a compatibility writer record and the lock has no writer thread. | `KernelPthreadExtendedCompatExports.cs` |
| `SHARPEMU_TEMP0_DIR` | path | Set the host directory for the guest `temp0` mount. The default is `user/temp/<app name>/temp0` next to the executable. When unset, the kernel code sets this variable to the default path. | `AppContentExports.cs`, `KernelMemoryCompatExports.cs` |
| `SHARPEMU_TRACE_TITLE_SHADER_STATE` | `1` | The SPIR-V translator changes the pixel shader at address 0x0000000500781200 for diagnosis. The first float output then shows the execution state, the wave mask state, and the export state as colors. Default is off. | `Gen5SpirvTranslator.cs` |

## GnmMode (PS4 / GCN)

The environment variables documented in the other sections still apply to
GnmMode's shared CPU, memory, audio, savedata and GPU paths, with the same
defaults and platform/backend restrictions. This section adds GnmMode-specific
controls and highlights shared switches that also produce GNM diagnostics.

These switches apply to the PS4 GnmMode path. Detailed GNM logging is off by
default. Set the logging variables to exactly `1` before starting the game;
unset them or use `0` for normal play. Restart the game after changing them.
The two GNM log switches are independent: enable both for a full GNM trace.

| Variable | Value / default | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_LOG_GNM` | `1`; default off | Enables GPU target and shadow addresses, vertex-fetch linking and decode diagnostics, tessellation linking, scatter-copy details, packet traces, shader-bind memory probes, and sampled submit/flip timing. Strings and diagnostic-only counters are skipped when off. | `GnmDiagnostics.cs`; GnmMode GPU, shader, GNM driver and VideoOut code |
| `SHARPEMU_LOG_GNM_IMAGES` | `1`; default off | Enables successful GCN T# to AGC descriptor conversions, raw before/after descriptor words, extended conversion warnings, and thin-1D texture readback diagnostics. Successful conversion traces and warnings have separate limits of 192 distinct shader/descriptor layouts per process; address-only variations are omitted. With this switch off, conversion failures still produce short, deduplicated warnings. | `GnmDiagnostics.cs`, `GcnImageDescriptor.cs`, `GcnSampledImageDetiler.cs` |
| `SHARPEMU_GNM_PACKET_STUBS` | `0` keeps the exports; default on | Keeps `sceGnmIsUserPaEnabled`, `sceGnmSetVsShader`, `sceGnmSetPsShader` and `sceGnmSetCsShader` on their managed exports. By default each of these imports gets a native x86-64 stub in the guest that writes what the export writes. A null or short command buffer, a null register block, a VS modifier with bits outside `0x030003C0` and a nonzero `PGM_HI` take the export. The stubs are not installed with `SHARPEMU_LOG_GNM=1`, import logging, an import filter or the guest write watch. | `GnmGuestStubs.cs` |
| `SHARPEMU_GNM_TESSELLATION` (exposed in GUI) | `0` disables; default on | Enables translation of GCN tessellation stages. Only `0` disables it; leave unset for normal rendering. Disabling it can remove tessellated geometry. | `GnmCommandPackets.cs` |
| `SHARPEMU_GNM_TROPHY_KEY` (exposed in GUI) | 32 hexadecimal characters; unset by default | PS4 retail trophy key used with `sce_sys/npbind.dat` to decrypt ESFM metadata inside `sce_sys/trophy/trophy00.trp`. Configure it under Options → GnmMode → Trophy key. The launcher saves it in local GUI settings and passes it to the game process through this variable. Restart a running game after changing it. Trophy progress uses the existing trophy store and notifications. No key is bundled. | `GnmTrophyPackageReader.cs`, `GnmTrophyExports.cs` |
| `SHARPEMU_LOG_AJM` (shared) | `1`; default off | Also enables `[GNMMODE][AJM]` audio job and codec diagnostics. Independent of the GNM log switches. See also Log channels below. | `GnmAjmExports.cs` |
| `SHARPEMU_PROFILE_PERFORMANCE` (shared, exposed in GUI) | `1`; default off | Also enables `[PERF][GNM_IMAGES]` summaries every 5 seconds while there is image activity: normalization time, detile cache hits, hash cost, CPU/GPU detiles, GPU reuse, abandoned work, and invalidations. It also enables shared performance reports. | `GnmImageProfile.cs` |

The first successful PS4 savedata `Mount` or `Mount2` logs its ABI translation
once per process. Later successful mounts stay quiet, including with GNM logging
enabled; mount failures remain visible. Startup title/module and patch messages,
warnings and errors do not require a GNM log switch. Existing warning sampling
and limits still apply.

```powershell
$env:SHARPEMU_LOG_GNM = '1'
$env:SHARPEMU_LOG_GNM_IMAGES = '1'
```

For normal play, remove these entries from the GUI's additional environment
variables, or remove them from the launching shell:

```powershell
Remove-Item Env:SHARPEMU_LOG_GNM -ErrorAction SilentlyContinue
Remove-Item Env:SHARPEMU_LOG_GNM_IMAGES -ErrorAction SilentlyContinue
```

## GPU and Vulkan

These variables change the GPU path or the Vulkan presenter.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_AMM_COVERAGE` | `0` | `0` turns off the early buffer owners of GPU memory. By default, when the GPU memory manager (AMM) maps a range, the buffer cache creates the buffer owners of each page of the range before the work that the guest submits next, because shaders reach that memory through device addresses that they read on the GPU, before any binding names it. With `0`, the first device-address accesses of a new range read zeros and drop their stores until a device-address fault brings the page in. | `GuestBufferCache.cs` |
| `SHARPEMU_ASYNC_COMPUTE_PIPELINES` | `0` | `0` compiles a compute pipeline inline, inside the pipeline cache's lock. By default the host shader compiler runs on worker threads (half the processor count, at least two), so a long compile does not stop other queues from creating their own pipelines. | `VulkanVideoPresenter.Pipelines.cs` |
| `SHARPEMU_ASYNC_GUEST_READBACK` | `0` | `0` makes a guest thread that reads GPU-written buffer memory wait until the render thread has copied the data back. The default starts the copy on the render thread and lets the guest thread wait for it on a separate readback slot, so the render thread continues. | `GuestBufferCache.cs` |
| `SHARPEMU_CAPTURE_PIXEL_EXEC_PCS` | list (`pc:register` pairs) | At each given instruction PC, the pixel shader writes the execution flag to the given VGPR register. The value is 1.0 when the flag is set and 0.0 when it is not. `SHARPEMU_CAPTURE_PIXEL_VGPR_ADDRESS` must match the shader address. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_CAPTURE_PIXEL_IMAGE_ADDRESS` | hex address | Selects the pixel shader for the image capture by its program address. The default is no capture. Use it with `SHARPEMU_CAPTURE_PIXEL_IMAGE_PC`. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_CAPTURE_PIXEL_IMAGE_PC` | number (instruction PC) | Sets the image instruction whose result the SPIR-V translator copies to four VGPR registers. `SHARPEMU_CAPTURE_PIXEL_IMAGE_ADDRESS` must match the shader address. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_CAPTURE_PIXEL_IMAGE_VGPR_BASE` | number (0 to 252) | Sets the first VGPR register that receives the captured image components. The default is 248. Values above 252 use the default. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_CAPTURE_PIXEL_VGPR_ADDRESS` | hex address | Selects the pixel shader for the VGPR capture, execution capture and path marker functions by its program address. The default is no capture. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_CAPTURE_PIXEL_VGPR_DEST_BASE` | number (0 to 252) | Sets the first destination VGPR register for `SHARPEMU_CAPTURE_PIXEL_VGPR_SOURCES`. The default is 248. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_CAPTURE_PIXEL_VGPR_IGNORE_EXEC` | `1` | Makes the VGPR capture copies occur without the execution flag guard. The default applies the guard. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_CAPTURE_PIXEL_VGPR_PC` | number (instruction PC) | Sets the instruction PC at which the translator copies the source VGPR registers. `SHARPEMU_CAPTURE_PIXEL_VGPR_ADDRESS` must match the shader address. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_CAPTURE_PIXEL_VGPR_POINTS` | list (`pc:source:destination` triples) | At each given instruction PC, the pixel shader copies the source VGPR register to the destination register. Register numbers must be less than 256. `SHARPEMU_CAPTURE_PIXEL_VGPR_ADDRESS` must match the shader address. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_CAPTURE_PIXEL_VGPR_SOURCES` | list (one to four register numbers) | Gives the source VGPR registers that the translator copies at `SHARPEMU_CAPTURE_PIXEL_VGPR_PC`. The copies go to the registers that start at the destination base. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_DETILE` | `1` or `0` | Controls the detile step for tiled surfaces. The default detiles only the trusted swizzle modes. `1` also detiles the approximate modes and `0` uploads all surfaces as raw data. | `GnmTiling.cs` |
| `SHARPEMU_DISABLE_FILL_CLEAR` | `1` | Stops the adaptation that treats a transparent premultiplied fill draw as a target overwrite. The default keeps the adaptation on. | `ShaderPipelineCache.Adaptations.cs` |
| `SHARPEMU_ENABLE_CHUNKED_DRAWS` | `1` | The Vulkan presenter reads the value into a field. No code uses the field, so the variable has no effect. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_FORCE_ATTRIBUTE_FRAGMENT` | number (attribute location) | The Vulkan presenter reads the number into a field. No code uses the field, so the variable has no effect. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_FORCE_DEFAULT_RASTER_STATE` | `1` | The Vulkan presenter reads the value into a field. No code uses the field, so the variable has no effect. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_FORCE_FULLSCREEN_PIPELINE` | `1` | The Vulkan presenter reads the value into a field. No code uses the field, so the variable has no effect. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_FORCE_FULLSCREEN_VERTEX` | `1` | The Vulkan presenter reads the value into a field. No code uses the field, so the variable has no effect. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_FORCE_PACKED_EXPORT_ONE` | `1` | The SPIR-V translator replaces each packed half-float export component with the constant 1.0. This applies to all shaders. Default is off. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_FORCE_PACKED_EXPORT_STORE_ONE` | `1` | The SPIR-V translator writes (1.0, 1.0) to the packed half-float pair before the export reads it. This applies only to the pixel shader at guest address 0x0000000500781200. Default is off. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_FORCE_PACKED_STORE_EXEC_VALUES` | `1` | Each packed half-float store writes 1.0 when the EXEC mask is active and 0.5 when it is not. This shows the EXEC state as a color. This applies only to the pixel shader at guest address 0x0000000500781200. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_FORCE_PIXEL_EXPORT_ADDRESS` | hex address | Sets the shader address filter for the pixel export debug overrides. The value is a hex address, and the `0x` prefix is optional. When unset, the overrides apply to all pixel shaders. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_FORCE_PIXEL_EXPORT_PACK_VGPR_BASE` | number | Float pixel outputs read four vector registers that start at this base plus four times the export target. The translator packs the values to half-float and unpacks them again. The address filters select the shaders. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_FORCE_PIXEL_EXPORT_VGPR_ADDRESS` | hex address | Sets the shader address filter for the two VGPR base overrides. The `0x` prefix is optional. When unset, the filter from `SHARPEMU_FORCE_PIXEL_EXPORT_ADDRESS` applies. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_FORCE_PIXEL_EXPORT_VGPR_BASE` | number | Float pixel outputs read four vector registers that start at this base plus four times the export target. These values replace the decoded export sources. The address filters select the shaders. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_FORCE_PIXEL_MAGENTA` | `1` | Each selected pixel shader export writes opaque magenta. The control flow, EXEC mask, geometry and raster state stay the same. Use `SHARPEMU_FORCE_PIXEL_EXPORT_ADDRESS` to select one shader. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_FORCE_SOLID_FRAGMENT` | `1` | The Vulkan presenter reads the value into a field. No code uses the field, so the variable has no effect at this time. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_FORCE_TITLE_COMPARE_4D4` | `1` | The compare instruction at shader PC 0x4D4 always gives the result true. This applies only to the shader at guest address 0x0000000500781200. Default is off. | `Gen5SpirvTranslator.Alu.cs` |
| `SHARPEMU_FORCE_TITLE_COMPARE_540` | `1` | The compare instruction at shader PC 0x540 always gives the result true. This applies only to the shader at guest address 0x0000000500781200. Default is off. | `Gen5SpirvTranslator.Alu.cs` |
| `SHARPEMU_FORCE_TITLE_DEFAULT_RASTER_STATE` | `1` | The Vulkan presenter reads the value into a field. No code uses the field, so the variable has no effect at this time. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_FORCE_TITLE_EARLY_COLOR` | `1` | The pixel shader at guest address 0x0000000500781200 writes a constant to its first output and returns at once. A float output gets opaque magenta. An integer output gets zero. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_FORCE_TITLE_EXPORT_EXEC` | `1` | The translator sets the EXEC mask to true and writes 1 to 64-bit register 126 before each pixel export store. This applies only to the pixel shader at guest address 0x0000000500781200. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_FORCE_TITLE_FULLSCREEN_VERTEX` | `1` | The Vulkan presenter reads the value into a field. No code uses the field, so the variable has no effect at this time. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_FORCE_TITLE_SINGLE_MRT` | `1` | The translator declares only the first pixel output for the pixel shader at guest address 0x0000000500781200. It does not declare the other render target outputs. Default is off. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_FORCE_TITLE_SOLID_FRAGMENT` | `1` | The Vulkan presenter reads the value into a field. No code uses the field, so the variable has no effect at this time. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_FORCE_TITLE_VERTEX_OUTPUTS_ONE` | `1` | Vertex export targets 32 to 35 write the vector (1, 1, 1, 1). This applies only to the vertex shader at guest address 0x0000000500780000. Default is off. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_GPU_WAIT_SPIN_US` | number (microseconds) | Sets how long a wait for GPU work polls before it blocks. A short poll saves the wake-up delay when the GPU finishes soon. `0` blocks at once. The default is 150. | `GpuWaitSpin.cs` |
| `SHARPEMU_GRAPHICS_PIPELINE_LIBRARY` | `0` | `0` builds every graphics pipeline whole, with one descriptor set. By default, on a device that links `VK_EXT_graphics_pipeline_library` parts fast, the vertex input, vertex stage, pixel stage and color outputs compile once as separate parts and each pipeline links them: the vertex set is pushed, the bindless heap is set 1 and the pixel set comes from a descriptor pool. Render workers take pixel sets from their own pools, which return when the slice's submission completes. Enabling the extension changes the device, so the driver may compile every pipeline again after a change. | `VulkanVideoPresenter.PipelineLibraries.cs`, `VulkanVideoPresenter.Device.Setup.cs` |
| `SHARPEMU_GRAPHICS_SUBGROUPS` | `0` or `1` | Set `1` to use native Vulkan subgroup operations in graphics shaders. Set `0` to use the fallback path. When unset, the presenter uses them only if the subgroup size is 32 and the vertex and fragment stages support subgroups. | `VulkanVideoPresenter.cs`, `VulkanVideoPresenter.Device.Setup.cs` |
| `SHARPEMU_HEAP_RECORD_TABLE_IMAGES` | `0` | On a host with a bindless heap, a materialization binding at least 64 images triggers a replan. The program keeps the new plan if it gains heap records. Set to `0` to disable the size trigger. | `ShaderProgramCache.cs` |
| `SHARPEMU_IMAGE_LOOKUP_MEMO` | `0` | `0` turns off the image lookup memo. The default keeps the result of each image lookup that found an image with the same backing, and gives it again for the same request until an image is registered or removed. | `GuestImageCache.Lookup.cs` |
| `SHARPEMU_OCCLUSION_GPU_DUMPS` | `0` | `0` turns off GPU copies of pending occlusion results. By default, later GPU buffer reads receive these results without waiting for CPU publication. Guest memory publication remains ordered in both modes. | `VulkanVideoPresenter.Occlusion.cs`, `VulkanOcclusionQueries.GpuResults.cs` |
| `SHARPEMU_MARK_PIXEL_PCS` | list of `pc:register` pairs | Makes the SPIR-V pixel shader write the float value 1.0 to a shader register when execution reaches the given instruction PC. Use decimal numbers, a register below 256, and a comma between pairs. It has an effect only for the shader address in `SHARPEMU_CAPTURE_PIXEL_VGPR_ADDRESS`. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_MAX_GUEST_WORK_PER_RENDER` | number | Sets the maximum number of guest command stream slices that the Vulkan presenter runs in one render pass. The default is 1024. The value must be more than 0. | `VulkanVideoPresenter.cs`, `VulkanVideoPresenter.CommandStream.cs` |
| `SHARPEMU_READBACK_LINEAR_IMAGES` | `0` | `0` turns off the readback of linear images. By default, a linear storage image or color target that the GPU writes is copied back to guest memory when its work completes, so a CPU thread that waits for a GPU-filled image, such as an occlusion buffer whose sentinel it wrote, continues. Images of up to 256 bytes are eligible on every GPU write so the guest can read results such as exposure values without writing to the image first. Larger images remain eligible through the frame after their first GPU write or a CPU store. GnmMode targets must use the guest's linear layout for readback. The log names the first 16 images read back (`linear image readback`). | `VulkanVideoPresenter.Scheduler.cs`, `GuestImageCache.Tracking.cs`, `HostLayoutTargets.cs` |
| `SHARPEMU_RENDERDOC_CAPTURE_TIMEOUT_SECONDS` | number (seconds) | Set the maximum time for a RenderDoc frame capture. The emulator discards a capture that does not end in this time. The range is 1 to 120. The default is 15. | `RenderDocCapture.cs` |
| `SHARPEMU_RENDERDOC_DLL` | path | Set the path of the RenderDoc library file. The emulator tries this path first. When unset or when the load fails, it searches the default library name and the known install paths. | `RenderDocCapture.cs` |
| `SHARPEMU_RENDERDOC_WAIT` | number (seconds) or `enter` | Set to make the emulator wait before it starts Vulkan, so that you can attach RenderDoc. `enter` waits until you press Enter. A number waits that many seconds, from 1 to 300. Other text waits 15 seconds. | `VulkanVideoPresenter.Device.Setup.cs` |
| `SHARPEMU_RENDER_WORK_BUDGET_MS` | number (milliseconds) | Set the maximum time that one render call uses for queued guest work in the Vulkan presenter. Work that remains stays in the queue for the next frame. `0` removes the limit. The default is 0. | `VulkanVideoPresenter.cs`, `VulkanVideoPresenter.RenderLoop.cs` |
| `SHARPEMU_RESOURCE_PREFETCH` | `0` | `0` makes the shader resource materialization read each guest word one at a time. The default reads adjacent words of descriptors and the flattened resource table in one read of resident guest memory. A range that the GPU may still own is read word by word as before. | `ShaderProgramCache.cs`, `RawReadPrefetch.cs` |
| `SHARPEMU_SHADER_ANALYSIS_CACHE_PATH` | path or `0` | Sets the directory of the shader-analysis cache, which keeps the scalar value graph of each analysed shader as a `.graph` file so a later launch can skip the analysis. The default is `SharpEmu/shader-analysis` in the local application data folder (`%LOCALAPPDATA%` on Windows, `~/.local/share` on Linux). `0` turns the cache off. The cache removes its oldest files when it grows over 256 MiB. **Clear** next to **Compiled shader files** in Options deletes its `.graph` files. | `ScalarGraphDiskCache.cs` |
| `SHARPEMU_SHADER_MAX_STEPS` | number | Set the maximum number of dispatcher loop steps in each translated shader invocation. The limit makes sure that an incorrect loop stops. `0` removes the limit. The default is 100000. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_SHADER_PREWARM` (exposed in GUI) | `0` | `0` turns off the shader prewarm list. By default, each compute program that a game compiles is added at once to `shader-prewarm.bin` in `user/pipeline_cache/<title id>/`, so a stopped game keeps the list. At the next launch after a change of the shader translator or of the GPU driver, background threads translate the listed programs again and create their pipelines, so that the driver compiles them before the game asks for them. The `shader-prewarm.stamp` file names the build and driver that last did this; with the same build and driver, the launch does no prewarm work. The log shows `Shader prewarm done` and `Shader prewarm hits`. On Windows it replaces the cache file by default; on Linux it works beside the cache file. It has no effect with the per-shader cache files of `SHARPEMU_VK_PIPELINE_CACHE_SHARDS`. | `VulkanVideoPresenter.ShaderPrewarm.cs`, `ShaderPrewarmList.cs`, `ShaderProgramCache.cs` |
| `SHARPEMU_SKIP_ALL_COMPUTE` | `1` | The Vulkan presenter reads the value `1` into a field, but no code uses that field, so it has no effect. The default is off. | `VulkanVideoPresenter.cs` |
| `SHARPEMU_SKIP_TALL_COMPUTE_Z` | number | Effect not clear from the code. The Vulkan presenter reads the number into a field for a minimum Z group count. No code uses that field. The default is 0. | `VulkanVideoPresenter.cs` |
| `SHARPEMU_SRT_NATIVE` | `0` | `0` turns off the compiled shader resource (SRT) evaluator. By default, the resource plan of each shader is compiled once to .NET code (`DynamicMethod`) on a low-priority background thread named `SRT compiler`; until it is ready, the plan is evaluated by the interpreter, so the first use of a new shader does not wait for the compilation. With `0`, every plan always uses the interpreter. The compiled path is also off when the runtime does not support dynamic code, for example in a Native AOT build. | `CompiledResourceEvaluator.cs`, `ShaderResourcePlan.cs`, `RuntimeValueEvaluator.cs` |
| `SHARPEMU_SUSPEND_POINTS_IN_FLIGHT` | `0` | `0` makes `sceAgcSuspendPoint` wait until the frame boundary it queued is processed. The default lets one boundary wait behind the graphics commands, so the guest CPU can run one frame ahead. A wait that follows its own queue's store to the same label still sees that value when the title rewrites the label for the next frame (Dead Cells). | `CommandStreamQueue.cs`, `GpuCommandInterpreter.cs` |
| `SHARPEMU_VK_DEBUG_LABELS` | `1` | Turns on Vulkan object names and command labels for capture tools. `SHARPEMU_VK_VALIDATION=1` also turns them on. Default is off because the labels add overhead to each draw. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_VK_DEVICE` | text (part of a device name) | Selects the Vulkan device whose name contains this text. The comparison ignores case. When unset, the presenter gives a score to each device and prefers a discrete GPU. | `VulkanVideoPresenter.Device.Setup.cs`, `VulkanVideoPresenter.cs` |
| `SHARPEMU_VK_PIPELINE_CACHE_PATH` | path | Sets the path of the Vulkan pipeline cache file. The path can contain environment variables. Default is `user/pipeline_cache/<title id>/` below the user data root. The shader prewarm list goes to the same directory. With the per-shader cache, the files go to a `.shards` directory next to this path. | `VulkanVideoPresenter.Device.Setup.cs`, `VulkanPipelineCacheStorage.cs` |
| `SHARPEMU_VK_PIPELINE_CACHE` (exposed in GUI) | `0`, `1` or `file` | Selects the Vulkan pipeline cache file, which keeps the driver's compiled pipelines. `1` or `file` saves and loads one cache file. `0` keeps the cache in memory only on every system. The default is memory only on Windows: the GPU driver keeps its own shader cache on disk, and the shader prewarm list (`SHARPEMU_SHADER_PREWARM`) rebuilds it after an update. Linux keeps a cache file by default. | `VulkanVideoPresenter.Device.Setup.cs` |
| `SHARPEMU_VK_PIPELINE_CACHE_SHARDS` | `1` or `0` | `1` keeps one Vulkan pipeline cache file for each compute shader and for each vertex and pixel shader pair, in `vulkan-pipeline-cache.bin.shards`, also on Windows. `0` keeps the whole cache in one file. The default is `0`: NVIDIA adds about 2 MB of driver data to every cache file, so a file for each shader uses much more disk. A shard file loads when its pipeline is first created, and a save writes only the files that got new pipelines. The shard mode removes the old single file when `SHARPEMU_VK_PIPELINE_CACHE_PATH` is not set. A cache file that grows over 256 MiB is emptied, so the next launch starts it again. | `VulkanVideoPresenter.Device.Setup.cs`, `VulkanVideoPresenter.PipelineCacheShards.cs` |
| `SHARPEMU_VK_PIPELINE_CACHE_LEGACY_SHARDS` | `1` | `1` names the per-shader cache files by the guest shader hash. The default names them by a hash of the translated SPIR-V, so a translator change does not load records that no longer match. | `VulkanVideoPresenter.PipelineCacheShards.cs` |

## Audio and video

These variables apply to audio output and video playback.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_ALSA_DEVICE` | text (ALSA device name) | Sets the ALSA playback device on Linux. The default is `default`. | `PosixAlsaAudioStream.cs` |
| `SHARPEMU_AUDIO_LATENCY_MS` (exposed in GUI) | number (milliseconds) | Sets the target depth of the SDL audio queue, which is the playback latency. The default is 60. Values of zero or less use the default. | `SdlHostAudio.cs` |
| `SHARPEMU_BINK_MODE` (exposed in GUI) | text (`native`, `ffmpeg`, `dummy`, `skip`, `guest`) | Selects how the emulator handles Bink movies. `guest` is the default, including for unknown values. `native` or `ffmpeg` decodes on the host. `dummy` shows a placeholder frame; `skip` skips the movie. Runtime startup logs `BINK VIDEO PLAYBACK MODE: HOST`, `GUEST`, `SKIP`, or `DUMMY`. This reports the selected mode, not decoder success. | `HostMovieBridge.cs`, `SharpEmuRuntime.cs` |
| `SHARPEMU_LOG_MOVIE_SYNC` | `1` | Records the difference between the movie clock and the guest audio position during movie playback. The emulator reads the value one time at start. | `MediaFramePlayback.cs` |
| `SHARPEMU_MOVIE_CLOCK` (exposed in GUI) | `wall` | Sets the time base for host-decoded movie playback. By default, playback follows the guest audio clock and uses the wall clock when no guest audio flows. `wall` makes playback always use the wall clock. | `MediaFramePlayback.cs` |
| `SHARPEMU_TRACE_AVPLAYER_IMAGES` | `1` | Traces video buffer addresses, the first 16 frame payload summaries per process, and stop, close, and end-of-stream transitions. Transition lines include the video timestamp and playback clock. It also enables video buffer range checks for image traces. The default is off. | `AvPlayerExports.cs` |

## Input

These variables apply to the controller and input libraries.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_AUTO_CROSS` | list (seconds, for example `40,52,64`) | Presses the Cross button for 0.4 seconds at each time in the list. The times are seconds from process start. The default is no automatic press. | `PadExports.cs` |
| `SHARPEMU_BTHID_CB_FAIL` | text (`nf` or `ni`) | Makes `sceBluetoothHidRegisterCallback` return an error. `nf` returns NOT_FOUND and `ni` returns NOT_IMPLEMENTED. The default returns the usual result. | `BluetoothHidExports.cs` |
| `SHARPEMU_BTHID_EVENT_CODE` | number (decimal or `0x` hex) | Sets the event code of the synthetic Bluetooth HID callback event. The default is 0. It has an effect only with `SHARPEMU_BTHID_FIRE_CALLBACK=1`. | `BluetoothHidExports.cs` |
| `SHARPEMU_BTHID_EVENT_SIZE` | number (bytes, decimal or `0x` hex) | Sets the size of the zeroed event structure for the synthetic Bluetooth HID callback. The default is 256. It has an effect only with `SHARPEMU_BTHID_FIRE_CALLBACK=1`. | `BluetoothHidExports.cs` |
| `SHARPEMU_BTHID_FIRE_CALLBACK` | `1` | Calls the registered Bluetooth HID guest callback one time with a zeroed event structure. The call occurs at the first `sceBluetoothHidRegisterDevice`. The default is off. | `BluetoothHidExports.cs` |
| `SHARPEMU_IME_AUTOFILL` | `1` | Skips the on-screen keyboard of `sceImeDialogInit` and fills the game's text buffer at once with its existing text, or with `SHARPEMU_DEFAULT_PROFILE` (default `Sharp`) when it is empty. The default opens the keyboard. | `ImeDialogExports.cs` |

## Memory and CPU

These variables apply to guest memory and guest code execution.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_AGC_PACKET_STUBS` | `0` | Keeps the sceAgc command builders on their managed exports. By default each of these imports gets a native x86-64 stub in the guest: the register, index, draw and dispatch packet builders, `sceAgcCbSetShRegistersDirect`, `sceAgcCbSetShRegisterRangeDirect`, the register-indirect patchers, `sceAgcGetDataPacketPayloadAddress` and `sceAgcCreatePrimState`. A stub writes what the export writes and jumps to the export for every case it does not cover, including a command buffer without room. The emulator does not install the stubs while import logging, an import filter, AGC tracing or the guest write watch is active. | `AgcExports.PacketStubs.cs`, `DirectExecutionBackend.AgcStubs.cs`, `DirectExecutionBackend.AgcStateStubs.cs`, `DirectExecutionBackend.GuestStubs.cs` |
| `SHARPEMU_AGC_PATCH_STUBS` | `0` | Keeps only the register-indirect patchers (`sceAgcSet{Cx,Sh,Uc}RegIndirectPatch*`) on their managed exports. `SHARPEMU_AGC_PACKET_STUBS=0` turns them off too. | `AgcExports.PacketStubs.cs` |
| `SHARPEMU_DISABLE_GUEST_ALLOCATOR_HOLE_RECOVERY` | `1` | Stops the Windows fault recovery for a guest allocator that reads an empty pool node. The default recovers the fault and continues at the allocator fallback code. | `DirectExecutionBackend.Exceptions.cs` |
| `SHARPEMU_DISABLE_MITIGATION_RELAUNCH` | `1` | Stops the Windows relaunch of the emulator as a child process with Control Flow Guard and CET shadow stacks off. The default starts the child process. | `Program.cs`, `SelfLoader.cs` |
| `SHARPEMU_DISABLE_NATIVE_GUEST_WORKERS` | `1` | Stops the use of native worker threads for guest thread execution on Windows. The default uses the native workers. | `DirectExecutionBackend.NativeWorker.cs` |
| `SHARPEMU_DISABLE_POSIX_SIGNALS` | `1` | Does not install the POSIX signal handlers on Linux. The emulator then cannot recover guest faults. | `DirectExecutionBackend.PosixSignals.cs` |
| `SHARPEMU_DISABLE_RAW_HANDLER` | `1` | Does not install the raw vectored exception handler on Windows. On POSIX hosts it stops the raw sentinel recovery. The default keeps the two functions on. | `DirectExecutionBackend.Exceptions.cs`, `DirectExecutionBackend.PosixSignals.cs` |
| `SHARPEMU_HLE_FAST_MEMCPY` | `0` | Keeps `memcpy`, `memmove` and `memset` on their managed exports. By default native stubs in the guest copy and fill guest memory. A copy whose destination starts inside its source, a copy of 2 GiB or more, a fill larger than 1 MiB and an address below 0x10000 or above the user range take the export. | `DirectExecutionBackend.MemoryStubs.cs` |
| `SHARPEMU_HLE_FAST_MUTEX` | `0` | Keeps `scePthreadMutexLock`, `scePthreadMutexUnlock`, `pthread_mutex_lock` and `pthread_mutex_unlock` on their managed exports. By default on Windows x64, native stubs take a free mutex and release a single-level hold. The owner and recursion words are in the guest mutex object, and a waiters bit in the owner word sends every contended, recursive or queued case to the export. The log shows `Native mutex stubs enabled: TLS slot N` at start. The emulator does not install the stubs with pthread tracing or the mutex hand-off profile. | `DirectExecutionBackend.MutexStubs.cs`, `KernelPthreadCompatExports.cs` |
| `SHARPEMU_HLE_FAST_PATH` | `0` | Keeps `scePthreadSelf`, `pthread_self`, `scePthreadGetspecific`, `pthread_getspecific`, `scePthreadGetthreadid`, `pthread_getthreadid_np`, `gettimeofday`, `clock_gettime`, `sceKernelClockGettime`, `sched_yield`, `pthread_yield`, `scePthreadYield`, `pthread_once`, `scePthreadOnce`, `_Getpctype`, `strchr` and `wcschr` on their managed exports. By default native stubs in the guest answer them. The thread stubs run on Windows x64 and read the calling thread's fast-path block; a host thread without a bound guest thread, a key of 1024 or more and a thread without a value table take the export. The thread id stub answers after the export has answered once for the calling thread. `gettimeofday` runs on Windows x64, reads `GetSystemTimePreciseAsFileTime` and writes a zero time zone as the export does. The clock stubs run on Windows x64: clock 0 reads `GetSystemTimePreciseAsFileTime`, the monotonic clocks read `QueryPerformanceCounter` less the time the guest clock was held; the process time clock (15), a held clock and a hold that begins or ends during the read take the export. The yield stubs call `SwitchToThread` and then `Sleep(0)` when no other thread ran, as the export does. The once stubs return at once for a once control already marked done and take the export otherwise. An address below 0x10000 or above the user range takes the export. `strchr` and `wcschr` stop after 1 MiB of bytes or 1M wide characters as the exports do. The log shows `Native pthread_self and pthread_getspecific stubs enabled: TLS slot N` at start. The emulator does not install the thread stubs with pthread tracing. | `DirectExecutionBackend.FastPathStubs.cs`, `DirectExecutionBackend.MutexStubs.cs` |
| `SHARPEMU_HOST_WORKER_PRIORITY` | `0` | `0` leaves the emulator's render, resolve, GPU priority and staging copy worker threads at normal priority without an affinity mask. The default raises them above normal priority and keeps them off the render core when the render core reservation is active, so spinning guest threads do not delay them. | `HostLaneReservation.cs` |
| `SHARPEMU_IGNORE_INT41` | `0` or `false` | The fault handler skips guest `int 0x41` instructions and continues at the next instruction by default. Set `0` or `false` to stop this recovery. The emulator shows a warning for the first 16 traps and then for each 65536th trap. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Exceptions.cs` |
| `SHARPEMU_IGNORE_STACK_CHK` | `1` | Recovers from a guest stack-protector failure call (NID `Ou3iL1abvng`) when a UD2 instruction follows the call. The emulator sets the return address to the function epilogue 20 bytes before. It does this only when the code bytes match the known pattern. | `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LAZY_RESERVE_PRIME_MB` | number | Sets the number of megabytes that the emulator commits at the start of each reserve-only memory region. The default is 64 and the maximum is 4096. The value 0 turns the initial commit off. | `PhysicalVirtualMemory.cs` |
| `SHARPEMU_NATIVE_WORKER_MAX_CONCURRENT` | number | Sets the maximum number of native guest worker runs that execute at the same time. The default is 2. The emulator limits the value to the range 1 to 64. | `DirectExecutionBackend.NativeWorker.cs`, `DirectExecutionBackend.cs` |
| `SHARPEMU_GUEST_AFFINITY` | `1` | Applies the guest thread affinity to the host threads. The default leaves host threads unpinned, because pinning let spinning guest workers starve the render thread. | `DirectExecutionBackend.cs` |
| `SHARPEMU_GUEST_TSC` | `0` | Gives the guest the host time stamp counter rate. By default the guest reads a counter at the console rate of 1594023850 Hz: `sceKernelReadTsc` and `sceKernelGetTscFrequency` use it, and the loader rewrites guest `RDTSC` and `RDTSCP` instructions to scale the host counter. Titles that convert TSC ticks with a compiled-in console frequency run too fast without it. The log shows `Guest TSC: ...` at start and the `RDTSC/RDTSCP guest TSC rewrite` count for each module. The guest TSC needs a host with BMI2 and an RDTSC host counter; otherwise the guest reads the host counter. | `KernelRuntimeCompatExports.cs`, `RdtscRewrite.cs`, `GuestRedZonePatcher.cs`, `DirectExecutionBackend.cs` |
| `SHARPEMU_RENDER_CORE` | `0` | `0` turns off the render core reservation. On Windows hosts with 8 to 64 logical processors, the default gives the render thread the last physical core of the fastest efficiency class with a high priority, and keeps guest threads off that core. | `HostLaneReservation.cs`, `VulkanVideoPresenter.Present.cs`, `DirectExecutionBackend.cs` |
| `SHARPEMU_RESERVED_HOST_LANES` | number | Set the number of host logical processors that guest thread affinity does not use. The emulator keeps these processors for its own threads. The default is three eighths of the processor count, with a minimum of 2. It has an effect only with `SHARPEMU_GUEST_AFFINITY=1`. | `DirectExecutionBackend.cs` |
| `SHARPEMU_TSC_FREQ_HZ` | number (Hz, minimum 1000000) | Sets the frequency of the host counter. The guest TSC scales the host counter from this frequency; with `SHARPEMU_GUEST_TSC=0` the kernel library reports it to the guest. When unset, the emulator uses the calibrated RDTSC frequency, then the CPUID frequency, then the host stopwatch frequency. | `KernelRuntimeCompatExports.cs` |
| `SHARPEMU_WATCH_BULK_DEST_HI` | hex number | Limits the `SHARPEMU_WATCH_BULK_TORN` scan to writes whose upper 32 address bits equal this value. When unset, the scan uses the direct-memory address band. | `GuestWriteWatch.cs` |
| `SHARPEMU_WATCH_BULK_TORN` | `1` | Examines each aligned 8-byte value in managed bulk writes to guest memory. It reports torn values and shifted pointer values with a stack trace. It writes a maximum of 64 reports for each kind. | `GuestWriteWatch.cs` |
| `SHARPEMU_WATCH_POOL_HEADER` | `1` | Monitors the header slot at offset 0x40 of each pool mapping with size 0x10000 and protection 0xF2. It reports each managed write to a monitored slot with a stack trace. It monitors a maximum of 64 slots. | `GuestWriteWatch.cs` |
| `SHARPEMU_WATCH_VALUE1` | `1` | Reports managed writes of 1 to 8 bytes that have the value 1 and go to the direct-memory address band. Each report has a stack trace. It writes a maximum of 128 reports. | `GuestWriteWatch.cs` |
| `SHARPEMU_WATCH_VALUE_PATTERN` | `1` | Reports each managed 8-byte write whose low half is 1 and whose high half is between 1 and 0xFFFF. Each report has a stack trace. | `GuestWriteWatch.cs` |
| `SHARPEMU_WATCH_WRITE` | hex address | Monitors the 8 bytes at this guest address. It reports each managed write that touches these bytes with the address, the length, the first value, and a stack trace. Default is off. | `GuestWriteWatch.cs` |

## Loader

These variables apply to the program loader and the module system.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_AMPR_INDEX_CACHE` | path (directory) | Sets the directory for the AMPR file index cache. The default is `SharpEmu/ampr-index` in the local application data folder. | `AmprFileRegistry.cs` |
| `SHARPEMU_AMPR_REINDEX` | `1` | Ignores the AMPR index cache on disk and scans the application file tree again. Use it after manual changes to the application files. | `AmprFileRegistry.cs` |
| `SHARPEMU_APP0_DIR` | path (directory) | Sets the host directory for the guest `/app0` mount. The default is the directory of the loaded executable. The directory name also identifies the per-application data folders. | `SharpEmuRuntime.cs`, `KernelMemoryCompatExports.cs`, `AppContentExports.cs` |
| `SHARPEMU_DEVLOG_APP_DIR` | path (directory) | Sets the host directory for the guest devlog application path. The default is `user/game_logs/<title id>/devlog/app` below the emulator directory. | `KernelMemoryCompatExports.cs` |
| `SHARPEMU_DISABLE_RED_ZONE_PATCH` | `1` | Stops the load-time patch that protects the guest stack red zone on Windows. The default applies the patch. On Linux, the loader does not apply this patch. | `GuestRedZonePatcher.cs` |
| `SHARPEMU_DOWNLOAD0_DIR` | path (directory) | Sets the host directory for the guest `/download0` mount. The default is a `download0` folder in the per-application writable directory. The emulator sets the variable to the default when it is not set. | `KernelMemoryCompatExports.cs` |
| `SHARPEMU_GUEST_ARGS` | text | Adds arguments to the guest process entry frame after the image name. White space divides the arguments. The emulator uses only the first two. | `CpuDispatcher.cs` |
| `SHARPEMU_GUEST_ENV_<NAME>` | text | Adds `<NAME>=<value>` to the guest `environ` array, which `getenv` reads in a guest libc module. Each host variable with this prefix adds one entry, sorted by name. Without such variables, `environ` is an empty list. | `HleDataSymbols.cs` |
| `SHARPEMU_HOSTAPP_DIR` | path | Sets the host directory for the guest `/hostapp` mount. The default is `user/game_logs/<title id>/hostapp` below the emulator directory. The emulator makes the directory if it is absent. | `KernelMemoryCompatExports.cs`, `KernelGameLogPathTests.cs` |
| `SHARPEMU_LLE_LIBC_ALL` | `1` | Sends all libc imports to the guest libc module and not to the HLE handlers. `SHARPEMU_DISABLE_LLE_LIBC=1` and `SHARPEMU_LLE_LIBC_SAFE_ONLY=off` have priority. Default is off. The emulator does the same without this variable when the main image needs `libSceLibcInternal` but not `libc` and the application ships `libSceLibcInternal.prx` (a homebrew built with the payload SDK); the log then has a `libSceLibcInternal.prx serves the libc imports` line. | `DirectExecutionBackend.cs`, `SharpEmuRuntime.cs` |
| `SHARPEMU_LLE_LIBC_SAFE_ONLY` | `1`, `0`, `off`, `false` or `none` | Controls which libc imports use the guest libc module. Unset or `1` uses guest code only for exports on the safe list. `0` uses guest code for all libc exports, and `off`, `false` or `none` uses HLE for all of them. | `DirectExecutionBackend.cs` |
| `SHARPEMU_PRELOAD_ALL_SCE_MODULES` | `1` | Set to `1` to preload all system modules. When unset, the runtime does not preload the modules in its internal skip list. | `SharpEmuRuntime.cs` |

## Debugger

These variables apply to the debug server.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_SENTINEL_PROBE` | `1` | Set to `1` to call the native entry stub with the unresolved sentinel address 0xFFFE before the guest entry. The emulator writes a log line before and after the call. The default is off. | `DirectExecutionBackend.cs`, `Gen5NativeReturnSmokeTests.cs` |

## Log channels

Each variable adds one group of messages to the log. The default is off.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_LOG_ACM` | `1` | Writes `acm.` trace lines from the Acm library handlers to stderr. Default is off. | `AcmExports.cs` |
| `SHARPEMU_LOG_AGC_SHADER` | `1` | Writes only the AGC shader trace lines and the Vulkan shader trace lines. `SHARPEMU_LOG_AGC=1` also turns this on. Default is off. | `AgcExports.cs`, `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_LOG_AGC` | `1` | Starts the full AGC trace: command submissions, shader creation, draws and dispatches. It also turns on the AGC shader trace and the Vulkan shader trace. Default is off. | `AgcExports.cs`, `RenderExecutor.Trace.cs`, `AgcExports.ShaderState.cs` |
| `SHARPEMU_TRACE_MESH` | `1` | Traces geometry draw selection, mesh setup, resources, transfers, and queue submission. Output and history are bounded. Default is off. See [Mesh draw tracing](mesh-draw-tracing.md). | `MeshDrawTrace.cs` |
| `SHARPEMU_LOG_AJM` | `1` | Writes `ajm.` trace lines to stderr: context initialization, codec registration, split buffer descriptors and ATRAC9 decode state. Default is off. | `AjmExports.cs`, `Atrac9DecodeState.cs` |
| `SHARPEMU_LOG_ALLOC_IMPORTS` | `1` | Writes more trace lines for `sceKernelGetGPI` (the returned mask) and for the PRT aperture set call (the raw register values). Default is off. | `KernelRuntimeCompatExports.cs` |
| `SHARPEMU_LOG_ALL_IMPORTS` | `1` | Writes a debug line for each import stub during setup. The lines show if the import uses a direct bridge, a trampoline, HLE or a runtime symbol. Default is off. | `DirectExecutionBackend.cs` |
| `SHARPEMU_LOG_AMPR_READS` | `1` | Writes only the AMPR file read trace lines and the pak directory tracker lines. `SHARPEMU_LOG_AMPR=1` also turns this on. Default is off. | `AmprExports.cs`, `PakDirectoryTracker.cs` |
| `SHARPEMU_LOG_AMPR` | `1` | Writes trace lines for AMPR command buffers, APR submissions and waits, and the pak directory tracker. It also turns on the AMPR read trace. Default is off. | `AmprExports.cs`, `KernelAprCompatExports.cs`, `PakDirectoryTracker.cs` |
| `SHARPEMU_LOG_APP_CONTENT` | `1` | Writes an `app_content` trace line to stderr for each AppContent call. The default is off. | `AppContentExports.cs` |
| `SHARPEMU_LOG_AUDIO_OUT2` | `1` | Writes an `audio_out2` trace line to stderr for each AudioOut2 operation. The default is off. | `AudioOut2Exports.cs` |
| `SHARPEMU_LOG_AUDIO_OUT` | `1` | Records `sceAudioOutOutput` calls and the peak amplitude of the submitted samples. It writes the first 8 calls and then every 200th call. The emulator reads the value one time at start. | `AudioOutExports.cs` |
| `SHARPEMU_LOG_BOOTSTRAP` | `1` | Writes a trace line for each call through the bootstrap bridge import. The line shows the handle, the symbol name and the output address. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LOG_CONTEXT` | `1` | Writes `guest_context` trace lines to stderr. Each import dispatch shows the NID, the return address, the managed thread, the guest thread and the fiber. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LOG_DATA_REBIND` | `1` | Writes one `[RUNTIME]` line for each imported data relocation. The line shows if the relocation is rebound, unresolved or write-failed. | `SharpEmuRuntime.cs` |
| `SHARPEMU_LOG_DISCMAP` | `1` | Writes a trace line for each DiscMap call. The line shows the export name, the path, the offset and the size. | `DiscMapExports.cs` |
| `SHARPEMU_LOG_DISCORD` | `1` | Writes `[DISCORD]` messages from the rich presence client of the GUI to stderr. The default is off. | `DiscordRichPresence.cs` |
| `SHARPEMU_LOG_DLSYM` | `1` | Writes a trace line for each successful `sceKernelDlsym` call. The line shows the module handle, the symbol name and the resolved address. | `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LOG_EQUEUE` | `1` | Writes trace lines for kernel event queue operations. The emulator reads the value one time at start. | `KernelEventQueueCompatExports.cs` |
| `SHARPEMU_LOG_EVENT_FLAG` | `1` | Writes trace lines for kernel event flag operations. The emulator reads the value one time at start. | `KernelEventFlagCompatExports.cs` |
| `SHARPEMU_LOG_EXPECTED_IMPORT_RESULTS` | `1` | Shows import error results that the emulator knows as usual, for example file-not-found probes, timeouts and busy trylocks. It shows the first 8 results for each NID and result, and then every 10000th. The default hides these results. | `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_TRACE_PAD_INPUT` | `1` | Logs pad open, get-handle, and close results, plus changes in focus, button bits, and connected-session guest writes, including reopened handles. It stops after 64 handle events and 256 input changes. Retained lookup results and input snapshots have the same bounds. Default is off. | `PadInputChangeTrace.cs` |
| `SHARPEMU_LOG_FIBER` | `1` | Writes `fiber` trace lines for the Fiber library calls. It also writes a line for each fiber context transfer in the CPU backend. | `FiberExports.cs`, `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LOG_FILE` | path | Writes all log entries to this file with timestamps and appends to an existing file. The file receives every log level. `SHARPEMU_LOG_LEVEL` then limits only the console output. | `SharpEmuLog.cs` |
| `SHARPEMU_LOG_FMOD` | `1` | Writes a trace line for the FMOD `system_set_output` compatibility call. The line shows the system address, the output type and the call count. | `FmodCompatExports.cs` |
| `SHARPEMU_LOG_GUARDS` | `1` | Writes a trace line for each C++ static guard operation. The line shows the guard address, the guard word, the state flags and the owner thread. | `CxxAbiExports.cs` |
| `SHARPEMU_LOG_GUEST_EXCEPTIONS` | `1` | Writes `guest_exception` trace lines when the emulator raises and delivers a guest exception. The lines show the target thread and the exception type. | `DirectExecutionBackend.cs`, `KernelExceptionCompatExports.cs` |
| `SHARPEMU_LOG_GUEST_THREADS` | `1` | Writes guest thread scheduler messages to stderr. The messages show thread state changes, yields, wakes, exits, nested callbacks and affinity failures. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs`, `KernelRuntimeCompatExports.cs` |
| `SHARPEMU_LOG_GUEST_THREAD_SNAPSHOTS` | `1` | Writes one snapshot line for each guest thread every second. The line shows the state, the import count, the last NID, the last return address and the block reason. The ready-dispatch thread then wakes every second. | `DirectExecutionBackend.cs` |
| `SHARPEMU_LOG_HTTP2` | `1` | Writes an `http2` trace line for each Http2 library call. The line shows the operation, the id and four arguments. | `Http2Exports.cs` |
| `SHARPEMU_LOG_HTTP` | `1` | Writes an `http` trace line for each Http library call. The line shows the operation, the id and four arguments. | `HttpExports.cs` |
| `SHARPEMU_LOG_IO_FILTER` | text | Limits the `SHARPEMU_LOG_IO` output to paths that contain this text. The comparison ignores case. When unset, the emulator shows all paths. | `KernelMemoryCompatExports.cs` |
| `SHARPEMU_LOG_JSON` | `1` | Writes a `json` trace line for each Json library call. Text values show a maximum of 128 characters. | `JsonExports.cs` |
| `SHARPEMU_LOG_LAZY_COMMIT` | `1` | Writes a trace line for every lazy memory commit fault. The default shows only the first 16 faults and then every 256th fault. | `DirectExecutionBackend.Exceptions.cs` |
| `SHARPEMU_LOG_LEVEL` | text | Sets the minimum log level. The values are `Trace`, `Debug`, `Info`, `Warning` or `Warn`, `Error`, `Critical` or `Fatal`, and `None`. The default is `Info`, and the comparison ignores case. | `SharpEmuLog.cs` |
| `SHARPEMU_LOG_LIBC_ALLOC` | `1` | Writes a trace line for each guest libc allocation call. The line shows the size, the alignment, the result address and the return address of the caller. | `KernelMemoryCompatExports.cs` |
| `SHARPEMU_LOG_NET` | `1` | Writes `net` trace lines for Net library calls and debug lines for kernel socket operations. It also writes each payload that the guest sends on a connected socket to stdout as text. | `NetExports.cs`, `KernelSocketCompatExports.cs` |
| `SHARPEMU_LOG_NGS2` | `1` | Writes trace lines for Ngs2 audio library calls. The default is off. | `Ngs2Exports.cs` |
| `SHARPEMU_LOG_NO_COLOR` | `1` | Stops the use of colors in the console log. The values `1`, `true`, `yes` and `on` are accepted. The console log has no colors when the output is redirected. | `SharpEmuLog.cs` |
| `SHARPEMU_LOG_NP_WEB_API2` | `1` | Writes an `npwebapi2` trace line for each NpWebApi2 call. The line shows the operation, the id, the first argument and the initialized state. | `NpWebApi2Exports.cs` |
| `SHARPEMU_LOG_OPEN` | `1` | Writes trace lines for guest file open operations to stderr. The default is off. | `KernelMemoryCompatExports.cs` |
| `SHARPEMU_LOG_PLAYGO` | `1` | Writes `playgo` trace lines for PlayGo calls. For single-entry locus queries it shows the first 32 calls and then every 1000th call. | `PlayGoExports.cs` |
| `SHARPEMU_PLAYGO_DISABLE_METADATA_FALLBACK` | `1` | Diagnostic comparison. When no PlayGo metadata file is present, Open returns `0x80B2000E` instead of using inferred chunks. This also applies when app0 is unset. Read at PlayGo initialization. Default off. Existing metadata handling is unchanged; this does not validate metadata contents. Remove after the test because some games depend on the fallback. | `PlayGoExports.cs` |
| `SHARPEMU_LOG_POINTER_WINDOW_SIZE` | hex number | Sets the byte size of each memory window that `SHARPEMU_LOG_POINTER_WINDOWS` shows after a guest fault. The value is hexadecimal, with or without `0x`. The default is 0x80. | `DirectExecutionBackend.Exceptions.cs` |
| `SHARPEMU_LOG_POSIX_SIGNALS` | `1` | Writes a trace line for every POSIX signal that the fault handler receives. When unset, the log shows only the first 16 signals and then every 1024th signal. | `DirectExecutionBackend.PosixSignals.cs` |
| `SHARPEMU_LOG_PROC_PARAM_PTRS` | `1` | Shows the pointer fields in the process parameter block. This dump is part of the `SHARPEMU_LOG_PROC_PARAM` trace, so set that variable also. | `KernelRuntimeCompatExports.cs` |
| `SHARPEMU_LOG_PROC_PARAM` | `1` | Shows the address and the contents of the process parameter block of the guest program. The default is off. | `KernelRuntimeCompatExports.cs` |
| `SHARPEMU_LOG_PS5_USER_SLOTS` | `1` | Adds four 0x60-byte memory dumps to the IL2CPP exception diagnostic. The dumps start at the fixed guest address 0x801A73110 and have a step of 0x51C8 bytes. | `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LOG_PSML` | `1` | Writes `psml.` trace lines for the PSML library calls to stderr. The default is off. | `PsmlExports.cs` |
| `SHARPEMU_LOG_PTHREADS` | `1` | Writes pthread trace lines and enables the condition variable trace. Mutex lines include the guest object words, owner, recursion count, type, and result. These lines do not require an error and do not contain retained event history. The default is off. | `KernelPthreadCompatExports.cs`, `KernelExports.cs` |
| `SHARPEMU_LOG_PTHREAD_CONDS` | `1` | Writes a `pthread_cond_` trace line for each condition variable operation. The line shows the waiter count, the signal epoch, and the result. | `KernelPthreadCompatExports.cs` |
| `SHARPEMU_LOG_PTHREAD_FASTPATH` | `1` | Writes trace lines for the mutex fast path. It shows the first 16 fast-path unlocks with the mutex object words. It shows one busy result for each mutex address. | `KernelPthreadCompatExports.cs` |
| `SHARPEMU_LOG_PTHREAD_MUTEX_FILTER` | list of hex addresses | Selects mutex trace lines by guest mutex address or resolved address. Use a comma, a semicolon, or a space between hexadecimal addresses. A valid address list enables the selected lines without `SHARPEMU_LOG_PTHREADS`. Output does not require an error. | `KernelPthreadCompatExports.cs` |
| `SHARPEMU_LOG_REFSCAN_ADDRS` | list of hex addresses | After a guest fault, scans executable guest memory from 0x800000000 to 0x810000000 for instructions that refer to the given addresses. It shows a maximum of 24 hits for each address. Use a comma between the hexadecimal addresses. | `DirectExecutionBackend.Exceptions.cs` |
| `SHARPEMU_LOG_REGISTER_WINDOWS` | `1` | After a guest fault, shows a 0x80-byte memory window at each general register value that is 0x10000 or more. The default is off. | `DirectExecutionBackend.Exceptions.cs` |
| `SHARPEMU_LOG_SAVEDATA` | `1` | Writes `savedata.` and `save_data_dialog.` trace lines for the save data calls to stderr. The default is off. | `SaveDataExports.cs`, `SaveDataDialogExports.cs` |
| `SHARPEMU_LOG_SEMA` | `1` | Writes trace lines for the kernel semaphore operations. The emulator reads the value one time at start. The default is off. | `KernelSemaphoreCompatExports.cs` |
| `SHARPEMU_LOG_SHARE` | `1` | Writes `share.` trace lines for the Share library calls to stderr. The default is off. | `ShareExports.cs` |
| `SHARPEMU_LOG_SSL` | `1` | Writes an `ssl.` trace line for each SSL library call. The line shows the operation, the identifier, and the first argument. | `SslExports.cs` |
| `SHARPEMU_LOG_STACK_CHK` | `1` | Writes diagnostic lines when the guest calls the stack check failure import. The lines show the return address, the guard registers, and the stack slots from rbp-0x10 to rbp-0x80. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LOG_STDIO` | `1` | Writes trace lines for the libc stdio calls of the guest. The emulator reads the value one time at start. The default is off. | `LibcStdioExports.cs` |
| `SHARPEMU_LOG_STRLEN_BURSTS` | `1` | Writes a warning when the guest calls `strlen` 24 times in sequence. The warning shows the return address and the last five different imports before the burst. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LOG_STRLEN` | `1` | Keeps `strlen` calls in the import trace. When unset, the import trace does not show `strlen` calls. It also starts the burst detection of `SHARPEMU_LOG_STRLEN_BURSTS`. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LOG_THREAD_MODE` | `1` | Writes `[THREADMODE]` lines when a native guest worker thread is created, starts a guest run, and stops a guest run. Each line shows the host thread identifiers. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.NativeWorker.cs` |
| `SHARPEMU_LOG_USER_SERVICE` | `1` | Writes trace lines for the user service library calls. Each line includes the guest return address of the call. | `UserServiceExports.cs` |
| `SHARPEMU_LOG_USLEEP` | `1` | Writes trace lines for `usleep` calls: the first 32 calls and then every 10000th call. It also stops the native inline `usleep` stub and the leaf import path, so each call goes through the traced handler. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs`, `KernelRuntimeCompatExports.cs` |
| `SHARPEMU_DISABLE_EXTRQ_REWRITE` | `1` | Disables the load-time EXTRQ rewrite on hosts without SSE4a. Uses fault-time recovery instead. The default is off. | `Sse4aExtractRewrite.cs` |
| `SHARPEMU_LOG_VIDEOOUT_FPS` (exposed in GUI) | `1` | Writes periodic frame rate lines with flip, present, draw, pipeline, and buffer pool counts. `SHARPEMU_PROFILE_PERFORMANCE=1` starts the same output. | `VideoOutExports.cs` |
| `SHARPEMU_LOG_VIDEOOUT` | `1` | Writes `videoout.` trace lines for the video output calls, such as flip events and frame dumps. The default is off. | `VideoOutExports.cs` |
| `SHARPEMU_LOG_VK_RESOURCES` | `1` | Writes a `vk.global_buffer` trace line one time for each new guest buffer that the Vulkan presenter binds. The line shows the base address and the size. | `VulkanVideoPresenter.Draws.Recording.cs`, `VulkanVideoPresenter.GuestBuffers.cs` |
| `SHARPEMU_LOG_VMEM` | `1` | Writes debug lines for guest virtual memory operations and `[HOSTMEM]` lines for host memory operations. Adds `[VMEM][ALLOC_SEARCH]` for the first 64 searches, with up to five rejected candidates per search, and `[VMEM][ALLOC_FAILURE]` for the first 32 allocation exceptions, including the phase and stack. The default is off. | `PhysicalVirtualMemory.cs`, `KernelVirtualRangeAllocator.cs`, `HostMemory.cs`, `PosixHostMemory.cs` |
| `SHARPEMU_LOG_WIDE_PRINTF_ARGS` | `1` | Writes trace lines for the arguments of printf format calls, such as string arguments. Use `SHARPEMU_LOG_WIDE_PRINTF_FILTER` to limit the output. | `KernelMemoryCompatExports.cs` |
| `SHARPEMU_LOG_WIDE_PRINTF_FILTER` | text | Limits the `SHARPEMU_LOG_WIDE_PRINTF_ARGS` trace to format strings that contain this text. The comparison is case-sensitive. When unset, the trace includes all format strings. | `KernelMemoryCompatExports.cs` |
| `SHARPEMU_LOG_WIDE_PRINTF` | `1` | Writes a trace line for each wide-character printf call. The line shows the first 160 characters of the format and of the result. | `KernelMemoryCompatExports.cs` |
| `SHARPEMU_LOG_WIDE` | `1` | Shows the first 32 bytes at the string address for each `wcslen` call. The default is off. | `KernelMemoryCompatExports.cs` |
| `SHARPEMU_PERIODIC_SNAPSHOT_SECONDS` | number (seconds) | Set a number of seconds to write the stall watchdog snapshot at that interval. The default is 0, which writes no periodic snapshot. The stall watchdog must be on. | `DirectExecutionBackend.cs` |

## Traces

Each variable records a detailed sequence of events. Traces can be large.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_DIAG_TRACE_COMPUTE` | list of hex shader hashes | For the first 4 dispatches of each listed compute shader, writes `[GPU][DIAG] ComputeInputs` lines: the group counts, the indirect argument address and bytes, the user data, 128 bytes at each user-data pointer with up to 512 bytes of each buffer descriptor found there, the bound buffers and the device-address ranges. The emulator reads the bytes after it synchronizes GPU writes back to guest memory, and each line shows whether the pages were GPU-dirty. A matching dispatch is recorded on the serial path. Separate hashes with a comma or a semicolon. Default is off. | `VulkanVideoPresenter.ComputeInputTrace.cs`, `RenderRecorder.Compute.cs` |
| `SHARPEMU_DIAG_WATCH_ADDRESS` | list of hex addresses | Before each compute dispatch, reads 16 bytes at each address after GPU writes are synchronized back. When the bytes changed, writes a `[GPU][DIAG] Watch` line with the old and new bytes, the hash and shader address of this dispatch and of the previous one, the scheduler tick and whether the page was GPU-dirty. While a watch is active, every compute dispatch is recorded on the serial path. Guest addresses can move between runs; `SHARPEMU_DIAG_WATCH_USER_DATA` finds them while the game runs. Default is off. | `VulkanVideoPresenter.ComputeInputTrace.cs` |
| `SHARPEMU_DIAG_WATCH_USER_DATA` | `hash,high,low` (hex hash, two decimal user-data indices) | When the compute shader with this hash is dispatched, adds the address `(user_data[high] << 32) \| user_data[low]` to the `SHARPEMU_DIAG_WATCH_ADDRESS` list and writes a `[GPU][DIAG] Watch added` line. It watches up to 64 addresses. Example: `85C061E737DAD569,0,3`. Default is off. | `VulkanVideoPresenter.ComputeInputTrace.cs` |
| `SHARPEMU_LOG_IMPORT_FILTER` | text | Writes a trace line for each import that contains this text. The emulator compares the text with the library name, the export name and the NID, and ignores case. When unset, the filter selects no imports. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LOG_IMPORT_FRAMES` | `1` | Adds the guest frame chain to each traced import. It applies only to imports that `SHARPEMU_LOG_ALL_IMPORTS` or `SHARPEMU_LOG_IMPORT_FILTER` selects. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LOG_IMPORT_PERIODIC` | `1` | Starts the periodic import trace. It shows the early import bands and every 100000th import dispatch. The default is off because the stderr output decreases the speed. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LOG_IMPORT_RECENT` | `1` | Writes the recent import history after each traced import. It applies only to imports that `SHARPEMU_LOG_ALL_IMPORTS` or `SHARPEMU_LOG_IMPORT_FILTER` selects. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_PROBE_IMPORT_RET_ADDRESS` | hex address | Set a guest return address. Match the import return address or the immediate saved caller. Record each matching call with its registers. Read 512 stack bytes and 128 bytes at R15 on the first match or when R14 changes on that host thread. At those points, follow aligned pointers from R15 for at most three levels, 4096 candidates, and 128 readable regions of 128 bytes. Read 400 bytes at R12 and 8192 bytes at R13 for the first 2048 matches and each 65536th match. All memory reads are checked. This memory can contain guest data. Keep the log private. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_PROBE_IMPORT_ROOT_ADDRESS` | hex address | With the return-address probe enabled, capture an additional pointer graph on the first match and each R14 transition. Read up to 128 regions of 512 bytes, at most five pointer levels and 4096 candidates. Use checked reads. The snapshot is not atomic and can contain guest data. Keep it private. The default is off. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_PROBE_IMPORT_ROOT_PATHS` | hex pointer paths | Optional paths from the configured root, separated by semicolons. Each slash-separated hexadecimal offset reads a pointer at the current address plus that offset. Offsets have no `0x` prefix. Limit: 16 paths, eight offsets each. Each resolved path gets a 512-byte snapshot and an independent bounded pointer graph, so unrelated roots cannot exhaust its budget. Reads are checked but not atomic. Keep logs private. | `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_TRACE_MUTEX_ADDRESS` | hex address | Buffer import entry and normal return events whose first argument matches this guest address. Retain the first 65536 events and report dropped events. Write timestamps, thread handles, caller, results, and registers at normal process exit. Suppress the large return-address snapshots while enabled. A returned event records the import result, not proof that a deferred lock has been acquired. Default off. | `DirectExecutionBackend.MutexTrace.cs` |
| `SHARPEMU_TRACE_MUTEX_MEMORY_CALLERS`, `SHARPEMU_TRACE_MUTEX_MEMORY_PATHS` | hex caller list; memory paths | With the mutex trace enabled, include mutex and condition imports from selected callers even when their first argument differs from the selected mutex. Capture memory before and after host dispatch; a host return does not prove that a blocked guest call has resumed. Match the direct return address or the saved frame caller. Separate callers with commas and paths with semicolons. A path starts with `frame`, `r15`, `stack` (the import-entry stack, including its return address), or an absolute hex address. Each `/offset` reads a pointer at the current address plus that hex offset. Retain the last 2048 snapshots, up to 16 paths and 512 bytes per path. Report host thread IDs, the total count, and unreadable regions at normal shutdown. These reads are not atomic across threads and can affect timing. Default off. | `DirectExecutionBackend.MutexTrace.cs` |
| `SHARPEMU_TRACE_MUTEX_RIP_START`, `SHARPEMU_TRACE_MUTEX_RIP_END` | hex addresses | With mutex tracing and guest RIP sampling enabled, retain the last 2048 register snapshots in this start-inclusive, end-exclusive range. Include 256 checked stack bytes read after the sampled thread resumes; these bytes are not an atomic call stack. Write at normal process exit. Default off. Logs can contain guest data; keep them private. | `DirectExecutionBackend.MutexTrace.cs` |
| `SHARPEMU_PROBE_IMPORT_RET` | text (NID or `*`) | Set an import NID, or `*` for all imports. For the first 8 applicable import calls, the emulator writes the bytes and the disassembly before the return address. The default is off. | `DirectExecutionBackend.cs`, `DirectExecutionBackend.Imports.cs`, `DirectExecutionBackend.Diagnostics.cs` |
| `SHARPEMU_RTC_PROBE_RANGE` | hex address range (`start-end`) | Set a range of guest addresses. When a caller of `sceRtcGetCurrentTick` returns into this range, the emulator writes 0x100 bytes of code near that return address. It does this one time only. | `RtcExports.cs` |
| `SHARPEMU_TRACE_AGC_EQ_ACCESSORS` | `1` | Set to `1` to write an `agc.eq_accessor` line for calls to the AGC event accessor functions. Each line shows the accessor, the event address, the result and the event bytes. After 64 lines, the emulator writes only at power-of-two counts. | `AgcExports.Events.cs` |
| `SHARPEMU_TRACE_DCC_WRITERS` | `1` | Writes a `[GPU][DCC_WRITER]` line with the shader program and a call stack for each GPU buffer write that overlaps DCC metadata. It also writes `[GPU][BOUNDED_FILL_REFUSED]` lines when a fill shader is not changed into a buffer fill. Each kind writes a maximum of 64 lines. | `DccWriterTrace.cs` |
| `SHARPEMU_TRACE_FOCUSED_CONTINUATION` | `1` | Set to `1` to write `focused_continuation` lines for guest thread continuations. The emulator writes a line only when the stack pointer is in the range 0x6FFFAC000000 to 0x6FFFAC200000. | `DirectExecutionBackend.cs` |
| `SHARPEMU_TRACE_FRAME_PACKETS` | `1` | Writes a `[FRAMEPKT]` line at a flip with the draw count and the dispatch count of the frame. It shows the first 8 flips, each 60th flip, and each flip that has no draws. Default is off. | `AgcExports.CommandStream.cs` |
| `SHARPEMU_TRACE_GPU_MEMORY_ADDRESS` | hex address or `auto` | Writes `[GPU][MEMORY_TRACE]` lines for GPU memory events that touch the page of the given address. The value `auto` selects the page of the first device-address fault. Default is off. | `GuestGpuMemoryHook.cs` |
| `SHARPEMU_TRACE_GPU_READS` | `1` | Writes a `[GPU][SYNC_READ]` line with the shader hash, the stage and the address when a shader resource read must wait for GPU-written memory. It writes one line for each shader and page, and a maximum of 64 lines. | `GpuReadTrace.cs`, `VulkanVideoPresenter.Pipelines.cs` |
| `SHARPEMU_TRACE_GUEST_IMAGES` | `1`, `present` or `every:N[@M]` | `1` and `present` write Vulkan present trace lines (`vk.present_taken`, `vk.present_dropped`, `vk.present_sample`). The code reads the `every:N[@M]` form, but no code uses the result. Default is off. | `VulkanVideoPresenter.Draws.Recording.cs`, `VulkanVideoPresenter.Present.cs` |
| `SHARPEMU_TRACE_GUEST_IMAGE_ADDRS` | list of hex addresses or `*` | The guest image write tracker writes `[WT][LIFETIME]` lines for each tracked range that contains a listed address. `*` selects all ranges. The Vulkan presenter also reads the list, but no code uses that filter. | `GuestImageWriteTracker.cs`, `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_TRACE_GUEST_IMAGE_FORMAT` | text (Vulkan format name) | Effect not clear from the code. The Vulkan presenter keeps the name for an image filter that compares the image format, but no code calls the filter. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_TRACE_GUEST_IMAGE_HEIGHT` | number | Effect not clear from the code. The Vulkan presenter keeps the number for an image filter that compares the image height, but no code calls the filter. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_TRACE_GUEST_IMAGE_WIDTH` | number | Effect not clear from the code. The Vulkan presenter keeps the number for an image filter that compares the image width, but no code calls the filter. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_TRACE_GUEST_MEMORY_LIFETIME` | list of source names or `*` | The guest image write tracker writes `[WT][LIFETIME]` lines for each tracked range that has a listed source name. Use a comma or a semicolon between names. `*` selects all sources. | `GuestImageWriteTracker.cs` |
| `SHARPEMU_TRACE_GUEST_WRITES` | list of hex addresses or `*` | Effect not clear from the code. The Vulkan presenter reads the list in an address filter for guest image writes, but no code calls the filter. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_TRACE_IMAGE_CLEARS` | `1` | Traces Vulkan image clear decisions, metadata, and image history. Includes volume descriptor data, metadata slice samples, and clear decisions before and after image use. Volume output stops at 2,048 records or 256 keys; each metadata range scan is limited to 8 MiB. Default is off. Set before launch. Tracing can affect timing. See [Image clear tracing](image-clear-tracing.md). | `ImageClearTrace.cs`, `GuestImageCache.VolumeClearTrace.cs` |
| `SHARPEMU_TRACE_PACKED_EXPORT` | `1` | The SPIR-V translator writes `[AGC][PACKED-EXPORT]` and `[AGC][TITLE-IR]` lines for packed export analysis. It does this only for the shader program at address 0x0000000500781200. Default is off. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_TRACE_PRESENTED_GUEST_IMAGE_ADDRS` | list of hex addresses or `*` | Writes a `vk.present_sample` trace line when the presenter shows a guest image at a listed address. It records the first presentation of each address unless `SHARPEMU_TRACE_PRESENTED_GUEST_IMAGE_OCCURRENCE` is set. | `VulkanVideoPresenter.Draws.Recording.cs`, `VulkanVideoPresenter.RenderLoop.cs` |
| `SHARPEMU_TRACE_PRESENTED_GUEST_IMAGE_OCCURRENCE` | number | Selects which presentation of an address in `SHARPEMU_TRACE_PRESENTED_GUEST_IMAGE_ADDRS` the presenter records. Default is 0, which selects the first presentation. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_TRACE_TITLE_INTERFACE` | `1` | The SPIR-V translator writes `[AGC][TITLE-INTERFACE]` lines with the export and interpolation instructions of a shader. It does this only for the programs at addresses 0x0000000500780000 and 0x0000000500781200. | `Gen5SpirvTranslator.cs` |
| `SHARPEMU_TRACE_WRITER_ADDRESS` | hex address | Writes a `[GPU][TARGET_WRITER]` line with the shader program and a call stack for each GPU buffer write that covers this guest address. It writes a maximum of 64 lines. Default is off. | `DccWriterTrace.cs` |

## Data dumps

Each variable writes data to files.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_DUMP_FAULT_STACK_WINDOW` | `1` | Writes the full stack window from RSP-0x300 to RSP+0x100 to the error output when a guest fault report occurs. The default writes only the short stack list. | `DirectExecutionBackend.Exceptions.cs` |
| `SHARPEMU_DUMP_FIXED_SOLID_FRAGMENT` | path | The Vulkan presenter reads the value into a field. No code uses the field, so the variable has no effect. | `VulkanVideoPresenter.Draws.Recording.cs` |
| `SHARPEMU_DUMP_SPIRV_ADDRESS` | hex address | Limits the shader dump of `SHARPEMU_DUMP_SPIRV=1` to the shader at this guest address. The default writes all shaders. | `ShaderProgramCache.cs` |
| `SHARPEMU_DUMP_VIDEOOUT` | `1` | Writes submitted VideoOut frame buffers as BMP files with a text metadata file. It writes a maximum of 8 frames and skips a frame that did not change. | `VideoOutExports.cs`, `VideoOutExports.FlipRequests.cs` |
| `SHARPEMU_GUEST_IMAGE_DUMP_CONTINUOUS` | `1` | Writes a swapchain dump for each presented frame, not only for the first one. It needs `SHARPEMU_GUEST_IMAGE_DUMP_DIR` and an active presented-image trace. Each dump waits for the GPU, so the frame rate decreases. | `VulkanVideoPresenter.Present.Frames.cs` |
| `SHARPEMU_GUEST_IMAGE_DUMP_DIR` | path | Sets the directory for raw swapchain dumps. The presenter writes `present-NNNN-WxH-format.bgra` files there when `SHARPEMU_TRACE_GUEST_IMAGES` is `1` or `present`. The presenter makes the directory if it is absent. | `VulkanVideoPresenter.Present.Frames.cs` |
| `SHARPEMU_LOG_DISASM_ADDRS` | list of hex addresses | Adds more addresses to the fault disassembly dump. Use a comma between the addresses. The emulator uses this list only when `SHARPEMU_LOG_DISASM` is `1`, and it shows 48 instructions for each address. | `DirectExecutionBackend.Exceptions.cs` |
| `SHARPEMU_LOG_DISASM` | `1` | Writes guest disassembly to stderr when a guest fault, an abort or an illegal instruction occurs. It shows the code before the fault address, before the stack return address and before three frame return addresses. | `DirectExecutionBackend.Exceptions.cs` |
| `SHARPEMU_LOG_IL2CPP_EXCEPTION` | `1` | Writes a diagnostic dump when the guest calls the unresolved import with NID `cfwBSQyr5Ys`. The dump shows the registers, the code pointers on the stack and the frame pointer chain. The emulator writes a maximum of 4 dumps. | `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_LOG_POINTER_WINDOWS` | list of hex addresses | Writes a memory window for each address when a guest access fault occurs. Use a comma between the addresses. The window size is 0x80 bytes unless `SHARPEMU_LOG_POINTER_WINDOW_SIZE` sets a different size. | `DirectExecutionBackend.Exceptions.cs` |
| `SHARPEMU_PSSR_CAPTURE` | `1` | Enables PSSR diagnostics in PS5 Pro mode. Press F10 in the game window to capture the next four PSSR dispatches. Supported input and output images are saved as raw `.bin` files with `.json` metadata under `user/logs/pssr-captures/` in the SharpEmu data directory. The default is off. | `PsmlExports.cs`, `SdlHostWindow.cs` |
| `SHARPEMU_SNAPSHOT_COMPUTE_HASH` | shader hash | Takes image snapshots before and after the first two Vulkan dispatches of the compute shader with this hash. See [selected draw snapshots](image-clear-tracing.md#selected-draw-snapshots). | `VulkanVideoPresenter.ImageSnapshots.cs` |
| `SHARPEMU_SNAPSHOT_PIXEL_HASH` | shader hash | Takes input and output image snapshots of the first two Vulkan draws with this pixel shader hash. The default is off. See [selected draw snapshots](image-clear-tracing.md#selected-draw-snapshots) for limits and output paths. | `VulkanVideoPresenter.ImageSnapshots.cs` |
| `SHARPEMU_SHADER_SPIRV_DUMP_DIR` | path | Set a directory for shader dumps. When set, the Vulkan presenter writes each SPIR-V module to a numbered `.spv` file. The `SHARPEMU_DUMP_SPIRV=1` dumps also use this directory. Their default is `shader-dumps` next to the executable. | `VulkanVideoPresenter.Pipelines.cs`, `ShaderProgramCache.cs`, `VulkanVideoPresenter.Device.Setup.cs` |
| `SHARPEMU_SWAPCHAIN_DUMP_EVERY` | number (frames) | Set a number N to trace the presented swapchain image at each Nth present. This operates only when `SHARPEMU_TRACE_GUEST_IMAGES` is `1` or `present`. The default is 0, which traces only the first presented image. | `VulkanVideoPresenter.Present.Frames.cs`, `VulkanVideoPresenter.Draws.Recording.cs` |

## Performance measurement

Each variable records timings or counts.

### Resource preparation and compilation details

These reports use existing switches. Set them before starting the game process.
No new environment variable is required. The performance and frame-trace
switches are also available in the GUI.

| Switches set to `1` | Additional measurements |
| --- | --- |
| `SHARPEMU_PROFILE_PERFORMANCE` | Resource-cache diagnostics and written-upload timers. Also enables the render and compilation measurements below. |
| `SHARPEMU_PROFILE_RENDER` | Render phases, compute compilation, and shader translation. This switch alone does not enable resource-cache or written-upload diagnostics. |
| Either profile above, plus `SHARPEMU_PROFILE_PERFORMANCE_FRAME_TRACE` | Descriptor preparation and binding details, including stall reports. |
| `SHARPEMU_PROFILE_PERFORMANCE` plus `SHARPEMU_PROFILE_PERFORMANCE_FRAME_TRACE` | Detailed resource-materialization phases, allocation totals, and sampled recorder and consumer-lookup timings. |

Frame trace alone does not enable these profiles. For all details, use:

```powershell
$env:SHARPEMU_PROFILE_PERFORMANCE = '1'
$env:SHARPEMU_PROFILE_PERFORMANCE_FRAME_TRACE = '1'
```

Render phase reports separate deferred draw and dispatch translation, program
prefetch waits and validation, synchronous resolution, and shared-gate waits.
They also measure program decoding, planning, layout/request construction,
translation, and compute pipeline waiting. Detail scopes require an active
render profile scope on the calling thread.

Resolve workers keep phase counters per thread and aggregate them at reporting
time. `[PERF][SUBMIT_SITE]` and `[PERF][PROMOTION_SITE]` sample one call stack
per 64 calls. Their `n` values are estimates; `sample_every` records the sampling
interval. Profiling still adds work, so compare gameplay FPS with the same
profiling settings on both machines, and confirm results with profiling off.

`[PERF][COMPUTE_COMPILE]` reports cumulative asynchronous compile start delay,
compiler-slot wait, pipeline-cache load, driver compilation, and result
consumption delay. These are worker wall times, not GPU execution times.
`[PERF][SHADER_TRANSLATION]` reports cumulative translation pass times and
instruction/block counts across compile threads, including prewarm work.

`[PERF][DESCRIPTOR_DETAIL]` reports cumulative preparation and binding times.
`[PERF][DESCRIPTOR_STALL]` records each measured operation that takes at least
10 ms. It includes the shader hash, resource counts, thread allocations, and
process-wide GC counts. GC counts do not establish the cause of a stall.

Resource-cache reports include:

- `[PERF][RESOURCE_CACHE]`: cache outcomes, variant visits, generation changes,
  and refresh-rejection counters.
- `[PERF][RESOURCE_CACHE_TIME]`: lookup/validation, table refresh, full
  materialization, and cache-storage time, with totals and shader details.
- `[PERF][RESOURCE_CACHE_DETAIL]`: validation reads and comparisons, refresh
  reads and comparisons, table evaluation, and verification. `attempted_bytes`
  includes requested reads that fail; it is not a transferred-byte count.
- `[PERF][RESOURCE_CACHE_MISS]` and `[PERF][RESOURCE_CACHE_SHADER]`: stale entries,
  previously evicted keys, other key misses, and report overflow.
- `[PERF][RESOURCE_CHANGED_WORD]`, `[PERF][RESOURCE_READ_CONSUMER]`, and
  `[PERF][RESOURCE_CONSUMER_PENDING]`: changed dependency words, observed
  descriptor/table/address-range consumers, and unmatched consumer requests.
- `[PERF][RESOURCE_EVALUATION_PATH]`: evaluation-path call counts.

Cache timing, detail, and miss reports reset their interval counters when read.
Changed-word samples are limited to four per shader and 256 overall per report.
Pending consumer requests and consumer samples are each limited to 256.
Each consumer sample lists at most 32 consumers. Missing samples do not prove
that a word has no consumer. Per-shader timing and miss maps keep at most 4,096
keys; reports print up to 24 shader rows and identify timing overflow/unprinted
totals or miss overflow. These limits do not change cache acceptance decisions.

`[PERF][RESOURCE_MATERIALIZATION]` reports cumulative inclusive phase times and
allocation totals. `ReadRecording` and `ConsumerLookup` sample one call in 64
per thread and phase. Their reported times and call counts cover only sampled
calls; they are not extrapolated totals. Other listed phases are not sampled.

`[PERF][GUEST_MEMORY]` adds `WrittenUploadRegionSetup`, `WrittenUploadLockWait`,
`WrittenUploadRangeScan`, `WrittenUploadSource`, and `WrittenUploadOwnership`.
These measure written-upload setup, locking, range processing, source upload,
and ownership publication. They require the performance switch, not frame trace.

Do not add nested inclusive timings or concurrent worker times to obtain frame
cost. Compare matching scene windows and use differences for cumulative reports.
Profiling can change execution time. These reports do not prove an FPS gain.

Implementation: `RenderPhaseProfile.cs`, `ComputeCompileProfile.cs`,
`ShaderTranslationProfile.cs`, `DescriptorStallProfile.cs`,
`ResourceMaterializationCache.Diagnostics.cs`, `ResourceMaterializationProfile.cs`,
`GuestMemoryProfile.cs`, and their instrumented callers.

### Reservation details and other switches

With `SHARPEMU_PROFILE_PERFORMANCE=1`, the memory report includes
`[PERF][RESERVATION_TOTAL]` call counts and inclusive query times by stage.
`[PERF][RESERVATION_DETAIL]` records owned overlaps, native reservation failures,
and Windows allocation/page queries. Details include range bounds and available
native error values. Each report keeps at most four distinct samples per stage
and 32 overall. Totals include omitted samples; `omitted_calls` counts calls
excluded from the detail samples. Each report resets the counters. Query success
records the native result, not whether the caller accepts the returned bounds.
These records use the existing switch; no separate variable is required.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_LOG_AUDIO_QUEUE` | `1` | Writes one `[PERF][AUDIO]` line per second for each SDL audio stream. The line shows the queue depth in milliseconds, the submit rate, the fill percentage and the drops. The emulator reads the value one time at start. | `SdlHostAudio.cs` |
| `SHARPEMU_PERF_HLE_NODICT` | `1` | Use with `SHARPEMU_PERF_HLE=1`. Set to `1` to stop the call count dictionary and the top call count report. The dispatch time report stays on. | `DirectExecutionBackend.Diagnostics.cs` |
| `SHARPEMU_PERF_HLE` | `1` | Set to `1` to measure the time of each HLE import dispatch. After each 500000 calls, the emulator writes `[PERF][HLE]` lines with the call counts and the cost of the top exports. The default is off. | `DirectExecutionBackend.Diagnostics.cs`, `DirectExecutionBackend.Imports.cs` |
| `SHARPEMU_PERF_MEM` | `1` | Set to `1` to count the POSIX fault signals that the signal handler receives. The emulator writes a `[PERF][MEM] posix_faults` line after each 100000 signals. This has an effect only on POSIX hosts. | `DirectExecutionBackend.PosixSignals.cs` |
| `SHARPEMU_PROFILE_DCB_PARSE` | `1` | Set to `1` to measure the time to parse draw command buffers. The emulator writes `[PERF][DCB_PARSE]` lines. `SHARPEMU_PROFILE_PERFORMANCE=1` also starts this profile. | `DcbParseProfile.cs` |
| `SHARPEMU_PROFILE_DCB_SUBMISSION` | `1` | Set to `1` to measure command buffer submission and geometry snapshot work. The emulator writes `[PERF][DCB_SUBMIT]`, `[PERF][VERTEX_SNAPSHOT]` and `[PERF][SNAPSHOT_PREPASS]` lines. `SHARPEMU_PROFILE_PERFORMANCE=1` also starts this profile. | `DcbSubmissionProfile.cs` |
| `SHARPEMU_PROFILE_GPU_DRAWS` | `1` | Use with the render profile. Writes a GPU timestamp after each draw and dispatch, so that the `[PERF][GPU_INTERVAL]` lines give the GPU time of each pipeline. The default writes only two timestamps for each submission for the `[PERF][GPU_BUSY]` lines, because one timestamp for each draw can change the GPU time. | `VulkanCommandProfile.cs` |
| `SHARPEMU_PROFILE_GUEST_IMAGE_TRACKER` | `1` | Set to `1` to record counters for the guest image write tracker. The emulator writes `[PERF][GUEST_IMAGE_TRACKER]` and `[PERF][GUEST_IMAGE_TRACKER_RANGE]` lines. `SHARPEMU_PROFILE_PERFORMANCE=1` also starts this profile. | `GuestImageWriteTracker.cs` |
| `SHARPEMU_PROFILE_GUEST_RIP_INTERVAL_MS` | number (milliseconds) | Set the time between samples of the guest code profiler. The value must be more than 0. The default is 2. | `DirectExecutionBackend.GuestSampler.cs` |
| `SHARPEMU_PROFILE_GUEST_RIP_REPORT_S` | number (seconds) | Set the sample window for each buffered guest profiler report. The value must be more than 0. The default is 15. Reports are written at normal process exit, not after each window. | `DirectExecutionBackend.GuestSampler.cs` |
| `SHARPEMU_PROFILE_GUEST_RIP_THREAD` | text | Set a text filter for the guest code profiler. The profiler samples only guest threads whose name contains this text. The comparison ignores case. When unset, the profiler samples all guest threads. | `DirectExecutionBackend.GuestSampler.cs` |
| `SHARPEMU_PROFILE_GUEST_RIP` | `1` | Start the guest instruction-address sampler. Retain the first 4096 report lines, including module records. Write them and the dropped-line count at normal process exit, even without mutex tracing. Forced termination can lose the reports. With `SHARPEMU_TRACE_MUTEX_ADDRESS`, also retain up to 65536 location samples for contexts that accessed that address. Sampling briefly suspends host threads and can affect timing. Default off. | `DirectExecutionBackend.GuestSampler.cs`, `DirectExecutionBackend.Imports.cs`, `DirectExecutionBackend.MutexTrace.cs` |
| `SHARPEMU_PROFILE_GUEST_SCHEDULER` | `1` | Set to `1` to record guest thread scheduler statistics. The emulator writes `[PERF][GUEST_SCHED]` lines. With `SHARPEMU_PROFILE_PERFORMANCE_FRAME_TRACE=1`, it also records guest thread flow events. `SHARPEMU_PROFILE_PERFORMANCE=1` also starts this profile. | `DirectExecutionBackend.GuestSchedulerProfile.cs`, `GuestThreadFlowProfile.cs` |
| `SHARPEMU_PROFILE_RENDER_REPORT_S` | number (seconds) | Set the time between render profile reports. The value can be a decimal number and must be more than 0. The default is 5. | `RenderPhaseProfile.cs` |
| `SHARPEMU_PROFILE_RENDER` | `1` | Set to `1` to measure the time of each render thread phase. The emulator writes `[PERF][RENDER]`, `[PERF][RENDER_MS]` and related lines. With `SHARPEMU_PROFILE_PERFORMANCE_FRAME_TRACE=1`, it also records GPU memory access counters. `SHARPEMU_PROFILE_PERFORMANCE=1` also starts this profile. | `RenderPhaseProfile.cs`, `GpuMemoryAccessProfile.cs` |
| `SHARPEMU_PROFILE_SYNC_ON_ADDRESS` | `1` | Set to `1` to start the detailed sync-on-address profile. The emulator also records the guest call stack for each wait and wake call. It writes `[PERF][SYNC_ADDR]` and `[PERF][SYNC_THREAD]` lines. `SHARPEMU_PROFILE_PERFORMANCE=1` starts the profile without the call stack. | `KernelSyncOnAddressProfile.cs`, `KernelSyncOnAddressCompatExports.cs` |
| `SHARPEMU_PROFILE_TEXTURE_PREPARATION` | `1` | Set to `1` to measure texture preparation work. The emulator writes `[PERF][TEXTURE_PREP]` lines. `SHARPEMU_PROFILE_PERFORMANCE=1` also starts this profile. | `TexturePreparationProfile.cs` |

## Internal

The emulator sets these variables for its own processes. Do not set them manually.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_MITIGATED_CHILD` | `1` | The Windows launcher sets this variable to 1 when it starts the child process with CFG and CET mitigations off. The child accepts the `--sharpemu-mitigated-child` argument only when the value is 1. Do not set it manually. | `Program.cs`, `EmulatorProcess.cs` |

## Tests and tools

Only the tests, the scripts or the build tools read these variables.

| Variable | Value | Function | Code that reads it |
| --- | --- | --- | --- |
| `SHARPEMU_BACKING_VIEW_FAULT_WORKER` | `1` | The backing view fault test sets this for its child process. The value `1` tells the child to do the fault sequence. Do not set it manually. | `BackingViewFaultTests.cs`, `GuestFaultWorker.cs` |
| `SHARPEMU_BUFFER_FAULT_WORKER` | `1` | The guest buffer fault test sets this for its child process. The value `1` tells the child to do the fault sequence. Do not set it manually. | `GuestBufferFaultTests.cs`, `GuestFaultWorker.cs` |
| `SHARPEMU_FAULT_WORKER_REPORT` | path | The fault test parent sets this to a temporary file path for its child process. The child writes its result (`completed` or `skipped`) to this file. When unset, the child writes the result to the error stream. | `GuestFaultWorker.cs` |
| `SHARPEMU_IMAGE_FAULT_WORKER` | `1` | The guest image fault test sets this for its child process. The value `1` tells the child to do the fault sequence. Do not set it manually. | `GuestImageFaultTests.cs`, `GuestFaultWorker.cs` |
| `SHARPEMU_NATIVE_RETURN_SMOKE_WORKER` | `1` | The native return smoke test sets this for its child process. The value `1` tells the child to run the synthetic guest entry. Do not set it manually. | `Gen5NativeReturnSmokeTests.cs` |
| `SHARPEMU_SOCKET_CONNECTION_TEST_WORKER` | `1` | The kernel socket connection test sets this for its child process. The value `1` tells the child to do the connect sequence. Do not set it manually. | `KernelSocketConnectionTests.cs` |
| `SHARPEMU_TEST_REFERENCE_SPIRV_DIR` | path | Sets the directory that contains the reference compiled shader files for the GPU image tests. The tests make sure that each file has the recorded SHA-256 hash. When unset, these tests skip the reference comparison. | `ImageTestHarness.cs` |
| `SHARPEMU_TEST_REQUIRE_DEVICE` | `1` | Makes a GPU test fail when a Vulkan device or a device feature is missing. Default is to skip the test. | `ImageTestHarness.cs` |
| `SHARPEMU_TEST_REQUIRE_REFERENCE_SPIRV` | `1` | Makes a test fail when a reference shader file, its directory, or a necessary device is missing. Default is to skip the test. | `ImageTestHarness.cs`, `GuestFaultWorker.cs` |
| `SHARPEMU_TEST_VK_VALIDATION` | `1` | Loads the Vulkan validation layer in the headless test device and prints the validation messages. Default is off. | `HeadlessVulkan.cs` |
| `SHARPEMU_THREAD_CONTEXT_TEST_WORKER` | `1` | The Windows thread context capture test sets this for its child process. The value `1` tells the child to do the capture sequence. Do not set it manually. | `WindowsThreadContextCaptureTests.cs`, `GuestFaultWorker.cs` |

## Variables that the code reads but does not use

The code reads these variables into a field or a filter. No other code uses that field or filter.
Thus they have no effect, or only a part of their function operates. The rows above give the details.

- `SHARPEMU_DUMP_FIXED_SOLID_FRAGMENT`
- `SHARPEMU_ENABLE_CHUNKED_DRAWS`
- `SHARPEMU_FORCE_ATTRIBUTE_FRAGMENT`
- `SHARPEMU_FORCE_DEFAULT_RASTER_STATE`
- `SHARPEMU_FORCE_FULLSCREEN_PIPELINE`
- `SHARPEMU_FORCE_FULLSCREEN_VERTEX`
- `SHARPEMU_FORCE_SOLID_FRAGMENT`
- `SHARPEMU_FORCE_TITLE_DEFAULT_RASTER_STATE`
- `SHARPEMU_FORCE_TITLE_FULLSCREEN_VERTEX`
- `SHARPEMU_FORCE_TITLE_SOLID_FRAGMENT`
- `SHARPEMU_SKIP_TALL_COMPUTE_Z`
- `SHARPEMU_TRACE_GUEST_IMAGE_FORMAT`
- `SHARPEMU_TRACE_GUEST_IMAGE_HEIGHT`
- `SHARPEMU_TRACE_GUEST_IMAGE_WIDTH`
- `SHARPEMU_TRACE_GUEST_WRITES`

### Configurable ownership capture

See the [guest ownership trace guide](guest-ownership-trace.md) for a tested JSON
example, launch commands, field definitions, output interpretation, and limits.

`SHARPEMU_TRACE_OWNERSHIP_PLAN` selects a local JSON array of capture points. Default off.
Each point has `Caller` (hex return address), `Import` (export name), `Name`, `Returned`
(default false), `Capacity` (default 4096), and `Regions`. It takes precedence over the
mutex event trace. No guest addresses are built into the diagnostic.

Each region has `Name`, `Address`, and either `Length` or `End`. Expressions start with
a hex value or `arg0`, `arg1`, `arg2`, `rbx`, `frame`, `r12`, `r13`, `r14`, `r15`, or `stack`.
`stack` includes the import-entry return address. Operators run left to right: `+`, `-`,
and `*` use hex operands; `/offset` reads an eight-byte pointer at that offset.
`FollowPointers` reads 64 bytes at each pointer in the captured region.

The capture retains the first events per point, with at most 256 KiB per region and
a 128 MiB accounting budget. It reports dropped events, unreadable regions, and truncation.
Snapshots are not atomic across threads. A host return is not proof of guest continuation
completion. Normal process exit writes the trace; forced termination can lose it.
The capture only reads guest state and does not change allocation, waits, or completion.
