// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.HLE;
using SharpEmu.HLE.Host;
using SharpEmu.HLE.Host.Sdl;

namespace SharpEmu.Libs.Audio;

public static class AudioInExports
{
    internal const int ErrorInvalidHandle = unchecked((int)0x80260101);
    internal const int ErrorInvalidSize = unchecked((int)0x80260102);
    internal const int ErrorInvalidFrequency = unchecked((int)0x80260103);
    internal const int ErrorInvalidType = unchecked((int)0x80260104);
    internal const int ErrorInvalidPointer = unchecked((int)0x80260105);
    internal const int ErrorInvalidParam = unchecked((int)0x80260106);
    internal const int ErrorPortFull = unchecked((int)0x80260107);
    internal const int ErrorNotOpened = unchecked((int)0x80260109);
    internal const int SilentStateDeviceNone = 1;

    private const int HandleBase = 0x30000000;
    private const int HandleBaseMask = 0x7F000000;
    private const int PortCount = 7;
    private const uint MaximumType = 5;
    private const uint FloatFormat = 0x10;
    private const uint HqFrequency = 48000;
    private const uint HqFrames = 128;
    private const uint HqFormat = 2;

    internal delegate IHostAudioCapture? CaptureFactory(int sampleRate, int channels, HostPcmFormat format);

    private sealed class Port(int frames, int frameBytes, uint frequency)
    {
        private long _nextSilence;

        public object Gate { get; } = new();
        public int Frames { get; } = frames;
        public int ByteLength { get; } = frames * frameBytes;
        public IHostAudioCapture? Capture { get; set; }
        public bool Closed { get; set; }

        public void PaceSilence()
        {
            var now = Stopwatch.GetTimestamp();
            var start = Math.Max(_nextSilence, now);
            _nextSilence = start + (Stopwatch.Frequency * Frames / frequency);
            if (start > now)
            {
                Thread.Sleep(TimeSpan.FromSeconds((double)(start - now) / Stopwatch.Frequency));
            }
        }
    }

    private static readonly Lock PortGate = new();
    private static readonly Port?[] Ports = new Port?[PortCount];
    private static CaptureFactory _openCapture = SdlAudioCapture.TryOpen;

    [SysAbiExport(Nid = "SxQprgjttKE", ExportName = "sceAudioInInit",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceAudioIn")]
    public static int Init(CpuContext ctx) => ctx.SetReturn(0);

    [SysAbiExport(Nid = "5NE8Sjc7VC8", ExportName = "sceAudioInOpen",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceAudioIn")]
    public static int Open(CpuContext ctx) => ctx.SetReturn(OpenPort(ctx));

    [SysAbiExport(Nid = "nya-R5gDYhM", ExportName = "sceAudioInHqOpen",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceAudioIn")]
    public static int HqOpen(CpuContext ctx)
    {
        if ((uint)ctx[CpuRegister.R8] != HqFrequency)
        {
            return ctx.SetReturn(ErrorInvalidFrequency);
        }

        if ((uint)ctx[CpuRegister.Rcx] != HqFrames)
        {
            return ctx.SetReturn(ErrorInvalidSize);
        }

        return ctx.SetReturn((uint)ctx[CpuRegister.R9] != HqFormat ? ErrorInvalidParam : OpenPort(ctx));
    }

    [SysAbiExport(Nid = "LozEOU8+anM", ExportName = "sceAudioInInput",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceAudioIn")]
    public static int Input(CpuContext ctx)
    {
        var result = FindPort((int)ctx[CpuRegister.Rdi], out var port);
        if (result != 0)
        {
            return ctx.SetReturn(result);
        }

        var destination = ctx[CpuRegister.Rsi];
        if (destination == 0)
        {
            return ctx.SetReturn(ErrorInvalidPointer);
        }

        GuestClockHold.WaitWhilePaused();
        Span<byte> pcm = stackalloc byte[port!.ByteLength];
        lock (port.Gate)
        {
            if (port.Closed)
            {
                return ctx.SetReturn(ErrorNotOpened);
            }

            var read = port.Capture?.Read(pcm) ?? 0;
            pcm[read..].Clear();
            if (port.Capture is null)
            {
                port.PaceSilence();
            }
        }

        return ctx.SetReturn(ctx.Memory.TryWrite(destination, pcm) ? port.Frames : ErrorInvalidPointer);
    }

    [SysAbiExport(Nid = "Jh6WbHhnI68", ExportName = "sceAudioInClose",
        Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libSceAudioIn")]
    public static int Close(CpuContext ctx)
    {
        var handle = (int)ctx[CpuRegister.Rdi];
        Port? port;
        lock (PortGate)
        {
            var result = FindPort(handle, out port);
            if (result != 0)
            {
                return ctx.SetReturn(result);
            }

            Ports[handle & 0xFF] = null;
        }

        ClosePort(port!);
        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "BohEAQ7DlUE",
        ExportName = "sceAudioInGetSilentState",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceAudioIn")]
    public static int GetSilentState(CpuContext ctx)
    {
        var result = FindPort((int)ctx[CpuRegister.Rdi], out var port);
        return ctx.SetReturn(result != 0 ? result : port!.Capture is null ? SilentStateDeviceNone : 0);
    }

    private static int OpenPort(CpuContext ctx)
    {
        var type = (uint)ctx[CpuRegister.Rsi];
        var frames = (uint)ctx[CpuRegister.Rcx];
        var frequency = (uint)ctx[CpuRegister.R8];
        var param = (uint)ctx[CpuRegister.R9];
        if (frames is not (128 or 256))
        {
            return ErrorInvalidSize;
        }

        if (frequency is not (16000 or 48000))
        {
            return ErrorInvalidFrequency;
        }

        if (type > MaximumType)
        {
            return ErrorInvalidType;
        }

        if ((uint)ctx[CpuRegister.Rdx] != 0 || (param & ~FloatFormat) > 2)
        {
            return ErrorInvalidParam;
        }

        var channels = (param & 0x0F) == 2 ? 2 : 1;
        var format = (param & FloatFormat) != 0 ? HostPcmFormat.Float32 : HostPcmFormat.Signed16;
        var frameBytes = channels * (format == HostPcmFormat.Float32 ? sizeof(float) : sizeof(short));
        var port = new Port((int)frames, frameBytes, frequency);
        int slot;
        lock (port.Gate)
        {
            lock (PortGate)
            {
                slot = Array.IndexOf(Ports, null);
                if (slot < 0)
                {
                    return ErrorPortFull;
                }

                Ports[slot] = port;
            }

            try
            {
                port.Capture = _openCapture((int)frequency, channels, format);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARN] Microphone unavailable; the game hears silence: {exception.Message}");
            }
        }

        return HandleBase | ((int)type << 16) | slot;
    }

    private static int FindPort(int handle, out Port? port)
    {
        port = null;
        var slot = handle & 0xFF;
        if ((handle & HandleBaseMask) != HandleBase || slot >= PortCount)
        {
            return ErrorInvalidHandle;
        }

        lock (PortGate)
        {
            port = Ports[slot];
        }

        return port is null ? ErrorNotOpened : 0;
    }

    private static void ClosePort(Port port)
    {
        lock (port.Gate)
        {
            port.Closed = true;
            port.Capture?.Dispose();
        }
    }

    internal static void SetCaptureFactoryForTests(CaptureFactory factory) => _openCapture = factory;

    internal static void ResetForTests()
    {
        lock (PortGate)
        {
            foreach (var port in Ports)
            {
                if (port is not null)
                {
                    ClosePort(port);
                }
            }

            Array.Clear(Ports);
        }

        _openCapture = SdlAudioCapture.TryOpen;
    }
}
