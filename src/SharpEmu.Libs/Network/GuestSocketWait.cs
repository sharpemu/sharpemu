// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Net;
using System.Net.Sockets;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Network;

// A guest thread blocked in a socket call on the console can still be interrupted: a signal sent to it runs its
// handler and the call then resumes (SA_RESTART). Unity's collector stops the world that way and waits for every
// thread to acknowledge, so a receive that holds the host thread without ever running the pending handler hangs the
// whole game. The wait therefore runs in slices, and the handlers raised for this thread run between them.
internal static class GuestSocketWait
{
    private const int SliceMicroseconds = 10_000;
    private const int SetInitialRetransmission = unchecked((int)0x98000011);
    private static readonly byte[] NoConnectRetries = [0xFF, 0xFF, 0xFE, 0];

    // Returns once the socket has data, a pending connection, an error or end of stream to report (the call that
    // follows then returns at once), or false when the socket's receive timeout ran out first. A non-blocking
    // socket never waits.
    internal static bool WaitUntilReadable(CpuContext ctx, Socket socket)
    {
        if (!socket.Blocking)
        {
            return true;
        }

        var timeoutMilliseconds = socket.ReceiveTimeout;
        var deadline = timeoutMilliseconds > 0
            ? Environment.TickCount64 + timeoutMilliseconds
            : long.MaxValue;
        while (!socket.Poll(SliceMicroseconds, SelectMode.SelectRead))
        {
            GuestThreadExecution.Scheduler?.DeliverPendingGuestExceptionIfReady(ctx);
            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }
        }

        return true;
    }

    internal static bool Connect(CpuContext ctx, Socket socket, IPEndPoint endpoint, int timeoutMilliseconds)
    {
        if (OperatingSystem.IsWindows() && socket.SocketType == SocketType.Stream && IPAddress.IsLoopback(endpoint.Address))
        {
            socket.IOControl(SetInitialRetransmission, NoConnectRetries, null);
        }

        if (!socket.Blocking)
        {
            socket.Connect(endpoint);
            return true;
        }

        var deadline = timeoutMilliseconds > 0 ? Environment.TickCount64 + timeoutMilliseconds : long.MaxValue;
        var connection = socket.ConnectAsync(endpoint);
        while (!((IAsyncResult)connection).AsyncWaitHandle.WaitOne(SliceMicroseconds / 1000))
        {
            GuestThreadExecution.Scheduler?.DeliverPendingGuestExceptionIfReady(ctx);
            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }
        }

        connection.GetAwaiter().GetResult();
        return true;
    }
}
