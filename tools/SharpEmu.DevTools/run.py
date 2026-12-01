# Copyright (C) 2026 SharpEmu Emulator Project
# SPDX-License-Identifier: GPL-2.0-or-later
"""sharpemu-dev run --preset crash|render|skips|full -- COMMAND [ARG ...]

Runs COMMAND with the diagnostic switches of a preset set to 1 for that command only, and returns its exit code.
  crash   SHARPEMU_DEVICE_FAULT_REPORT, SHARPEMU_VK_CHECKPOINTS   (docs/gpu-crash-diagnostics.md)
  render  SHARPEMU_VK_DEBUG_LABELS                                (docs/gpu-labels.md)
  skips   SHARPEMU_SKIP_REPORT                                    (docs/skip-report.md)
  full    all of them
"""
import argparse
import os
import subprocess
import sys

PRESETS = {
    'crash': ('SHARPEMU_DEVICE_FAULT_REPORT', 'SHARPEMU_VK_CHECKPOINTS'),
    'render': ('SHARPEMU_VK_DEBUG_LABELS',),
    'skips': ('SHARPEMU_SKIP_REPORT',),
}
PRESETS['full'] = sum(PRESETS.values(), ())


def main(argv):
    ap = argparse.ArgumentParser(prog='sharpemu-dev run', usage=__doc__.splitlines()[0],
                                 description=__doc__.partition('\n\n')[2],
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--preset', required=True, choices=PRESETS)
    split = argv.index('--') if '--' in argv else len(argv)
    args, command = ap.parse_args(argv[:split]), argv[split + 1:]
    if not command:
        ap.error('give the command to run after --')
    names = PRESETS[args.preset]
    print('sharpemu-dev run: ' + ' '.join(n + '=1' for n in names), file=sys.stderr)
    try:
        return subprocess.run(command, env=dict(os.environ, **dict.fromkeys(names, '1'))).returncode
    except FileNotFoundError:
        print(f'sharpemu-dev run: command not found: {command[0]}', file=sys.stderr)
        return 127


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
