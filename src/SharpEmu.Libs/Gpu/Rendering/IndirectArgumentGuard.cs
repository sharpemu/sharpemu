// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Rendering;

internal static class IndirectArgumentGuard
{
    public const uint MaxInstanceCount = 1u << 20;
    public const uint MaxAutoVertexCount = 1u << 25;
    public const uint SlotBytes = 32;
    public const uint SlotWords = SlotBytes / sizeof(uint);
}
