// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// A material table selects its image through a record the shader indexes at run time. While the table is small the
// planner binds every image it can select, as it always did; when it selects more than a draw can bind, a host with the
// bindless heap plans the program again so the image is a heap record read at run time, and any other host rejects the draw.
[Collection(SchedulingStateCollection.Name)]
public sealed class HeapRecordReplanTests : IDisposable
{
    private const ulong Code = PipelineTestGuest.MemoryBase + 0x1000;
    private const ulong Header = PipelineTestGuest.MemoryBase + 0x8000;
    private const ulong Function = PipelineTestGuest.MemoryBase + 0x9000;
    private const ulong CallTable = PipelineTestGuest.MemoryBase + 0xA000;
    private const ulong Srt = PipelineTestGuest.MemoryBase + 0x1_0000;
    private const ulong Materials = PipelineTestGuest.MemoryBase + 0x2_0000;
    private const ulong Heap = PipelineTestGuest.MemoryBase + 0x8_0000;
    private const uint MaterialBytes = 0x74;
    private const uint KeyOffset = 60;
    private const uint ImageType2D = 9;
    private const uint Format32Float = 22;
    private const uint Format32Uint = 20;

    private readonly FatalScope _fatal = new();
    private readonly PipelineTestGuest _guest = new();

    public void Dispose() => _fatal.Dispose();

    private static uint Low(ulong value) => unchecked((uint)value);

    private static uint High(ulong value) => (uint)(value >> 32);

    // The shader's user data: the pointer to its resource table, then two sampler descriptors.
    private static uint[] UserData(ulong srt = Srt) =>
        [Low(srt), High(srt), 0x880, 0x00FFF000, 0x0A503F44, 0, 0x880, 0x00FFF000, 0x0A503F44, 0];

    // The resource table the shader reads at fixed offsets (+32: the material V#, +48: the heap V#), the material
    // records, and the heap of T#s they select by key.
    private void WriteScene(uint materialCount, uint declaredCount = 0, ulong offset = 0)
    {
        // The V#s may declare more records than the guest has mapped, as a game's pools do.
        var declared = declaredCount == 0 ? materialCount : declaredCount;
        var materials = Materials + offset;
        var heap = Heap + offset;
        _guest.WriteWords(Srt + offset + 32,
            Low(materials), High(materials) | (MaterialBytes << 16), declared, 0x00FFF000,
            Low(heap), High(heap), declared * 32, 0x00FFF000);
        var records = new uint[materialCount * (MaterialBytes / 4)];
        for (uint material = 0; material < materialCount; material++)
        {
            records[material * (MaterialBytes / 4) + KeyOffset / 4] = material;
        }

        _guest.WriteWords(materials, records);
        for (uint key = 0; key < materialCount; key++)
        {
            // Every record holds a different image, so no two candidates share a binding.
            _guest.WriteWords(heap + key * 32, 0x2000 + key, Format32Float << 20, 0, 0xFAC | (ImageType2D << 28), 0, 0, 0, 0);
        }
    }

    // One record of the table holds an image of another kind than the others (an integer texture where they are float).
    private void WriteImageOfAnotherKind(uint key) =>
        _guest.WriteWords(Heap + key * 32, 0x2000 + key, Format32Uint << 20, 0, 0xFAC | (ImageType2D << 28), 0, 0, 0, 0);

    private static StageCompileOptions PixelOptions() => new()
    {
        PixelInfo = new PixelInputInfo(),
        PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
    };

    private bool TryCompile(out ShaderStageResources stage, out string rejection, bool linked = false)
    {
        // Linked, the shader first calls a function that returns at once, through a table whose V# follows its user data.
        _guest.WriteWords(Function, 0xBF800000, 0xBE80200E);
        _guest.WriteWords(CallTable, Low(Function), High(Function), 0, 0);
        _guest.RegisterProgram(Code, Header, linked
            ? [0xF4280406, 125u << 25, 0xBF8C0000, 0xBE8E0310, 0xBE8F0311, 0xBE900312, 0xBE910313, 0xBE8E210E, .. CapturedShaders.MaterialTablePixelShader]
            : CapturedShaders.MaterialTablePixelShader);
        var source = _guest.Source(Code, ShaderStage.Pixel, linked
            ? [.. UserData(), 0, 0, .. PipelineTestGuest.BufferDescriptor(CallTable, 16, 1, 0)] : UserData());
        var cursor = 0u;
        return _guest.Programs.TryGetProgram(source, PixelOptions(), strictShaders: false, ref cursor, out _, out stage, out rejection);
    }

    [Fact]
    public void ANewSessionStartsWithTheHeapPlanEvenWhenTheTableShrank()
    {
        _guest.Host.SupportsBindlessHeap = true;
        var path = _guest.Host.HeapRecordPath = Path.GetTempFileName();
        try
        {
            _guest.RegisterProgram(Code, Header, CapturedShaders.MaterialTablePixelShader);
            foreach (var count in new uint[] { 200, 3 })
            {
                WriteScene(count);
                var cache = new ShaderProgramCache(_guest.Context, _guest.Compiler, _guest.Host);
                var cursor = 0u;
                cache.GetOrCompile(_guest.Source(Code, ShaderStage.Pixel, UserData()), PixelOptions(), ref cursor, out _);
                Assert.True(_guest.Compiler.Requests.Last().Resources.Info.UsesBindlessHeap);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Programs are planned beside each other, so several can outgrow their bindings at once: the next session knows them all.
    [Fact]
    public void ProgramsThatOutgrowTheirBindingsTogetherAreAllRemembered()
    {
        const int programs = 256;
        _guest.Host.SupportsBindlessHeap = true;
        var path = _guest.Host.HeapRecordPath = Path.GetTempFileName();
        try
        {
            var cache = new ShaderProgramCache(_guest.Context, _guest.Compiler, _guest.Host);
            var remember = typeof(ShaderProgramCache).GetMethod("RememberHeapRecords", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .CreateDelegate<Action<ShaderSource>>(cache);
            var threads = Enumerable.Range(0, 4).Select(thread => new Thread(() =>
            {
                for (var program = thread; program < programs; program += 4)
                    remember(new ShaderSource(new RegisteredShader(Code, 0, 4, 0, 0, 0, 0), (ulong)program, [], 0, ShaderStage.Pixel));
            })).ToArray();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();
            Assert.Equal(programs, File.ReadLines(path).Distinct().Count());
        }
        finally
        {
            File.Delete(path);
        }
    }

    // A worker defers unreadable descriptors. Linked shaders can lose the page while reading the call table.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ATableTheGpuOwnsIsReadBackBeforeTheDrawFails(bool linked, bool ahead = false)
    {
        WriteScene(materialCount: 8);
        var owned = !linked;
        _guest.Host.WordRead = address => owned |= address == Function;
        _guest.Host.RefuseCleanRead = address => owned && address is >= Srt + 32 and < Srt + 64;
        _guest.Host.ResolvesAhead = ahead;
        if (ahead)
        {
            Assert.Throws<SharpEmu.Libs.Gpu.GpuCommands.SerialResolveRequiredException>(() => TryCompile(out _, out _, linked));
            Assert.Empty(_guest.Compiler.Requests);
            _guest.Host.ResolvesAhead = false;
            _guest.Host.RefuseCleanRead = null;
        }

        Assert.True(TryCompile(out _, out var rejection, linked), rejection);
        Assert.True(Assert.Single(_guest.Compiler.Requests).Resources.Info.Images.Count > 1);
    }

    [Fact]
    public void ATableThatFitsStaysOnItsPlannedBinding()
    {
        _guest.Host.SupportsBindlessHeap = true;
        WriteScene(materialCount: 8);

        Assert.True(TryCompile(out _, out var rejection), rejection);

        var request = Assert.Single(_guest.Compiler.Requests);
        Assert.False(request.Resources.Info.UsesBindlessHeap);
        Assert.Empty(request.HeapImageByMemoryIndex);
        Assert.True(request.Resources.Info.Images.Count > 1);
    }

    [Fact]
    public void ATableTooLargeToBindIsRejectedWithoutTheHeap()
    {
        _guest.Host.SupportsBindlessHeap = false;
        WriteScene(materialCount: 200);

        Assert.False(TryCompile(out _, out var rejection));

        Assert.Contains("ImageCapacityExceeded", rejection);
        Assert.Empty(_guest.Compiler.Requests);
    }

    [Fact]
    public void ATableTooLargeToBindIsReadFromTheHeapWhenTheHostHasOne()
    {
        _guest.Host.SupportsBindlessHeap = true;
        WriteScene(materialCount: 200);

        Assert.True(TryCompile(out var stage, out var rejection), rejection);

        var request = Assert.Single(_guest.Compiler.Requests);
        Assert.True(request.Resources.Info.UsesBindlessHeap);
        Assert.NotEmpty(request.HeapImageByMemoryIndex);
        // The material table is no longer enumerated: nothing but the fixed images is bound.
        Assert.True(request.Resources.Info.Images.Count < 8);
        Assert.Equal(request.Resources.Info.Images.Count, stage.Resources.Images.Length);

        // The program keeps its heap plan: another draw finds the permutation, whatever the table holds now.
        WriteScene(materialCount: 3);
        Assert.True(TryCompile(out _, out rejection), rejection);
        Assert.Single(_guest.Compiler.Requests);
    }

    // SHARPEMU_HEAP_RECORD_TABLE_IMAGES: a table that fits but binds many images at every use is read from the heap as well,
    // planned so before its first compile.
    [Fact]
    public void ATableThatBindsManyImagesIsReadFromTheHeapAtTheThreshold()
    {
        _guest.Host.SupportsBindlessHeap = true;
        _guest.Programs.HeapRecordTableImages = 4;
        WriteScene(materialCount: 8);

        Assert.True(TryCompile(out var stage, out var rejection), rejection);

        var request = Assert.Single(_guest.Compiler.Requests);
        Assert.True(request.Resources.Info.UsesBindlessHeap);
        Assert.NotEmpty(request.HeapImageByMemoryIndex);
        Assert.Equal(request.Resources.Info.Images.Count, stage.Resources.Images.Length);

        // Another draw keeps the heap plan's permutation.
        WriteScene(materialCount: 3);
        Assert.True(TryCompile(out _, out rejection), rejection);
        Assert.Single(_guest.Compiler.Requests);
    }

    [Fact]
    public async Task ADrawRematerializesItsResourcesWhenAnotherDrawReplans()
    {
        const ulong otherTableOffset = 0x4_0000;
        var timeout = TimeSpan.FromSeconds(30);
        _guest.Host.SupportsBindlessHeap = true;
        _guest.Programs.HeapRecordTableImages = 6;
        _guest.RegisterProgram(Code, Header, CapturedShaders.MaterialTablePixelShader);
        WriteScene(materialCount: 3);
        WriteScene(materialCount: 8, offset: otherTableOffset);
        var source = _guest.Source(Code, ShaderStage.Pixel, UserData());
        var otherSource = _guest.Source(Code, ShaderStage.Pixel, UserData(Srt + otherTableOffset));

        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var replanned = new ManualResetEventSlim();
        // Only the original plan reads the first table's image descriptors during materialization.
        _guest.Host.RefuseCleanRead = address =>
        {
            if (address == Heap && reading.TrySetResult())
                Assert.True(replanned.Wait(timeout), "The second draw did not finish.");
            return false;
        };

        var firstDraw = Task.Run(() =>
        {
            var cursor = 0u;
            Assert.True(_guest.Programs.TryGetProgram(source, PixelOptions(), strictShaders: false,
                ref cursor, out _, out var stage, out var rejection), rejection);
            return stage;
        });

        ShaderStageResources firstStage;
        try
        {
            await reading.Task.WaitAsync(timeout);
            var cursor = 0u;
            Assert.True(_guest.Programs.TryGetProgram(otherSource, PixelOptions(), strictShaders: false,
                ref cursor, out _, out var secondStage, out var rejection), rejection);
            Assert.Equal(1u, secondStage.Program!.Bindings!.HeapViewCount);
            Assert.Equal(Heap + otherTableOffset, Assert.Single(secondStage.Resources.Heaps).Base);
        }
        finally
        {
            replanned.Set();
            firstStage = await firstDraw.WaitAsync(timeout);
        }

        Assert.Equal(firstStage.Program!.Bindings!.HeapViewCount, (uint)firstStage.Resources.Heaps.Length);
        Assert.Equal(Heap, Assert.Single(firstStage.Resources.Heaps).Base);
        Assert.Single(_guest.Compiler.Requests);
    }

    // Below the threshold the table keeps its planned binding.
    [Fact]
    public void ATableBelowTheThresholdStaysOnItsPlannedBinding()
    {
        _guest.Host.SupportsBindlessHeap = true;
        _guest.Programs.HeapRecordTableImages = 64;
        WriteScene(materialCount: 8);

        Assert.True(TryCompile(out _, out var rejection), rejection);

        var request = Assert.Single(_guest.Compiler.Requests);
        Assert.False(request.Resources.Info.UsesBindlessHeap);
    }

    // Demon's Souls (compute 0x9FB5CC274B5E4F82): "indirect image table ... has incompatible candidates", and the dispatch was
    // skipped every frame. An image of another kind cannot share the table's binding.
    [Fact]
    public void ATableWithAnImageOfAnotherKindIsReadFromTheHeapWhenTheHostHasOne()
    {
        _guest.Host.SupportsBindlessHeap = true;
        WriteScene(materialCount: 8);
        WriteImageOfAnotherKind(key: 5);

        Assert.True(TryCompile(out _, out var rejection), rejection);

        var request = Assert.Single(_guest.Compiler.Requests);
        Assert.True(request.Resources.Info.UsesBindlessHeap);
        Assert.NotEmpty(request.HeapImageByMemoryIndex);
    }

    [Fact]
    public void ATableWithAnImageOfAnotherKindReadsItAsNullWithoutTheHeap()
    {
        _guest.Host.SupportsBindlessHeap = false;
        WriteScene(materialCount: 8);
        WriteImageOfAnotherKind(key: 5);

        Assert.True(TryCompile(out _, out var rejection), rejection);

        var request = Assert.Single(_guest.Compiler.Requests);
        Assert.False(request.Resources.Info.UsesBindlessHeap);
        Assert.True(request.Resources.Info.Images.Count > 1);

        // The program keeps reading such a candidate as null: a table of one kind again finds the permutation.
        WriteScene(materialCount: 8);
        Assert.True(TryCompile(out _, out rejection), rejection);
    }

    // A pool V# declares far more records than a draw can enumerate (the Ghost of Yotei fog cards pick their record per lane
    // from such a table). The table used to read as the null image without asking the heap; a host that has one reads it.
    [Fact]
    public void ATableTooLargeToEnumerateIsReadFromTheHeapWhenTheHostHasOne()
    {
        _guest.Host.SupportsBindlessHeap = true;
        WriteScene(materialCount: 4, declaredCount: 0x40000);

        Assert.True(TryCompile(out _, out var rejection), rejection);

        var request = Assert.Single(_guest.Compiler.Requests);
        Assert.True(request.Resources.Info.UsesBindlessHeap);
        Assert.NotEmpty(request.HeapImageByMemoryIndex);
    }

    [Fact]
    public void ATableTooLargeToEnumerateStillReadsAsNullWithoutTheHeap()
    {
        _guest.Host.SupportsBindlessHeap = false;
        WriteScene(materialCount: 4, declaredCount: 0x40000);

        Assert.True(TryCompile(out _, out var rejection), rejection);

        var request = Assert.Single(_guest.Compiler.Requests);
        Assert.False(request.Resources.Info.UsesBindlessHeap);
    }

    [Fact]
    public void ATableWithUnreadableCandidateEntriesIsReadFromTheHeapWhenTheHostHasOne()
    {
        uint[] bitScanAddressTableShader =
        [
            0x7E040500, // v_readfirstlane_b32 s2, v0
            0xBF070280, // s_cmp_lg_u32 0, s2
            0xBF840006, // s_cbranch_scc0 6
            0xBE821302, // s_ff1_i32_b32 s2, s2
            0x8F028502, // s_lshl_b32 s2, s2, 5
            0xF40C0100, 0x04000000, // s_load_dwordx8 s[4:11], s[0:1], s2
            0xF0000100, 0x00010000, // image_load v0, v0, s[4:11] dmask:0x1 dim:1D
            0xBF810000, // s_endpgm
        ];

        _guest.Host.SupportsBindlessHeap = true;
        for (uint key = 0; key < 4; key++)
        {
            _guest.WriteWords(Heap + key * 32, 0x2000 + key, Format32Float << 20, 0, 0xFAC | (8u << 28), 0, 0, 0, 0);
        }

        // Only four entries are readable on the host; probing all 32 bit-scan slots fails host enumeration.
        _guest.Host.RefuseCleanRead = address => address >= Heap + 4 * 32;
        _guest.RegisterProgram(Code, Header, bitScanAddressTableShader);
        var source = _guest.Source(Code, ShaderStage.Compute, [Low(Heap), High(Heap)]);
        var cursor = 0u;

        Assert.True(_guest.Programs.TryGetProgram(source, PipelineTestGuest.ComputeOptions(32), strictShaders: true,
            ref cursor, out _, out var stage, out var rejection), rejection);

        var request = Assert.Single(_guest.Compiler.Requests);
        Assert.True(request.Resources.Info.UsesBindlessHeap);
        Assert.NotEmpty(request.HeapImageByMemoryIndex);
        Assert.Equal(1u, stage.Program!.Bindings!.HeapViewCount);
    }
}
