// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class ScalarGraphDiskCacheTests
{
    [Fact]
    public void CachePreservesConditionalMasksAndMedianSources()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sharpemu-graph-" + Guid.NewGuid().ToString("N"));
        try
        {
            var program = Program(
                new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop3, "VMed3U32", [0u, 0u],
                    [Operand(0x10000), Operand(0x20000), Gen5Operand.Vector(7)],
                    [Gen5Operand.Vector(3)], null),
                new Gen5ShaderInstruction(8, Gen5ShaderEncoding.Vop2, "VCndmaskB32", [0u, 0u],
                    [Gen5Operand.Vector(3), Gen5Operand.Vector(7)], [Gen5Operand.Vector(4)],
                    new Gen5SdwaControl(5, 0, 4, 5, false, false, 0, 0, 0, false, null)),
                EndProgram(16));
            var direct = ScalarGraphDiskCache.Build(program, 0, 4, null, 64, "0");
            var fresh = ScalarGraphDiskCache.Build(program, 0, 4, null, 64, directory);
            var file = Assert.Single(Directory.GetFiles(directory, "*.graph"));
            var timestamp = File.GetLastWriteTimeUtc(file);
            var restored = ScalarGraphDiskCache.Build(program, 0, 4, null, 64, directory);
            Assert.Equal(timestamp, File.GetLastWriteTimeUtc(file));
            byte[] Snapshot(ScalarValueGraph graph)
            {
                Assert.Single(graph.ConditionalMaskResults);
                Assert.Equal(3, Assert.Single(graph.UnsignedMedianSources).Value.Length);
                using var stream = new MemoryStream();
                using var writer = new BinaryWriter(stream);
                graph.WriteSnapshot(writer);
                return stream.ToArray();
            }
            Assert.Equal(Snapshot(direct), Snapshot(fresh));
            Assert.Equal(Snapshot(direct), Snapshot(restored));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void HitMarksItsEntryUsedWithoutRewritingIt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sharpemu-graph-" + Guid.NewGuid().ToString("N"));
        try
        {
            var program = Program(ScalarLoad(0, 2, 8), EndProgram(8));
            _ = ScalarGraphDiskCache.Build(program, 0, 16, null, 64, directory);
            var file = Assert.Single(Directory.GetFiles(directory, "*.graph"));
            var written = File.GetLastWriteTimeUtc(file);
            var old = written.AddDays(-1);
            File.SetLastAccessTimeUtc(file, old);
            _ = ScalarGraphDiskCache.Build(program, 0, 16, null, 64, directory);
            Assert.Equal(written, File.GetLastWriteTimeUtc(file));
            Assert.True(File.GetLastAccessTimeUtc(file) > old);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void TrimDropsTheEntriesUsedLongestAgoUntilTheTarget()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sharpemu-graph-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            var now = DateTime.UtcNow;
            string Entry(string name, int hoursAgoWritten, int hoursAgoUsed)
            {
                var path = Path.Combine(directory, name + ".graph");
                File.WriteAllBytes(path, new byte[100]);
                File.SetLastWriteTimeUtc(path, now.AddHours(-hoursAgoWritten));
                File.SetLastAccessTimeUtc(path, now.AddHours(-hoursAgoUsed));
                return path;
            }

            // Written first but used last: kept, where trimming by write time would drop it first. A hit leaves the
            // last access time at or after the write time.
            var usedLast = Entry("a", 10, 0);
            var usedFirst = Entry("b", 9, 9);
            var usedSecond = Entry("c", 8, 5);
            var usedThird = Entry("d", 7, 3);
            Assert.Equal(400, ScalarGraphDiskCache.Trim(directory, 100, 500, 300));
            Assert.Equal(200, ScalarGraphDiskCache.Trim(directory, 100, 450, 300));
            Assert.True(File.Exists(usedLast));
            Assert.True(File.Exists(usedThird));
            Assert.False(File.Exists(usedFirst));
            Assert.False(File.Exists(usedSecond));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void CachePreservesExcludedRegistersAcrossReloads()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sharpemu-graph-" + Guid.NewGuid().ToString("N"));
        try
        {
            var program = Program(ScalarLoad(0, 2, 8), EndProgram(8));
            foreach (var mask in new[] { 0UL, 0xFCUL })
            {
                var direct = ScalarGraphDiskCache.Build(program, 0, 16, null, 64, "0", mask);
                var fresh = ScalarGraphDiskCache.Build(program, 0, 16, null, 64, directory, mask);
                var path = Path.Combine(directory, ScalarGraphDiskCache.Key(program, 0, 16, null, 64, mask) + ".graph");
                var timestamp = File.GetLastWriteTimeUtc(path);
                var restored = ScalarGraphDiskCache.Build(program, 0, 16, null, 64, directory, mask);
                Assert.Equal(timestamp, File.GetLastWriteTimeUtc(path));
                foreach (var graph in new[] { direct, fresh, restored })
                {
                    Assert.Equal(mask, graph.ExcludedUserDataRegisters);
                    Assert.Equal(mask != 0, graph.Accesses[0]!.Handle!.Operands[0].IsUndefined);
                    Assert.Equal(mask == 0 ? new uint[] { 2, 3 } : Array.Empty<uint>(),
                        BindingLayout.CollectUserDataRegisters(program, 0, 16, graph.ExcludedUserDataRegisters));
                }
            }
            Assert.Equal(2, Directory.GetFiles(directory, "*.graph").Length);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void SnapshotPreservesCyclesInterningAndInstructionProvenance()
    {
        var program = Program(ScalarLoad(0, 0, 4), EndProgram(8));
        var graph = ScalarValueGraph.Build(program, 0, 4);
        var phi = graph.Phi(0, ScalarValueType.U32);
        phi.SetPhiOperands([1, 2], [graph.UserData(0), phi]);
        graph.BranchConditions[0] = phi;
        graph.BuilderInstruction = (4, "unsupported");
        var undefined = graph.Undefined(ScalarValueType.U32);
        var scan = graph.FindLowestSetBit(graph.UserData(1), 12);
        graph.BranchConditions[4] = undefined;
        graph.BranchConditions[12] = scan;
        graph.ConditionalMaskResults[4] = phi;
        graph.UnsignedMedianSources[8] = [phi, undefined, scan];
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true)) graph.WriteSnapshot(writer);
        stream.Position = 0;
        using var reader = new BinaryReader(stream);
        var restored = ScalarValueGraph.ReadSnapshot(reader, program, 0, 4, null, 64);
        var loop = restored.BranchConditions[0];
        Assert.Same(loop, loop.Operands[1]);
        Assert.Same(loop, restored.ConditionalMaskResults[4]);
        Assert.Equal(new[] { loop, restored.BranchConditions[4], restored.BranchConditions[12] },
            restored.UnsignedMedianSources[8]);
        Assert.Equal(new[] { 1, 2 }, loop.PhiPredecessors);
        Assert.Same(restored.UserData(0), loop.Operands[0]);
        Assert.Same(restored.UserData(0).Operands, restored.UserData(1).Operands);
        Assert.Same(restored.BranchConditions[4], restored.Undefined(ScalarValueType.U32));
        Assert.True(restored.TryGetUndefinedOrigin(restored.BranchConditions[4], out var origin));
        Assert.Equal((4u, "unsupported"), origin);
        Assert.Same(restored.BranchConditions[12], restored.FindLowestSetBit(restored.UserData(1), 12));
        Assert.Equal(graph.Accesses.Length, restored.Accesses.Length);
        Assert.NotSame(graph.Accesses[0]!.Read, restored.Accesses[0]!.Read);
        Assert.True(restored.Equivalent(graph.Accesses[0]!.Read!, restored.Accesses[0]!.Read!));
    }

    [Fact]
    public void CacheReusesSnapshotAndRebuildsTruncatedOrCorruptEntries()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sharpemu-graph-" + Guid.NewGuid().ToString("N"));
        try
        {
            var program = Program(ScalarLoad(0, 0, 4), EndProgram(8));
            var first = ScalarGraphDiskCache.Build(program, 0, 4, null, 64, directory);
            var file = Assert.Single(Directory.GetFiles(directory, "*.graph"));
            var bytes = File.ReadAllBytes(file);
            var timestamp = File.GetLastWriteTimeUtc(file);
            var second = ScalarGraphDiskCache.Build(program, 0, 4, null, 64, directory);
            Assert.Equal(timestamp, File.GetLastWriteTimeUtc(file));
            Assert.NotSame(first, second);
            Assert.Equal(first.Values.Count, second.Values.Count);
            var different = Program(ScalarLoad(0, 2, 4), EndProgram(8));
            var differentKey = ScalarGraphDiskCache.Key(different, 0, 4, null, 64);
            var differentFile = Path.Combine(directory, differentKey + ".graph");
            File.WriteAllBytes(differentFile, bytes);
            _ = ScalarGraphDiskCache.Build(different, 0, 4, null, 64, directory);
            Assert.NotEqual(bytes, File.ReadAllBytes(differentFile));
            foreach (var corrupt in new[] { bytes[..20], bytes.Select((b, i) => i == 40 ? (byte)(b ^ 1) : b).ToArray() })
            {
                File.WriteAllBytes(file, corrupt);
                var rebuilt = ScalarGraphDiskCache.Build(program, 0, 4, null, 64, directory);
                Assert.Equal(first.Values.Count, rebuilt.Values.Count);
                Assert.Equal(bytes, File.ReadAllBytes(file));
            }
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void KeysIncludeEffectiveInstructionsControlsWaveAndFixedFunctionLoads()
    {
        var instruction = ScalarLoad(0, 0, 4);
        var program = Program(instruction, EndProgram(8));
        string Key(Gen5ShaderProgram p, uint wave = 64, IReadOnlySet<uint>? loads = null, uint count = 4) =>
            ScalarGraphDiskCache.Key(p, 0, count, loads, wave);
        var key = Key(program);
        Assert.NotEqual(key, Key(program, 32));
        Assert.NotEqual(key, Key(program, count: 8));
        Assert.NotEqual(key, Key(program, loads: new HashSet<uint> { 0 }));
        Assert.NotEqual(key, Key(Program(instruction with { Opcode = "SBufferLoadDword" }, EndProgram(8))));
        Assert.NotEqual(key, Key(Program(instruction with { Control = new Gen5ScalarMemoryControl(1, 32, null) }, EndProgram(8))));
        Assert.Equal(key, Key(program with { Address = program.Address + 4096 }));

        const int length = 4096;
        var large = Program([.. Enumerable.Range(0, length).Select(i => Nop((uint)i * 4)), EndProgram(length * 4)]);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var largeKey = Key(large);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, length * 96);
        Assert.NotEqual(key, largeKey);
    }

    // A graph is built in memory unless SHARPEMU_SHADER_ANALYSIS_CACHE_PATH names a folder: the game's folder keeps none.
    // On 3683 recorded vertex/pixel programs a warm entry cost more than building the graph (key, open, read, inflate,
    // touch: +0.24 ms and +0.4 MB per program), so the default per-game cache only slowed first use. Before this change
    // the presenter named the game's folder through ShaderAnalysisCache.UseGameFolder; the hook is called here when present.
    [Fact]
    public void PlanningKeepsNoGraphsInTheGamesFolder()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sharpemu-graph-" + Guid.NewGuid().ToString("N"));
        var useGameFolder = typeof(ScalarValueGraph).Assembly.GetType("SharpEmu.ShaderCompiler.Resources.ShaderAnalysisCache")
            ?.GetMethod("UseGameFolder");
        try
        {
            useGameFolder?.Invoke(null, [directory]);
            _ = ScalarGraphDiskCache.Build(Program(ScalarLoad(0, 2, 8), EndProgram(8)), 0, 16, null, 64);
            Assert.False(Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any());
        }
        finally
        {
            useGameFolder?.Invoke(null, [null]);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
