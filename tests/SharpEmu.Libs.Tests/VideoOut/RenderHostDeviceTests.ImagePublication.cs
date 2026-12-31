// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Silk.NET.Vulkan;
using System.Reflection;
using Xunit;
using SharpEmu.ShaderCompiler.Vulkan;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed partial class RenderHostDeviceTests
{
    // Programs of a slice read or write some bytes of an image the card has written, as a buffer. The join publishes the image in front of the segment, and
    // everything ends as after the render thread's own recording. An item that comes behind other users of those bytes begins a segment.
    [Theory]
    [InlineData("read, others", ";", 0)]
    [InlineData("others, read", ";", 0)]
    [InlineData("others, write", ";", 0)]
    [InlineData("others, format", ";", 0)]
    // The one in front reads more than the image. That leaves the image its contents, and finds what the memory held before.
    [InlineData("others, window, read", ";;", 0)]
    [InlineData("others, draw, read", ";;", 0)]
    // Two slices are recorded at the same time, so the worker of the second does not know of the draw, or of the image it makes.
    [InlineData("others, draw, cut, others, read", ";;", 0)]
    [InlineData("others, draw, cut, others, write", ";;", 0)]
    [InlineData("others, draw, cut, others, format", ";;", 0)]
    [InlineData("others, draw, cut, others, window, read", ";;", 10)]
    [InlineData("others, make, cut, others, read", "image lookup;;", 10)]
    public void TheJoinPublishesImagesUnderTheAccessesOfASegment(string items, string reasons, int inline)
    {
        if (!Ready()) return;
        var own = RunOverImages(items, refused: true);
        var joined = RunOverImages(items, refused: false);
        Assert.Equal(own.Words, joined.Words);
        Assert.Contains(items.Contains("cut") || items.Contains("draw") ? 0xFF0000FFu : 0x55555555u, joined.Words);
        Assert.Equal((reasons, inline), (joined.Reasons, joined.Inline));
    }

    // The card has drawn the image, three rows of blocks. The row that a program writes to goes to the buffer in front of the segment and returns to the image
    // behind it. Accesses by buffer find it in between, a use of the image waits. The image keeps its bytes unless something else writes to them.
    [Theory]
    [InlineData("others, format start", ";", true, 3u)]
    [InlineData("others, format, read, others, format start", ";", true, 3u)]
    [InlineData("others, format start, sample", ";;", true, 3u)]
    [InlineData("others, format, write", ";", false, 6u)]
    public void ARowThatAProgramWritesReturnsToItsImageBehindTheSegment(string items, string reasons, bool owned, uint written)
    {
        if (!Ready()) return;
        var own = RunOverImages(items, refused: true, tiled: true);
        var joined = RunOverImages(items, refused: false, tiled: true);
        Assert.Equal(own.Words, joined.Words);
        Assert.Equal(owned ? 1u : 0, joined.Words[^1]);
        Assert.Contains(written, joined.Words[3..]);
        Assert.Equal(items.Contains("sample") ? BitConverter.SingleToUInt32Bits(3 / 255f) : 0, joined.Words[2]);
        Assert.Equal((reasons, 0), (joined.Reasons, joined.Inline));
    }

    // A program adds a word to bytes of an image the card has written. The worker has bound that buffer when it finds a reason to leave the program to the
    // render thread: it also writes bytes that the stream has stored to in the same segment, or it reads the image itself. The segment in front of the program
    // takes neither its publication nor its write, so the image is still published in front of it.
    [Theory]
    [InlineData("others, write beside a store", "slice store write", 0x55555558u)]
    // The texel 0x55555555 reads as a third, whose bits the program adds.
    [InlineData("others, sample into itself", "image over a buffer write", 0x55555555u + 0x3EAAAAABu)]
    public void AProgramLeftBehindItsFirstWriteStillFindsTheImageUnderIt(string items, string reason, uint sum)
    {
        if (!Ready()) return;
        var own = RunOverImages(items, refused: true);
        var joined = RunOverImages(items, refused: false);
        Assert.Contains(reason, joined.Reasons);
        Assert.Equal(sum, own.Words[3]);
        Assert.Equal(own.Words, joined.Words);
    }

    // The image stands aside for another one in its memory. A slice that samples it brings it back at the join. Only a read behind that finds its bytes, one in
    // front finds what the memory held before, and as long as nothing brings it back it costs nothing.
    [Theory]
    [InlineData("others, sample, read", ";;", 0x55555555u)]
    [InlineData("others, read, sample", ";;", 0x20202020u)]
    [InlineData("others, read", ";", 0x20202020u)]
    public void AnImageSetAsideIsPublishedBehindTheUseThatBringsItBack(string items, string reasons, uint read)
    {
        if (!Ready()) return;
        var own = RunOverImages(items, refused: true, aside: true);
        var joined = RunOverImages(items, refused: false, aside: true);
        Assert.Equal(read, own.Words[0]);
        Assert.Equal(own.Words, joined.Words);
        Assert.Equal((reasons, 0), (joined.Reasons, joined.Inline));
    }

    // One memory has two images of different layouts. A use of one takes over what an item in front stored through the other, also in the same slice.
    [Theory]
    [InlineData("others, store, sample", ";;", 1f)]
    // A store behind the sample stays in the segment, and the next sample begins one.
    [InlineData("others, sample, store, sample", ";;", 1f / 3, 1f)]
    [InlineData("others, store, cut, others, sample", ";;", 1f)]
    // From the third time on the stage is remembered with its images.
    [InlineData("others, sample, others, sample, others, sample, store, sample", ";;", 1f / 3, 1f / 3, 1f / 3, 1f)]
    // A program that uses both itself stays where it is.
    [InlineData("others, exchange", ";", 1f / 3)]
    [InlineData("others, exchange, sample", ";;", 1f / 3, 1f)]
    [InlineData("others, exchange, exchange", ";;", 1f / 3, 1f)]
    public void AnImageTakesOverWhatTheOtherImageOfItsSurfaceGotInTheSameSlice(string items, string reasons, params float[] samples) =>
        SampleOneImageAndStoreToTheOther(items, reasons, 0, samples, row: false);

    // The images are the 1D and the 2D one of a single row. A store to one leaves the other stale, so nobody takes that again: not the join of a use that was
    // recorded in front of the store, not a worker behind it.
    [Theory]
    [InlineData("others, store, sample", ";;", 1, 1f)]
    [InlineData("others, sample, cut, others, store, cut, others, sample", ";;;", 9, 32f / 255, 1f)]
    [InlineData("others, sample, store, join, others, sample", ";image lookup;", 1, 32f / 255, 1f)]
    public void TheStaleImageOfASingleRowIsNotSampledAgain(string items, string reasons, int inline, params float[] samples) =>
        SampleOneImageAndStoreToTheOther(items, reasons, inline, samples, row: true);

    private void SampleOneImageAndStoreToTheOther(string items, string reasons, int inline, float[] samples, bool row)
    {
        if (!Ready()) return;
        var own = RunOverImages(items, refused: true, pair: true, row: row);
        var joined = RunOverImages(items, refused: false, pair: true, row: row);
        Assert.Equal(samples.Aggregate(0u, static (sum, value) => sum + BitConverter.SingleToUInt32Bits(value)), own.Words[2]);
        Assert.Equal(own.Words, joined.Words);
        Assert.Equal((reasons, inline), (joined.Reasons, joined.Inline));
    }

    // A program reads an image and stores to its memory as a buffer, or the other way round. It finds that when it runs once more, also right behind itself,
    // where a dispatch keeps its bindings. The first two store what they have read, a third, so the texel is 0xAB then.
    [Theory]
    [InlineData("others, update, update", 0x3EAAAAABu, 0x3F2BABACu)]
    [InlineData("others, update raw, update raw", 0x3EAAAAABu, 0x3F2BABACu)]
    [InlineData("others, reflect, reflect", 0x55555555u, 0u)]
    public void ARepeatedProgramFindsWhatItHasStoredToTheMemoryOfItsImage(string items, uint first, uint second)
    {
        if (!Ready()) return;
        Assert.Equal((first + second, first + second), (RunOverImages(items, refused: true).Words[2], RunOverImages(items, refused: false).Words[2]));
    }

    private (string Reasons, int Inline, uint[] Words) RunOverImages(string items, bool refused, bool aside = false, bool pair = false, bool row = false,
        bool tiled = false)
    {
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        const ulong mapped = 0x40000, window = 0x38000;
        ulong Map() => harness.MapBacked(mapped, ReadWrite);
        var (vertices, sums, word, apart, filled, drawn) = (Map(), Map(), Map(), Map(), Map(), Map());
        // Three rows of tiled blocks, so the render thread publishes some of them alone.
        var target = RegisterWords.Color(drawn, 128, 384, GuestTileMode.RenderTarget, sliceStart: 0, sliceMax: 0, depth: 1);
        var image = tiled || items.Contains("draw") || items.Contains("make") ? drawn : filled;
        var owner = ResourceSlotIdentifier.Invalid;
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        harness.Write(filled, Enumerable.Repeat((byte)0x20, 0x8000).ToArray());
        harness.Write(word, BitConverter.GetBytes(3));
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var (inline, reasons, programs, kept) = (0, "", 0, 0u);
        presenter.Run(() =>
        {
            var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices, interpolationShader: SpirvFixedShaders.CreateSolidFragment(1f, 0f, 0f, 1f),
                vertexShader: CreatePositionVertexShader());
            if (tiled || items.Contains("draw"))
            {
                new RenderExecutor(presenter.RenderHost, provider).DrawAuto(1, Banks(target), Draw());
                var request = ImageRequestBuilders.ColorTarget(target, 0xF, 0, ignoreTargetMask: false)!.Value.Request;
                owner = harness.Images.FindImage(ref request);
                // As behind a frame that has published it.
                if (!tiled) harness.Images.GetImage(owner).ClearGpuModified();
            }
            else if (image == filled)
            {
                if (row)
                {
                    foreach (var type in new[] { GuestImageType.Color2D, GuestImageType.Color1D })
                        MakeImage(harness, filled, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm, height: 1, type: type);
                }
                else
                {
                    if (pair) MakeImage(harness, filled, Format.R8Uint, GuestPixelFormat.Bits8UInt, 256, 1);
                    MakeFilledImage(harness, filled, 1f / 3, aside);
                }
            }

            foreach (var memory in new[] { sums, word, apart, filled, drawn }) harness.Cache.ObtainBuffer(memory, mapped, isWritten: false, allowStream: false);
            harness.Cache.RefreshSnapshot();
            var sink = new SliceDrawSink();
            var resolve = new RenderExecutor(presenter.RenderHost, provider, sink);
            using var cutter = new ShortSliceTests.Cutter(presenter, record: item =>
            {
                inline++;
                translation.RunDeferred(item);
            });
            // The guest waits between the items.
            var syncs = 0;
            uint[] Word(ulong address) => [(uint)address, (uint)(address >> 32), 4, 0];
            void Add(ulong from, uint bytes, ulong to, int times = 1, bool formatted = false)
            {
                var stage = MakeAddWordStage(presenter, from, bytes, to, (ulong)(3 + programs++), out var module, formatted);
                for (syncs++; times > 0; times--) cutter.Add(ShortSliceTests.DispatchOf(stage, module, guestSyncs: syncs));
            }

            // An item that comes again has the same stage, whose uses its worker has noted in the segment.
            var stages = new Dictionary<string, (ShaderStageResources Stage, ShaderProgram Module)>();
            void UseImages(string item)
            {
                if (!stages.TryGetValue(item, out var made))
                {
                    var program = item switch
                    {
                        "sample" or "sample into itself" => Program(Image(0, "ImageLoad", 4, dimension: row ? 0u : 1, dmask: 1), BufferAtomicAdd(8, 0), EndProgram(16)),
                        "update" or "update raw" => Program(Image(0, "ImageLoad", 4, dmask: 1), BufferAtomicAdd(8, 0), BufferStore(16, 12, formatted: item == "update"), EndProgram(24)),
                        "reflect" => Program(BufferLoad(0, 12), BufferAtomicAdd(8, 0), MoveVector(16, 4, 0), Image(24, "ImageStore", 4, dmask: 1), EndProgram(32)),
                        "store" => Program(MoveVector(0, 4, row ? BitConverter.SingleToUInt32Bits(1f) : 0xFF), Image(8, "ImageStore", 12, dmask: 1), EndProgram(16)),
                        _ => Program(Image(0, "ImageLoad", 4, dmask: 1), BufferAtomicAdd(8, 0), MoveVector(16, 4, 0xFF), Image(24, "ImageStore", 12, dmask: 1), EndProgram(32)),
                    };
                    uint[][] images = row
                        ? [RegisterWords.Texture(image, GuestPixelFormat.Bits8_8_8_8UNorm, 64, 1, GuestImageType.Color1D), RegisterWords.Texture(image, GuestPixelFormat.Bits8_8_8_8UNorm, 64, 1)]
                        : [tiled ? RegisterWords.Texture(image, GuestPixelFormat.Bits8_8_8_8UNorm, 128, 384, tile: GuestTileMode.RenderTarget)
                            : RegisterWords.Texture(image, GuestPixelFormat.Bits8_8_8_8UNorm, 64, 64), RegisterWords.Texture(image, GuestPixelFormat.Bits8UInt, 256, 64)];
                    if (item is "update" or "update raw" or "reflect") images[1] = [(uint)image, (uint)(image >> 32), 4, item == "update" ? 20u << 12 | 4 : 0];
                    stages[item] = made = (ShortSliceTests.MakeAtomicAddStage(presenter, 0, out var module, program,
                        userData: [.. Word(item == "sample into itself" ? image + 0x100 : sums + 8), .. images[0], .. images[1]], programId: (ulong)(3 + programs++)), module);
                }

                cutter.Add(ShortSliceTests.DispatchOf(made.Stage, made.Module, guestSyncs: ++syncs));
            }

            void Join()
            {
                cutter.AsProducer(host.FlushSlice);
                foreach (var (_, done, slice) in cutter.Cut())
                {
                    Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
                    foreach (var segment in (System.Collections.IEnumerable)slice.GetType().GetField("Segments")!.GetValue(slice)!)
                        reasons += segment.GetType().GetField("SerialReason")!.GetValue(segment) + ";";
                    if (refused) RefuseRecordings(slice);
                }

                cutter.Run();
            }

            cutter.BindToPresenter();
            try
            {
                foreach (var item in items.Split(", "))
                {
                    switch (item)
                    {
                        case "read": Add(image + 0x100, 4, sums); break;
                        case "write": Add(word, 4, image + 0x100); break;
                        case "format": Add(word, 4, image + 0x100, formatted: true); break;
                        case "format start": Add(word, 4, image, formatted: true); break;
                        case "window": Add(image, (uint)window, sums + 4); break;
                        case "sample" or "sample into itself" or "store" or "exchange" or "update" or "update raw" or "reflect": UseImages(item); break;
                        case "write beside a store":
                            cutter.Write(apart + 0x2000, 7, 0, 0, 0);
                            cutter.Add(ShortSliceTests.DispatchOf(ShortSliceTests.MakeAtomicAddStage(presenter, 0, out var both,
                                Program(BufferLoad(0, 0), BufferAtomicAdd(8, 4), BufferAtomicAdd(16, 8), EndProgram(24)),
                                userData: [.. Word(word), .. Word(image + 0x100), .. Word(apart + 0x2000)], programId: (ulong)(3 + programs++)), both, guestSyncs: ++syncs));
                            break;
                        // The workers get no slice of fewer items.
                        case "others": Add(apart, 4, apart + 0x1000, times: 8); break;
                        case "cut": cutter.BetweenSegments(static () => { }); break;
                        case "join": Join(); break;
                        default:
                            resolve.DrawAuto(2, Banks(target), Draw());
                            cutter.Add((AgcExports.DeferredWork)Activator.CreateInstance(
                                typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDrawWork", BindingFlags.NonPublic)!, sink.Draw)!);
                            break;
                    }
                }

                Join();
                harness.Scheduler.Finish();
                Assert.False(harness.Images.HasPendingRows);
                kept = harness.Images.PeekImage(owner) is { IsGpuModified: true } ? 1u : 0;
            }
            finally { presenter.SetField("_commandThread", null!); }
        });
        foreach (var memory in new[] { sums, image }) Assert.True(harness.Cache.TrySynchronizeCpuRead(memory, 0x4000));
        uint[] words = [harness.ReadUInt32(sums), harness.ReadUInt32(sums + 4), harness.ReadUInt32(sums + 8), harness.ReadUInt32(image + 0x100), harness.ReadUInt32(image + 0x104),
            harness.ReadUInt32(image), kept];
        harness.Shutdown();
        _vulkan!.AssertNoValidationMessages();
        return (reasons, inline, words);
    }

    // Adds the word at the one address to that at the other, or stores it there with a format (R32_UINT).
    internal static ShaderStageResources MakeAddWordStage(PresenterUnderTest presenter, ulong from, uint bytes, ulong to, ulong programId, out ShaderProgram module, bool formatted = false) =>
        ShortSliceTests.MakeAtomicAddStage(presenter, 0, out module,
            Program(BufferLoad(0, 0), formatted ? BufferStore(8, 4, formatted: true) : BufferAtomicAdd(8, 4), EndProgram(16)),
            userData: [(uint)from, (uint)(from >> 32), bytes, 0, (uint)to, (uint)(to >> 32), 4, formatted ? 20u << 12 | 4 : 0], programId: programId);

    // An image of 64x64 texels the card has filled. An image over the second half of its memory can take its turn.
    internal static void MakeFilledImage(CacheHarness harness, ulong address, float value, bool aside)
    {
        var identifier = MakeImage(harness, address, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm);
        var image = harness.Images.GetImage(identifier);
        FillImage(harness, image, value);
        harness.Images.MarkGpuWritten(identifier);
        if (!aside) return;
        while (harness.Scheduler.CurrentTick <= 40) harness.Scheduler.Finish();
        image.LastAccessTick = 0;
        harness.Images.RunGarbageCollector();
        MakeImage(harness, address + 0x2000, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm);
        Assert.True(image.Parked);
    }

    private static ResourceSlotIdentifier MakeImage(CacheHarness harness, ulong address, Format format, GuestPixelFormat guest, uint width = 64, uint bytes = 4,
        uint height = 64, GuestImageType type = GuestImageType.Color2D)
    {
        var request = LinearRequest(address, width * height * bytes, format, guest, type, new Extent3D(width, height, 1), 1, bytes, 1);
        if (type == GuestImageType.Color1D) request.View = request.View with { Type = ImageViewType.Type1D };
        var made = harness.Images.FindImage(ref request, exactFormat: true);
        harness.Images.AcquireTextureView(made, request);
        return made;
    }
}
