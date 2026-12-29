// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.Core.Loader;
using SharpEmu.Core.Memory;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

public sealed class SelfLoaderTests
{
    private const uint Ps4SelfMagic = 0x4F153D1D;
    private const uint Ps5SelfMagic = 0x5414F5EE;
    private const int SelfHeaderSize = 0x20;
    private const int ElfHeaderSize = 0x40;
    private const int ProgramHeaderSize = 0x38;
    private const int DynamicAt = 0x200;
    private const int StringsAt = 0x400;
    private const int SymbolsAt = 0x500;
    private const int JmpRelAt = 0x600;
    private const int RelaAt = 0x700;
    private const int GotAt = 0x800;
    private const string ImportNid = "tU5e3f9gSiU";

    [Theory]
    [InlineData((byte)2, 312475648UL)]
    [InlineData((byte)0, null)]
    public void OnlyNativeExecutablesUseTheTitleMemoryBudget(byte abi, ulong? expected)
    {
        var imageData = CreateSelfImage(Ps5SelfMagic, 0x10, 0x1000_0101, 0x32);
        imageData[SelfHeaderSize + 8] = abi;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            System.IO.File.WriteAllText(Path.Combine(directory.FullName, "param.json"),
                """{"kernel":{"flexibleMemorySize":312475648}}""");
            var image = new SelfLoader().Load(imageData, new VirtualMemory(),
                new SharpEmu.Core.PhysicalFileSystem(), directory.FullName);
            Assert.Equal(expected, image.MemoryBudget?.FlexibleBytes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(Ps4SelfMagic, (byte)0x00, 0x0000_0101u, (ushort)0x22)]
    [InlineData(Ps5SelfMagic, (byte)0x00, 0x0000_0101u, (ushort)0x22)]
    [InlineData(Ps5SelfMagic, (byte)0x10, 0x1000_0101u, (ushort)0x32)]
    public void Load_AcceptsSupportedSelfHeaderVariants(
        uint magic,
        byte version,
        uint keyType,
        ushort flags)
    {
        var imageData = CreateSelfImage(magic, version, keyType, flags);

        var image = new SelfLoader().Load(imageData, new VirtualMemory());

        Assert.True(image.IsSelf);
        Assert.Equal(2, image.ElfHeader.AbiVersion);
        Assert.Empty(image.ProgramHeaders);
        Assert.Empty(image.MappedRegions);
    }

    [Theory]
    [InlineData(0x05, (byte)0x00)]
    [InlineData(0x06, (byte)0x02)]
    [InlineData(0x07, (byte)0x00)]
    public void Load_RejectsUnsupportedStructuralSelfHeaderValues(int offset, byte value)
    {
        var imageData = CreateSelfImage(Ps5SelfMagic, 0x10, 0x1000_0101, 0x32);
        imageData[offset] = value;

        Assert.Throws<InvalidDataException>(() =>
            new SelfLoader().Load(imageData, new VirtualMemory()));
    }

    [Theory]
    [InlineData(0xDEADBEEF)]
    [InlineData(0x7F454C47)] // bare ELF magic read big-endian as a "SELF" candidate is not a SELF
    public void Load_RejectsUnrecognizedLeadingMagic(uint magic)
    {
        var imageData = new byte[SelfHeaderSize + ElfHeaderSize];
        BinaryPrimitives.WriteUInt32BigEndian(imageData, magic);

        Assert.Throws<InvalidDataException>(() =>
            new SelfLoader().Load(imageData, new VirtualMemory()));
    }

    [Fact]
    public void Load_RejectsImageSmallerThanElfHeader()
    {
        // A few bytes short of ElfHeaderSize (0x40); ParseLayout guards this
        // before any magic dispatch, so the error is deterministic for both
        // SELF and ELF inputs.
        var imageData = new byte[ElfHeaderSize - 1];

        Assert.Throws<InvalidDataException>(() =>
            new SelfLoader().Load(imageData, new VirtualMemory()));
    }

    [Fact]
    public void Load_RejectsTruncatedSelfHeader()
    {
        // SELF magic is present and recognized, but the image ends before the
        // SELF header + embedded ELF header can be read. ParseLayout computes
        // elfOffset = SelfHeaderSize + segments*SelfSegmentSize and then
        // EnsureRange must fail.
        var imageData = new byte[SelfHeaderSize + ElfHeaderSize];
        BinaryPrimitives.WriteUInt32BigEndian(imageData, Ps5SelfMagic);
        imageData[0x05] = 0x01;
        imageData[0x06] = 0x01;
        imageData[0x07] = 0x12;
        var truncated = imageData.AsSpan(0, SelfHeaderSize + 0x10).ToArray();

        Assert.Throws<InvalidDataException>(() =>
            new SelfLoader().Load(truncated, new VirtualMemory()));
    }

    [Fact]
    public void Load_ParsesEmbeddedElfHeaderFromSelfContainer()
    {
        var imageData = CreateSelfImage(Ps5SelfMagic, 0x10, 0x1000_0101, 0x32);

        var image = new SelfLoader().Load(imageData, new VirtualMemory());

        Assert.True(image.IsSelf);
        // The ELF header parsed out of the SELF container must be a valid x86-64
        // ELF64 little-endian image with the PS5 ABI marker that drives Gen5
        // selection in SharpEmuRuntime.
        Assert.True(image.ElfHeader.HasElfMagic);
        Assert.True(image.ElfHeader.Is64Bit);
        Assert.True(image.ElfHeader.IsLittleEndian);
        Assert.Equal(2, image.ElfHeader.AbiVersion);
        Assert.Equal(62, image.ElfHeader.Machine);
    }

    [Fact]
    public void Load_AcceptsBareDecryptedElf()
    {
        // A decrypted eboot that has already been stripped of its SELF wrapper
        // is accepted directly; IsSelf must be false and the ELF header is read
        // from offset 0.
        var imageData = new byte[ElfHeaderSize];
        WriteMinimalElfHeader(imageData);

        var image = new SelfLoader().Load(imageData, new VirtualMemory());

        Assert.False(image.IsSelf);
        Assert.True(image.ElfHeader.HasElfMagic);
        Assert.True(image.ElfHeader.Is64Bit);
        Assert.Equal(62, image.ElfHeader.Machine);
        Assert.Empty(image.ProgramHeaders);
        Assert.Empty(image.MappedRegions);
    }

    [Theory]
    [InlineData(0x10, 2, 3UL, "e_type")]
    [InlineData(0x10, 2, 2UL, "e_type")]
    [InlineData(0x10, 2, 0xFE00UL, "e_type")]
    [InlineData(0x06, 1, 0UL, "EI_VERSION")]
    [InlineData(0x07, 1, 0UL, "EI_OSABI")]
    [InlineData(0x08, 1, 1UL, "EI_ABIVERSION")]
    [InlineData(0x14, 4, 0UL, "e_version")]
    [InlineData(0x3A, 2, 32UL, "e_shentsize")]
    public void Load_RejectsElfThatIsNotAPs5Image(int offset, int width, ulong value, string field)
    {
        var imageData = new byte[ElfHeaderSize];
        WriteMinimalElfHeader(imageData);
        WriteField(imageData.AsSpan(offset), width, value);

        var exception = Assert.Throws<InvalidDataException>(() =>
            new SelfLoader().Load(imageData, new VirtualMemory()));

        Assert.Contains(field, exception.Message);
    }

    [Fact]
    public void Load_RejectsPlainElfWithARebuildHint()
    {
        var imageData = new byte[ElfHeaderSize];
        WriteMinimalElfHeader(imageData);
        BinaryPrimitives.WriteUInt16LittleEndian(imageData.AsSpan(0x10), 3);

        var exception = Assert.Throws<InvalidDataException>(() =>
            new SelfLoader().Load(imageData, new VirtualMemory()));

        Assert.Contains("0x0003", exception.Message);
        Assert.Contains("0xFE10", exception.Message);
        Assert.Contains("fake SELF", exception.Message);
    }

    [Theory]
    [InlineData((ushort)0xFE10, (byte)2)]
    [InlineData((ushort)0xFE18, (byte)2)]
    [InlineData((ushort)0xFE18, (byte)0)]
    public void Load_AcceptsPs5ExecutablesAndModules(ushort type, byte abiVersion)
    {
        var imageData = new byte[ElfHeaderSize];
        WriteMinimalElfHeader(imageData);
        BinaryPrimitives.WriteUInt16LittleEndian(imageData.AsSpan(0x10), type);
        imageData[0x08] = abiVersion;

        var image = new SelfLoader().Load(imageData, new VirtualMemory());

        Assert.Equal(type, image.ElfHeader.Type);
        Assert.Equal(abiVersion, image.ElfHeader.AbiVersion);
    }

    [Theory]
    [InlineData("both-strtab", "DT_STRTAB")]
    [InlineData("pltrel-rel", "DT_PLTREL")]
    [InlineData("no-pltrel", "DT_PLTREL")]
    [InlineData("debug", "DT_DEBUG")]
    [InlineData("textrel", "DT_TEXTREL")]
    [InlineData("syment", "DT_SYMENT")]
    [InlineData("relaent", "DT_RELAENT")]
    [InlineData("no-symtab", "DT_SYMTAB")]
    [InlineData("no-rela", "DT_RELA")]
    [InlineData("no-jmprel", "DT_JMPREL")]
    public void Load_RejectsDynamicTableThatBreaksPs5Rules(string mutation, string tag)
    {
        var entries = ValidDynamicEntries(importName: null);
        void Replace(long entryTag, ulong value) => entries[entries.FindIndex(entry => entry.Tag == entryTag)] = (entryTag, value);
        switch (mutation)
        {
            case "both-strtab":
                entries.Add((0x61000035, StringsAt));
                break;
            case "pltrel-rel":
                Replace(0x14, 0x11);
                break;
            case "no-pltrel":
                entries.RemoveAll(entry => entry.Tag == 0x14);
                break;
            case "debug":
                Replace(0x15, 1);
                break;
            case "textrel":
                entries.Add((0x16, 0));
                break;
            case "syment":
                Replace(0x0B, 16);
                break;
            case "relaent":
                Replace(0x09, 16);
                break;
            case "no-symtab":
                entries.RemoveAll(entry => entry.Tag == 0x06);
                break;
            case "no-rela":
                entries.RemoveAll(entry => entry.Tag == 0x07);
                break;
            case "no-jmprel":
                entries.RemoveAll(entry => entry.Tag == 0x17);
                break;
        }

        var exception = Assert.Throws<InvalidDataException>(() =>
            new SelfLoader().Load(CreateElfWithDynamicTable(entries, importName: null), new VirtualMemory()));

        Assert.Contains(tag, exception.Message);
    }

    [Fact]
    public void Load_AcceptsCompletePs5DynamicTable()
    {
        var image = new SelfLoader().Load(
            CreateElfWithDynamicTable(ValidDynamicEntries(importName: null), importName: null), new VirtualMemory());

        Assert.Empty(image.ImportStubs);
    }

    [Fact]
    public void Load_RejectsBareNidImport()
    {
        var entries = ValidDynamicEntries(ImportNid);

        var exception = Assert.Throws<InvalidDataException>(() =>
            new SelfLoader().Load(CreateElfWithDynamicTable(entries, ImportNid), new VirtualMemory()));

        Assert.Contains(ImportNid, exception.Message);
        Assert.Contains("NID#library#module", exception.Message);
    }

    [Fact]
    public void Load_ResolvesNidLibraryModuleImportByNid()
    {
        var name = ImportNid + "#A#B";
        var memory = new VirtualMemory();

        var image = new SelfLoader().Load(
            CreateElfWithDynamicTable(ValidDynamicEntries(name), name), memory);

        var (stubAddress, nid) = Assert.Single(image.ImportStubs);
        Assert.Equal(ImportNid, nid);

        Span<byte> gotEntry = stackalloc byte[sizeof(ulong)];
        Assert.True(memory.TryRead(image.EntryPoint + GotAt, gotEntry));
        Assert.Equal(stubAddress, BinaryPrimitives.ReadUInt64LittleEndian(gotEntry));
    }

    [Theory]
    [InlineData("Vo5V8KAwCmk#A#B", true)]
    [InlineData("tn3VlD0hG60#A#B", false)]
    public void Load_LetsTheStartUpPictureStayForATitleThatHidesItItself(string importName, bool stays)
    {
        SharpEmu.Libs.VideoOut.VideoOutExports.SplashHoldsGuestFrames = !stays;
        try
        {
            _ = new SelfLoader().Load(CreateElfWithDynamicTable(ValidDynamicEntries(importName), importName), new VirtualMemory());
            Assert.Equal(stays, SharpEmu.Libs.VideoOut.VideoOutExports.SplashHoldsGuestFrames);
        }
        finally { SharpEmu.Libs.VideoOut.VideoOutExports.SplashHoldsGuestFrames = false; }
    }

    [Fact]
    public void Load_RecordsImportedModulesWithoutSymbolRelocations()
    {
        var imageData = CreateElfWithImportedModule("libExample.PS5");

        var image = new SelfLoader().Load(imageData, new VirtualMemory());

        Assert.Equal(["libExample.PS5"], image.ImportedModuleNames);
    }

    internal static byte[] CreateSelfImage(uint magic, byte version, uint keyType, ushort flags)
    {
        var imageData = new byte[SelfHeaderSize + ElfHeaderSize];
        var selfHeader = imageData.AsSpan(0, SelfHeaderSize);
        BinaryPrimitives.WriteUInt32BigEndian(selfHeader, magic);
        selfHeader[0x04] = version;
        selfHeader[0x05] = 0x01;
        selfHeader[0x06] = 0x01;
        selfHeader[0x07] = 0x12;
        BinaryPrimitives.WriteUInt32LittleEndian(selfHeader[0x08..], keyType);
        BinaryPrimitives.WriteUInt16LittleEndian(selfHeader[0x0C..], SelfHeaderSize);
        BinaryPrimitives.WriteUInt64LittleEndian(selfHeader[0x10..], (ulong)imageData.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(selfHeader[0x18..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(selfHeader[0x1A..], flags);

        WriteMinimalElfHeader(imageData.AsSpan(SelfHeaderSize, ElfHeaderSize));
        return imageData;
    }

    private static void WriteMinimalElfHeader(Span<byte> header)
    {
        header.Clear();
        header[0x00] = 0x7F;
        header[0x01] = (byte)'E';
        header[0x02] = (byte)'L';
        header[0x03] = (byte)'F';
        header[0x04] = 2;
        header[0x05] = 1;
        header[0x06] = 1;
        header[0x07] = 9;
        header[0x08] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(header[0x10..], 0xFE10);
        BinaryPrimitives.WriteUInt16LittleEndian(header[0x12..], 62);
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x14..], 1);
        BinaryPrimitives.WriteUInt64LittleEndian(header[0x20..], ElfHeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header[0x34..], ElfHeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header[0x36..], 0x38);
    }

    private static byte[] CreateElfWithImportedModule(string moduleName)
    {
        const long dtSceNeededModule = 0x6100000F;
        const long dtSceStrTab = 0x61000035;
        const long dtSceStrSize = 0x61000037;

        var entries = ValidDynamicEntries(importName: null);
        entries.RemoveAll(entry => entry.Tag is 0x05 or 0x0A);
        entries.Add((dtSceStrTab, StringsAt));
        entries.Add((dtSceStrSize, (ulong)StringTable(moduleName).Length));
        entries.Add((dtSceNeededModule, 1));
        var imageData = CreateElfWithDynamicTable(entries, importName: null);
        StringTable(moduleName).CopyTo(imageData.AsSpan(StringsAt));
        return imageData;
    }

    private static List<(long Tag, ulong Value)> ValidDynamicEntries(string? importName) =>
    [
        (0x05, StringsAt),
        (0x0A, (ulong)StringTable(importName).Length),
        (0x06, SymbolsAt),
        (0x0B, 24),
        (0x07, RelaAt),
        (0x08, 0),
        (0x09, 24),
        (0x17, JmpRelAt),
        (0x02, importName is null ? 0UL : 24UL),
        (0x14, 7),
        (0x15, 0),
    ];

    private static byte[] StringTable(string? text) =>
        System.Text.Encoding.ASCII.GetBytes("\0" + (text ?? string.Empty) + "\0");

    private static byte[] CreateElfWithDynamicTable(IReadOnlyList<(long Tag, ulong Value)> entries, string? importName)
    {
        var imageData = new byte[0x1000];
        WriteMinimalElfHeader(imageData.AsSpan(0, ElfHeaderSize));
        BinaryPrimitives.WriteUInt64LittleEndian(imageData.AsSpan(0x20), ElfHeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(imageData.AsSpan(0x36), ProgramHeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(imageData.AsSpan(0x38), 2);
        var dynamicSize = (ulong)((entries.Count + 1) * 0x10);
        WriteProgramHeader(
            imageData.AsSpan(ElfHeaderSize, ProgramHeaderSize),
            type: 1,
            fileOffset: 0,
            virtualAddress: 0,
            fileSize: (ulong)imageData.Length,
            memorySize: (ulong)imageData.Length);
        WriteProgramHeader(
            imageData.AsSpan(ElfHeaderSize + ProgramHeaderSize, ProgramHeaderSize),
            type: 2,
            fileOffset: DynamicAt,
            virtualAddress: DynamicAt,
            fileSize: dynamicSize,
            memorySize: dynamicSize);
        for (var i = 0; i < entries.Count; i++)
        {
            WriteDynamicEntry(imageData.AsSpan(DynamicAt + i * 0x10), entries[i].Tag, entries[i].Value);
        }

        StringTable(importName).CopyTo(imageData.AsSpan(StringsAt));
        if (importName is not null)
        {
            var symbol = imageData.AsSpan(SymbolsAt + 24, 24);
            BinaryPrimitives.WriteUInt32LittleEndian(symbol, 1);
            symbol[4] = 0x12;
            var relocation = imageData.AsSpan(JmpRelAt, 24);
            BinaryPrimitives.WriteUInt64LittleEndian(relocation, GotAt);
            BinaryPrimitives.WriteUInt64LittleEndian(relocation[8..], (1UL << 32) | 7);
        }

        return imageData;
    }

    private static void WriteProgramHeader(
        Span<byte> header,
        uint type,
        ulong fileOffset,
        ulong virtualAddress,
        ulong fileSize,
        ulong memorySize)
    {
        const ProgramHeaderFlags flags = ProgramHeaderFlags.Read | ProgramHeaderFlags.Write;
        BinaryPrimitives.WriteUInt32LittleEndian(header, type);
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x04..], (uint)flags);
        BinaryPrimitives.WriteUInt64LittleEndian(header[0x08..], fileOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(header[0x10..], virtualAddress);
        BinaryPrimitives.WriteUInt64LittleEndian(header[0x20..], fileSize);
        BinaryPrimitives.WriteUInt64LittleEndian(header[0x28..], memorySize);
        BinaryPrimitives.WriteUInt64LittleEndian(header[0x30..], 0x1000);
    }

    private static void WriteField(Span<byte> destination, int width, ulong value)
    {
        for (var i = 0; i < width; i++)
        {
            destination[i] = (byte)(value >> (8 * i));
        }
    }

    private static void WriteDynamicEntry(Span<byte> entry, long tag, ulong value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(entry, tag);
        BinaryPrimitives.WriteUInt64LittleEndian(entry[0x08..], value);
    }
}
