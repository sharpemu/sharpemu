// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.Host;

internal interface IHostAudioCapture : IDisposable
{
    int Read(Span<byte> destination);
}
