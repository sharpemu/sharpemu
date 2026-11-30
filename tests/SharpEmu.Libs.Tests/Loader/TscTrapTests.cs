// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using SharpEmu.Core.Loader;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

[Collection(GuestRedZonePatcherCollection.Name)]
public sealed unsafe class TscTrapTests : IDisposable
{
    private const ulong DirtyMarker = 0xDEAD_BEEF_DEAD_BEEF;
    private static readonly DateTime OldStamp = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sharpemu-tsc-trap-");

    public TscTrapTests() => TscTrapRegistry.Clear();

    private static bool Supported =>
        OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        RdtscRewrite.IsRequired;

    // rdtsc|rdtscp; ret -- too short for a relocation span and nothing before it to borrow.
    private static byte[] Read(bool rdtscp) => rdtscp ? [0x0F, 0x01, 0xF9, 0xC3] : [0x0F, 0x31, 0xC3];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnrelocatableReadBecomesUd2AndIsRecorded(bool rdtscp)
    {
        if (!Supported) return;
        var code = Read(rdtscp);
        using var image = new GuestRedZoneCacheTests.Image(code);

        var result = image.Patch(_directory.FullName, code);

        Assert.Equal(1, result.TscCandidates);
        Assert.Equal(0, result.TscRewrites);
        Assert.Equal(1, result.TscTrapped);
        Assert.Equal(0, result.PatchedSites);
        Assert.Equal(0x0F, image.ReadByte(0));
        Assert.Equal(0x0B, image.ReadByte(1));
        Assert.Equal(rdtscp ? 0x90 : 0xC3, image.ReadByte(2));
        if (rdtscp) Assert.Equal(0xC3, image.ReadByte(3));
        Assert.True(TscTrapRegistry.IsTrapped(image.Base));
    }

    [Fact]
    public void ARelocatedReadIsNotTrapped()
    {
        if (!Supported) return;
        // rdtsc followed by enough straight-line code to fit a five-byte jump.
        byte[] code = [0x0F, 0x31, 0x48, 0x89, 0xC1, 0x48, 0x89, 0xD1, 0xC3];
        using var image = new GuestRedZoneCacheTests.Image(code);

        var result = image.Patch(_directory.FullName, code);

        Assert.Equal(1, result.TscCandidates);
        Assert.Equal(1, result.TscRewrites);
        Assert.Equal(0, result.TscTrapped);
        Assert.Equal(0xE9, image.ReadByte(0));
        Assert.False(TscTrapRegistry.IsTrapped(image.Base));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrappedSitesSurviveTheCacheAtAnotherImageBase(bool rdtscp)
    {
        if (!Supported) return;
        var code = Read(rdtscp);
        using (var first = new GuestRedZoneCacheTests.Image(code)) first.Patch(_directory.FullName, code);
        var path = Assert.Single(Directory.GetFiles(_directory.FullName, "*.bin"));
        File.SetLastWriteTimeUtc(path, OldStamp);

        using var second = new GuestRedZoneCacheTests.Image(code);
        var cached = second.Patch(_directory.FullName, code);

        Assert.Equal(OldStamp, File.GetLastWriteTimeUtc(path));
        Assert.Equal(1, cached.TscTrapped);
        Assert.Equal(0x0B, second.ReadByte(1));
        Assert.Equal(rdtscp ? 0x90 : 0xC3, second.ReadByte(2));
        Assert.True(TscTrapRegistry.IsTrapped(second.Base));
    }

    [Theory]
    [InlineData("length")]
    [InlineData("offset")]
    [InlineData("overlap")]
    [InlineData("missing")]
    public void InvalidTrappedSitesFallBackToFullScan(string corruption)
    {
        if (!Supported) return;
        var code = Read(false);
        using (var first = new GuestRedZoneCacheTests.Image(code)) first.Patch(_directory.FullName, code);
        var path = Assert.Single(Directory.GetFiles(_directory.FullName, "*.bin"));
        var plan = JsonNode.Parse(File.ReadAllBytes(path).AsSpan(32))!;
        switch (corruption)
        {
            case "length": plan["Trapped"]![0]!["Length"] = 3; break;
            case "offset": plan["Trapped"]![0]!["Offset"] = ulong.MaxValue; break;
            case "overlap":
                plan["Sites"] = new JsonArray(new JsonObject { ["Offset"] = 0, ["Length"] = 5, ["TerminalBranch"] = false });
                plan["Scan"]!["CandidateSites"] = 1;
                break;
            case "missing": plan["Trapped"] = null; break;
        }
        var payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(plan);
        File.WriteAllBytes(path, [.. SHA256.HashData(payload), .. payload]);
        File.SetLastWriteTimeUtc(path, OldStamp);

        using var second = new GuestRedZoneCacheTests.Image(code);
        var result = second.Patch(_directory.FullName, code);

        Assert.NotEqual(OldStamp, File.GetLastWriteTimeUtc(path));
        Assert.Equal(1, result.TscTrapped);
        Assert.Equal(0x0B, second.ReadByte(1));
    }

    [Fact]
    public void EmulationScalesTheCounterAndResumesAfterTheRead()
    {
        if (!Supported) return;
        const ulong site = 0x7_1000_0000UL;
        TscTrapRegistry.Register([new TscTrapSite(site, 2, false), new TscTrapSite(site + 0x10, 3, true)]);

        Assert.True(KernelRuntimeCompatExports.TryReadHostTsc(out var before));
        Assert.True(TscTrapRegistry.TryEmulate(site, out var rax, out _, out var rdx, out var writesRcx, out var next));
        Assert.True(KernelRuntimeCompatExports.TryReadHostTsc(out var after));

        Assert.False(writesRcx);
        Assert.Equal(site + 2, next);
        Assert.Equal(0UL, rax >> 32);
        Assert.Equal(0UL, rdx >> 32);
        Assert.InRange((rdx << 32) | rax, KernelRuntimeCompatExports.ScaleTsc(before, RdtscRewrite.Multiplier),
            KernelRuntimeCompatExports.ScaleTsc(after, RdtscRewrite.Multiplier));

        Assert.True(TscTrapRegistry.TryEmulate(site + 0x10, out _, out var rcx, out _, out writesRcx, out next));
        Assert.True(writesRcx);
        Assert.Equal(0UL, rcx >> 32);
        Assert.Equal(site + 0x13, next);
        Assert.Equal(1, TscTrapRegistry.HitsAt(site));
        Assert.False(TscTrapRegistry.TryEmulate(site + 1, out _, out _, out _, out _, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATrappedReadRunsToTheNextInstructionWithAScaledCounter(bool rdtscp)
    {
        if (!Supported) return;
        var code = Read(rdtscp);
        using var image = new GuestRedZoneCacheTests.Image(code);
        image.Patch(_directory.FullName, code);
        var handler = AddVectoredExceptionHandler(1, (nint)(delegate* unmanaged<void*, int>)&Handle);
        Assert.NotEqual(0, handler);
        var stub = BuildCaller(image.Base);
        var output = (ulong*)NativeMemory.AlignedAlloc(8 * 4, 64);
        try
        {
            Assert.True(KernelRuntimeCompatExports.TryReadHostTsc(out var before));
            ((delegate* unmanaged<ulong*, void>)stub)(output);
            Assert.True(KernelRuntimeCompatExports.TryReadHostTsc(out var after));

            Assert.Equal(0UL, output[0] >> 32);
            Assert.Equal(0UL, output[1] >> 32);
            Assert.InRange((output[1] << 32) | output[0], KernelRuntimeCompatExports.ScaleTsc(before, RdtscRewrite.Multiplier),
                KernelRuntimeCompatExports.ScaleTsc(after, RdtscRewrite.Multiplier));
            if (rdtscp)
            {
                Assert.Equal(0UL, output[2] >> 32);
                Assert.NotEqual(DirtyMarker, output[2]);
            }
            else
            {
                Assert.Equal(DirtyMarker, output[2]);
            }

            Assert.True(TscTrapRegistry.HitsAt(image.Base) >= 1);
        }
        finally
        {
            RemoveVectoredExceptionHandler(handler);
            NativeMemory.AlignedFree(output);
            HostMemory.Free((void*)stub, 0, HostMemory.MEM_RELEASE);
        }
    }

    // Calls the guest function and stores RAX, RDX and RCX after it returns.
    private static nint BuildCaller(ulong target)
    {
        var block = (nint)HostMemory.Alloc(null, 0x1000, HostMemory.MEM_RESERVE | HostMemory.MEM_COMMIT,
            HostMemory.PAGE_EXECUTE_READWRITE);
        Assert.NotEqual(0, block);
        var bytes = new List<byte> { 0x49, 0x89, OperatingSystem.IsWindows() ? (byte)0xCB : (byte)0xFB }; // mov r11, rcx|rdi
        bytes.AddRange([0x48, 0xB9]); bytes.AddRange(BitConverter.GetBytes(DirtyMarker));                  // mov rcx, marker
        bytes.AddRange([0x49, 0xBA]); bytes.AddRange(BitConverter.GetBytes(target));                       // mov r10, target
        bytes.AddRange([0x41, 0xFF, 0xD2]);                                                                // call r10
        bytes.AddRange([0x49, 0x89, 0x03, 0x49, 0x89, 0x53, 0x08, 0x49, 0x89, 0x4B, 0x10, 0xC3]);          // store, ret
        Marshal.Copy(bytes.ToArray(), 0, block, bytes.Count);
        return block;
    }

    [UnmanagedCallersOnly]
    private static int Handle(void* exceptionInfo)
    {
        var record = *(byte**)exceptionInfo;
        var context = *(byte**)((byte*)exceptionInfo + sizeof(nint));
        if (*(uint*)record != 0xC000001Du) return 0;
        var rip = *(ulong*)(context + 248);
        if (!TscTrapRegistry.TryEmulate(rip, out var rax, out var rcx, out var rdx, out var writesRcx, out var next))
            return 0;
        *(ulong*)(context + 120) = rax;
        *(ulong*)(context + 136) = rdx;
        if (writesRcx) *(ulong*)(context + 128) = rcx;
        *(ulong*)(context + 248) = next;
        return -1;
    }

    [DllImport("kernel32.dll")]
    private static extern nint AddVectoredExceptionHandler(uint first, nint handler);

    [DllImport("kernel32.dll")]
    private static extern uint RemoveVectoredExceptionHandler(nint handle);

    public void Dispose()
    {
        try { _directory.Delete(true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
