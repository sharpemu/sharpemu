// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text;
using SharpEmu.HLE;
using SharpEmu.Libs.AppContent;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Np;
using Xunit;

namespace SharpEmu.Libs.Tests.AppContent;

// The add-on state is static, so these tests must not run beside each other.
[CollectionDefinition(nameof(AddcontStateCollection), DisableParallelization = true)]
public sealed class AddcontStateCollection;

[Collection(nameof(AddcontStateCollection))]
public sealed class AddcontMountTests : IDisposable
{
    private const ulong MemoryBase = 0x1_0000_0000;
    private const ulong LabelAddress = MemoryBase;
    private const ulong MountPointAddress = MemoryBase + 0x100;
    private const int ErrorParameter = unchecked((int)0x80D90002);
    private const int ErrorNotFound = unchecked((int)0x80D90005);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sharpemu-addcont-" + Guid.NewGuid().ToString("N"));

    public AddcontMountTests()
    {
        KernelMemoryCompatExports.RegisterGuestPathMount("/download0", Path.Combine(_root, "download"));
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        Directory.CreateDirectory(Path.Combine(_root, "addcont"));
        AddcontEntitlements.DataRootOverride = Path.Combine(_root, "data");
        AddcontEntitlements.AddcontRootOverride = Path.Combine(_root, "addcont");
        AppContentExports.ResetRuntimeState();
    }

    public void Dispose()
    {
        AppContentExports.ResetRuntimeState();
        KernelMemoryCompatExports.UnregisterGuestPathMount("/download0");
        AddcontEntitlements.DataRootOverride = null;
        AddcontEntitlements.AddcontRootOverride = null;
        KernelMemoryCompatExports.ConfigureApplicationInfo(null);
        AddcontEntitlements.ConfigureConceptId(null);
        AddcontEntitlements.ResetRuntimeState();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("85y-je", true)]
    [InlineData("GHOST2APP0000000", true)]
    [InlineData("_mtqu6", true)]
    [InlineData("", false)]
    [InlineData("12345678901234567", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("a\b", false)]
    [InlineData("c:evil", false)]
    [InlineData("a b", false)]
    [InlineData("café", false)]
    public void LabelsFollowTheEntitlementCharset(string label, bool valid) =>
        Assert.Equal(valid, AddcontEntitlements.IsValidLabel(label));

    [Fact]
    public void MountRejectsAnInvalidLabelWithoutMounting()
    {
        var (context, memory) = CreateContext("../evil");
        Assert.Equal(ErrorNotFound, AppContentExports.AppContentAddcontMount(context));
        Assert.Equal(string.Empty, ReadMountPoint(memory));
        Assert.False(Directory.Exists(Path.Combine(_root, "evil")));
    }

    [Fact]
    public void UnmountRemovesOnlyThePackageMount()
    {
        var package = Directory.CreateDirectory(Path.Combine(_root, "addcont", "85y-je"));
        File.WriteAllBytes(Path.Combine(package.FullName, "asset"), [1]);
        var (ctx, memory) = CreateContext("85y-je");
        Assert.Equal(0, AppContentExports.AppContentAddcontMount(ctx));
        var guestPath = ReadMountPoint(memory) + "/asset";
        Assert.True(File.Exists(KernelMemoryCompatExports.ResolveGuestPath(guestPath)));
        ctx[CpuRegister.Rdi] = MountPointAddress;
        Assert.Equal(0, AppContentExports.AppContentAddcontUnmount(ctx));
        Assert.False(File.Exists(KernelMemoryCompatExports.ResolveGuestPath(guestPath)));
        Assert.True(File.Exists(Path.Combine(package.FullName, "asset")));
        ctx[CpuRegister.Rdi] = 0;
        Assert.Equal(0, AppContentExports.AppContentAddcontMount(ctx));
        Assert.True(File.Exists(KernelMemoryCompatExports.ResolveGuestPath(ReadMountPoint(memory) + "/asset")));
    }

    [Fact]
    public void ReadOnlyPackageReportsFileErrorsAndAllowsOpeningExistingAssetsWithCreate()
    {
        var package = Directory.CreateDirectory(Path.Combine(_root, "addcont", "85y-je"));
        File.WriteAllBytes(Path.Combine(package.FullName, "asset"), [1, 2, 3]);
        var (ctx, memory) = CreateContext("85y-je");
        Assert.Equal(0, AppContentExports.AppContentAddcontMount(ctx));
        var point = ReadMountPoint(memory);
        const ulong path = MemoryBase + 0x200;
        void SetPath(string member, uint flags)
        {
            memory.WriteCString(path, point + member);
            ctx[CpuRegister.Rdi] = path;
            ctx[CpuRegister.Rsi] = flags;
        }
        SetPath("/asset", 0x200);
        Assert.Equal(0, KernelExports.KernelOpen(ctx));
        ctx[CpuRegister.Rdi] = ctx[CpuRegister.Rax];
        Assert.Equal(0, KernelMemoryCompatExports.KernelClose(ctx));
        SetPath("/asset", 0xa00);
        Assert.Equal(unchecked((int)0x80020011), KernelExports.KernelOpen(ctx));
        SetPath("/missing", 1);
        Assert.Equal(unchecked((int)0x80020002), KernelExports.KernelOpen(ctx));
        SetPath("/missing", 0x201);
        Assert.Equal(unchecked((int)0x8002001e), KernelExports.KernelOpen(ctx));
        SetPath("/asset", 1);
        Assert.Equal(unchecked((int)0x8002001e), KernelMemoryCompatExports.KernelTruncate(ctx));
        Assert.Equal(unchecked((int)0x8002001e), KernelMemoryCompatExports.KernelUnlink(ctx));
        Assert.Equal(-1, KernelMemoryCompatExports.PosixUnlink(ctx));
        Assert.Equal(ulong.MaxValue, ctx[CpuRegister.Rax]);
        SetPath("", 0);
        Assert.Equal(unchecked((int)0x80020015), KernelMemoryCompatExports.KernelTruncate(ctx));
        Assert.Equal(unchecked((int)0x80020011), KernelMemoryCompatExports.KernelMkdir(ctx));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(package.FullName, "asset")));
        Assert.False(File.Exists(Path.Combine(package.FullName, "missing")));
    }

    [Fact]
    public void DuplicateMountIsBusyAndUnmountedNumbersCanBeReused()
    {
        Directory.CreateDirectory(Path.Combine(_root, "addcont", "85y-je"));
        Directory.CreateDirectory(Path.Combine(_root, "addcont", "5d5c48"));
        var (context, memory) = CreateContext("85y-je");
        Assert.Equal(0, AppContentExports.AppContentAddcontMount(context));
        var first = ReadMountPoint(memory);

        Assert.Equal(unchecked((int)0x80D90003), AppContentExports.AppContentAddcontMount(context));
        Assert.Equal(string.Empty, ReadMountPoint(memory));

        WriteLabel(memory, "5d5c48");
        Assert.Equal(0, AppContentExports.AppContentAddcontMount(context));
        Assert.NotEqual(first, ReadMountPoint(memory));
        memory.WriteCString(MountPointAddress, first);
        context[CpuRegister.Rdi] = MountPointAddress;
        Assert.Equal(0, AppContentExports.AppContentAddcontUnmount(context));
        WriteLabel(memory, "85y-je");
        context[CpuRegister.Rdi] = 1;
        Assert.Equal(ErrorParameter, AppContentExports.AppContentAddcontMount(context));
        context[CpuRegister.Rdi] = 0;
        Assert.Equal(0, AppContentExports.AppContentAddcontMount(context));
        Assert.Equal(first, ReadMountPoint(memory));
        Assert.True(Directory.Exists(Path.Combine(_root, "download", "pdlc")));
    }

    [Fact]
    public void AMissingPackageIsRefusedWithoutAMountPoint()
    {
        var (context, memory) = CreateContext("85y-je");
        Assert.Equal(ErrorNotFound, AppContentExports.AppContentAddcontMount(context));
        Assert.Equal(string.Empty, ReadMountPoint(memory));
        Assert.False(Directory.Exists(Path.Combine(_root, "addcont", "85y-je")));
    }

    [Fact]
    public void OwnedLabelsComeFromTheTitleDefaultsAndOnlyForThatTitle()
    {
        KernelMemoryCompatExports.ConfigureApplicationInfo("PPSA26344");
        AddcontEntitlements.ConfigureConceptId("10003923");
        Assert.Equal(
            new[] { "GHOST2APP0000000", "GHOST2BASE000000" },
            AddcontEntitlements.Owned().Select(entitlement => entitlement.Label));
        Assert.True(AddcontEntitlements.Owns("GHOST2APP0000000"));
        Assert.True(AddcontEntitlements.TryGet("GHOST2BASE000000", out var entitlement));
        Assert.Equal(4u, entitlement.DownloadStatus);
        Assert.Same(AddcontEntitlements.Owned(), AddcontEntitlements.Owned());

        KernelMemoryCompatExports.ConfigureApplicationInfo("PPSA00000");
        AddcontEntitlements.ConfigureConceptId(null);
        Assert.Empty(AddcontEntitlements.Owned());
        Assert.False(AddcontEntitlements.Owns("GHOST2APP0000000"));
    }

    // Every regional release of a game shares one concept id: the EU GTA V dump
    // (PPSA04263) owns the same labels as the US one.
    [Fact]
    public void ARegionalTitleIdMatchesTheDefaultsOfItsConceptId()
    {
        KernelMemoryCompatExports.ConfigureApplicationInfo("PPSA04263");
        AddcontEntitlements.ConfigureConceptId("201930");
        Assert.Equal(
            new[] { "85y-je", "5d5c48", "_mtqu6" },
            AddcontEntitlements.Owned().Select(entitlement => entitlement.Label));
    }

    // Street Fighter 6 has no default row: an unknown concept id owns nothing.
    [Fact]
    public void AnUnknownConceptIdOwnsNothing()
    {
        KernelMemoryCompatExports.ConfigureApplicationInfo("PPSA02633");
        AddcontEntitlements.ConfigureConceptId("10001615");
        Assert.Empty(AddcontEntitlements.Owned());
    }

    [Fact]
    public void ATitleIdEntryInTheConfigurationFileWinsOverAConceptIdEntry()
    {
        File.WriteAllText(
            Path.Combine(_root, "data", "entitlements.json"),
            "{}");
        Directory.CreateDirectory(Path.Combine(_root, "data", "user"));
        File.WriteAllText(
            Path.Combine(_root, "data", "user", "entitlements.json"),
            "{ \"10001615\": [\"CONCEPT-1\"], \"PPSA02633\": [\"TITLE-1\"] }");
        KernelMemoryCompatExports.ConfigureApplicationInfo("PPSA02633");
        AddcontEntitlements.ConfigureConceptId("10001615");
        Assert.Equal(new[] { "TITLE-1" }, AddcontEntitlements.Owned().Select(entitlement => entitlement.Label));

        KernelMemoryCompatExports.ConfigureApplicationInfo("PPSA02634");
        Assert.Equal(new[] { "CONCEPT-1" }, AddcontEntitlements.Owned().Select(entitlement => entitlement.Label));
    }

    [Fact]
    public void OnlyValidAddcontFolderNamesAreEnumerated()
    {
        Directory.CreateDirectory(Path.Combine(_root, "addcont", "PACK-1"));
        Directory.CreateDirectory(Path.Combine(_root, "addcont", "bad name"));
        Directory.CreateDirectory(Path.Combine(_root, "addcont", "THIS_LABEL_IS_FAR_TOO_LONG"));
        KernelMemoryCompatExports.ConfigureApplicationInfo("PPSA00000");
        AddcontEntitlements.ResetRuntimeState();
        Assert.Equal(new[] { "PACK-1" }, AddcontEntitlements.Owned().Select(entitlement => entitlement.Label));
    }

    private static (CpuContext Context, FakeCpuMemory Memory) CreateContext(string label)
    {
        var memory = new FakeCpuMemory(MemoryBase, 0x1_000);
        var context = new CpuContext(memory, Generation.Gen5);
        WriteLabel(memory, label);
        context[CpuRegister.Rdi] = 0;
        context[CpuRegister.Rsi] = LabelAddress;
        context[CpuRegister.Rdx] = MountPointAddress;
        return (context, memory);
    }

    private static void WriteLabel(FakeCpuMemory memory, string label)
    {
        var bytes = new byte[17];
        Encoding.UTF8.GetBytes(label).AsSpan(0, Math.Min(17, Encoding.UTF8.GetByteCount(label))).CopyTo(bytes);
        Assert.True(memory.TryWrite(LabelAddress, bytes));
    }

    private static string ReadMountPoint(FakeCpuMemory memory)
    {
        var bytes = new byte[16];
        Assert.True(memory.TryRead(MountPointAddress, bytes));
        var length = Array.IndexOf(bytes, (byte)0);
        return Encoding.ASCII.GetString(bytes, 0, length < 0 ? bytes.Length : length);
    }
}
