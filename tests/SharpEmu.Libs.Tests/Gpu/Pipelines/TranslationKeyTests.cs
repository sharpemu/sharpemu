// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// A translation's key holds what decides the stored bytes: the translator's code, the variables it reads and the request.
[Collection(TranslationDiskCacheCollection.Name)]
public sealed class TranslationKeyTests : IDisposable
{
    private const ulong CodeAddress = PipelineTestGuest.MemoryBase + 0x1_0000;
    private const ulong HeaderAddress = PipelineTestGuest.MemoryBase + 0x8000;
    private const ulong BufferAddress = PipelineTestGuest.MemoryBase + 0x4_0000;

    private static readonly Assembly[] TranslatorAssemblies =
        [typeof(ShaderCompileRequest).Assembly, typeof(Gen5SpirvTranslator).Assembly];

    // The variables of a boot as its runner sets them: translator switches and runtime switches.
    private static readonly Dictionary<string, string?> Boot = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SHARPEMU_DEVICE_FAULT_REPORT"] = "1",
        ["SHARPEMU_PREWARM_LINKED"] = "none",
        ["SHARPEMU_STRUCTURED_CF"] = "1",
        ["SHARPEMU_VK_PIPELINE_CACHE"] = "file",
    };

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SharpEmuTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TranslationDiskCache.UseGameFolder(null, null);
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    // The game process is the child the launch relaunches with SHARPEMU_MITIGATED_CHILD=1, and its session sets its game's
    // folders. Runtime switches change between boots. None of it may change a key, or the last boot's translations would
    // miss.
    [Fact]
    public void TheLaunchedChildItsSessionAndRuntimeSwitchesKeepTheKey()
    {
        var (key, request) = RecordedRequest();
        var parent = KeyIn(TranslationDiskCache.Translator, With(Boot), key, request);

        var child = KeyIn(TranslationDiskCache.Translator, With(Boot,
            ("SHARPEMU_MITIGATED_CHILD", "1"), ("SHARPEMU_APP0_DIR", "fixture-app0"), ("SHARPEMU_TEMP0_DIR", "fixture-temp0"),
            ("SHARPEMU_DEVICE_FAULT_REPORT", null), ("SHARPEMU_PREWARM_LINKED", "all"), ("SHARPEMU_LOG_AJM", "1")), key, request);

        Assert.NotNull(parent);
        Assert.Equal(parent, child);
    }

    // A variable the translator reads, and a build whose translator assemblies changed, are part of every key.
    [Fact]
    public void ATranslatorSwitchOrATranslatorBuildChangesTheKey()
    {
        var (key, request) = RecordedRequest();
        var translator = TranslationDiskCache.Translator;
        var parent = KeyIn(translator, With(Boot), key, request);

        Assert.NotEqual(parent, KeyIn(translator, With(Boot, ("SHARPEMU_EXEC_GUARD_ELISION", "0")), key, request));
        Assert.NotEqual(parent, KeyIn(translator, With(Boot, ("SHARPEMU_STRUCTURED_CF", "0")), key, request));
        Assert.NotEqual(parent, KeyIn(translator, With(Boot, ("SHARPEMU_STRUCTURED_CF", "")), key, request));
        Assert.NotEqual(parent, KeyIn([Guid.NewGuid().ToString("N"), translator[1], translator[2]], With(Boot), key, request));
        Assert.NotEqual(parent, KeyIn([translator[0], Guid.NewGuid().ToString("N"), translator[2]], With(Boot), key, request));
    }

    // SHARPEMU_SKIP_RT skips whole dispatches (ShaderPipelineCache) and leaves every key as unset does, so a boot that skips
    // ray tracing reuses every stored translation.
    [Fact]
    public void ADispatchSkipOfRayTracingKeepsTheKey()
    {
        var (key, request) = RecordedRequest();
        var translator = TranslationDiskCache.Translator;
        var parent = KeyIn(translator, With(Boot), key, request);

        Assert.Equal(parent, KeyIn(translator, With(Boot, ("SHARPEMU_SKIP_RT", "1")), key, request));
        Assert.Equal(parent, KeyIn(translator, With(Boot, ("SHARPEMU_SKIP_RT", "0")), key, request));
    }

    [Fact]
    public void FixedAddressDiagnosticsBypassTheCacheAndDisabledDiagnosticsReuseTheNormalKey()
    {
        var (key, request) = RecordedRequest();
        var translator = TranslationDiskCache.Translator;
        var normal = KeyIn(translator, With(Boot), key, request);
        Assert.NotNull(normal);

        foreach (var name in TranslationDiskCache.UncachedVariables)
        {
            Assert.Null(KeyIn(translator, With(Boot, (name, "1")), key, request));
            Assert.Equal(normal, KeyIn(translator, With(Boot, (name, "0")), key, request));
        }

        var relocated = request.WithProgram(request.Program with { Address = request.Program.Address + 0x1000 });
        Assert.Equal(normal, KeyIn(translator, With(Boot), key, relocated));
    }

    [Theory]
    [InlineData("SHARPEMU_CAPTURE_PIXEL_IMAGE_ADDRESS")]
    [InlineData("SHARPEMU_CAPTURE_PIXEL_VGPR_ADDRESS")]
    [InlineData("SHARPEMU_FORCE_PIXEL_EXPORT_ADDRESS")]
    [InlineData("SHARPEMU_FORCE_PIXEL_EXPORT_VGPR_ADDRESS")]
    [InlineData("SHARPEMU_TRACE_PACKED_EXPORT_ADDRESS")]
    public void CachedAddressSelectorsDistinguishRelocatedPrograms(string selector)
    {
        var (key, request) = RecordedRequest();
        var relocated = request.WithProgram(request.Program with { Address = request.Program.Address + 0x1000 });
        var capture = With(Boot, (selector, $"0x{request.Program.Address:X}"));
        var translator = TranslationDiskCache.Translator;
        var captured = KeyIn(translator, capture, key, request);
        Assert.NotNull(captured);
        var relocatedKey = KeyIn(translator, capture, key, relocated);
        Assert.NotNull(relocatedKey);
        Assert.NotEqual(captured, relocatedKey);
    }

    // Builds with the same translator share the folder whatever the switches; a translator change moves it.
    [Fact]
    public void TheFolderIsTheTranslatorAndTheBackend()
    {
        var translator = TranslationDiskCache.Translator;
        var folder = TranslationDiskCache.FolderName(translator, "backend");

        Assert.Equal(folder, TranslationDiskCache.FolderName([.. translator], "backend"));
        Assert.NotEqual(folder, TranslationDiskCache.FolderName([Guid.NewGuid().ToString("N"), translator[1], translator[2]], "backend"));
        Assert.NotEqual(folder, TranslationDiskCache.FolderName(translator, "another backend"));
        TranslationDiskCache.UseGameFolder(_directory, "backend", translator, With(Boot, ("SHARPEMU_EXEC_GUARD_ELISION", "0")));
        Assert.Equal(Path.Combine(_directory, folder), TranslationDiskCache.Folder);
    }

    [Fact]
    public void AdditionalBufferFormatsAreKeyedByTheirMapping()
    {
        var (key, request) = RecordedRequest();
        string? FormatKey(uint format, uint number)
        {
            var plan = ShaderResourcePlan.Extract(request.Program, request.Stage, request.Hash,
                request.UserDataBase, request.UserDataCount,
                decodeAdditionalBufferFormat: value => value == format ? (12u, number) : null);
            return KeyIn(TranslationDiskCache.Translator, With(Boot), key,
                new ShaderCompileRequest(plan, request.Resources, request.Bindings));
        }

        var original = FormatKey(127, 6);
        Assert.NotNull(original);
        Assert.Equal(original, FormatKey(127, 6));
        Assert.NotEqual(original, FormatKey(126, 6));
        Assert.NotEqual(original, FormatKey(127, 5));
    }

    private string? KeyIn(IReadOnlyList<string> translator, Func<string, string?> variables, ProgramKey key, ShaderCompileRequest request)
    {
        TranslationDiskCache.UseGameFolder(_directory, "backend", translator, variables);
        return TranslationDiskCache.Key(key, 0, new ResourceSpecialization(), 0, request);
    }

    private static Func<string, string?> With(Dictionary<string, string?> variables, params (string Name, string? Value)[] changes)
    {
        var changed = new Dictionary<string, string?>(variables, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in changes)
        {
            changed[name] = value;
        }

        return name => changed.GetValueOrDefault(name);
    }

    // A recorded compute program's request and program key, translated with the cache off.
    private static (ProgramKey Key, ShaderCompileRequest Request) RecordedRequest()
    {
        TranslationDiskCache.UseGameFolder(null, null);
        var guest = new PipelineTestGuest(Translate);
        guest.RegisterProgram(CodeAddress, HeaderAddress, PipelineTestGuest.FormatLoadProgram);
        var cursor = 0u;
        guest.Programs.GetOrCompile(
            guest.Source(CodeAddress, ShaderStage.Compute,
                PipelineTestGuest.BufferDescriptor(BufferAddress, 4, 64, BufferDescriptorWords.Format32UInt)),
            PipelineTestGuest.ComputeOptions(threadsX: 64), ref cursor, out _);
        var request = Assert.Single(guest.Compiler.Requests);
        return (new ProgramKey(ShaderStage.Compute, request.Hash, request.UserDataCount, 0, 0, []), request);
    }

    // A commit or CI stamp in a translator assembly would change its module version id, and so every key, in each build.
    [Fact]
    public void TheTranslatorAssembliesCarryNoBuildStamp()
    {
        foreach (var assembly in TranslatorAssemblies)
        {
            var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            Assert.DoesNotContain('+', version);
            Assert.Empty(assembly.GetCustomAttributes<AssemblyMetadataAttribute>());
        }
    }

    // What the cache stores for the Vulkan backend is the translator's SPIR-V and input mask as they are; code that
    // transformed them here would need a part in the key.
    [Fact]
    public void TheVulkanBackendKeepsTheTranslatorsOutputUnchanged()
    {
        var (_, request) = RecordedRequest();
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var translated, out var error), error);

        Assert.True(new VulkanGuestGpuBackend().TryCompileProgram(request, out var shader, out error), error);

        Assert.Equal(translated.Spirv, shader!.Payload);
        Assert.Equal(translated.InputLocationMask, shader.InputLocationMask);
    }

    private static byte[] Translate(ShaderCompileRequest request)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }
}
