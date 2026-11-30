# Copyright (C) 2026 SharpEmu Emulator Project
# SPDX-License-Identifier: GPL-2.0-or-later
"""sharpemu-dev crash group LOG [LOG ...]
   sharpemu-dev crash decode DUMP.bin --sdk GFSDK_Aftermath_Lib.x64.dll [--spirv DIR_OR_FILE ...] [--json OUT.json]

group   reads emulator logs (stderr or log files) and prints one line per run that lost the Vulkan device or failed fast,
        then the runs clustered by a group id: the faulting shader and device state when a vendor dump was decoded
        (decode), else the failing call, else the FailFast message with numbers masked. Repeats of one crash count together.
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
CHECKPOINT = re.compile(r'\[GPU\]\[ERROR\] checkpoint queue=\S+ stage=\S*BottomOfPipe\S* seq=(\d+) op=(\S+)')
FAILFAST = 'System.Environment.FailFast'
AFTERMATH_API = 0x21B   # GFSDK_Aftermath_Version_API


def parse_log(lines):
    """-> dict(kind, site, tick, fault_addresses, vendor_bin, checkpoint), or None when the run neither lost the device nor
    failed fast. site = the first failing call of a device loss, or the message line above the first stack frame of a FailFast."""
    lost = False
    failfast = False
    tick = 0
    site = message = checkpoint = vendor = None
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
        if checkpoint is None and (m := CHECKPOINT.search(line)):
            checkpoint = f'{m.group(2)} seq={m.group(1)}'
    if not lost and not failfast:
        return None
    text = '\n'.join(lines)
    return dict(kind='device_lost' if lost else 'failfast',
                site=(site or '') if lost else (message or 'FailFast (no message line)')[:120],
                tick=tick, vendor_bin=vendor or '', checkpoint=checkpoint or '',
                fault_addresses=[f'{kind}@0x{addr.upper()}' for kind, addr in ADDR.findall(text)])


def group_of(crash, decoded=None):
    if decoded and decoded.get('device_state'):
        state = decoded['device_state'].replace('Error_DMA_', '').lower()
        if state == 'pagefault':
            state += '-' + (decoded.get('access', '').split() or ['?'])[0].lower()
        # The dump lists every shader active at the fault in no stable order; group by the whole set.
        shaders = sorted(set(decoded.get('shaders') or [])) or ['noshader']
        return f"{state}/{'+'.join(shaders[:4])}{'+...' if len(shaders) > 4 else ''}"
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


def load_decoded(log, vendor_bin):
    if not vendor_bin:
        return None
    dump = pathlib.Path(vendor_bin)
    local = log.parent / pathlib.PureWindowsPath(vendor_bin).name
    paths = (dump, local) if dump.is_absolute() else (log.parent / dump, local, dump)
    for path in paths:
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
    c.GFSDK_Aftermath_GpuCrashDump_GetActiveShadersInfo(decoder, count.value, infos)
    hashes = []
    for i in range(count.value):
        h = ctypes.c_uint64()
        c.GFSDK_Aftermath_GetShaderHashForShaderInfo(decoder, ctypes.byref(infos[i]), ctypes.byref(h))
        hashes.append(h.value)
    return hashes


def decode(dump, sdk, spirv=(), out_json=None):
    """Aftermath decode of one vendor dump -> dict(device_state, access, fault_va, shaders [hex], matches [(file, hex)], json)."""
    data = pathlib.Path(dump).read_bytes()
    # The file starts with a VkDeviceFaultVendorBinaryHeaderVersionOne whose first word is its own size.
    header = struct.unpack_from('<I', data, 0)[0] if len(data) >= 4 else 0
    if header < 4 or header >= len(data):
        raise ValueError(f'{dump}: not a vendor fault binary (size {len(data)}, header {header})')
    blob = data[header:]
    c = ctypes.CDLL(os.path.abspath(sdk))
    decoder = ctypes.c_void_p()
    buf = ctypes.create_string_buffer(blob, len(blob))
    r = c.GFSDK_Aftermath_GpuCrashDump_CreateDecoder(AFTERMATH_API, buf, len(blob), ctypes.byref(decoder))
    if r & 0xFFFFFFFF != 0x1:   # GFSDK_Aftermath_Result_Success
        raise RuntimeError(f'CreateDecoder failed: {r & 0xFFFFFFFF:#x} (not an Aftermath dump, or an SDK of another version)')

    try:
        class Spirv(ctypes.Structure):
            _fields_ = [('pData', ctypes.c_uint64), ('size', ctypes.c_uint32)]
        library, keep, files = {}, [], []
        for a in spirv:
            p = pathlib.Path(a)
            files += sorted(p.rglob('*.spv')) if p.is_dir() else [p]

        def spirv_hash(b):
            sb = ctypes.create_string_buffer(b, len(b))
            keep.append(sb)
            h = ctypes.c_uint64()
            c.GFSDK_Aftermath_GetShaderHashSpirv(AFTERMATH_API, ctypes.byref(Spirv(ctypes.addressof(sb), len(b))), ctypes.byref(h))
            return h.value
        named = {}
        for f in files:
            b = f.read_bytes()
            named[f] = spirv_hash(b)
            library.setdefault(named[f], b)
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
    crashed = 0
    for path in logs:
        log = pathlib.Path(path)
        crash = parse_log(log.read_text(encoding='utf-8', errors='replace').splitlines())
        if crash is None:
            continue
        crashed += 1
        groups.setdefault(group_of(crash, load_decoded(log, crash['vendor_bin'])), []).append(path)
        print(f"{path}: {crash['kind']} site={crash['site']} tick={crash['tick'] or '-'} "
              f"vendor_bin={crash['vendor_bin'] or '-'} checkpoint={crash['checkpoint'] or '-'}")
    print(f'\n{crashed} of {len(logs)} runs crashed')
    for g, paths in sorted(groups.items(), key=lambda kv: -len(kv[1])):
        more = ', ...' if len(paths) > 4 else ''
        print(f'  {len(paths):>3}  {g}   ({", ".join(os.path.basename(p) for p in paths[:4])}{more})')
    return 0 if crashed else 1


def main(argv):
    ap = argparse.ArgumentParser(prog='sharpemu-dev crash', description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest='cmd', required=True)
    sub.add_parser('group').add_argument('logs', nargs='+')
    d = sub.add_parser('decode')
    d.add_argument('dump')
    d.add_argument('--sdk', required=True, help='Aftermath SDK library (GFSDK_Aftermath_Lib.x64.dll on Windows, libGFSDK_Aftermath_Lib.x64.so on Linux)')
    d.add_argument('--spirv', action='append', default=[])
    d.add_argument('--json')
    a = ap.parse_args(argv)
    if a.cmd == 'group':
        return cmd_group(a.logs)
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
