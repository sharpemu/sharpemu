# Copyright (C) 2026 SharpEmu Emulator Project
# SPDX-License-Identifier: GPL-2.0-or-later
"""sharpemu-dev: developer tools around SharpEmu's diagnostics (docs/developer-toolkit.md).

  sharpemu-dev skips A.json [B.json]        rank / diff skip reports            (SHARPEMU_SKIP_REPORT)
  sharpemu-dev crash group LOG...           cluster crashed runs by signature
  sharpemu-dev crash summary LOG            what one crashed run recorded
  sharpemu-dev crash decode DUMP --sdk DLL  decode a GPU crash dump             (SHARPEMU_DEVICE_FAULT_REPORT)
  sharpemu-dev run --preset P -- CMD...     run CMD with the switches of a preset (crash, render, skips, full)

Each command prints its own help with -h.
"""
import importlib
import os
import sys

COMMANDS = {'skips': 'skips', 'crash': 'crash', 'run': 'run'}


def main(argv):
    if not argv or argv[0] in ('-h', '--help', 'help'):
        print(__doc__)
        return 0 if argv else 2
    if argv[0] not in COMMANDS:
        print(f'unknown command {argv[0]!r}; one of: {", ".join(COMMANDS)}', file=sys.stderr)
        return 2
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    return importlib.import_module(COMMANDS[argv[0]]).main(argv[1:]) or 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
