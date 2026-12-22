using System;
using System.Runtime.InteropServices;

namespace Remold.Core.Migoto;

/// <summary>Text drawn the size and shape a loader draws its own warnings: 16-point Arial, with Windows
/// supplying the characters Arial lacks, so a mod's name reads whatever language it is in.</summary>
internal static class NoticeText
{
    const int FontHeight = -21;
    const int Normal = 400, DefaultCharset = 1, Antialiased = 4, Transparent = 1, White = 0xFFFFFF;
    const uint Center = 0x1, WordBreak = 0x10, CalcRect = 0x400, NoPrefix = 0x800, BreakLongWords = 0x2000;
    const uint Layout = Center | WordBreak | NoPrefix | BreakLongWords;

    /// <summary>How much of each pixel the text covers, one byte a pixel, as wide as its longest
    /// line.</summary>
    internal static (int Width, int Height, byte[] Coverage) Draw(string text, int maxWidth)
    {
        IntPtr dc = Need(CreateCompatibleDC(IntPtr.Zero)), font = IntPtr.Zero, bitmap = IntPtr.Zero;
        IntPtr oldFont = IntPtr.Zero, oldBitmap = IntPtr.Zero;
        try
        {
            font = Need(CreateFontW(FontHeight, 0, 0, 0, Normal, 0, 0, 0, DefaultCharset, 0, 0, Antialiased, 0, "Arial"));
            oldFont = SelectObject(dc, font);
            var area = new Rect { Right = maxWidth };
            if (DrawTextW(dc, text, -1, ref area, Layout | CalcRect) == 0) throw Failed();
            int width = area.Right, height = area.Bottom;
            var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
            bitmap = Need(CreateDIBSection(dc, ref info, 0, out IntPtr bits, IntPtr.Zero, 0));
            oldBitmap = SelectObject(dc, bitmap);
            SetTextColor(dc, White);
            SetBkMode(dc, Transparent);
            if (DrawTextW(dc, text, -1, ref area, Layout) == 0) throw Failed();
            GdiFlush();
            var pixels = new byte[width * height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            var coverage = new byte[width * height];
            for (int i = 0; i < coverage.Length; i++) coverage[i] = pixels[i * 4 + 1];
            return (width, height, coverage);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) SelectObject(dc, oldBitmap);
            if (oldFont != IntPtr.Zero) SelectObject(dc, oldFont);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (font != IntPtr.Zero) DeleteObject(font);
            DeleteDC(dc);
        }
    }

    static IntPtr Need(IntPtr handle) => handle != IntPtr.Zero ? handle : throw Failed();
    static InvalidOperationException Failed() => new("Windows couldn't draw the mod's in-game warning text.");

    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfo
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPerMeter, YPerMeter, ColorsUsed, ColorsImportant, Color;
    }

    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr item);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern int SetTextColor(IntPtr dc, int color);
    [DllImport("gdi32.dll")] static extern int SetBkMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFontW(int height, int width, int escapement, int orientation, int weight, uint italic,
        uint underline, uint strikeOut, uint charset, uint outPrecision, uint clipPrecision, uint quality,
        uint pitchAndFamily, string face);
    [DllImport("gdi32.dll")]
    static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits,
        IntPtr section, uint offset);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int DrawTextW(IntPtr dc, string text, int length, ref Rect area, uint format);
}
