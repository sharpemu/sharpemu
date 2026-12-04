// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Text.RegularExpressions;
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
public sealed partial class TranslationKeyTests : IDisposable
{
    private const ulong CodeAddress = PipelineTestGuest.MemoryBase + 0x1_0000;
    private const ulong HeaderAddress = PipelineTestGuest.MemoryBase + 0x8000;
    private const ulong BufferAddress = PipelineTestGuest.MemoryBase + 0x4_0000;

    // Read by the translator or by this cache, and never part of an entry: profiles that time the work, the folder of the
    // analysis cache and this cache's own mode.
    private static readonly string[] UnkeyedVariables =
    [
        "SHARPEMU_PROFILE_PERFORMANCE",
        "SHARPEMU_PROFILE_PERFORMANCE_FRAME_TRACE",
        "SHARPEMU_PROFILE_RENDER",
        "SHARPEMU_PROFILE_SHADER_PLANNING",
        "SHARPEMU_SHADER_ANALYSIS_CACHE_PATH",
        "SHARPEMU_TRANSLATION_CACHE",
    ];

    private static readonly Assembly[] TranslatorAssemblies =
        [typeof(ShaderCompileRequest).Assembly, typeof(Gen5SpirvTranslator).Assembly];

    // The files whose SHARPEMU_ reads can change a stored entry: the translator, and the backend code between its output
    // and the cache (VulkanGuestGpuBackend.TryCompileProgram wraps the output in VulkanCompiledGuestShader).
    private static readonly string[] TranslatorSourceFolders = ["src/SharpEmu.ShaderCompiler", "src/SharpEmu.ShaderCompiler.Vulkan"];
    private static readonly string[] BackendSourceFiles =
        ["src/SharpEmu.Libs/Gpu/Vulkan/VulkanGuestGpuBackend.cs", "src/SharpEmu.Libs/Gpu/Vulkan/VulkanCompiledGuestShader.cs"];

    [GeneratedRegex("\"(SHARPEMU_[A-Z0-9_]+)\"")]
    private static partial Regex VariableName();

    // A name put together at run time would escape the list.
    [GeneratedRegex("\"SHARPEMU_\"|\\$@?\"SHARPEMU_[A-Z0-9_]*\\{")]
    private static partial Regex ComposedVariableName();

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

    // A key hashes its fields as they are written and its JSON fields as UTF-8 from a reused buffer, but the bytes hashed
    // are the ones a buffered writer gave for the same fields with each JSON field written as a string, so a key, and every
    // stored translation, stays the same.
    [Fact]
    public void AKeyHashesTheBytesOfItsFieldsWrittenAsStrings()
    {
        var (key, request) = RecordedRequest();
        var json = (System.Text.Json.JsonSerializerOptions)typeof(TranslationDiskCache)
            .GetField("Json", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var specialization = new ResourceSpecialization
        {
            BaseBufferCount = 1,
            Buffers = [new BufferSpecialization(4, 0xFAC)],
            Images = [new ImageSpecialization(ImageNumericClass.Float, ImageDimension.Dim3D, 1, 0, 0xFAC, 7, 0, 0, false)],
            ImageDescriptorGroups = [0, 0],
        };
        var values = typeof(ShaderCompileRequest).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.GetIndexParameters().Length == 0 && property.Name != nameof(ShaderCompileRequest.Program))
            .Select(property => property.GetValue(request)).Where(value => value is not null).Append(specialization)
            .Concat(request.Program.Instructions.Select(instruction => instruction.Control).Where(control => control is not null))
            .ToList();
        Assert.Contains(request.Program.Instructions, instruction => instruction.Control is not null);
        Assert.True(values.Count > 20);
        foreach (var value in values)
        {
            var type = value is ResourceSpecialization ? typeof(ResourceSpecialization) : value!.GetType();
            Assert.Equal(Written(writer => writer.Write(System.Text.Json.JsonSerializer.Serialize(value, type, json))),
                Written(writer => TranslationDiskCache.WriteJson(writer, value!, type)));
        }

        var variables = With(Boot);
        var prefix = TranslationDiskCache.KeyPrefix(TranslationDiskCache.Translator, "backend", variables);
        var fields = Written(writer => TranslationDiskCache.WriteKey(writer, prefix, key, 0, specialization, 0, request));
        TranslationDiskCache.UseGameFolder(_directory, "backend", TranslationDiskCache.Translator, variables);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fields)),
            TranslationDiskCache.Key(key, 0, specialization, 0, request));
    }

    private static byte[] Written(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
        {
            write(writer);
        }

        return stream.ToArray();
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

    [Fact]
    public void TheTranslatorIsTheTwoTranslatorAssembliesAndTheRuntimeNotTheBuild()
    {
        Assert.Equal(
            new[]
            {
                typeof(ShaderCompileRequest).Module.ModuleVersionId.ToString("N"),
                typeof(Gen5SpirvTranslator).Module.ModuleVersionId.ToString("N"),
                Environment.Version.ToString(),
            },
            TranslationDiskCache.Translator);
        Assert.DoesNotContain(typeof(TranslationDiskCache).Module.ModuleVersionId.ToString("N"), TranslationDiskCache.Translator);
    }

    [Theory]
    [InlineData("SHARPEMU_SKIP_RT")]
    [InlineData("SHARPEMU_PREWARM_LINKED")]
    [InlineData("SHARPEMU_DEVICE_FAULT_REPORT")]
    [InlineData("SHARPEMU_VK_PIPELINE_CACHE")]
    public void SwitchesTheTranslatorNeverReadsAreNoPartOfTheKey(string name) => Assert.DoesNotContain(name.ToUpperInvariant(), TranslationDiskCache.KeyedVariables);

    [Theory]
    [InlineData("SHARPEMU_WAVE64_PAIRED")]
    [InlineData("sharpemu_structured_cf")]
    public void SwitchesTheTranslatorReadsAreKeyed(string name) => Assert.Contains(name.ToUpperInvariant(), TranslationDiskCache.KeyedVariables);

    // Every SHARPEMU_ name in the translator's sources (and the backend's) is keyed or listed as never changing an entry,
    // and every listed name is still read there.
    [Fact]
    public void EveryVariableTheTranslatorReadsIsKeyedOrListed()
    {
        var root = SourceRoot();
        var files = TranslatorSourceFolders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
            .Concat(BackendSourceFiles.Select(file => Path.Combine(root, file)))
            .ToArray();
        Assert.NotEmpty(files);
        var read = new SortedSet<string>(StringComparer.Ordinal);
        var composed = new List<string>();
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (Match match in VariableName().Matches(text))
            {
                read.Add(match.Groups[1].Value);
            }

            if (ComposedVariableName().IsMatch(text))
            {
                composed.Add(Path.GetRelativePath(root, file));
            }
        }

        var keyed = TranslationDiskCache.KeyedVariables.ToHashSet(StringComparer.Ordinal);
        var unkeyed = UnkeyedVariables.Concat(TranslationDiskCache.UncachedVariables)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Empty(composed);
        Assert.Empty(keyed.Intersect(unkeyed).ToArray());
        // A name read there that neither list holds.
        Assert.Empty(read.Where(name => !keyed.Contains(name) && !unkeyed.Contains(name)).ToArray());
        // A listed name no longer read there (the cache's own mode is read by the cache, not by the translator).
        Assert.Empty(keyed.Concat(unkeyed).Where(name => !read.Contains(name) && name != "SHARPEMU_TRANSLATION_CACHE").Order().ToArray());
    }

    // A game runs in the mitigated child the launch relaunches with SHARPEMU_MITIGATED_CHILD=1, and a session sets the
    // folders of its game (SHARPEMU_APP0_DIR, ...). None may be keyed: a key that held them would miss every translation
    // a boot launched another way or from another folder stored. The names come from every SetEnvironmentVariable of a
    // SHARPEMU_ literal or constant in the emulator's sources, so a new one is checked as it lands.
    [Fact]
    public void NoVariableTheLaunchOrTheSessionSetsIsKeyed()
    {
        var root = SourceRoot();
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var folder in new[] { "src/SharpEmu.CLI", "src/SharpEmu.Core", "src/SharpEmu.HLE", "src/SharpEmu.Libs" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
            {
                var text = File.ReadAllText(file);
                var constants = ConstantVariable().Matches(text)
                    .GroupBy(match => match.Groups[1].Value)
                    .ToDictionary(group => group.Key, group => group.First().Groups[2].Value, StringComparer.Ordinal);
                foreach (Match match in SetVariable().Matches(text))
                {
                    if (match.Groups[1].Success)
                    {
                        set.Add(match.Groups[1].Value);
                    }
                    else if (constants.TryGetValue(match.Groups[2].Value, out var name))
                    {
                        set.Add(name);
                    }
                }
            }
        }

        Assert.Contains("SHARPEMU_MITIGATED_CHILD", set);
        Assert.Empty(set.Intersect(TranslationDiskCache.KeyedVariables, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    [GeneratedRegex("const\\s+string\\s+(\\w+)\\s*=\\s*\"(SHARPEMU_[A-Z0-9_]+)\"")]
    private static partial Regex ConstantVariable();

    [GeneratedRegex("SetEnvironmentVariable\\(\\s*(?:\"(SHARPEMU_[A-Z0-9_]+)\"|(\\w+))\\s*,")]
    private static partial Regex SetVariable();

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

    private static string SourceRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "src", "SharpEmu.ShaderCompiler.Vulkan")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException($"No source tree above {AppContext.BaseDirectory}.");
    }
}
