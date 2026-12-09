// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// The programs a scene brings are planned and translated ahead of the stream from the prewarm list's stage records, in
// the order an earlier session created them, so their first draws do not plan and translate them one at a time.
public sealed class ProgramPrefetchTests : IDisposable
{
    private const ulong CodeAddress = PipelineTestGuest.MemoryBase + 0x1_0000;
    private const ulong HeaderAddress = PipelineTestGuest.MemoryBase + 0x8000;
    private const ulong SecondCodeAddress = PipelineTestGuest.MemoryBase + 0x2_0000;
    private const ulong SecondHeaderAddress = PipelineTestGuest.MemoryBase + 0x9000;
    private const ulong BufferAddress = PipelineTestGuest.MemoryBase + 0x4_0000;

    // buffer_load_format_x v1 instead of v0: another program than FormatLoadProgram.
    private static readonly uint[] SecondLoadProgram = [0xE0000000, 0x80000100, 0xBF810000];

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SharpEmuTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private ShaderPrewarmList Open() => ShaderPrewarmList.Open(_directory) ?? throw new InvalidOperationException("The list did not open.");

    private static byte[] Compile(ShaderCompileRequest request)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }

    private static StageCompileOptions PixelOptions() => new()
    {
        PixelInfo = new PixelInputInfo { InputCount = 1 },
        PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
        PixelInputEnable = 0x2,
        PixelInputAddress = 0x2,
    };

    private static PipelineTestGuest Guest(ShaderPrewarmList list, uint[]? first = null)
    {
        var guest = new PipelineTestGuest(Compile);
        guest.Host.ShaderPrewarm = list;
        guest.Programs.PrefetchWorkersDisabled = true;
        guest.RegisterProgram(CodeAddress, HeaderAddress, first ?? PipelineTestGuest.FormatLoadProgram);
        guest.RegisterProgram(SecondCodeAddress, SecondHeaderAddress, SecondLoadProgram);
        return guest;
    }

    private static void Draw(PipelineTestGuest guest, ulong codeAddress, uint format = BufferDescriptorWords.Format32UInt)
    {
        var cursor = 0u;
        var userData = PipelineTestGuest.BufferDescriptor(BufferAddress, 4, 64, format);
        guest.Programs.GetOrCompile(guest.Source(codeAddress, ShaderStage.Pixel, userData), PixelOptions(), ref cursor, out _);
    }

    // A session that draws the given programs in order, so the list records their stages in that order.
    private byte[][] Record(uint[]? first, params ulong[] codeAddresses)
    {
        using var list = Open();
        var guest = Guest(list, first);
        foreach (var codeAddress in codeAddresses)
        {
            Draw(guest, codeAddress);
        }

        return [.. guest.Compiler.Shaders.Select(static shader => shader.Spirv)];
    }

    [Fact]
    public void APrefetchedProgramLeavesTheStreamOnlyItsModuleToCreate()
    {
        var recorded = Record(null, CodeAddress);

        using var list = Open();
        var stage = Assert.Single(list.LoadedStageSequence());
        var guest = Guest(list);
        Assert.True(guest.Programs.PrefetchStage(stage, 0));
        Assert.Single(guest.Compiler.Shaders);
        Assert.Empty(guest.Host.Modules);

        Draw(guest, CodeAddress);

        // The stream translated nothing: its module is the prefetched translation, the same SPIR-V the first session made.
        Assert.Single(guest.Compiler.Shaders);
        Assert.Equal(recorded[0], Assert.IsType<FakeCompiledShader>(Assert.Single(guest.Host.CompiledShaders)).Spirv);
        Assert.Equal(1, guest.Programs.PrefetchUsed);
        Assert.Equal(1, guest.Programs.PrefetchTranslationsUsed);

        // A program the cache has already is not planned again.
        Assert.False(guest.Programs.PrefetchStage(stage, 0));
    }

    [Fact]
    public void TheStreamCreatingARecordedProgramQueuesTheProgramsRecordedAfterIt()
    {
        Record(null, CodeAddress, SecondCodeAddress);

        using var list = Open();
        var stages = list.LoadedStageSequence();
        Assert.Equal(2, stages.Count);
        var guest = Guest(list);
        Assert.False(guest.Programs.IsPrefetchScheduled(1));

        Draw(guest, CodeAddress);

        Assert.True(guest.Programs.IsPrefetchScheduled(1));
        Assert.True(guest.Programs.PrefetchStage(stages[1], 1));
        var translations = guest.Compiler.Shaders.Count;
        Draw(guest, SecondCodeAddress);
        Assert.Equal(translations, guest.Compiler.Shaders.Count);
        Assert.Equal(1, guest.Programs.PrefetchUsed);
        Assert.Equal(2, guest.Host.CompiledShaders.Count);
    }

    [Fact]
    public void APrefetchedTranslationServesOnlyTheSpecializationItWasMadeFor()
    {
        // A formatted store keeps its buffer's format in the module: two formats are two specializations.
        Record(PipelineTestGuest.FormatStoreProgram, CodeAddress);

        using var list = Open();
        var guest = Guest(list, PipelineTestGuest.FormatStoreProgram);
        Assert.True(guest.Programs.PrefetchStage(Assert.Single(list.LoadedStageSequence()), 0));

        // Another buffer format: the stream translates its own permutation and leaves the prefetched one unused.
        Draw(guest, CodeAddress, BufferDescriptorWords.Format32x4UInt);
        Assert.Equal(2, guest.Compiler.Shaders.Count);
        Assert.Equal(0, guest.Programs.PrefetchTranslationsUsed);
        Assert.Equal(1, guest.Programs.PrefetchUsed);
    }
}
