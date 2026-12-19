// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.SaveData;
using SharpEmu.Libs.Tests.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.SaveData;

[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class SaveDataDialogExportsTests : IDisposable
{
    private const ulong Address = 0x1_0000_0000;
    private const ulong MessageAddress = Address + 0x180;
    private const int StatusRunning = 2;
    private const int StatusFinished = 3;
    private readonly CpuContext _context = new(new FakeCpuMemory(Address, 0x200), Generation.Gen5);

    public SaveDataDialogExportsTests()
    {
        SaveDataDialogExports.SaveDataDialogTerminate(_context);
        Assert.Equal(0, SaveDataDialogExports.SaveDataDialogInitialize(_context));
        _context[CpuRegister.Rdi] = Address;
    }

    public void Dispose() => SaveDataDialogExports.SaveDataDialogTerminate(_context);

    [Theory]
    [InlineData(2u, 0x50ul, 2u)]
    [InlineData(3u, 0x58ul, 5u)]
    [InlineData(5u, 0ul, 0u)]
    public void ButtonlessDialogsStayRunningUntilTheGameClosesThem(uint mode, ulong messageOffset, uint kind)
    {
        OpenDialog(mode, messageOffset, kind);
        for (var poll = 0; poll < 4; poll++)
        {
            Assert.Equal(StatusRunning, SaveDataDialogExports.SaveDataDialogUpdateStatus(_context));
            Assert.Equal(StatusRunning, SaveDataDialogExports.SaveDataDialogGetStatus(_context));
        }

        Assert.Equal(0, SaveDataDialogExports.SaveDataDialogClose(_context));
        Assert.Equal(StatusFinished, SaveDataDialogExports.SaveDataDialogGetStatus(_context));
    }

    [Theory]
    [InlineData(2u, 0x50ul, 0u)]
    [InlineData(3u, 0x58ul, 2u)]
    [InlineData(3u, 0ul, 0u)]
    public void DialogsWithButtonsStillCompleteWithoutAHostDialog(uint mode, ulong messageOffset, uint kind)
    {
        OpenDialog(mode, messageOffset, kind);
        Assert.Equal(StatusFinished, SaveDataDialogExports.SaveDataDialogUpdateStatus(_context));
    }

    private void OpenDialog(uint mode, ulong messageOffset, uint kind)
    {
        Assert.True(_context.TryWriteUInt32(Address + 0x34, mode));
        if (messageOffset != 0)
        {
            Assert.True(_context.TryWriteUInt64(Address + messageOffset, MessageAddress));
            Assert.True(_context.TryWriteUInt32(MessageAddress, kind));
        }

        Assert.Equal(0, SaveDataDialogExports.SaveDataDialogOpen(_context));
    }
}
