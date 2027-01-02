// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.Libs.Ngs2;
using Xunit;

namespace SharpEmu.Libs.Tests.Ngs2;

public sealed partial class Ngs2MixerTests
{
    private const uint Linear = 0;
    private const int StopFadeSamples = 64;

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public void AStoppedGen4VoiceFadesOutBeforeItIsFree(uint eventId)
    {
        QueueEndlessTone();
        Play();
        Assert.Equal(.25f, Render()[0]);
        Gen4Control(_voice, Parameter(6, 12, data => U32(data, 8, eventId)));
        Assert.Equal(FadedTone(StopFadeSamples), RenderWhileInUse(StopFadeSamples));
        Assert.Equal(0u, Gen4StateFlags(48));
        Assert.All(Render(), sample => Assert.Equal(0f, sample));
    }

    [Fact]
    public void AVoiceFollowsItsFadeInAndReleasePoints()
    {
        QueueEndlessTone();
        SetEnvelope([(Linear, 4, 1f), (Linear, 480000, 1f)], [(Linear, 128, 0f)]);
        Play();
        Assert.Equal(new[] { .0625f, .0625f, .125f, .125f, .1875f, .1875f, .25f, .25f }, Render());
        Assert.All(Render(), sample => Assert.Equal(.25f, sample));
        Control(_voice, Parameter(6, 12, data => U32(data, 8, 2)));
        Assert.Equal(FadedTone(128)[..128], RenderWhileInUse(64));
        Assert.Equal(3u, Gen4StateFlags(48));
        Assert.Equal(BitConverter.SingleToUInt32Bits(.5f), Read32(Params + 4));
        Control(_voice, Parameter(6, 12, data => U32(data, 8, 2)));
        Assert.Equal(FadedTone(128)[128..], RenderWhileInUse(64));
        Assert.Equal(9u, Gen4StateFlags(48));
        Assert.All(Render(), sample => Assert.Equal(0f, sample));
    }

    [Fact]
    public void ANewFormatDropsTheFadePointsOfThePreviousSound()
    {
        QueueEndlessTone();
        SetEnvelope([(Linear, 480000, 1f)], [(Linear, 480000, 0f)]);
        QueueEndlessTone();
        Play();
        Assert.All(Render(), sample => Assert.Equal(.25f, sample));
    }

    [Theory]
    [InlineData(33u, 0u, 0x804A8070u)]
    [InlineData(1u, 32u, 0x804A8070u)]
    [InlineData(1u, 0u, 0x804A8074u)]
    public void InvalidFadePointsAreRejected(uint forward, uint release, uint error)
    {
        QueueEndlessTone();
        Write(Params + 0x400, new byte[] { 6, 0, 0, 0 });
        Write(Params, Parameter(0x10000006, 24, data =>
        {
            U32(data, 8, forward); U32(data, 12, release); U64(data, 16, Params + 0x400);
        }));
        Assert.Equal(unchecked((int)error), InvokeControl(_voice, Params));
    }

    [Fact]
    public void AVolumeChangeIsSpreadAcrossTheNextGrain()
    {
        QueueEndlessTone();
        Play();
        Assert.All(Render(), sample => Assert.Equal(.25f, sample));
        SetVolume(.5f);
        Assert.Equal(new[] { .25f, .25f, .21875f, .21875f, .1875f, .1875f, .15625f, .15625f }, Render());
        Assert.All(Render(), sample => Assert.Equal(.125f, sample));
        SetVolume(0f);
        Assert.Equal(new[] { .125f, .125f, .09375f, .09375f, .0625f, .0625f, .03125f, .03125f }, Render());
        Assert.All(Render(), sample => Assert.Equal(0f, sample));
        SetVolume(1f);
        Assert.Equal(new[] { 0f, 0f, .0625f, .0625f, .125f, .125f, .1875f, .1875f }, Render());
    }

    [Fact]
    public void QueuedAdpcmBlocksContinueWithTheFilterHistoryOfThePreviousBlock()
    {
        const float Scale = 4096f / 16;
        float[] filter = [-8237f / 8192, -2596f / 8192, -2071f / 8192, 227f / 8192];
        var unit = Enumerable.Repeat((byte)0x3E, Ngs2VagDecoder.UnitBytes).ToArray();
        unit[0] = 0x54;
        unit[1] = 0x20;
        Write(Samples, unit);
        Write(Samples + 0x100, unit);
        var history = new float[4];
        var expected = new float[2 * 2 * Ngs2VagDecoder.UnitSamples];
        for (var i = 0; i < expected.Length / 2; i++)
        {
            var sample = (i % 2 == 0 ? -2 : 3) * Scale;
            for (var tap = 0; tap < history.Length; tap++) sample += history[tap] * filter[tap];
            history = [sample, history[0], history[1], history[2]];
            expected[2 * i] = expected[2 * i + 1] = MathF.Round(sample) / 32768f;
        }

        Control(_voice, Parameter(0x10000000, 40, data => Format(0x1c, 1, 48000).CopyTo(data, 8)));
        Block(Blocks, 0, Ngs2VagDecoder.UnitBytes, Ngs2VagDecoder.UnitSamples);
        Block(Blocks + 40, 0x100, Ngs2VagDecoder.UnitBytes, Ngs2VagDecoder.UnitSamples);
        QueueBlocks(2);
        Play();
        var actual = Enumerable.Range(0, Ngs2VagDecoder.UnitSamples / 2).SelectMany(_ => Render()).ToArray();
        for (var i = 0; i < expected.Length; i++) Assert.Equal(expected[i], actual[i], 4);
    }

    [Fact]
    public void AdpcmVoicesReportTheCompressedBytesTheyHaveRead()
    {
        Control(_voice, Parameter(0x10000000, 40, data => Format(0x1c, 1, 48000).CopyTo(data, 8)));
        Write(Samples, new byte[3 * Ngs2VagDecoder.UnitBytes]);
        Block(Blocks, 0, 3 * Ngs2VagDecoder.UnitBytes, 3 * Ngs2VagDecoder.UnitSamples);
        QueueBlocks(1);
        Play();
        Render();
        Assert.Equal(3u, Gen4StateFlags(48));
        Assert.Equal(4UL, Read64(Params + 16));
        Assert.Equal(3UL * Ngs2VagDecoder.UnitBytes, Read64(Params + 24));
    }

    private void QueueEndlessTone()
    {
        Setup();
        Pcm(8192, 8192, 8192, 8192);
        Block(Blocks, 0, 8, 4, repeats: uint.MaxValue);
        QueueBlocks(1);
    }

    private void QueueBlocks(uint count) => Control(_voice, Parameter(0x10000001, 32, data =>
    {
        U64(data, 8, Samples); U32(data, 16, 1); U32(data, 20, count); U64(data, 24, Blocks);
    }));

    private void SetVolume(float volume) =>
        Control(_voice, Parameter(2, 16, data => BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(12), volume)));

    private void SetEnvelope((uint Curve, uint Samples, float Height)[] forward, (uint Curve, uint Samples, float Height)[] release)
    {
        var points = forward.Concat(release).ToArray();
        var data = new byte[points.Length * 12];
        for (var i = 0; i < points.Length; i++)
        {
            U32(data, i * 12, points[i].Curve);
            U32(data, i * 12 + 4, points[i].Samples);
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 12 + 8), points[i].Height);
        }
        Write(Params + 0x400, data);
        Control(_voice, Parameter(0x10000006, 24, parameter =>
        {
            U32(parameter, 8, (uint)forward.Length); U32(parameter, 12, (uint)release.Length); U64(parameter, 16, Params + 0x400);
        }));
    }

    private float[] RenderWhileInUse(int samples) => Enumerable.Range(0, samples / 4).SelectMany(_ =>
    {
        Assert.Equal(3u, Gen4StateFlags(48));
        return Render();
    }).ToArray();

    private static float[] FadedTone(int samples) => Enumerable.Range(1, samples)
        .SelectMany(i => new[] { .25f * (1f - i / (float)samples), .25f * (1f - i / (float)samples) }).ToArray();
}
