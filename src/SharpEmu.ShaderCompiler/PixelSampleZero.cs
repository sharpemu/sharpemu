// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler;

// A pixel program that the guest shades once per pixel while PA_SC_AA_CONFIG declares more coverage samples than the draw
// rasterizes (the guest's EQAA-style checkerboard targets, or mixed color and depth sample counts) reads its "@ sample"
// inputs at sample 0: PERSP_SAMPLE and LINEAR_SAMPLE interpolate at the programmed location of sample 0, and the position
// inputs do too when SPI_BARYC_CNTL.POS_FLOAT_LOCATION asks for the iterated sample. The host rasterizes the draw's own sample
// count, usually one, at the pixel center and cannot vary sample locations per row, so the translated program moves its
// interpolation point to that location instead. Coverage and depth stay at the pixel center: a triangle edge can differ by up to
// 1/4 pixel from the guest's, an accepted limitation.
//
// The state is one value that identifies the program variant: the sample-0 location bytes of the four pixels of a 2x2 quad
// (the programmed location depends on the pixel's position in the quad), and which inputs move. Zero means the pixel center. It
// is baked into the program, keyed on those four bytes only, since the only per-draw dynamic data a pixel program reads would
// have to travel through the binding layout; a title that alternates the locations per frame costs one variant per set.
public static class PixelSampleZero
{
    // The location bytes, one per quad position in the order of PA_SC_AA_SAMPLE_LOCS: X0Y0, X1Y0, X0Y1, X1Y1 (low byte first).
    public const ulong LocationMask = 0xFFFFFFFFul;
    // PERSP_SAMPLE and LINEAR_SAMPLE interpolate at sample 0.
    public const ulong BarycentricsFlag = 1ul << 32;
    // POS_X_FLOAT and POS_Y_FLOAT sit at sample 0.
    public const ulong PositionFlag = 1ul << 33;

    private const uint InputPerspectiveSample = 1u << 0;
    private const uint InputLinearSample = 1u << 4;
    private const uint InputPositionX = 1u << 8;
    private const uint InputPositionY = 1u << 9;
    private const int WordsPerPixel = 4;

    // SPI_BARYC_CNTL.POS_FLOAT_LOCATION: 2 is the iterated sample number.
    public static uint PositionFloatLocation(uint barycentricControl) => (barycentricControl >> 16) & 3u;

    // Whether the guest shades once per pixel and reads sample 0 although it declares more coverage samples than the host
    // rasterizes. aaSamples is PA_SC_AA_CONFIG.MSAA_NUM_SAMPLES as a count, rasterSamples the draw's host sample count,
    // mixedSamples that the color attachments hold fewer samples than the depth attachment (the draw already shades once per
    // pixel there), and psIterSample PA_SC_MODE_CNTL_1.PS_ITER_SAMPLE (shade per sample, which is what a real multisampled
    // draw does).
    public static bool ReadsSampleZero(uint aaSamples, uint rasterSamples, bool mixedSamples, bool psIterSample) =>
        !psIterSample && aaSamples > 1 && (mixedSamples || aaSamples > rasterSamples);

    // The sample-0 bytes of the four quad positions out of the 16 PA_SC_AA_SAMPLE_LOCS words (words 0, 4, 8 and 12 hold
    // samples 0 to 3 of X0Y0, X1Y0, X0Y1 and X1Y1; sample 0 is the low byte).
    public static uint PackLocations(ReadOnlySpan<uint> locationWords)
    {
        var packed = 0u;
        for (var quad = 0; quad < 4 && (quad + 1) * WordsPerPixel <= locationWords.Length; quad++)
        {
            packed |= (locationWords[quad * WordsPerPixel] & 0xFFu) << (quad * 8);
        }

        return packed;
    }

    // The state of a draw: zero when the program reads none of the inputs that move.
    public static ulong Create(bool readsSampleZero, ReadOnlySpan<uint> locationWords, uint inputAddress, uint inputEnable,
        uint barycentricControl)
    {
        if (!readsSampleZero)
        {
            return 0;
        }

        var inputs = inputAddress & inputEnable;
        var state = 0ul;
        if ((inputs & (InputPerspectiveSample | InputLinearSample)) != 0)
        {
            state |= BarycentricsFlag;
        }

        if (PositionFloatLocation(barycentricControl) == 2 && (inputs & (InputPositionX | InputPositionY)) != 0)
        {
            state |= PositionFlag;
        }

        return state == 0 ? 0 : state | PackLocations(locationWords);
    }

    public static bool InterpolatesBarycentrics(ulong state) => (state & BarycentricsFlag) != 0;

    public static bool MovesPosition(ulong state) => (state & PositionFlag) != 0;

    // The offset of sample 0 from the pixel center, in pixels, at the quad position (x & 1, y & 1): each byte holds X in bits
    // 3:0 and Y in bits 7:4, signed 4-bit in 1/16 pixel.
    public static (float X, float Y) Offset(ulong state, int quadX, int quadY)
    {
        var shift = (((quadY & 1) << 1) | (quadX & 1)) * 8;
        var location = (uint)(state >> shift) & 0xFFu;
        return (SignedNibble(location & 0xFu) / 16f, SignedNibble(location >> 4) / 16f);
    }

    private static int SignedNibble(uint value) => (int)(value << 28) >> 28;
}
