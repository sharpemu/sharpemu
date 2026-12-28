// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Direct;

public sealed unsafe class DirectDescriptorsTests
{
    private const ulong Hash = 0xD530;
    private const uint RefusedFormat = 0x40;

    private readonly ConvertingFrontend _frontend = new();
    private readonly DirectDescriptors _descriptors = new();
    private readonly ulong[] _registers = GC.AllocateArray<ulong>(ushort.MaxValue + 1, pinned: true);
    private readonly uint[] _userData = GC.AllocateArray<uint>(16, pinned: true);
    private readonly uint[] _words = GC.AllocateArray<uint>(64, pinned: true);
    private readonly ShaderResourcePlan _plan;
    private readonly DirectStage _stage;

    public DirectDescriptorsTests()
    {
        _plan = ShaderResourcePlan.Extract(Program(BufferLoad(0, 0), Image(8, "ImageLoad", 8), EndProgram(16)), ShaderStage.Vertex, Hash, 0, 16,
            normalizeBufferDescriptor: _frontend.NormalizeBufferDescriptor, normalizeImageDescriptor: _frontend.NormalizeImageDescriptor);
        var table = DirectTable.Create(_plan, out var refusal);
        Assert.Equal("", refusal);
        _stage = new DirectStage(table!, new ShaderStageResources(new ShaderProgramInfo { Plan = _plan, Frontend = _frontend, Hash = Hash }, new ResourceSnapshot()), 0, 0);
        new uint[] { 0x1000, 0x1234, 256, 0x10, 0, 0, 0, 0, 0x2000, 1, 2, 3, 4, 0, 0, 0 }.CopyTo(_userData, 0);
    }

    [Fact]
    public void ADirectDrawCountsTheTexturesItSamples()
    {
        var program = new ShaderProgramInfo { Plan = _plan, Frontend = _frontend, Hash = Hash, Images = [new ImageResourceInfo(Libs.Gpu.Rendering.ImageResourceClass.Sampled, false)] };
        var stage = new DirectStage(_stage.Table, new ShaderStageResources(program, new ResourceSnapshot()), 0, 0);
        new uint[] { 0x2000, 0, 0, 0, 0, 1u << 25, 7, 0 }.CopyTo(_words, 4);
        var statistics = new MipStatistics();
        var report = new byte[MipStatistics.ReportBytes];

        fixed (uint* words = _words) stage.NoteSampledTextures(words, statistics);

        Assert.True(statistics.TryWriteReport(report));
        Assert.Equal(0x10000u | (7u << 24), BitConverter.ToUInt32(report, (int)MipStatistics.FirstCounterOffset + 7 * 8));
    }

    [Fact]
    public void ConvertedWordsEqualTheMaterializedDescriptors()
    {
        Assert.True(TryConvert(out _));
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(_plan, new ResourceRuntimeInputs { UserData = _userData }, ref snapshot, ref specialization));
        Assert.Equal(Assert.Single(snapshot.Buffers), _words[..4]);
        Assert.Equal(Assert.Single(snapshot.Images), _words[4..12]);
        Assert.Equal(new uint[] { 0x1000, 0x34, 256, 0x11 }, _words[..4]);
    }

    [Fact]
    public void ImageConversionsAreKeptUntilTheirVersionChanges()
    {
        Assert.True(TryConvert(out var first));
        var words = _words.ToArray();
        Assert.True(TryConvert(out var repeated));
        Assert.Equal(1, _frontend.Conversions);
        Assert.Equal(first, repeated);
        Assert.Equal(words, _words);

        _frontend.Version++;
        _frontend.Format = 21;
        Assert.True(TryConvert(out var replaced));
        Assert.Equal(2, _frontend.Conversions);
        Assert.NotEqual(first, replaced);
    }

    [Fact]
    public void WordsTheConversionDropsStillDistinguishDraws()
    {
        Assert.True(TryConvert(out var first));
        var words = _words.ToArray();
        _userData[12]++;
        Assert.True(TryConvert(out var other));
        Assert.Equal(words, _words);
        Assert.NotEqual(first, other);
    }

    // An integer image needs a copy of a sampler that filters another image. The copy has no words of its own.
    [Fact]
    public void ASamplerSharedWithAnIntegerImageKeepsItsTable()
    {
        const uint format32Sint = 21, format32Float = 22;
        var plan = ShaderResourcePlan.Extract(Program(Image(0, "ImageSample", 0, 16), Image(8, "ImageSample", 8, 16), EndProgram(16)), ShaderStage.Pixel, Hash, 0, 20);
        uint[] ImageWords(uint address, uint format) =>
            [address, format << 20, 3 | 3 << 14, 9u << 28 | DescriptorConstants.IdentityDestinationSelect, 0, 0, 0, 0];
        uint[] userData = [.. ImageWords(0x1000, format32Float), .. ImageWords(0x2000, format32Sint), 0, 0xFFF000, 0, 0];
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, new ResourceRuntimeInputs { UserData = userData }, ref snapshot, ref specialization));
        Assert.Equal((1, 2), (plan.Info.Samplers.Count, snapshot.Samplers.Length));
        var expected = new ShaderStageResources(new ShaderProgramInfo { Plan = plan, Hash = Hash }, snapshot);
        Assert.Null(DirectDraws.TableOf(in expected, out _));
        snapshot.Samplers[1] = [.. snapshot.Samplers[0]];
        Assert.NotNull(DirectDraws.TableOf(in expected, out _));
    }

    [Fact]
    public void DescriptorsTheCommandThreadCannotConvertAreRefused()
    {
        _frontend.Prepared = false;
        Assert.False(TryConvert(out _));
        _frontend.Prepared = true;
        Assert.True(TryConvert(out _));
        _userData[3] |= RefusedFormat;
        Assert.False(TryConvert(out _));
    }

    [Fact]
    public void AbsentImagesNeedNoConversion()
    {
        _userData.AsSpan(8).Clear();
        _frontend.Prepared = false;
        Assert.True(TryConvert(out _));
        Assert.False(_words.AsSpan(4, 8).ContainsAnyExcept(0u));
    }

    [Fact]
    public void AStateThatKeepsFailingItsConversionsIsRefused()
    {
        var state = new DirectState(default, false);
        for (var index = 0; index < 100_000; index++) state.NoteConversion(index % 5 != 0);
        Assert.Equal(DirectState.Unknown, state.Phase);
        for (var index = 0; index < 2000; index++) state.NoteConversion(false);
        Assert.Equal(DirectState.Refused, state.Phase);
    }

    [Fact]
    public void DirectUserConfigKeepsTopologyButIgnoresThePerDrawIndexOffset()
    {
        var user = new UserConfigRegisters { PrimitiveType = 4 };
        var key = DirectDigest.OfUserConfig(user);
        user.IndexOffset = 8;
        Assert.Equal(key, DirectDigest.OfUserConfig(user));
        user.PrimitiveType = 5;
        Assert.NotEqual(key, DirectDigest.OfUserConfig(user));
    }

    [Fact]
    public void DirectProgramsIgnoreTheMeshDataPointerButKeepProgramIdentity()
    {
        var shader = new ShaderProgramRegisters();
        shader.Vertex.ExportAddress = 0x1000;
        shader.Vertex.GeometryUserDataAddress = 0x2000;
        var key = DirectDigest.OfPrograms(shader, 1);

        shader.Vertex.GeometryUserDataAddress = 0x3000;
        Assert.Equal(key, DirectDigest.OfPrograms(shader, 1));
        Assert.NotEqual(key, DirectDigest.OfPrograms(shader, 2));
        shader.Vertex.GeometryAddress = 0x4000;
        Assert.NotEqual(key, DirectDigest.OfPrograms(shader, 1));
    }

    // The bounds only matter while the test is on. A pass leaves new ones behind each frame.
    [Theory]
    [InlineData(0u, true)]
    [InlineData(8u, false)]
    public void DepthBoundsSeparateDrawsOnlyWhileTheirTestIsOn(uint control, bool same)
    {
        var context = new ContextRegisters();
        context.DepthTarget = context.DepthTarget with { DepthControl = control };
        var key = DirectDigest.OfContext(context, null);
        context.DepthBoundsMin = 0.25f;
        Assert.Equal(same, key == DirectDigest.OfContext(context, null));
        (context.DepthBoundsMin, context.DepthBoundsMax) = (0f, 0.75f);
        Assert.Equal(same, key == DirectDigest.OfContext(context, null));
    }

    // A tessellated draw leaves its table's address behind, a new one each frame, for the draws after it.
    [Fact]
    public void DirectProgramsIgnoreTablePointersThatNoDirectDrawReads()
    {
        var shader = new ShaderProgramRegisters();
        shader.Vertex.ExportAddress = 0x1000;
        var key = DirectDigest.OfPrograms(shader, 1);
        shader.Vertex.HullUserDataAddress = 0x2000;
        shader.Pixel.UserDataAddress = 0x3000;
        shader.Pixel.AuxiliaryTableAddress = 0x4000;
        Assert.Equal(key, DirectDigest.OfPrograms(shader, 1));
        shader.Vertex.HullAddress = 0x5000;
        Assert.NotEqual(key, DirectDigest.OfPrograms(shader, 1));
    }

    [Fact]
    public void TheWrittenRegistersOfAStageThatDeclaresNoneSeparateItsDraws()
    {
        var shader = new ShaderProgramRegisters();
        Assert.Equal(0ul, DirectDigest.UndeclaredUserData(shader));
        shader.Vertex.GeometryUserScalars.SetRange(0, [1, 2], default);
        shader.Pixel.UserScalars.SetRange(0, [1, 2, 3, 4], default);
        Assert.Equal((2ul << 32) | 4, DirectDigest.UndeclaredUserData(shader));
        shader.Vertex.GeometryResource2 = GeometryResource2.Decode(2u << 1);
        Assert.Equal(4ul, DirectDigest.UndeclaredUserData(shader));
        shader.Pixel.Resource2 = PixelResource2.Decode(4u << 1);
        Assert.Equal(0ul, DirectDigest.UndeclaredUserData(shader));
    }

    [Fact]
    public void AProgramThatReadsMoreUserDataThanItsStateKeepsIsNoTemplate()
    {
        var state = new DirectState(default, false);
        state.Learn(RecordOf());
        Assert.Null(state.Refusal);
        fixed (uint* words = _words)
        {
            Assert.Null(DirectDraws.Mismatch(state, words, RecordOf()));
            Assert.Equal("vertex_shape", DirectDraws.Mismatch(state, words, RecordOf(0)));
        }
    }

    // The user data of a fused mesh program starts with an address that no direct key holds.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFusedMeshProgramIsNoTemplate(bool fused)
    {
        var plan = ShaderResourcePlan.Extract(Program(EndProgram(0)) with { IsFusedProgram = fused }, ShaderStage.Mesh, Hash, 0, 16);
        var stage = new ShaderStageResources(new ShaderProgramInfo { Plan = plan, Hash = Hash, Bindings = new BindingLayout() }, new ResourceSnapshot());
        var record = RecordOf();
        record.State.Programs = new GraphicsPrograms(new VertexInputInfo { Stage = stage }, new PixelInputInfo()) { Available = true, MeshInput = new MeshDrawConfiguration() };
        Assert.Equal(fused ? "geometry" : null, DirectDraws.Refuses(record, indirect: false));
    }

    private static ResolvedDraw RecordOf(params uint[] registers)
    {
        var program = new ShaderProgramInfo
        {
            Plan = ShaderResourcePlan.Extract(Program(EndProgram(0)), ShaderStage.Vertex, Hash, 0, 16),
            Hash = Hash,
            Bindings = new BindingLayout { UserDataRegisters = registers },
        };
        var stage = new ShaderStageResources(program, new ResourceSnapshot { UserData = new uint[registers.Length] });
        var record = new ResolvedDraw { Kind = ResolvedDrawKind.Draw };
        record.State.ColorCount = 1;
        record.State.PixelActive = false;
        record.State.Programs = new GraphicsPrograms(new VertexInputInfo { Stage = stage }, new PixelInputInfo()) { Available = true };
        return record;
    }

    private bool TryConvert(out DirectKey key)
    {
        var memory = new NoMemory();
        fixed (uint* userData = _userData, words = _words)
        fixed (ulong* registers = _registers)
        {
            Assert.True(_stage.Table.TryEvaluate(ref memory, userData, _userData.Length, 0, words, registers));
            var digest = new DirectDigest(default);
            var converted = _descriptors.TryNormalize(_stage, words, ref digest);
            if (converted) digest.AddDescriptors(_stage.Table, words);
            key = digest.Key;
            return converted;
        }
    }

    private struct NoMemory : IDirectTableMemory
    {
        public readonly byte* Resolve(ulong address, uint bytes) => null;
    }

    private sealed class ConvertingFrontend : IShaderFrontend
    {
        public long Version;
        public uint Format = 22;
        public int Conversions;
        public bool Prepared = true;

        public ulong CacheDomain => 1;

        public BufferDescriptorNormalizer NormalizeBufferDescriptor => static words =>
            (words[3] & RefusedFormat) != 0 ? throw new InvalidDataException("test") : [words[0], words[1] & 0xFFFF00FF, words[2], words[3] | 1];

        public ImageDescriptorNormalizer NormalizeImageDescriptor => (words, _, _, _) => [words[0], Format << 20, 0, 0xFACu | (9u << 28), 0, 0, 0, 0];

        public Func<long> ImageNormalizationVersion => () => Version;

        public uint[] NormalizeImageForResolution(ReadOnlySpan<uint> words, ShaderStage stage, ulong shaderHash, string source, bool allowPreparation)
        {
            Assert.False(allowPreparation);
            Assert.Equal(Hash, shaderHash);
            Conversions++;
            return Prepared ? NormalizeImageDescriptor(words, stage, shaderHash, source) : throw new SerialResolveRequiredException("test");
        }

        public RegisteredShader ReadShader(CpuContext context, ulong codeAddress, string label, ReadOnlySpan<uint> userData = default) => throw new NotSupportedException();

        public bool TryDecode(CpuContext context, RegisteredShader shader, out Gen5ShaderProgram program, out string error) => throw new NotSupportedException();
    }
}
