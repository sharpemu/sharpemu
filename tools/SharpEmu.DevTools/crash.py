# Copyright (C) 2026 SharpEmu Emulator Project
# SPDX-License-Identifier: GPL-2.0-or-later
"""sharpemu-dev crash group LOG [LOG ...]
   sharpemu-dev crash summary LOG [--sdk GFSDK_Aftermath_Lib.x64.dll] [--spirv DIR_OR_FILE ...]
   sharpemu-dev crash decode DUMP.bin --sdk GFSDK_Aftermath_Lib.x64.dll [--spirv DIR_OR_FILE ...] [--json OUT.json]

group   reads emulator logs (stderr or log files) and prints one line per run that lost the Vulkan device or failed fast,
        then the runs clustered by a signature: the device state and the shaders active at the fault when a vendor dump
        was decoded (decode), else the failing call, else the FailFast message with numbers masked. Repeats of one crash
        count together.
summary prints what one crashed run recorded: failing call, tick, the last finished checkpoint of each queue, fault
        addresses, the decoded dump beside the log (or decoded now with --sdk) and the fault report lines about the buffers
        at the fault.
decode  decodes the NVIDIA vendor binary that SHARPEMU_DEVICE_FAULT_REPORT=1 writes (VK_EXT_device_fault, an Aftermath GPU
        crash dump) with NVIDIA's Aftermath SDK library (not shipped here: the DLL is in the Aftermath SDK or the Nsight
        Graphics install, lib/x64). Prints the device state, access, fault address and the active shaders' Aftermath
        hashes; --spirv files (*.spv, folders searched recursively) are hashed the same way and the ones that match an
        active shader are named, which maps the fault to a SharpEmu module. The JSON of the full decode is written next
        to the dump (or at --json).
"""
import argparse
import collections
import ctypes
import json
import os
import pathlib
import re
import struct
import sys

LOST = re.compile(r'(\S+(?:\([^)]*\))?) failed(?::| with| for the deferred buffers:) ErrorDeviceLost\b')
TICK = re.compile(r'ErrorDeviceLost, tick=(\d+)')
ADDR = re.compile(r'\[GPU\]\[FAULT\] address\[\d+\] type=DeviceFaultAddressType(\w+?)Ext reported=0x([0-9A-Fa-f]+)')
VENDOR = re.compile(r'vendor binary written: (.+?\.bin)\s*$')
CHECKPOINT = re.compile(r'\[GPU\]\[ERROR\] checkpoint queue=(\S+) stage=\S*BottomOfPipe\S* seq=(\d+) op=(\S+)')
FAULT_DETAIL = '[GPU][FAULT]   '   # indented report lines: buffers at a fault address, their release, table writers
MAX_FAULT_DETAILS = 10
FAILFAST = 'System.Environment.FailFast'
AFTERMATH_API = 0x21B   # GFSDK_Aftermath_Version_API
MAX_DUMP_BYTES = 512 << 20


def parse_log(lines):
    """-> dict(kind, site, tick, fault_addresses, fault_details, vendor_bin, checkpoint), or None when the run neither lost
    the device nor failed fast. site = the first failing call of a device loss, or the message line above the first stack
    frame of a FailFast. checkpoint = the last finished command of each queue (every queue reports its own).
    fault_details = the first MAX_FAULT_DETAILS indented fault report lines, fault_details_omitted the count of the rest."""
    lost = False
    failfast = False
    tick = 0
    site = message = vendor = None
    checkpoints = {}
    for i, line in enumerate(lines):
        if 'ErrorDeviceLost' in line:
            lost = True
            if not tick and (m := TICK.search(line)):
                tick = int(m.group(1))
            if site is None and (m := LOST.search(line)):
                site = m.group(1)
        if FAILFAST in line and not failfast:
            failfast = True
            message = next((lines[j].strip() for j in range(i - 1, max(-1, i - 4), -1)
                            if lines[j].strip() and not lines[j].lstrip().startswith('at ')), '')
        if vendor is None and (m := VENDOR.search(line)):
            vendor = m.group(1)
        if (m := CHECKPOINT.search(line)) and m.group(1) not in checkpoints:
            checkpoints[m.group(1)] = f'{m.group(3)} seq={m.group(2)}'
    if not lost and not failfast:
        return None
    text = '\n'.join(lines)
    details = [line.strip() for line in lines if FAULT_DETAIL in line]
    return dict(kind='device_lost' if lost else 'failfast',
                site=(site or '') if lost else (message or 'FailFast (no message line)')[:120],
                tick=tick, vendor_bin=vendor or '',
                checkpoint='; '.join(f'{queue}: {last}' for queue, last in checkpoints.items()),
                fault_addresses=[f'{kind}@0x{addr.upper()}' for kind, addr in ADDR.findall(text)],
                fault_details=details[:MAX_FAULT_DETAILS], fault_details_omitted=max(0, len(details) - MAX_FAULT_DETAILS))


def group_of(crash, decoded=None, shown=None):
    """The signature runs are grouped by. shown=N names only the first N active shaders, for display."""
    if decoded and decoded.get('device_state'):
        state = decoded['device_state'].replace('Error_DMA_', '').lower()
        if state == 'pagefault':
            state += '-' + (decoded.get('access', '').split() or ['?'])[0].lower()
        # The dump lists every shader active at the fault in no stable order; group by the whole set.
        shaders = sorted(set(decoded.get('shaders') or [])) or ['noshader']
        more = f' +{len(shaders) - shown} more' if shown and len(shaders) > shown else ''
        return f"{state}/{'+'.join(shaders[:shown])}{more}"
    if crash['kind'] == 'device_lost':
        return f"lost/{crash['site'] or 'unknown call'}"
    return 'failfast/' + re.sub(r'0x[0-9A-Fa-f]+|\d+', '#', crash['site'])[:60].strip()


def summarize_vendor(parts):
    sections = {}
    for part in parts:
        sections.update(part)
    device, fault = sections.get('Device info', {}), sections.get('Page fault info') or {}
    va = fault.get('GPU virtual address')
    return dict(device_state=device.get('Device state', ''),
                access=(fault.get('Access Type', '') + ' ' + fault.get('Fault Type', '')).strip(),
                fault_va=f'0x{va:X}' if isinstance(va, int) else '')


def dump_paths(log, vendor_bin):
    """Where the vendor binary named in a log can be: where it was written, or beside the log if the logs were moved."""
    dump = pathlib.Path(vendor_bin)
    local = log.parent / pathlib.PureWindowsPath(vendor_bin).name
    return (dump, local) if dump.is_absolute() else (log.parent / dump, local, dump)


def load_decoded(log, vendor_bin):
    if not vendor_bin:
        return None
    for path in dump_paths(log, vendor_bin):
        for suffix in ('.summary.json', '.json'):
            try:
                data = json.loads(pathlib.Path(str(path) + suffix).read_text(encoding='utf-8'))
                if isinstance(data, list):
                    data = summarize_vendor(data)
                if isinstance(data.get('device_state'), str) and data['device_state']:
                    return data
            except (OSError, ValueError, TypeError, AttributeError):
                continue
    return None


def _active_shaders(c, decoder):
    class Info(ctypes.Structure):
        _fields_ = [('shaderHash', ctypes.c_uint64), ('debugUid', ctypes.c_uint64), ('isInternal', ctypes.c_uint32),
                    ('shaderType', ctypes.c_uint32)]
    count = ctypes.c_uint32()
    if c.GFSDK_Aftermath_GpuCrashDump_GetActiveShadersInfoCount(decoder, ctypes.byref(count)) & 0xFFFFFFFF != 0x1:
        return []
    count.value = min(count.value, 4096)
    infos = (Info * max(1, count.value))()
    if c.GFSDK_Aftermath_GpuCrashDump_GetActiveShadersInfo(decoder, count.value, infos) & 0xFFFFFFFF != 0x1:
        return []
    hashes = []
    for i in range(count.value):
        h = ctypes.c_uint64()
        if c.GFSDK_Aftermath_GetShaderHashForShaderInfo(decoder, ctypes.byref(infos[i]), ctypes.byref(h)) & 0xFFFFFFFF == 0x1:
            hashes.append(h.value)
    return hashes


def _spirv_hash(c, data):
    """The Aftermath hash of one SPIR-V module, or None when the SDK cannot hash it."""
    class Spirv(ctypes.Structure):
        _fields_ = [('pData', ctypes.c_uint64), ('size', ctypes.c_uint32)]
    sb = ctypes.create_string_buffer(data, len(data))
    h = ctypes.c_uint64()
    r = c.GFSDK_Aftermath_GetShaderHashSpirv(AFTERMATH_API, ctypes.byref(Spirv(ctypes.addressof(sb), len(data))), ctypes.byref(h))
    return h.value if r & 0xFFFFFFFF == 0x1 else None


def decode(dump, sdk, spirv=(), out_json=None):
    """Aftermath decode of one vendor dump -> dict(device_state, access, fault_va, shaders [hex], matches [(file, hex)], json)."""
    size = os.path.getsize(dump)
    if size > MAX_DUMP_BYTES:
        raise ValueError(f'{dump}: {size} bytes; a vendor fault binary is at most {MAX_DUMP_BYTES >> 20} MiB')
    data = pathlib.Path(dump).read_bytes()
    # The file starts with a VkDeviceFaultVendorBinaryHeaderVersionOne: uint32 headerSize, uint32 headerVersion (1), ...
    header, version = struct.unpack_from('<II', data) if len(data) >= 8 else (0, 0)
    if version != 1 or not 8 <= header < len(data):
        raise ValueError(f'{dump}: not a vendor fault binary (size {len(data)}, header size {header}, '
                         f'header version {version}, expected 1)')
    blob = data[header:]
    c = ctypes.CDLL(os.path.abspath(sdk))
    decoder = ctypes.c_void_p()
    buf = ctypes.create_string_buffer(blob, len(blob))
    r = c.GFSDK_Aftermath_GpuCrashDump_CreateDecoder(AFTERMATH_API, buf, len(blob), ctypes.byref(decoder))
    if r & 0xFFFFFFFF != 0x1:   # GFSDK_Aftermath_Result_Success
        raise RuntimeError(f'CreateDecoder failed: {r & 0xFFFFFFFF:#x} (not an Aftermath dump, or an SDK of another version)')

    try:
        library, keep, files = {}, [], []
        for a in spirv:
            p = pathlib.Path(a)
            files += sorted(p.rglob('*.spv')) if p.is_dir() else [p]
        named = {}
        for f in files:
            b = f.read_bytes()
            if (h := _spirv_hash(c, b)) is not None:
                named[f] = h
                library.setdefault(h, b)
        setdata_t = ctypes.CFUNCTYPE(None, ctypes.c_void_p, ctypes.c_uint32)

        @ctypes.CFUNCTYPE(None, ctypes.POINTER(ctypes.c_uint64), setdata_t, ctypes.c_void_p)
        def lookup(h, setdata, user):
            b = library.get(h[0])
            if b is not None:
                sb = ctypes.create_string_buffer(b, len(b))
                keep.append(sb)
                setdata(ctypes.addressof(sb), len(b))
        size = ctypes.c_uint32()
        r = c.GFSDK_Aftermath_GpuCrashDump_GenerateJSON(decoder, 0x3FFF, 0, None, lookup, None, None, ctypes.byref(size))
        if r & 0xFFFFFFFF != 0x1 or not 0 < size.value <= 256 << 20:
            raise RuntimeError(f'GenerateJSON failed: {r & 0xFFFFFFFF:#x} size={size.value}')
        out = ctypes.create_string_buffer(size.value + 1)
        r = c.GFSDK_Aftermath_GpuCrashDump_GetJSON(decoder, size.value + 1, out)
        if r & 0xFFFFFFFF != 0x1:
            raise RuntimeError(f'GetJSON failed: {r & 0xFFFFFFFF:#x}')
        json_path = pathlib.Path(out_json) if out_json else pathlib.Path(str(dump) + '.json')
        json_path.write_bytes(out.value)
        active = _active_shaders(c, decoder)
    finally:
        c.GFSDK_Aftermath_GpuCrashDump_DestroyDecoder(decoder)
    summary = summarize_vendor(json.loads(out.value.decode('utf-8', 'replace')))
    summary.update(shaders=[f'{h:016X}' for h in active],
                   matches=[(str(f), f'{h:016X}') for f, h in named.items() if h in active], json=str(json_path))
    pathlib.Path(str(dump) + '.summary.json').write_text(json.dumps(summary, indent=2), encoding='utf-8')
    return summary


def cmd_group(logs):
    groups = collections.OrderedDict()
    labels = {}
    crashed = 0
    for path in logs:
        log = pathlib.Path(path)
        crash = parse_log(log.read_text(encoding='utf-8', errors='replace').splitlines())
        if crash is None:
            continue
        crashed += 1
        decoded = load_decoded(log, crash['vendor_bin'])
        key = group_of(crash, decoded)
        labels.setdefault(key, group_of(crash, decoded, shown=4))
        groups.setdefault(key, []).append(path)
        print(f"{path}: {crash['kind']} site={crash['site']} tick={crash['tick'] or '-'} "
              f"vendor_bin={crash['vendor_bin'] or '-'} checkpoint={crash['checkpoint'] or '-'}")
    print(f'\n{crashed} of {len(logs)} runs crashed')
    for g, paths in sorted(groups.items(), key=lambda kv: -len(kv[1])):
        more = ', ...' if len(paths) > 4 else ''
        print(f'  {len(paths):>3}  {labels[g]}   ({", ".join(os.path.basename(p) for p in paths[:4])}{more})')
    return 0 if crashed else 1


def cmd_summary(path, sdk=None, spirv=()):
    log = pathlib.Path(path)
    crash = parse_log(log.read_text(encoding='utf-8', errors='replace').splitlines())
    if crash is None:
        print(f'{path}: no lost device (ErrorDeviceLost) and no FailFast in this log', file=sys.stderr)
        return 1
    vendor = crash['vendor_bin']
    if sdk and vendor:
        dump = next((p for p in dump_paths(log, vendor) if p.is_file()), None)
        if dump is None:
            print(f'{path}: vendor binary {vendor} not found; copy it beside the log', file=sys.stderr)
            return 1
        decoded = decode(dump, sdk, spirv)
    else:
        decoded = load_decoded(log, vendor)
    lost = crash['kind'] == 'device_lost'
    rows = [('kind', 'device lost' if lost else 'FailFast'), ('call site' if lost else 'message', crash['site'] or '-'),
            ('tick', crash['tick'] or '-'), ('last finished checkpoints', crash['checkpoint'] or '-')]
    rows += [('fault address', a) for a in crash['fault_addresses']]
    rows.append(('vendor binary', vendor or '-'))
    if decoded:
        rows += [('device state', decoded['device_state']), ('access', decoded.get('access') or '-'),
                 ('fault VA', decoded.get('fault_va') or '-'),
                 ('active at the fault', ' '.join('0x' + h for h in decoded.get('shaders') or []) or '-')]
        rows += [('SPIR-V match', f'{f} = 0x{h}') for f, h in decoded.get('matches') or []]
    elif vendor:
        rows.append(('decoded', 'no (add --sdk DLL, or run crash decode first)'))
    print(f'{path}: what the run recorded (observed facts, no cause inferred)')
    for name, value in rows:
        print(f'  {name:<26}{value}')
    if crash['fault_details']:
        print('  fault report lines:')
        for line in crash['fault_details']:
            print('    ' + line)
        if crash['fault_details_omitted']:
            print(f"    ... and {crash['fault_details_omitted']} more in the log")
    return 0


def main(argv):
    ap = argparse.ArgumentParser(prog='sharpemu-dev crash', description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest='cmd', required=True)
    sub.add_parser('group').add_argument('logs', nargs='+')
    s = sub.add_parser('summary')
    s.add_argument('log')
    s.add_argument('--sdk', help='Aftermath SDK library: decode the vendor binary the log names')
    s.add_argument('--spirv', action='append', default=[])
    d = sub.add_parser('decode')
    d.add_argument('dump')
    d.add_argument('--sdk', required=True, help='Aftermath SDK library (GFSDK_Aftermath_Lib.x64.dll on Windows, libGFSDK_Aftermath_Lib.x64.so on Linux)')
    d.add_argument('--spirv', action='append', default=[])
    d.add_argument('--json')
    a = ap.parse_args(argv)
    if a.cmd == 'group':
        return cmd_group(a.logs)
    if a.cmd == 'summary':
        return cmd_summary(a.log, a.sdk, a.spirv)
    r = decode(a.dump, a.sdk, a.spirv, a.json)
    print(f"device state {r['device_state']}; access {r['access'] or '-'}; fault address {r['fault_va'] or '-'}")
    for h in r['shaders']:
        print(f'active shader 0x{h}')
    for f, h in r['matches']:
        print(f'MATCH {f} = 0x{h}')
    print(f"full decode: {r['json']}")
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
