// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Tests.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;
using SharpEmu.HLE;
using SharpEmu.ShaderCompiler;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

[Collection(SchedulingStateCollection.Name)]
public sealed class ShaderHeaderRegistryTests : IDisposable
{
    private readonly FatalScope _fatal = new();
    private const ulong Code = PipelineTestGuest.MemoryBase + 0x1000;
    private const ulong Header = PipelineTestGuest.MemoryBase + 0x8000;

    public void Dispose() => _fatal.Dispose();

    [Fact]
    public void DirectGraphicsCodeTracksChangesAtTheSameAddress()
    {
        var guest = new PipelineTestGuest();
        guest.WriteWords(Code, 0xBF810000, 0xBF810000);
        var registry = guest.Registry;

        var first = registry.RequireEntry(Code, "vertex", allowRawCode: true);
        Assert.Equal(4u, first.Shader.CodeSizeBytes);
        Assert.Same(first, registry.RequireEntry(Code, "vertex", allowRawCode: true));

        guest.WriteWords(Code, 0xBF800000, 0xBF810000);
        var replacement = registry.RequireEntry(Code, "vertex", allowRawCode: true);
        Assert.Equal(8u, replacement.Shader.CodeSizeBytes);
        Assert.Empty(VertexInputResolver.RequireTables(guest.Context, replacement.Shader).InputSemantics);
        Assert.Throws<SchedulerFatalException>(() => registry.RequireEntry(Code, "compute"));
    }

    [Fact]
    public void RawCodeComparisonAllowsAnotherShaderLookup()
    {
        const ulong sameSlot = Code + 0x2000;
        const ulong otherShader = Code + 0x100;
        var guest = new PipelineTestGuest();
        guest.WriteWords(Code, PipelineTestGuest.EndProgram);
        guest.WriteWords(sameSlot, PipelineTestGuest.EndProgram);
        guest.WriteWords(otherShader, PipelineTestGuest.EndProgram);
        var memory = new ComparingMemory(guest.Memory);
        var registry = new ShaderHeaderRegistry(new CpuContext(memory, Generation.Gen5), _ => null, _ => null);

        var original = registry.RequireEntry(Code, "compute", allowRawCode: true);
        registry.RequireEntry(sameSlot, "same recent slot", allowRawCode: true);

        var comparisons = 0;
        memory.BeforeCompare = address =>
        {
            Assert.Equal(Code, address);
            comparisons++;
            return Task.Run(() => registry.RequireEntry(otherShader, "graphics", allowRawCode: true));
        };

        Assert.Same(original, registry.RequireEntry(Code, "compute", allowRawCode: true));
        Assert.Equal(1, comparisons);
    }

    private sealed class ComparingMemory(ICpuMemory inner) : ICpuMemory
    {
        public Func<ulong, Task>? BeforeCompare { get; set; }

        public bool TryRead(ulong address, Span<byte> destination) => inner.TryRead(address, destination);
        public bool TryWrite(ulong address, ReadOnlySpan<byte> source) => inner.TryWrite(address, source);

        public bool TryCompare(ulong address, ReadOnlySpan<byte> expected, out bool equal)
        {
            BeforeCompare?.Invoke(address).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            return inner.TryCompare(address, expected, out equal);
        }
    }

    [Fact]
    public void FrontendHeadersReflectTheCurrentDrawUserDataAtTheSameCodeAddress()
    {
        var guest = new PipelineTestGuest();
        var frontend = new UserDataFrontend();
        var registry = new ShaderHeaderRegistry(guest.Context, _ => null, _ => null, frontend);
        var first = registry.RequireEntry(Code, "fetch", [1u]);
        var second = registry.RequireEntry(Code, "fetch", [2u]);
        Assert.Equal(4u, first.Shader.CodeSizeBytes);
        Assert.Equal(8u, second.Shader.CodeSizeBytes);
        Assert.Same(frontend, first.Shader.Frontend);
        Assert.Equal(first.Registrations, second.Registrations);
    }

    [Fact]
    public void ReplacingARegisteredHeaderInvalidatesTheReadCache()
    {
        var guest = new PipelineTestGuest();
        guest.RegisterProgram(Code, Header, PipelineTestGuest.EndProgram);
        var registry = guest.Registry;
        var original = registry.RequireEntry(Code, "first");
        Assert.Same(original, registry.RequireEntry(Code, "repeat"));
        guest.Write(Header + 0x54, BitConverter.GetBytes((ushort)17));
        ShaderHeaderRegistry.NoteRegistration();
        var replacement = registry.RequireEntry(Code, "updated");
        Assert.NotSame(original, replacement);
        Assert.Equal(17u, replacement.Shader.ScratchDwords);
    }

    [Fact]
    public void OnlyAShaderThatWasReadGetsANewVersionWhenItIsRegisteredAgain()
    {
        const ulong ReadCode = 0x7A11_0000_1000;
        const ulong OtherCode = 0x7A11_0000_2000;
        const ulong Continuation = 0x7A11_0000_3000;
        var headers = new System.Collections.Concurrent.ConcurrentDictionary<ulong, ShaderDescriptorSnapshot>();
        var first = new ShaderDescriptorSnapshot(1, 4, 0, 0, [], false, 0, null, []);
        var second = first with { HeaderAddress = 2 };

        ShaderHeaderRegistry.WriteHeader(headers, ReadCode, first);
        ShaderHeaderRegistry.WriteHeader(headers, ReadCode, first);
        Assert.Equal(0, ShaderHeaderRegistry.VersionOf(ReadCode));
        Assert.Same(first, ShaderHeaderRegistry.ReadHeader(headers, ReadCode));

        ShaderHeaderRegistry.WriteHeader(headers, OtherCode, first);
        Assert.Equal(0, ShaderHeaderRegistry.VersionOf(ReadCode));

        for (var version = 1; version <= 2; version++)
        {
            var registrations = ShaderHeaderRegistry.Registrations;
            ShaderHeaderRegistry.WriteHeader(headers, ReadCode, second);
            Assert.Equal(version, ShaderHeaderRegistry.VersionOf(ReadCode));
            Assert.True(ShaderHeaderRegistry.Registrations > registrations);
        }

        Assert.Same(second, ShaderHeaderRegistry.ReadHeader(headers, ReadCode));
        Assert.Equal(0, ShaderHeaderRegistry.VersionOf(OtherCode));

        ShaderHeaderRegistry.NoteContinuation(Continuation);
        var before = ShaderHeaderRegistry.Registrations;
        ShaderHeaderRegistry.WriteHeader(headers, Continuation, first);
        Assert.True(ShaderHeaderRegistry.Registrations > before);
    }

    [Fact]
    public void AnAddressReadBeforeItsRegistrationIsReadAgain()
    {
        const ulong Address = 0x7A11_0000_4000;
        var headers = new System.Collections.Concurrent.ConcurrentDictionary<ulong, ShaderDescriptorSnapshot>();
        Assert.Null(ShaderHeaderRegistry.ReadHeader(headers, Address));
        var before = ShaderHeaderRegistry.Registrations;
        ShaderHeaderRegistry.WriteHeader(headers, Address, new ShaderDescriptorSnapshot(1, 4, 0, 0, [], false, 0, null, []));
        Assert.True(ShaderHeaderRegistry.Registrations > before);
        Assert.Equal(1, ShaderHeaderRegistry.VersionOf(Address));
    }

    private sealed class UserDataFrontend : IShaderFrontend
    {
        public ulong CacheDomain => 1;
        public RegisteredShader ReadShader(CpuContext context, ulong codeAddress, string label, ReadOnlySpan<uint> userData = default) =>
            new(codeAddress, 0, userData[0] * 4, 0, 0, 0, 0);

        public bool TryDecode(CpuContext context, RegisteredShader shader, out Gen5ShaderProgram program, out string error)
        {
            program = null!;
            error = string.Empty;
            return false;
        }
    }

    [Theory]
    [InlineData(3, 19)]
    [InlineData(19, 3)]
    [InlineData(0, 65535)]
    public void FusedHeadersKeepEachScratchSize(int entryScratch, int continuationScratch)
    {
        var guest = new PipelineTestGuest();
        guest.RegisterProgram(Code, Header, PipelineTestGuest.EndProgram);
        guest.RegisterProgram(Code + 0x100, Header + 0x100, [0xBF800000, 0xBF810000]);
        guest.Write(Header + 0x54, BitConverter.GetBytes((ushort)entryScratch));
        guest.Write(Header + 0x154, BitConverter.GetBytes((ushort)continuationScratch));
        var registry = new ShaderHeaderRegistry(guest.Context, _ => guest.Snapshot(Header),
            _ => new FusedProgramParts(Code + 0x100, 8, (uint)continuationScratch));
        var registered = registry.Require(Code, "test");
        Assert.Equal((uint)entryScratch, registered.ScratchDwords);
        Assert.Equal((uint)continuationScratch, registered.ContinuationScratchDwords);
        Assert.True(registered.IsFused);
        Assert.Equal(new (ulong, uint)[] { (Code, 4), (Code + 0x100, 8) }, registered.CodeRanges);
        Assert.Equal(12u, registered.TotalCodeSizeBytes);
    }

    [Fact]
    public void OrdinaryShaderHasNoContinuationScratch()
    {
        var guest = new PipelineTestGuest();
        guest.RegisterProgram(Code, Header, PipelineTestGuest.EndProgram);
        guest.Write(Header + 0x54, BitConverter.GetBytes((ushort)7));
        var registered = guest.Registry.Require(Code, "test");
        Assert.Equal(7u, registered.ScratchDwords);
        Assert.Equal(0u, registered.ContinuationScratchDwords);
        Assert.False(registered.IsFused);
        Assert.Single(registered.CodeRanges);
    }

    [Fact]
    public void UnreadableContinuationScratchStopsRegistration()
    {
        var guest = new PipelineTestGuest();
        guest.RegisterProgram(Code, Header, PipelineTestGuest.EndProgram);
        var registry = new ShaderHeaderRegistry(guest.Context, _ => guest.Snapshot(Header),
            _ => new FusedProgramParts(Code + 0x100, 4, null));
        var failure = Assert.Throws<SchedulerFatalException>(() => registry.Require(Code, "test"));
        Assert.Contains("continuation shader scratch size is unreadable", failure.Message);
    }
}
