// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Net;
using System.Net.Sockets;
using SharpEmu.HLE;
using SharpEmu.Libs.Network;
using Xunit;

namespace SharpEmu.Libs.Tests.Network;

// The scheduler is process-wide state.
[Collection("GuestThreadFlowProfile")]
public sealed class GuestSocketWaitTests
{
    // Unity stops the world by raising a handler on every thread and waiting for each to acknowledge. A thread
    // blocked in a receive must run it while it waits, or the collector waits forever and the game hangs.
    [Fact]
    public void ABlockedReceiveRunsTheHandlersRaisedForItsThreadWhileItWaits()
    {
        using var receiver = BindLoopbackReceiver();
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var scheduler = new DeliveryScheduler();
        scheduler.OnDelivery = count =>
        {
            if (count == 3)
            {
                sender.SendTo([1, 2, 3], receiver.LocalEndPoint!);
            }
        };

        var previous = GuestThreadExecution.Scheduler;
        GuestThreadExecution.Scheduler = scheduler;
        try
        {
            Assert.True(GuestSocketWait.WaitUntilReadable(CreateContext(), receiver));
        }
        finally
        {
            GuestThreadExecution.Scheduler = previous;
        }

        Assert.True(scheduler.Deliveries >= 3);
        Assert.Equal(3, receiver.Receive(new byte[16]));
    }

    [Fact]
    public void ANonBlockingSocketDoesNotWait()
    {
        using var receiver = BindLoopbackReceiver();
        receiver.Blocking = false;

        Assert.True(GuestSocketWait.WaitUntilReadable(CreateContext(), receiver));
    }

    [Fact]
    public void TheWaitEndsWhenTheReceiveTimeoutRunsOut()
    {
        using var receiver = BindLoopbackReceiver();
        receiver.ReceiveTimeout = 50;

        Assert.False(GuestSocketWait.WaitUntilReadable(CreateContext(), receiver));
    }

    private static Socket BindLoopbackReceiver()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private static CpuContext CreateContext() =>
        new(new FakeCpuMemory(0x3_0000_0000, 0x1000), Generation.Gen5);

    private sealed class DeliveryScheduler : IGuestThreadScheduler
    {
        public int Deliveries { get; private set; }
        public Action<int>? OnDelivery { get; set; }
        public bool SupportsGuestContextTransfer => false;

        public void DeliverPendingGuestExceptionIfReady(CpuContext context)
        {
            Deliveries++;
            OnDelivery?.Invoke(Deliveries);
        }

        public bool TryCallGuestFunction(CpuContext callerContext, ulong entryPoint, ulong firstArgument, ulong secondArgument,
            ulong stackAddress, ulong stackSize, string reason, out string? error) => throw new NotSupportedException();
        public void RegisterGuestThreadContext(ulong threadHandle, CpuContext context) => throw new NotSupportedException();
        public bool TryStartThread(CpuContext creatorContext, GuestThreadStartRequest request, out string? error) => throw new NotSupportedException();
        public bool TryJoinThread(CpuContext callerContext, ulong threadHandle, out ulong returnValue, out string? error) => throw new NotSupportedException();
        public void Pump(CpuContext callerContext, string reason) => throw new NotSupportedException();
        public int WakeBlockedThreads(string wakeKey, int maxCount = int.MaxValue) => throw new NotSupportedException();
        public bool HasPendingGuestExceptionForCurrentThread() => false;
        public bool TrySetGuestThreadPriority(ulong guestThreadHandle, int guestPriority) => throw new NotSupportedException();
        public bool TrySetGuestThreadAffinity(ulong guestThreadHandle, ulong affinityMask) => throw new NotSupportedException();
        public IReadOnlyList<GuestThreadSnapshot> SnapshotThreads() => throw new NotSupportedException();
        public bool TryCallGuestFunction(CpuContext callerContext, ulong entryPoint, ulong firstArgument, ulong secondArgument,
            ulong thirdArgument, ulong stackAddress, ulong stackSize, string reason, out ulong returnValue, out string? error) =>
            throw new NotSupportedException();
        public bool TryCallGuestFunction(CpuContext callerContext, ulong entryPoint, ulong firstArgument, ulong secondArgument,
            ulong thirdArgument, ulong fourthArgument, ulong stackAddress, ulong stackSize, string reason,
            out ulong returnValue, out string? error) => throw new NotSupportedException();
        public bool TryCallGuestContinuation(CpuContext callerContext, GuestCpuContinuation continuation, string reason,
            out string? error) => throw new NotSupportedException();
        public bool TryRaiseGuestException(CpuContext callerContext, ulong threadHandle, ulong handler, int exceptionType,
            out string? error) => throw new NotSupportedException();
    }
}
