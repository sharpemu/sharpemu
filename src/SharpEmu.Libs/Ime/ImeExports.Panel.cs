// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Text;
using SharpEmu.HLE;
using SharpEmu.Libs.Overlay;
using SharpEmu.Libs.Pad;
using SharpEmu.Logging;

namespace SharpEmu.Libs.Ime;

public static partial class ImeExports
{
    private const int ImeErrorBusy = unchecked((int)0x80BC0001);
    private const int ImeErrorNotOpened = unchecked((int)0x80BC0002);
    private const int ImeErrorInvalidType = unchecked((int)0x80BC0011);
    private const int ImeErrorInvalidEnterLabel = unchecked((int)0x80BC0013);
    private const int ImeErrorInvalidMaxTextLength = unchecked((int)0x80BC0016);
    private const int ImeErrorInvalidInputTextBuffer = unchecked((int)0x80BC0017);
    private const int ImeErrorInvalidWork = unchecked((int)0x80BC0020);
    private const int ImeErrorInvalidArgument = unchecked((int)0x80BC0021);
    private const int ImeErrorInvalidHandler = unchecked((int)0x80BC0022);

    private const int ParamSize = 0x60;
    private const int ParamType = 0x04;
    private const int ParamEnterLabel = 0x10;
    private const int ParamFilter = 0x18;
    private const int ParamOption = 0x20;
    private const int ParamMaxTextLength = 0x24;
    private const int ParamInputTextBuffer = 0x28;
    private const int ParamWork = 0x40;
    private const int ParamArgument = 0x48;
    private const int ParamHandler = 0x50;
    private const int InvalidUserId = -1;
    private const int MaxTextLength = 2048;

    private const uint OptionNoAutoCapitalization = 0x2;
    private const uint OptionPassword = 0x4;
    private const uint Option4KCoordinates = 0x4000;

    private const int EventSize = 0x48;
    private const ulong EventTextOffset = 0x80;
    private const uint TextAreaModeEdit = 1;
    private const uint DeviceTypeController = 1;
    private const uint CaretMoveLeft = 1;
    private const uint CaretMoveRight = 2;
    private const ulong CaretIndexOffset = 0x0C;

    private static readonly SharpEmuLogger Log = SharpEmuLog.For("Ime");
    private static readonly object _panelGate = new();
    private static readonly List<PanelEvent> _panelEvents = [];
    private static Panel? _panel;

    private enum PanelEventId : uint
    {
        Open = 0,
        UpdateText = 1,
        UpdateCaret = 2,
        PressClose = 4,
        PressEnter = 5,
        ChangeDevice = 14,
    }

    private readonly record struct PanelEvent(PanelEventId Id, string Text = "", int Caret = 0, int EditIndex = 0, int EditLength = 0, uint CaretMove = 0);

    private sealed record Panel(ImeKeyboardSession Session, ulong Work, ulong Argument, ulong Handler, int MaxLength, uint Option);

    internal static bool PanelOpen => Volatile.Read(ref _panel) is not null;

    [SysAbiExport(
        Nid = "WmYDzdC4EHI",
        ExportName = "sceImeParamInit",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceIme")]
    public static int ImeParamInit(CpuContext ctx)
    {
        Span<byte> parameters = stackalloc byte[ParamSize];
        parameters.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(parameters, InvalidUserId);
        return ctx.SetReturn(ctx.Memory.TryWrite(ctx[CpuRegister.Rdi], parameters) ? 0 : ImeErrorInvalidAddress);
    }

    [SysAbiExport(
        Nid = "ziPDcIjO0Vk",
        ExportName = "sceImeGetPanelSize",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceIme")]
    public static int ImeGetPanelSize(CpuContext ctx)
    {
        if (!ctx.TryReadUInt32(ctx[CpuRegister.Rdi] + ParamOption, out var option))
        {
            return ctx.SetReturn(ImeErrorInvalidAddress);
        }

        var bounds = PanelBounds(option);
        return ctx.SetReturn(ctx.TryWriteUInt32(ctx[CpuRegister.Rsi], (uint)bounds.Width) && ctx.TryWriteUInt32(ctx[CpuRegister.Rdx], (uint)bounds.Height)
            ? 0
            : ImeErrorInvalidAddress);
    }

    [SysAbiExport(
        Nid = "RPydv-Jr1bc",
        ExportName = "sceImeOpen",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceIme")]
    public static int ImeOpen(CpuContext ctx)
    {
        Span<byte> parameters = stackalloc byte[ParamSize];
        if (ctx[CpuRegister.Rdi] == 0 || !ctx.Memory.TryRead(ctx[CpuRegister.Rdi], parameters))
        {
            return ctx.SetReturn(ImeErrorInvalidAddress);
        }

        var type = BinaryPrimitives.ReadUInt32LittleEndian(parameters[ParamType..]);
        var enterLabel = BinaryPrimitives.ReadUInt32LittleEndian(parameters[ParamEnterLabel..]);
        var filter = BinaryPrimitives.ReadUInt64LittleEndian(parameters[ParamFilter..]);
        var option = BinaryPrimitives.ReadUInt32LittleEndian(parameters[ParamOption..]);
        var maxLength = BinaryPrimitives.ReadUInt32LittleEndian(parameters[ParamMaxTextLength..]);
        var textBuffer = BinaryPrimitives.ReadUInt64LittleEndian(parameters[ParamInputTextBuffer..]);
        var work = BinaryPrimitives.ReadUInt64LittleEndian(parameters[ParamWork..]);
        var argument = BinaryPrimitives.ReadUInt64LittleEndian(parameters[ParamArgument..]);
        var handler = BinaryPrimitives.ReadUInt64LittleEndian(parameters[ParamHandler..]);
        var error = type > (uint)ImeTextKind.Number ? ImeErrorInvalidType
            : enterLabel > (uint)ImeEnterLabel.Go ? ImeErrorInvalidEnterLabel
            : maxLength is 0 or > MaxTextLength ? ImeErrorInvalidMaxTextLength
            : textBuffer == 0 ? ImeErrorInvalidInputTextBuffer
            : work == 0 ? ImeErrorInvalidWork
            : handler == 0 ? ImeErrorInvalidHandler
            : 0;
        if (error != 0)
        {
            return ctx.SetReturn(error);
        }

        lock (_panelGate)
        {
            if (_panel is not null || ImeDialogExports.IsRunning)
            {
                return ctx.SetReturn(ImeErrorBusy);
            }

            var session = new ImeKeyboardSession(
                ImeDialogExports.NextSession(),
                string.Empty,
                string.Empty,
                ImeDialogExports.ReadUtf16(ctx, textBuffer, (int)maxLength),
                (int)maxLength,
                (ImeTextKind)type,
                (option & OptionPassword) != 0,
                (option & OptionNoAutoCapitalization) == 0,
                (ImeEnterLabel)enterLabel,
                Environment.GetEnvironmentVariable(OverlayText.LanguageVariable));
            session.Begin();
            SystemDialogInput.Capture(wantsText: true);
            ImeKeyboardLayer.Instance.Show(session.View());
            _panelEvents.Clear();
            _panelEvents.Add(new PanelEvent(PanelEventId.Open));
            _panelEvents.Add(new PanelEvent(PanelEventId.ChangeDevice));
            _panel = new Panel(session, work, argument, handler, (int)maxLength, option);
        }

        Log.Info(FormattableString.Invariant($"The game opened the keyboard: type={(ImeTextKind)type} max={maxLength} option=0x{option:X}"));
        if (filter != 0)
        {
            Log.Warn("The game's text filter for the keyboard is not supported; it receives the text unfiltered.");
        }

        return ctx.SetReturn(0);
    }

    [SysAbiExport(
        Nid = "TmVP8LzcFcY",
        ExportName = "sceImeClose",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceIme")]
    public static int ImeClose(CpuContext ctx)
    {
        lock (_panelGate)
        {
            if (_panel is null)
            {
                return ctx.SetReturn(ImeErrorNotOpened);
            }

            _panel = null;
            _panelEvents.Clear();
            ImeKeyboardLayer.Instance.Hide();
            SystemDialogInput.Release();
            return ctx.SetReturn(0);
        }
    }

    [SysAbiExport(
        Nid = "ieCNrVrzKd4",
        ExportName = "sceImeSetText",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceIme")]
    public static int ImeSetText(CpuContext ctx)
    {
        var length = (uint)ctx[CpuRegister.Rsi];
        lock (_panelGate)
        {
            if (_panel is not { } panel)
            {
                return ctx.SetReturn(ImeErrorNotOpened);
            }

            if (ctx[CpuRegister.Rdi] == 0)
            {
                return ctx.SetReturn(ImeErrorInvalidAddress);
            }

            if (length > panel.MaxLength)
            {
                return ctx.SetReturn(ImeErrorInvalidArgument);
            }

            panel.Session.SetText(ImeDialogExports.ReadUtf16(ctx, ctx[CpuRegister.Rdi], (int)length));
            ImeKeyboardLayer.Instance.Show(panel.Session.View());
            return ctx.SetReturn(0);
        }
    }

    [SysAbiExport(
        Nid = "WLxUN2WMim8",
        ExportName = "sceImeSetCaret",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceIme")]
    public static int ImeSetCaret(CpuContext ctx)
    {
        lock (_panelGate)
        {
            if (_panel is not { } panel)
            {
                return ctx.SetReturn(ImeErrorNotOpened);
            }

            if (ctx[CpuRegister.Rdi] == 0 || !ctx.TryReadUInt32(ctx[CpuRegister.Rdi] + CaretIndexOffset, out var index))
            {
                return ctx.SetReturn(ImeErrorInvalidAddress);
            }

            panel.Session.SetCaret(index);
            ImeKeyboardLayer.Instance.Show(panel.Session.View());
            return ctx.SetReturn(0);
        }
    }

    [SysAbiExport(
        Nid = "-4GCfYdNF1s",
        ExportName = "sceImeUpdate",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceIme")]
    public static int ImeUpdate(CpuContext ctx)
    {
        if (!PanelOpen)
        {
            return ctx.SetReturn(0);
        }

        var handler = ctx[CpuRegister.Rdi];
        Panel panel;
        PanelEvent[] events;
        lock (_panelGate)
        {
            if (_panel is not { } open || (handler != 0 && handler != open.Handler))
            {
                return ctx.SetReturn(0);
            }

            panel = open;
            CollectPanelEvents(panel.Session);
            events = _panelEvents.ToArray();
            _panelEvents.Clear();
        }

        foreach (var panelEvent in events)
        {
            if (!ReferenceEquals(Volatile.Read(ref _panel), panel))
            {
                break;
            }

            if (!WritePanelEvent(ctx, panel, panelEvent))
            {
                return ctx.SetReturn(ImeErrorInvalidWork);
            }

            string? error = "no guest scheduler";
            if (GuestThreadExecution.Scheduler?.TryCallGuestFunction(ctx, panel.Handler, panel.Argument, panel.Work, 0, 0, "ime_event", out error) != true)
            {
                Log.Warn(FormattableString.Invariant($"The keyboard event {panelEvent.Id} did not reach the game: {error}"));
            }
        }

        return ctx.SetReturn(0);
    }

    private static void CollectPanelEvents(ImeKeyboardSession session)
    {
        var text = session.Text;
        var caret = session.Caret;
        var input = session.Poll();
        if (input != ImeKeyboardInput.None)
        {
            ImeKeyboardLayer.Instance.Show(session.View());
        }

        if (!string.Equals(text, session.Text, StringComparison.Ordinal))
        {
            _panelEvents.Add(TextChange(text, session.Text, session.Caret));
        }
        else
        {
            var move = session.Caret < caret ? CaretMoveLeft : CaretMoveRight;
            for (var steps = Math.Abs(session.Caret - caret); steps > 0; steps--)
            {
                _panelEvents.Add(new PanelEvent(PanelEventId.UpdateCaret, CaretMove: move));
            }
        }

        if (input is ImeKeyboardInput.Done or ImeKeyboardInput.Cancel)
        {
            _panelEvents.Add(new PanelEvent(input == ImeKeyboardInput.Done ? PanelEventId.PressEnter : PanelEventId.PressClose, session.Text, session.Caret));
        }
    }

    private static PanelEvent TextChange(string before, string after, int caret)
    {
        var length = after.Length - before.Length;
        var start = Math.Min(before.AsSpan().CommonPrefixLength(after), Math.Max(0, caret - Math.Max(0, length)));
        return new PanelEvent(PanelEventId.UpdateText, after, caret, start, length);
    }

    private static bool WritePanelEvent(CpuContext ctx, Panel panel, in PanelEvent panelEvent)
    {
        Span<byte> bytes = stackalloc byte[EventSize];
        bytes.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)panelEvent.Id);
        var parameter = bytes[8..];
        switch (panelEvent.Id)
        {
            case PanelEventId.Open:
                var bounds = PanelBounds(panel.Option);
                BinaryPrimitives.WriteSingleLittleEndian(parameter, bounds.Left);
                BinaryPrimitives.WriteSingleLittleEndian(parameter[4..], bounds.Top);
                BinaryPrimitives.WriteInt32LittleEndian(parameter[8..], bounds.Width);
                BinaryPrimitives.WriteInt32LittleEndian(parameter[12..], bounds.Height);
                break;
            case PanelEventId.ChangeDevice:
                BinaryPrimitives.WriteUInt32LittleEndian(parameter, DeviceTypeController);
                break;
            case PanelEventId.UpdateCaret:
                BinaryPrimitives.WriteUInt32LittleEndian(parameter, panelEvent.CaretMove);
                break;
            default:
                if (!ctx.Memory.TryWrite(panel.Work + EventTextOffset, Encoding.Unicode.GetBytes(panelEvent.Text + '\0')))
                {
                    return false;
                }

                BinaryPrimitives.WriteUInt64LittleEndian(parameter, panel.Work + EventTextOffset);
                BinaryPrimitives.WriteInt32LittleEndian(parameter[8..], panelEvent.Caret);
                if (panelEvent.Id == PanelEventId.UpdateText)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(parameter[12..], 1);
                    BinaryPrimitives.WriteUInt32LittleEndian(parameter[16..], TextAreaModeEdit);
                    BinaryPrimitives.WriteInt32LittleEndian(parameter[20..], panelEvent.EditIndex);
                    BinaryPrimitives.WriteInt32LittleEndian(parameter[24..], panelEvent.EditLength);
                }

                break;
        }

        return ctx.Memory.TryWrite(panel.Work, bytes);
    }

    private static SkiaSharp.SKRectI PanelBounds(uint option) => (option & Option4KCoordinates) != 0
        ? ImeKeyboardLayer.Instance.Bounds(3840, 2160)
        : ImeKeyboardLayer.Instance.Bounds(1920, 1080);
}
