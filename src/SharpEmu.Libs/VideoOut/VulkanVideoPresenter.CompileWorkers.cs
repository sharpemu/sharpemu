// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using System.Collections.Concurrent;
using Silk.NET.Vulkan;

internal static partial class VulkanVideoPresenter
{
    // The existing compiler gate chooses which builds may run. Only admitted work reaches these threads.
    private sealed class CompileWorkers : TaskScheduler, IDisposable
    {
        private readonly BlockingCollection<Task> _queue = new();
        private readonly Thread[] _threads;

        public CompileWorkers(int count, string name)
        {
            _threads = new Thread[count];
            for (var i = 0; i < count; i++)
            {
                _threads[i] = new Thread(Work) { IsBackground = true, Name = $"SharpEmu {name} {i}" };
                _threads[i].Start();
            }
        }

        protected override void QueueTask(Task task) => _queue.Add(task);
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        protected override IEnumerable<Task> GetScheduledTasks() => _queue.ToArray();
        public override int MaximumConcurrencyLevel => _threads.Length;

        private void Work()
        {
            foreach (var task in _queue.GetConsumingEnumerable())
            {
                TryExecuteTask(task);
            }
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            foreach (var thread in _threads) thread.Join();
            _queue.Dispose();
        }
    }

    private sealed partial class Presenter
    {
        private CompileWorkers? _compileWorkers;
        private CompileWorkers? _libraryWorkers;

        private void StartCompileWorkers(bool libraries)
        {
            if (_asyncGraphicsPipelines || _asyncComputePipelines)
            {
                _compileWorkers = new CompileWorkers(_computeLimits.Total, "pipeline compiler");
            }

            // A graphics compiler can wait for an early library that owns the part it needs.
            if (libraries && _earlyPixelLibraries)
            {
                _libraryWorkers = new CompileWorkers(Math.Max(2, Environment.ProcessorCount / 2), "library compiler");
            }
        }

        // A linked build can wait for memory and two kinds of slots. Keep those waits outside the compiler pool.
        private async Task<Pipeline> CompileLinkedPipeline(PendingComputePipeline pending, Func<Pipeline> compile)
        {
            var bytes = pending.SpirvBytes;
            if (!await WaitForLinkedAdmissionAsync(pending.Hash, bytes, LinkedCompileAdmission.Source.Demand,
                    pending.HeldBack).ConfigureAwait(false))
            {
                return default;
            }

            try
            {
                var slotStart = ComputeCompileProfile.Start();
                if (_linkedCompileSlots is not null) await _linkedCompileSlots.WaitAsync().ConfigureAwait(false);
                try
                {
                    await TakeCompiler(pending).ConfigureAwait(false);
                    ComputeCompileProfile.Record(ComputeCompileProfile.Part.SlotWait, slotStart);
                    return await Task.Factory.StartNew(compile, CancellationToken.None,
                        TaskCreationOptions.HideScheduler | TaskCreationOptions.RunContinuationsAsynchronously, _compileWorkers!).ConfigureAwait(false);
                }
                finally
                {
                    _linkedCompileSlots?.Release();
                }
            }
            finally
            {
                ReleaseLinkedAdmission(bytes);
            }
        }

        private bool WaitForLinkedAdmission(ulong hash, long spirvBytes, LinkedCompileAdmission.Source source,
            TaskCompletionSource? heldBack = null) =>
            WaitForLinkedAdmissionAsync(hash, spirvBytes, source, heldBack).GetAwaiter().GetResult();

        // Boot prewarm asks once. Demand and background work retry until admitted or shutdown closes admission.
        private async Task<bool> WaitForLinkedAdmissionAsync(ulong hash, long spirvBytes, LinkedCompileAdmission.Source source,
            TaskCompletionSource? heldBack = null)
        {
            var reported = false;
            var reportedRam = false;
            while (!_linkedAdmissionClosed)
            {
                var result = _linkedCompileAdmission.Admit(spirvBytes, out var memory, out var reserved, source);
                var available = memory.AvailableCommitBytes;
                if (result == LinkedCompileAdmission.Result.Admitted)
                {
                    if (reported)
                    {
                        try
                        {
                            Console.Error.WriteLine($"[GPU][LINKED_ADMISSION] admitted hash=0x{hash:X16} available_gb={available / (double)(1L << 30):F1} " +
                                $"reserved_gb={reserved / (double)(1L << 30):F1}");
                        }
                        catch
                        {
                            ReleaseLinkedAdmission(spirvBytes);
                            throw;
                        }
                    }

                    return true;
                }

                if (source == LinkedCompileAdmission.Source.BootPrewarm)
                {
                    return false;
                }

                heldBack?.TrySetResult();

                if (result == LinkedCompileAdmission.Result.WaitForRam && !reportedRam)
                {
                    reportedRam = true;
                    Console.Error.WriteLine($"[GPU][LINKED_ADMISSION] background waiting hash=0x{hash:X16} reason=low_ram " +
                        $"available_ram_mib={memory.AvailablePhysicalBytes >> 20} reserved_mib={reserved >> 20}");
                }
                else if (!reported)
                {
                    var needed = LinkedCompileAdmission.Estimate(spirvBytes) + LinkedCompileAdmission.MarginBytes;
                    Console.Error.WriteLine($"[GPU][LINKED_ADMISSION] waiting hash=0x{hash:X16} spirv_mb={spirvBytes / 1048576.0:F1} " +
                        $"needed_gb={needed / (double)(1L << 30):F1} available_gb={available / (double)(1L << 30):F1} " +
                        $"reserved_gb={reserved / (double)(1L << 30):F1}");
                }

                reported = true;
                await Task.Delay(500).ConfigureAwait(false);
            }

            return false;
        }

    }
}
