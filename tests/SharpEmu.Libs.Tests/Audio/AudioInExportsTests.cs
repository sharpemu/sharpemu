// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.Host;
using SharpEmu.HLE.Host.Sdl;
using SharpEmu.Libs.Audio;
using Xunit;

namespace SharpEmu.Libs.Tests.Audio;

public sealed class AudioInExportsTests : IDisposable
{
    private const ulong MemoryBase = 0x1_0000_0000;
    private const ulong Destination = MemoryBase + 0x100;
    private readonly FakeCpuMemory _memory = new(MemoryBase, 0x2000);
    private readonly CpuContext _ctx;

    public AudioInExportsTests()
    {
        AudioInExports.ResetForTests();
        _ctx = new CpuContext(_memory, Generation.Gen5);
    }

    [Fact]
    public void HighQualityPortDeliversCapturedStereoAndClosesTheDevice()
    {
        var capture = new FakeCapture(512);
        (int, int, HostPcmFormat) opened = default;
        AudioInExports.SetCaptureFactoryForTests((rate, channels, format) =>
        {
            opened = (rate, channels, format);
            return capture;
        });

        var handle = OpenHq();
        Assert.True(handle > 0);
        Assert.Equal((48000, 2, HostPcmFormat.Signed16), opened);
        Assert.Equal(0, SilentState(handle));
        Assert.Equal(128, Input(handle, Destination));
        var pcm = new byte[513];
        Assert.True(_memory.TryRead(Destination, pcm));
        Assert.All(pcm[..512], value => Assert.Equal(0x5A, value));
        Assert.Equal(0, pcm[512]);

        Assert.Equal(0, Close(handle));
        Assert.True(capture.Disposed);
        Assert.Equal(AudioInExports.ErrorNotOpened, Input(handle, Destination));
    }

    [Fact]
    public void ShortCaptureIsCompletedWithSilence()
    {
        AudioInExports.SetCaptureFactoryForTests((_, _, _) => new FakeCapture(100));
        Assert.True(_memory.TryWrite(Destination, Enumerable.Repeat((byte)0xFF, 512).ToArray()));

        Assert.Equal(128, Input(OpenHq(), Destination));

        var pcm = new byte[512];
        Assert.True(_memory.TryRead(Destination, pcm));
        Assert.All(pcm[..100], value => Assert.Equal(0x5A, value));
        Assert.All(pcm[100..], value => Assert.Equal(0, value));
    }

    [Fact]
    public void PortWithoutAMicrophoneReportsNoDeviceAndReadsSilence()
    {
        AudioInExports.SetCaptureFactoryForTests((_, _, _) => null);
        var handle = OpenHq();

        Assert.Equal(AudioInExports.SilentStateDeviceNone, SilentState(handle));
        Assert.Equal(128, Input(handle, Destination));
    }

    [Fact]
    public void InvalidArgumentsAndHandlesAreRefused()
    {
        AudioInExports.SetCaptureFactoryForTests((_, _, _) => null);

        Assert.Equal(AudioInExports.ErrorInvalidSize, OpenHq(frames: 256));
        Assert.Equal(AudioInExports.ErrorInvalidFrequency, OpenHq(frequency: 16000));
        Assert.Equal(AudioInExports.ErrorInvalidParam, OpenHq(param: 0));
        Assert.Equal(AudioInExports.ErrorInvalidType, OpenHq(type: 6));
        Assert.Equal(AudioInExports.ErrorInvalidHandle, Input(unchecked((int)0x80020002), Destination));
        Assert.Equal(AudioInExports.ErrorInvalidPointer, Input(OpenHq(), 0));
    }

    [Fact]
    public void AutomaticMicrophonePrefersTheOnlyWiredController()
    {
        const string headset = "Mikrofon (Razer Barracuda 2.4)";
        const string pad = "Headset Microphone (DualSense Wireless Controller)";

        Assert.Equal(pad, SdlAudioCapture.ChooseControllerMicrophone([headset, pad]));
        Assert.Null(SdlAudioCapture.ChooseControllerMicrophone([headset]));
        Assert.Null(SdlAudioCapture.ChooseControllerMicrophone([pad, "2- " + pad]));
    }

    public void Dispose() => AudioInExports.ResetForTests();

    private int OpenHq(uint type = 1, uint frames = 128, uint frequency = 48000, uint param = 2)
    {
        _ctx[CpuRegister.Rdi] = 0x10000000;
        _ctx[CpuRegister.Rsi] = type;
        _ctx[CpuRegister.Rdx] = 0;
        _ctx[CpuRegister.Rcx] = frames;
        _ctx[CpuRegister.R8] = frequency;
        _ctx[CpuRegister.R9] = param;
        return AudioInExports.HqOpen(_ctx);
    }

    private int Input(int handle, ulong destination)
    {
        _ctx[CpuRegister.Rdi] = unchecked((uint)handle);
        _ctx[CpuRegister.Rsi] = destination;
        return AudioInExports.Input(_ctx);
    }

    private int SilentState(int handle)
    {
        _ctx[CpuRegister.Rdi] = unchecked((uint)handle);
        return AudioInExports.GetSilentState(_ctx);
    }

    private int Close(int handle)
    {
        _ctx[CpuRegister.Rdi] = unchecked((uint)handle);
        return AudioInExports.Close(_ctx);
    }

    private sealed class FakeCapture(int bytes) : IHostAudioCapture
    {
        public bool Disposed { get; private set; }

        public int Read(Span<byte> destination)
        {
            destination[..bytes].Fill(0x5A);
            return bytes;
        }

        public void Dispose() => Disposed = true;
    }
}
