# Copyright (C) 2026 SharpEmu Emulator Project
# SPDX-License-Identifier: GPL-2.0-or-later
"""sharpemu-dev skips A.json [B.json] [--top N]

Ranks the entries of a skip report (SHARPEMU_SKIP_REPORT, docs/skip-report.md). With a second report, lists the entries
only in A, only in B, and the ones in both with their counts. An entry is the key (kind, reason, shader): a fix that
makes the emulator take the guest work removes the entry from B; a regression adds one.
"""
import argparse
import json
import sys


def load(path):
    with open(path, encoding='utf-8') as f:
        return json.load(f)


def key(entry):
    return (entry['kind'], entry['reason'], entry['shader'])


def line(rank, entry):
    res = entry['resources'][0] if entry.get('resources') else None
    where = f"{res['address']}+{res['size']}" if res else '-'
    return (f"{rank:>3} {entry['count']:>9} {entry['frames']:>6} {entry['firstFrame']:>6}  {entry['kind']:<20} "
            f"{entry['shader']:<18} {where:<36} {entry['reason']}")


def compare(a, b):
    """-> (only in a, only in b, [(entry in a, entry in b)]) in the rank order of a / b."""
    ka, kb = {key(e): e for e in a['entries']}, {key(e): e for e in b['entries']}
    return ([e for e in a['entries'] if key(e) not in kb], [e for e in b['entries'] if key(e) not in ka],
            [(e, kb[key(e)]) for e in a['entries'] if key(e) in kb])


def header(path, report):
    return f"{path}: {len(report['entries'])} entries, {report['events']} events, {report['frames']} frames, {report['seconds']} s"


def main(argv):
    ap = argparse.ArgumentParser(prog='sharpemu-dev skips', description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('reports', nargs='*', metavar='REPORT.json')
    ap.add_argument('--top', type=int, default=25, help='entries to list per section (default 25)')
    try:
        args = ap.parse_args(argv)
    except SystemExit as e:
        return e.code
    if not 1 <= len(args.reports) <= 2:
        ap.print_usage()
        return 2
    argv, top = args.reports, args.top
    a = load(argv[0])
    print(header(argv[0], a))
    for rank, entry in enumerate(a['entries'][:top], 1):
        print(line(rank, entry))
    if len(argv) == 2:
        b = load(argv[1])
        print('\n' + header(argv[1], b))
        only_a, only_b, both = compare(a, b)
        print('\nonly in A:')
        for rank, entry in enumerate(only_a[:top], 1):
            print(line(rank, entry))
        print('\nonly in B:')
        for rank, entry in enumerate(only_b[:top], 1):
            print(line(rank, entry))
        print('\nin both (count in A / count in B):')
        for ea, eb in both[:top]:
            print(f"  {ea['count']:>8} / {eb['count']:<8} {ea['kind']} {ea['shader']} {ea['reason']}")
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
