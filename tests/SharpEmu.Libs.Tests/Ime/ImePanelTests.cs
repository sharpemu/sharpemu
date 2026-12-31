// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text;
using SharpEmu.HLE;
using SharpEmu.Libs.Ime;
using SharpEmu.Libs.Pad;
using Xunit;
using ImeExports = SharpEmu.Libs.Ime.ImeExports;

namespace SharpEmu.Libs.Tests.Ime;

[Collection("GuestThreadFlowProfile")]
public sealed class ImePanelTests
{
    private const ulong Base = 0x1_0000_0000;
    private const ulong Parameters = Base;
    private const ulong Text = Base + 0x100;
    private const ulong Work = Base + 0x400;
    private const ulong Handler = 0x8_0000_1000;
    private const ulong OtherHandler = 0x8_0000_2000;
    private const ulong Argument = 0x1234;

    [Fact]
    public void AnOpenPanelReportsTheTypedTextToTheHandler()
    {
        var context = new CpuContext(new FakeCpuMemory(Base, 0x8000), Generation.Gen5);
        var events = new List<(uint Id, string Text, uint Caret, uint Index, int Length)>();
        var previous = GuestThreadExecution.Scheduler;
        GuestThreadExecution.Scheduler = new HandlerScheduler((entry, argument, address) =>
        {
            Assert.Equal((Handler, Argument), (entry, argument));
            Assert.True(context.TryReadUInt32(address, out var id));
            Assert.True(context.TryReadUInt64(address + 8, out var text));
            Assert.True(context.TryReadUInt32(address + 16, out var caret));
            Assert.True(context.TryReadUInt32(address + 28, out var index));
            Assert.True(context.TryReadUInt32(address + 32, out var length));
            events.Add(id is 0 ? (id, "", 0, 0, 0) : id is 14 ? (id, "", (uint)text, 0, 0) : (id, ImeDialogExports.ReadUtf16(context, text, 32), caret, index, (int)length));
        });
        try
        {
            context[CpuRegister.Rdi] = Parameters;
            Assert.Equal(0, ImeExports.ImeParamInit(context));
            Assert.True(context.TryWriteUInt32(Parameters + 0x24, 16));
            Assert.True(context.TryWriteUInt64(Parameters + 0x28, Text));
            Assert.True(context.TryWriteUInt64(Parameters + 0x40, Work));
            Assert.True(context.TryWriteUInt64(Parameters + 0x48, Argument));
            Assert.True(context.TryWriteUInt64(Parameters + 0x50, Handler));
            Assert.True(context.Memory.TryWrite(Text, Encoding.Unicode.GetBytes("ab\0")));
            Assert.Equal(0, ImeExports.ImeOpen(context));

            SystemDialogInput.OnText("b");
            context[CpuRegister.Rdi] = OtherHandler;
            Assert.Equal(0, ImeExports.ImeUpdate(context));
            Assert.Empty(events);

            context[CpuRegister.Rdi] = Handler;
            Assert.Equal(0, ImeExports.ImeUpdate(context));
            SystemDialogInput.OnKeyDown(0x0D);
            Assert.Equal(0, ImeExports.ImeUpdate(context));
            Assert.Equal([(0u, "", 0u, 0u, 0), (14u, "", 1u, 0u, 0), (1u, "abb", 3u, 2u, 1), (5u, "abb", 3u, 0u, 0)], events);
        }
        finally
        {
            Assert.Equal(0, ImeExports.ImeClose(context));
            GuestThreadExecution.Scheduler = previous;
        }

        Assert.False(SystemDialogInput.Capturing);
    }

    private sealed class HandlerScheduler(Action<ulong, ulong, ulong> handler) : IGuestThreadScheduler
    {
        public bool SupportsGuestContextTransfer => false;
        public void RegisterGuestThreadContext(ulong threadHandle, CpuContext context) { }
        public bool TryStartThread(CpuContext context, GuestThreadStartRequest request, out string? error) { error = null; return false; }
        public bool TryJoinThread(CpuContext context, ulong handle, out ulong value, out string? error) { value = 0; error = null; return false; }
        public void Pump(CpuContext context, string reason) { }
        public int WakeBlockedThreads(string key, int maxCount = int.MaxValue) => 0;
        public bool HasPendingGuestExceptionForCurrentThread() => false;
        public bool TrySetGuestThreadPriority(ulong handle, int priority) => false;
        public bool TrySetGuestThreadAffinity(ulong handle, ulong affinity) => false;
        public IReadOnlyList<GuestThreadSnapshot> SnapshotThreads() => [];
        public bool TryCallGuestFunction(CpuContext context, ulong entryPoint, ulong arg0, ulong arg1,
            ulong stackAddress, ulong stackSize, string reason, out string? error)
        {
            handler(entryPoint, arg0, arg1); error = null; return true;
        }
        public bool TryCallGuestFunction(CpuContext context, ulong entryPoint, ulong arg0, ulong arg1, ulong arg2,
            ulong stackAddress, ulong stackSize, string reason, out ulong value, out string? error)
        {
            value = 0; error = null; return false;
        }
        public bool TryCallGuestFunction(CpuContext context, ulong entryPoint, ulong arg0, ulong arg1, ulong arg2, ulong arg3,
            ulong stackAddress, ulong stackSize, string reason, out ulong value, out string? error)
        {
            value = 0; error = null; return false;
        }
        public bool TryCallGuestContinuation(CpuContext context, GuestCpuContinuation continuation, string reason, out string? error)
        { error = null; return false; }
        public bool TryRaiseGuestException(CpuContext context, ulong handle, ulong handler, int type, out string? error)
        { error = null; return false; }
    }
}
