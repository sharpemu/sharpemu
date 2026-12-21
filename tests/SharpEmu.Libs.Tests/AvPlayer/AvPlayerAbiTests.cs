// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Diagnostics;
using SharpEmu.HLE;
using SharpEmu.Libs.AvPlayer;
using Xunit;

namespace SharpEmu.Libs.Tests.AvPlayer;

public sealed class AvPlayerAbiTests
{
    [Theory]
    [InlineData(true, 0x1000UL, true)]
    [InlineData(false, 0UL, true)]
    [InlineData(true, 0UL, true)]
    [InlineData(false, 0x1000UL, false)]
    public void APlayerWithoutAnEventCallbackStartsOnItsOwn(bool autoStartRequested, ulong eventCallback, bool expected)
    {
        // Only a title that registers an event callback can see the ready state and call Start;
        // without one the player plays by itself, ends, and reports inactive.
        Assert.Equal(expected, AvPlayerExports.StartsAutomatically(autoStartRequested, eventCallback));
    }

    [Theory]
    [InlineData(Generation.Gen4, false, 108UL)]
    [InlineData(Generation.Gen5, false, 108UL)]
    [InlineData(Generation.Gen4, true, 164UL)]
    [InlineData(Generation.Gen5, true, 116UL)]
    public void InitAutoStartOffsetMatchesGeneration(
        Generation generation,
        bool extended,
        ulong expected)
    {
        Assert.Equal(expected, AvPlayerExports.GetAutoStartOffset(generation, extended));
    }

    [Theory]
    [InlineData(Generation.Gen4, false, 104UL)]
    [InlineData(Generation.Gen5, false, 104UL)]
    [InlineData(Generation.Gen4, true, 600UL)]
    [InlineData(Generation.Gen5, true, 552UL)]
    public void InitVideoBufferCountOffsetMatchesGeneration(
        Generation generation,
        bool extended,
        ulong expected)
    {
        Assert.Equal(
            expected,
            AvPlayerExports.GetOutputVideoFrameBufferCountOffset(
                generation,
                extended));
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(7, 7)]
    [InlineData(16, 16)]
    [InlineData(17, 2)]
    public void VideoBufferCountUsesTheDocumentedRange(int requested, int expected)
    {
        Assert.Equal(
            expected,
            AvPlayerExports.NormalizeOutputVideoFrameBufferCount(requested));
    }

    [Theory]
    [InlineData(0u, true)]
    [InlineData(1u, true)]
    [InlineData(2u, false)]
    [InlineData(uint.MaxValue, false)]
    public void AvSyncModeRejectsUnknownValues(uint mode, bool expected)
    {
        Assert.Equal(expected, AvPlayerExports.IsValidAvSyncMode(mode));
    }

    [Fact]
    public void DefaultSyncUsesDeliveredAudioAsTheVideoClock()
    {
        Assert.Equal(
            0,
            AvPlayerExports.CalculateExpectedDefaultSyncVideoFrame(
                hasAudio: true,
                deliveredAudioFrameCount: 0,
                internalClockSeconds: 10,
                framesPerSecond: 60));
        Assert.Equal(
            1,
            AvPlayerExports.CalculateExpectedDefaultSyncVideoFrame(
                hasAudio: true,
                deliveredAudioFrameCount: 1,
                internalClockSeconds: 10,
                framesPerSecond: 60));
    }

    [Fact]
    public void DefaultSyncRunsOnAtRealTimeOnceTheAudioHasEnded()
    {
        // A 59.94 fps clip of 1,081 frames whose audio ends after 845 blocks (18.027 s): the audio
        // clock stops on frame 1,080, one short of the read that reports the end of the video.
        Assert.Equal(
            1080,
            AvPlayerExports.CalculateExpectedDefaultSyncVideoFrame(
                hasAudio: true,
                deliveredAudioFrameCount: 845,
                internalClockSeconds: 30,
                framesPerSecond: 59.94));
        Assert.Equal(
            1083,
            AvPlayerExports.CalculateExpectedDefaultSyncVideoFrame(
                hasAudio: true,
                deliveredAudioFrameCount: 845,
                internalClockSeconds: 30,
                framesPerSecond: 59.94,
                secondsSinceAudioEnded: 0.05));
    }

    [Fact]
    public void CurrentTimeRunsOnOnceTheAudioHasEnded()
    {
        // 845 blocks of 1,024 samples at 48 kHz end at 18.026 s; half a second later the time has moved on.
        Assert.Equal(18_026UL, AvPlayerExports.DefaultSyncElapsedMilliseconds(845, secondsSinceAudioEnded: 0));
        Assert.Equal(18_526UL, AvPlayerExports.DefaultSyncElapsedMilliseconds(845, secondsSinceAudioEnded: 0.5));
    }

    [Fact]
    public void AudioEndIsTimedFromItsFirstFailedRead()
    {
        Assert.Equal(0, AvPlayerExports.SecondsSinceAudioEnded(audioEndedSeconds: -1, clockSeconds: 12));
        Assert.Equal(0.5, AvPlayerExports.SecondsSinceAudioEnded(audioEndedSeconds: 18, clockSeconds: 18.5));
        Assert.Equal(18, AvPlayerExports.NoteAudioEnd(audioEndedSeconds: -1, clockSeconds: 18));
        Assert.Equal(18, AvPlayerExports.NoteAudioEnd(audioEndedSeconds: 18, clockSeconds: 25));
    }

    [Fact]
    public void DeliveredAudioEndsWhenEveryBlockReadHasPlayedOut()
    {
        // Eight blocks of 21.3 ms read together at 0.2 s play until 0.371 s.
        var ended = -1.0;
        for (var block = 0; block < 8; block++)
        {
            ended = AvPlayerExports.NoteAudioRead(ended, clockSeconds: 0.2);
        }
        Assert.Equal(0.371, ended, 3);

        Assert.Equal(0.521, AvPlayerExports.NoteAudioRead(ended, clockSeconds: 0.5), 3);
        Assert.Equal(0.3, AvPlayerExports.NoteAudioEnd(ended, clockSeconds: 0.3));
    }

    [Fact]
    public void DefaultVideoOnlySyncUsesTheInternalClock()
    {
        Assert.Equal(
            90,
            AvPlayerExports.CalculateExpectedDefaultSyncVideoFrame(
                hasAudio: false,
                deliveredAudioFrameCount: 0,
                internalClockSeconds: 3,
                framesPerSecond: 30));
    }

    [Theory]
    [InlineData(Generation.Gen4, 40)]
    [InlineData(Generation.Gen5, 32)]
    public void LegacyStreamInfoSizeMatchesGeneration(
        Generation generation,
        int expected)
    {
        Assert.Equal(expected, AvPlayerExports.GetLegacyStreamInfoSize(generation));
    }

    [Theory]
    [InlineData(Generation.Gen4, 0u, 0u)]
    [InlineData(Generation.Gen4, 1u, 1u)]
    [InlineData(Generation.Gen5, 0u, 1u)]
    [InlineData(Generation.Gen5, 1u, 2u)]
    public void StreamTypeMatchesGeneration(
        Generation generation,
        uint streamIndex,
        uint expected)
    {
        Assert.Equal(expected, AvPlayerExports.GetStreamType(generation, streamIndex));
    }

    [Fact]
    public void Gen5StreamInfoExCarriesVideoColorMetadata()
    {
        var info = new byte[104];

        AvPlayerExports.WriteGen5StreamInfoEx(
            info,
            streamType: 1,
            width: 3840,
            height: 2160,
            framesPerSecond: 59.94,
            durationMilliseconds: 8_508,
            aspectRatio: 16f / 9f,
            videoFullRange: true,
            colorPrimaries: 9,
            transferCharacteristics: 16);

        Assert.Equal(16f / 9f, BinaryPrimitives.ReadSingleLittleEndian(info.AsSpan(24)));
        Assert.Equal(1, info[58]);
        Assert.Equal(59.94, BinaryPrimitives.ReadDoubleLittleEndian(info.AsSpan(0x40)));
        Assert.Equal(9u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(0x48)));
        Assert.Equal(16u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(0x4C)));
        Assert.Equal(8_508UL, BinaryPrimitives.ReadUInt64LittleEndian(info.AsSpan(0x60)));
    }

    [Fact]
    public void Gen5StreamInfoExCarriesAudioFormat()
    {
        var info = new byte[104];

        AvPlayerExports.WriteGen5AudioStreamInfoEx(
            info,
            streamType: 2,
            channelCount: 2,
            sampleRate: 48_000,
            durationMilliseconds: 38_767);

        Assert.Equal(104UL, BinaryPrimitives.ReadUInt64LittleEndian(info));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(8)));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(info.AsSpan(16)));
        Assert.Equal(48_000u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(20)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(24)));
        Assert.Equal(38_767UL, BinaryPrimitives.ReadUInt64LittleEndian(info.AsSpan(0x60)));
    }

    [Fact]
    public void Gen5FrameInfoExCarriesPitchCropAndFrameRate()
    {
        var info = new byte[104];

        AvPlayerExports.WriteVideoFrameInfo(
            info,
            Generation.Gen5,
            extended: true,
            bufferAddress: 0x1234_5000,
            timestamp: 2_903,
            width: 378,
            visibleWidth: 378,
            height: 150,
            pitch: 512,
            framesPerSecond: 29.97,
            aspectRatio: 2.52f,
            videoFullRange: true,
            colorPrimaries: 1,
            transferCharacteristics: 16);

        Assert.Equal(0x1234_5000UL, BinaryPrimitives.ReadUInt64LittleEndian(info));
        Assert.Equal(2_903UL, BinaryPrimitives.ReadUInt64LittleEndian(info.AsSpan(16)));
        Assert.Equal(378u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(24)));
        Assert.Equal(150u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(28)));
        Assert.Equal(2.52f, BinaryPrimitives.ReadSingleLittleEndian(info.AsSpan(32)));
        Assert.Equal(134u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(48)));
        Assert.Equal(512u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(60)));
        Assert.Equal(8, info[64]);
        Assert.Equal(8, info[65]);
        Assert.Equal(1, info[66]);
        Assert.Equal(29.97, BinaryPrimitives.ReadDoubleLittleEndian(info.AsSpan(0x48)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(0x50)));
        Assert.Equal(16u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(0x54)));
    }

    [Fact]
    public void FallbackFrameValidationUsesTheDecodedDimensions()
    {
        var fullHdFrame = new byte[1920 * 1080 * 4];

        Assert.True(AvPlayerExports.IsValidBgraFrame(fullHdFrame, 1920, 1080));
        Assert.False(AvPlayerExports.IsValidBgraFrame(fullHdFrame, 3840, 2160));
        Assert.False(AvPlayerExports.IsValidBgraFrame(fullHdFrame, 0, 1080));
    }

    [Fact]
    public void PosterSuppressesTheDuplicateFirstHostDecodedFrame()
    {
        var skipFirstDecodedFrame = true;

        Assert.False(AvPlayerExports.ShouldPublishFallbackPlaybackFrame(
            advanced: true,
            hasPresentation: true,
            ref skipFirstDecodedFrame));
        Assert.False(skipFirstDecodedFrame);

        Assert.True(AvPlayerExports.ShouldPublishFallbackPlaybackFrame(
            advanced: true,
            hasPresentation: true,
            ref skipFirstDecodedFrame));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void CompletedFallbackIsReleasedAtGuestEndOfStream(
        bool fallbackCompleted,
        bool guestEndOfStream,
        bool expected)
    {
        var completedTicks = Stopwatch.GetTimestamp();
        Assert.Equal(
            expected,
            AvPlayerExports.ShouldReleaseCompletedFallback(
                fallbackCompleted,
                guestEndOfStream,
                completedTicks,
                completedTicks));
    }

    /// <summary>
    /// A title that pauses its player after the poster frame never reaches end
    /// of stream, so the hold must expire on its own; otherwise the last movie
    /// image stays pinned over everything the game renders next.
    /// </summary>
    [Fact]
    public void CompletedFallbackHoldExpiresWithoutGuestEndOfStream()
    {
        var completedTicks = Stopwatch.GetTimestamp();
        Assert.False(
            AvPlayerExports.ShouldReleaseCompletedFallback(
                fallbackPlaybackCompleted: true,
                guestEndOfStream: false,
                completedTicks,
                completedTicks + (Stopwatch.Frequency / 10)));
        Assert.True(
            AvPlayerExports.ShouldReleaseCompletedFallback(
                fallbackPlaybackCompleted: true,
                guestEndOfStream: false,
                completedTicks,
                completedTicks + (Stopwatch.Frequency * 2)));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void PendingFallbackCompletionWaitsForLoopingToStop(
        bool completionPending,
        bool looping,
        bool expected)
    {
        Assert.Equal(
            expected,
            AvPlayerExports.ShouldCompleteGuestPlaybackAfterFallback(
                completionPending,
                looping));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void FallbackPresentationFollowsGuestPlaybackState(
        bool started,
        bool paused,
        bool expected)
    {
        Assert.Equal(
            expected,
            AvPlayerExports.ShouldPresentFallback(started, paused));
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, false)]
    public void CompletedFallbackCannotCreateFrozenPoster(
        bool fallbackAttempted,
        bool fallbackRunning,
        bool hasPresentation,
        bool expected)
    {
        Assert.Equal(
            expected,
            AvPlayerExports.ShouldCreateFallbackPoster(
                fallbackAttempted,
                fallbackRunning,
                hasPresentation));
    }
}

public sealed class Videodec2PictureInfoAbiTests
{
    [Fact]
    public void DimensionsPreservePitchAndAdjacentFields()
    {
        const ulong address = 0x100000000;
        var memory = new FakeCpuMemory(address, 0x100);
        var context = new CpuContext(memory, Generation.Gen5);
        var expected = Enumerable.Repeat((byte)0xab, 0x38).ToArray();
        Assert.True(memory.TryWrite(address, expected));
        Assert.True(SharpEmu.Libs.Codec.Videodec2Exports.TryWritePictureDimensions(context, address, 1920, 1080));
        BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(0x10), 1920);
        BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(0x18), 1080);
        var actual = new byte[expected.Length];
        Assert.True(memory.TryRead(address, actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoPicturePreservesSizeAndClearsTheReadyField(bool flush)
    {
        const ulong address = 0x100000000;
        var memory = new FakeCpuMemory(address, 0x100);
        var context = new CpuContext(memory, Generation.Gen5);
        var initial = Enumerable.Repeat((byte)0xab, 0x48).ToArray();
        BinaryPrimitives.WriteUInt64LittleEndian(initial, 0x48);
        Assert.True(memory.TryWrite(address, initial));
        context[CpuRegister.Rdi] = ulong.MaxValue;
        context[flush ? CpuRegister.Rdx : CpuRegister.Rcx] = address;
        // Both calls receive the frame buffer, whose accepted flag they clear.
        context[flush ? CpuRegister.Rsi : CpuRegister.Rdx] = address + 0x60;
        Assert.Equal(0, flush
            ? SharpEmu.Libs.Codec.Videodec2Exports.Videodec2Flush(context)
            : SharpEmu.Libs.Codec.Videodec2Exports.Videodec2Decode(context));
        var actual = new byte[initial.Length];
        Assert.True(memory.TryRead(address, actual));
        // No picture clears the ready flag, the error flag and the picture count.
        initial.AsSpan(8, 4).Clear();
        Assert.Equal(initial, actual);
    }
}
