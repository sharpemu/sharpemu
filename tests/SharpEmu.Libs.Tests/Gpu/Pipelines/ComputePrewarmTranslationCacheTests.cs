// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// A recorded compute program translates through the translation cache: the next prewarm of the build takes its SPIR-V
// from disk instead of translating it again.
[Collection(TranslationDiskCacheCollection.Name)]
public sealed class ComputePrewarmTranslationCacheTests : IDisposable
{
    private const ulong CodeAddress = PipelineTestGuest.MemoryBase + 0x1_0000;
    private const ulong HeaderAddress = PipelineTestGuest.MemoryBase + 0x8000;
    private const ulong BufferAddress = PipelineTestGuest.MemoryBase + 0x4_0000;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SharpEmuTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TranslationDiskCache.UseGameFolder(null, null);
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void ASecondPrewarmTakesTheRecordsTranslationFromTheCache()
    {
        var (record, code) = RecordedComputeProgram();
        TranslationDiskCache.UseGameFolder(Path.Combine(_directory, "translations"), "test-stamp");
        // The first prewarm's translation carries a marker no translation emits: a cache hit returns it.
        byte[] marker = [0, 0, 0, 0];
        var first = new FakeShaderCompiler(request => [.. Translate(request), .. marker]);
        Assert.True(Prewarm(record, code, first, out var stored, out var error), error);
        Assert.Single(first.Requests);

        Assert.True(Prewarm(record, code, new VulkanGuestGpuBackend(), out var loaded, out error), error);

        Assert.Equal(stored, loaded);
        Assert.Equal(marker, loaded[^marker.Length..]);
    }

    // A linked record compiles without the translation cache: its session looks the program up under the caller's key,
    // which carries the caller's device record count option the record does not keep, so a store under the record's key
    // would never be read. The prewarm translates once and stores nothing; the live lookup after it translates once and
    // stores the one entry, under its own key.
    [Fact]
    public void ALinkedPrewarmStoresNothingForTheLiveLookupToMiss()
    {
        TranslationDiskCache.UseGameFolder(null, null);
        using (var list = ShaderPrewarmList.Open(_directory) ?? throw new InvalidOperationException("The list did not open."))
        {
            CompileLinked(LinkedGuest(list));
        }

        ComputePrewarmRecord record;
        ShaderCodeCapture code;
        using (var reloaded = ShaderPrewarmList.Open(_directory) ?? throw new InvalidOperationException("The list did not reopen."))
        {
            (record, code) = Assert.Single(reloaded.LoadedComputes());
        }

        Assert.NotNull(record.Linked);
        Assert.False(record.DeviceRecordCounts);
        TranslationDiskCache.UseGameFolder(Path.Combine(_directory, "translations"), "test-stamp");
        var prewarm = new FakeShaderCompiler(Translate);
        Assert.True(Prewarm(record, code, prewarm, out _, out var error), error);
        Assert.Single(prewarm.Requests);
        Assert.Empty(CacheEntries());

        var live = LinkedGuest(null);
        CompileLinked(live);
        Assert.Single(live.Compiler.Requests);
        Assert.Single(CacheEntries());
    }

    [Fact]
    public void ASessionTakesThePreparedProgramOnce()
    {
        var (record, code) = RecordedComputeProgram();
        TranslationDiskCache.UseGameFolder(Path.Combine(_directory, "translations"), "test-stamp");
        using var list = ShaderPrewarmList.Open(_directory) ?? throw new InvalidOperationException("The list did not reopen.");
        Assert.True(ShaderProgramCache.TryCompilePrewarm(record, code, new FakeShaderCompiler(Translate), false, true, false,
            out _, out _, out var error, prepared: list.Prepared), error);
        Assert.Equal(1, list.Prepared.Count);
        Session(list);

        Assert.Equal(0, list.Prepared.Count);
        Assert.Equal(0, list.Prepared.RetainedBytes);
        Assert.Single(CacheEntries());
        Session(list);
        Assert.Single(CacheEntries());
    }

    [Fact]
    public void ProgramsPastTheByteLimitAreNotKept()
    {
        var (record, code) = RecordedComputeProgram();
        TranslationDiskCache.UseGameFolder(Path.Combine(_directory, "translations"), "test-stamp");
        var prepared = new PreparedComputePrograms(retainedByteLimit: 1);

        Assert.True(ShaderProgramCache.TryCompilePrewarm(record, code, new FakeShaderCompiler(Translate), false, true, false,
            out _, out _, out var error, prepared: prepared), error);

        Assert.Equal(0, prepared.Count);
        Assert.Equal(0, prepared.RetainedBytes);
    }

    [Fact]
    public void ASessionWithOtherThreadCountsLeavesThePreparedProgram()
    {
        var (record, code) = RecordedComputeProgram();
        TranslationDiskCache.UseGameFolder(Path.Combine(_directory, "translations"), "test-stamp");
        using var list = ShaderPrewarmList.Open(_directory) ?? throw new InvalidOperationException("The list did not reopen.");
        Assert.True(ShaderProgramCache.TryCompilePrewarm(record, code, new FakeShaderCompiler(Translate), false, true, false,
            out _, out _, out var error, prepared: list.Prepared), error);

        Session(list, threadsX: 32);

        Assert.Equal(1, list.Prepared.Count);
        Assert.Equal(2, CacheEntries().Length);
    }

    private static void Session(ShaderPrewarmList list, uint threadsX = 64)
    {
        var guest = new PipelineTestGuest(Translate);
        guest.Host.ShaderPrewarm = list;
        guest.RegisterProgram(CodeAddress, HeaderAddress, PipelineTestGuest.FormatLoadProgram);
        var cursor = 0u;
        guest.Programs.GetOrCompile(
            guest.Source(CodeAddress, ShaderStage.Compute,
                PipelineTestGuest.BufferDescriptor(BufferAddress, 4, 64, BufferDescriptorWords.Format32UInt)),
            PipelineTestGuest.ComputeOptions(threadsX: threadsX), ref cursor, out _);
    }

    private const ulong LinkedCaller = PipelineTestGuest.MemoryBase + 0x1000;
    private const ulong LinkedTable = PipelineTestGuest.MemoryBase + 0x10000;
    private const ulong LinkedCallee = PipelineTestGuest.MemoryBase + 0x20000;

    // ShaderPrewarmLinkedReplayTests' linked caller: it loads the callee address from a table and calls it with s_swappc.
    private static PipelineTestGuest LinkedGuest(ShaderPrewarmList? list)
    {
        var guest = new PipelineTestGuest(Translate);
        guest.Host.ShaderPrewarm = list;
        guest.RegisterProgram(LinkedCaller, HeaderAddress, [0xF4280400, 125u << 25, 0xBF8C0000, 0xBE8E0310, 0xBE8F0311,
            0xBE900312, 0xBE910313, 0xBE8E210E, 0xBF810000]);
        guest.WriteWords(LinkedCallee, 0xBF800000, 0xBE80200E);
        guest.WriteWords(LinkedTable, unchecked((uint)LinkedCallee), (uint)(LinkedCallee >> 32), 0x3000, 0);
        return guest;
    }

    private static void CompileLinked(PipelineTestGuest guest)
    {
        var cursor = 0u;
        guest.Programs.GetOrCompile(guest.Source(LinkedCaller, ShaderStage.Compute, PipelineTestGuest.BufferDescriptor(LinkedTable, 16, 1, 0)),
            PipelineTestGuest.ComputeOptions(32), ref cursor, out _);
    }

    private static string[] CacheEntries() => TranslationDiskCache.Folder is { } folder && Directory.Exists(folder)
        ? Directory.GetFiles(folder, "*.spvc")
        : [];

    private static bool Prewarm(ComputePrewarmRecord record, ShaderCodeCapture code, SharpEmu.Libs.Gpu.IGuestGpuBackend compiler,
        out byte[] payload, out string error)
    {
        var compiled = ShaderProgramCache.TryCompilePrewarm(record, code, compiler, false, true, false, out var shader, out _, out error);
        payload = shader?.Payload ?? [];
        return compiled;
    }

    private static byte[] Translate(ShaderCompileRequest request)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }

    private (ComputePrewarmRecord Record, ShaderCodeCapture Code) RecordedComputeProgram()
    {
        using (var list = ShaderPrewarmList.Open(_directory) ?? throw new InvalidOperationException("The list did not open."))
        {
            var guest = new PipelineTestGuest(Translate);
            guest.Host.ShaderPrewarm = list;
            guest.RegisterProgram(CodeAddress, HeaderAddress, PipelineTestGuest.FormatLoadProgram);
            var cursor = 0u;
            guest.Programs.GetOrCompile(
                guest.Source(CodeAddress, ShaderStage.Compute,
                    PipelineTestGuest.BufferDescriptor(BufferAddress, 4, 64, BufferDescriptorWords.Format32UInt)),
                PipelineTestGuest.ComputeOptions(threadsX: 64), ref cursor, out _);
        }

        using var reloaded = ShaderPrewarmList.Open(_directory) ?? throw new InvalidOperationException("The list did not reopen.");
        return Assert.Single(reloaded.LoadedComputes());
    }
}
