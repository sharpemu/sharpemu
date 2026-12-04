# Copyright (C) 2026 SharpEmu Emulator Project
# SPDX-License-Identifier: GPL-2.0-or-later
"""python -I -m unittest discover -s tools/SharpEmu.DevTools/tests   (synthetic data only)"""
import contextlib
import io
import json
import os
from pathlib import Path
import site
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), '..'))
import crash  # noqa: E402
import sharpemu_dev  # noqa: E402
import skips  # noqa: E402


def entry(kind, reason, shader, count, frames=10, first=3):
    return dict(kind=kind, reason=reason, shader=shader, count=count, frames=frames, firstFrame=first,
                resources=[dict(address='0x1000', size='0x20')])


class SkipDiff(unittest.TestCase):
    def test_entries_only_in_one_report_and_in_both(self):
        a = dict(entries=[entry('DrawDropped', 'mesh', '0xA', 5), entry('Unsupported', 'x', '0xB', 2)], events=7, frames=10, seconds=1)
        b = dict(entries=[entry('Unsupported', 'x', '0xB', 9), entry('DrawDropped', 'tess', '0xC', 1)], events=10, frames=10, seconds=1)
        only_a, only_b, both = skips.compare(a, b)
        self.assertEqual([e['shader'] for e in only_a], ['0xA'])
        self.assertEqual([e['shader'] for e in only_b], ['0xC'])
        self.assertEqual([(x['count'], y['count']) for x, y in both], [(2, 9)])

    def test_line_names_kind_shader_and_resource(self):
        line = skips.line(1, entry('DrawDropped', 'mesh draw', '0xA', 5))
        self.assertIn('DrawDropped', line)
        self.assertIn('0x1000+0x20', line)

    def test_help_and_bad_arguments_exit_cleanly(self):
        for argv, code in ((['--help'], 0), ([], 2), (['a.json', '--top', 'x'], 2)):
            with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
                try:
                    rc = skips.main(argv)
                except SystemExit as e:
                    rc = e.code
            self.assertEqual(rc, code, argv)


LOG_LOST = [
    '[GPU][FATAL] vkWaitSemaphores failed: ErrorDeviceLost, tick=103454',
    '[GPU][FAULT] address[1] type=DeviceFaultAddressTypeReadInvalidExt reported=0x00000003C6471000 precision=0x1000',
    '[GPU][FAULT] vendor binary written: /tmp/sharpemu-device-fault-1.bin',
    '[GPU][ERROR] checkpoint queue=graphics stage=PipelineStageBottomOfPipeBit seq=7 op=DrawIndexAuto submit=1',
]
LOG_FAILFAST = ['Guest heap 0x5000 exhausted after 12 retries', '   at System.Environment.FailFast(String)']


class CrashLog(unittest.TestCase):
    def test_device_lost_fields(self):
        c = crash.parse_log(LOG_LOST)
        self.assertEqual((c['kind'], c['site'], c['tick']), ('device_lost', 'vkWaitSemaphores', 103454))
        self.assertEqual(c['vendor_bin'], '/tmp/sharpemu-device-fault-1.bin')
        self.assertEqual(c['fault_addresses'], ['ReadInvalid@0x00000003C6471000'])
        self.assertEqual(c['checkpoint'], 'graphics: DrawIndexAuto seq=7')
        self.assertEqual(crash.group_of(c), 'lost/vkWaitSemaphores')

    def test_each_queue_keeps_its_own_last_checkpoint_and_extra_fault_lines_are_counted(self):
        lines = LOG_LOST + [
            '[GPU][ERROR] checkpoint queue=graphics stage=PipelineStageBottomOfPipeBit seq=9 op=Dispatch submit=2',
            '[GPU][ERROR] checkpoint queue=compute stage=PipelineStageBottomOfPipeBit seq=3 op=DispatchIndirect submit=1',
        ] + [f'[GPU][FAULT]   buffer {i}' for i in range(12)]
        c = crash.parse_log(lines)
        self.assertEqual(c['checkpoint'], 'graphics: DrawIndexAuto seq=7; compute: DispatchIndirect seq=3')
        self.assertEqual((len(c['fault_details']), c['fault_details_omitted']), (10, 2))

    def test_failfast_groups_with_numbers_masked(self):
        c = crash.parse_log(LOG_FAILFAST)
        self.assertEqual(c['kind'], 'failfast')
        self.assertEqual(crash.group_of(c), 'failfast/Guest heap # exhausted after # retries')
        self.assertEqual(crash.group_of(crash.parse_log(['Guest heap 0x9000 exhausted after 3 retries'] + LOG_FAILFAST[1:])),
                         crash.group_of(c))

    def test_device_lost_groups_present_and_deferred_submit_by_call(self):
        cases = [
            ('[LOADER][ERROR] Vulkan device lost; dropping subsequent guest GPU work. '
             'submit=flip vkQueuePresentKHR failed with ErrorDeviceLost.', 'vkQueuePresentKHR', 0),
            ('[GPU][FATAL] vkQueueSubmit failed for the deferred buffers: ErrorDeviceLost, tick=42', 'vkQueueSubmit', 42),
        ]
        for line, site_name, tick in cases:
            with self.subTest(site=site_name):
                c = crash.parse_log([line, LOG_LOST[0]])
                self.assertEqual(crash.group_of(c), 'lost/' + site_name)
                self.assertEqual(crash.parse_log([line])['tick'], tick)

    def test_clean_run_is_not_a_crash(self):
        self.assertIsNone(crash.parse_log(['[LOADER][INFO] started', 'exit 0']))

    def test_decoded_dump_groups_by_shader(self):
        c = crash.parse_log(LOG_LOST)
        dec = dict(device_state='Error_DMA_PageFault', access='Read Failed', shaders=['A60306257AD72538'])
        self.assertEqual(crash.group_of(c, dec), 'pagefault-read/A60306257AD72538')

    def test_decoded_dump_group_ignores_active_shader_order(self):
        c = crash.parse_log(LOG_LOST)
        first = dict(device_state='Error_DMA_PageFault', access='Read Failed', shaders=['BBBB', 'AAAA', 'BBBB'])
        second = dict(first, shaders=['AAAA', 'BBBB'])
        self.assertEqual(crash.group_of(c, first), crash.group_of(c, second))
        self.assertEqual(crash.group_of(c, second), 'pagefault-read/AAAA+BBBB')

    def test_decoded_dump_group_uses_the_whole_shader_set_and_shortens_only_the_display(self):
        c = crash.parse_log(LOG_LOST)
        first = dict(device_state='Error_DMA_PageFault', access='Read Failed', shaders=['A', 'B', 'C', 'D', 'E'])
        second = dict(first, shaders=['A', 'B', 'C', 'D', 'F'])
        self.assertNotEqual(crash.group_of(c, first), crash.group_of(c, second))
        self.assertEqual(crash.group_of(c, first, shown=4), 'pagefault-read/A+B+C+D +1 more')

    def test_decode_rejects_a_bad_dump_before_loading_the_sdk(self):
        version1 = (8).to_bytes(4, 'little') + (1).to_bytes(4, 'little')
        with tempfile.TemporaryDirectory() as d:
            for data in (b'', b'\x01\x00', (64).to_bytes(4, 'little') + b'\x00' * 8, version1,
                         (8).to_bytes(4, 'little') + (2).to_bytes(4, 'little') + b'AFTERMATH',
                         version1 + b'\x00' * 32):
                dump = Path(d) / 'bad.bin'
                dump.write_bytes(data)
                with mock.patch.object(crash, 'MAX_DUMP_BYTES', 32), self.assertRaises(ValueError):
                    crash.decode(dump, sdk=str(Path(d) / 'missing-sdk.dll'))

    def test_failed_sdk_calls_report_no_shader_hash(self):
        class FakeSdk:
            info_result = 1

            def GFSDK_Aftermath_GpuCrashDump_GetActiveShadersInfoCount(self, decoder, count):
                count._obj.value = 2
                return 1

            def GFSDK_Aftermath_GpuCrashDump_GetActiveShadersInfo(self, decoder, count, infos):
                infos[0].shaderHash, infos[1].shaderHash = 0xA, 0xB
                return self.info_result

            def GFSDK_Aftermath_GetShaderHashForShaderInfo(self, decoder, info, h):
                h._obj.value = info._obj.shaderHash
                return 1 if info._obj.shaderHash == 0xA else 0xBAD00001

            def GFSDK_Aftermath_GetShaderHashSpirv(self, api, spirv, h):
                return 0xBAD00001

        sdk = FakeSdk()
        self.assertEqual(crash._active_shaders(sdk, None), [0xA])
        sdk.info_result = 0xBAD00001
        self.assertEqual(crash._active_shaders(sdk, None), [])
        self.assertIsNone(crash._spirv_hash(sdk, b'\x03\x02\x23\x07'))

    def test_decoder_is_destroyed_once_when_decoding_fails(self):
        calls = []

        class FakeSdk:
            def GFSDK_Aftermath_GpuCrashDump_CreateDecoder(self, *args):
                return 1

            def GFSDK_Aftermath_GpuCrashDump_GenerateJSON(self, *args):
                raise OSError('decoder failure')

            def GFSDK_Aftermath_GpuCrashDump_DestroyDecoder(self, decoder):
                calls.append(decoder)
                return 1

        original = crash.ctypes.CDLL
        crash.ctypes.CDLL = lambda path: FakeSdk()
        try:
            with tempfile.TemporaryDirectory() as d:
                dump = Path(d) / 'vendor.bin'
                dump.write_bytes((8).to_bytes(4, 'little') + (1).to_bytes(4, 'little') + b'AFTERMATH')
                with self.assertRaises(OSError):
                    crash.decode(dump, sdk='fake.dll')
        finally:
            crash.ctypes.CDLL = original
        self.assertEqual(len(calls), 1)

    def test_group_cli_reads_decoded_vendor_dump_beside_the_log(self):
        with tempfile.TemporaryDirectory() as d:
            log = Path(d) / 'run.log'
            dump = 'vendor fault.bin'
            log.write_text('\n'.join([LOG_LOST[0], f'[GPU][FAULT] vendor binary written: {dump}']), encoding='utf-8')
            decoded = Path(d) / (dump + '.json')
            decoded.write_text(json.dumps([{'Device info': {'Device state': 'Error_DMA_PageFault'}},
                                           {'Page fault info': {'Access Type': 'Read'}}]), encoding='utf-8')
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                self.assertEqual(crash.main(['group', str(log)]), 0)
            self.assertIn('pagefault-read/noshader', output.getvalue())
            (Path(d) / (dump + '.summary.json')).write_text(json.dumps(
                dict(device_state='Error_DMA_PageFault', access='Read', shaders=['A60306257AD72538'])), encoding='utf-8')
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                self.assertEqual(crash.main(['group', str(log)]), 0)
            self.assertIn('pagefault-read/A60306257AD72538', output.getvalue())

    def test_summary_prints_the_recorded_facts_of_one_run(self):
        released = '[GPU][FAULT]   released buffer 0x00000003C6470000 size=0x2000 usage=Storage seq=4..9 reason=Evicted'
        with tempfile.TemporaryDirectory() as d:
            log = Path(d) / 'run.log'
            log.write_text('\n'.join(LOG_LOST + [released]), encoding='utf-8')
            (Path(d) / 'sharpemu-device-fault-1.bin.summary.json').write_text(json.dumps(
                dict(device_state='Error_DMA_PageFault', access='Read', fault_va='0x3C6471000', shaders=['A603'])),
                encoding='utf-8')
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                self.assertEqual(crash.main(['summary', str(log)]), 0)
            for fact in ('device lost', 'vkWaitSemaphores', '103454', 'DrawIndexAuto seq=7',
                         'ReadInvalid@0x00000003C6471000', 'Error_DMA_PageFault', '0x3C6471000', released):
                self.assertIn(fact, output.getvalue())
            self.assertRegex(output.getvalue(), r'active at the fault +0xA603')

            (Path(d) / 'sharpemu-device-fault-1.bin').write_bytes(b'dump')
            decoded = dict(device_state='Error_DMA_Hung', shaders=[], matches=[('m.spv', 'A603')])
            with mock.patch.object(crash, 'decode', return_value=decoded) as decode, \
                    contextlib.redirect_stdout(io.StringIO()) as output:
                self.assertEqual(crash.main(['summary', str(log), '--sdk', 'sdk.dll', '--spirv', 'spv']), 0)
            decode.assert_called_once_with(Path(d) / 'sharpemu-device-fault-1.bin', 'sdk.dll', ['spv'])
            self.assertIn('Error_DMA_Hung', output.getvalue())
            self.assertIn('m.spv = 0xA603', output.getvalue())

    def test_summary_of_a_clean_run_fails_with_a_message(self):
        with tempfile.TemporaryDirectory() as d:
            log = Path(d) / 'run.log'
            log.write_text('[LOADER][INFO] started\n', encoding='utf-8')
            err = io.StringIO()
            with contextlib.redirect_stderr(err):
                self.assertEqual(crash.main(['summary', str(log)]), 1)
            self.assertIn('no lost device', err.getvalue())


class Launcher(unittest.TestCase):
    def test_dispatcher_exposes_skips_crash_and_run(self):
        self.assertEqual(sorted(sharpemu_dev.COMMANDS), ['crash', 'run', 'skips'])
        err = io.StringIO()
        with contextlib.redirect_stderr(err):
            self.assertEqual(sharpemu_dev.main(['unknown']), 2)
        self.assertIn('skips, crash, run', err.getvalue())

    def test_run_preset_sets_the_switches_for_the_child_only(self):
        names = ('SHARPEMU_DEVICE_FAULT_REPORT', 'SHARPEMU_VK_CHECKPOINTS', 'SHARPEMU_VK_DEBUG_LABELS', 'SHARPEMU_SKIP_REPORT')
        expected = {'crash': names[:2], 'render': names[2:3], 'skips': names[3:], 'full': names}
        child = ('import json, os, sys; json.dump({n: os.environ.get(n) for n in sys.argv[2:]}, open(sys.argv[1], "w")); '
                 'sys.exit(3)')
        before = dict(os.environ)
        for preset, set_names in expected.items():
            with self.subTest(preset=preset), tempfile.TemporaryDirectory() as d:
                out = Path(d) / 'env.json'
                err = io.StringIO()
                with contextlib.redirect_stderr(err):
                    rc = sharpemu_dev.main(['run', '--preset', preset, '--', sys.executable, '-c', child, str(out), *names])
                self.assertEqual(rc, 3)
                seen = json.loads(out.read_text(encoding='utf-8'))
                self.assertEqual(seen, {n: '1' if n in set_names else os.environ.get(n) for n in names})
                for n in set_names:
                    self.assertIn(n + '=1', err.getvalue())
        self.assertEqual(dict(os.environ), before)

    def test_launcher_loads_python_user_site(self):
        python = Path(sys._base_executable).resolve()
        launcher = ['cmd.exe', '/d', '/c', r'.\sharpemu-dev.cmd'] if os.name == 'nt' else ['sh', './sharpemu-dev']
        tool_dir = Path(__file__).resolve().parents[1]
        with tempfile.TemporaryDirectory() as userbase:
            user_site = Path(userbase) / Path(site.getusersitepackages()).relative_to(site.getuserbase())
            user_site.mkdir(parents=True)
            (user_site / 'launcher-test.pth').write_text(
                'import sys; print("sharpemu-dev user site loaded")\n', encoding='utf-8')
            env = dict(os.environ, PYTHONUSERBASE=userbase, PYTHONDONTWRITEBYTECODE='1',
                       PATH=str(python.parent) + os.pathsep + os.environ['PATH'])
            env.pop('PYTHONNOUSERSITE', None)
            result = subprocess.run([*launcher, '--help'], cwd=tool_dir, env=env,
                                    capture_output=True, text=True, timeout=10)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('sharpemu-dev user site loaded', result.stdout.splitlines())


if __name__ == '__main__':
    unittest.main()
