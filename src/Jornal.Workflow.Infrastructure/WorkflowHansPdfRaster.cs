using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using PdfSharp.Pdf;

namespace Jornal.Workflow.Infrastructure;

internal static class WorkflowHansPdfRaster
{
    private const int Dpi = 600;

    internal static bool TryReplace(PdfDocument document, PdfDictionary form, WorkflowHansDrawingReference.Drawing drawing,
        double pageScaleX, double pageScaleY, Func<byte[], int, int, byte[]?> render)
    {
        var box = form.Elements.GetArray("/BBox");
        var matrix = form.Elements.GetArray("/Matrix")!;
        if (box?.Elements.Count != 4) return false;
        var x = box.Elements.GetReal(0);
        var y = box.Elements.GetReal(1);
        var w = box.Elements.GetReal(2) - x;
        var h = box.Elements.GetReal(3) - y;
        if (w <= 0 || h <= 0) return false;
        var width = w * matrix.Elements.GetReal(0) * pageScaleX * Dpi / 72;
        var height = h * matrix.Elements.GetReal(3) * pageScaleY * Dpi / 72;
        if (!(width is >= 1 and <= 6000 && height is >= 1 and <= 6000) || width * height > 12_000_000 ||
            !(Math.Abs(width / height / drawing.AspectRatio - 1) <= .025)) return false;
        int pixelsX = (int)Math.Round(width), pixelsY = (int)Math.Round(height);
        var rgb = render(drawing.Emf, pixelsX, pixelsY);
        if (rgb is null) return false;

        var operators = FormattableString.Invariant($"q\n{w:0.#########} 0 0 {h:0.#########} {x:0.#########} {y:0.#########} cm\n/OriginalDrawing Do\nQ\n");
        using var encoded = new MemoryStream();
        using (var zlib = new ZLibStream(encoded, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(Encoding.ASCII.GetBytes(operators));
        var image = new PdfDictionary(document);
        image.Elements.SetName("/Type", "/XObject");
        image.Elements.SetName("/Subtype", "/Image");
        image.Elements.SetInteger("/Width", pixelsX);
        image.Elements.SetInteger("/Height", pixelsY);
        image.Elements.SetInteger("/BitsPerComponent", 8);
        image.Elements.SetName("/ColorSpace", "/DeviceRGB");
        image.Elements.SetName("/Filter", "/FlateDecode");
        image.CreateStream(rgb);
        document.Internals.AddObject(image);
        var objects = new PdfDictionary(document);
        objects.Elements["/OriginalDrawing"] = image.Reference!;
        var resources = new PdfDictionary(document);
        resources.Elements["/XObject"] = objects;
        // Keep the original form's position, bounding box, and transform.
        form.Elements["/Resources"] = resources;
        form.Stream!.Value = encoded.ToArray();
        return true;
    }

    [SupportedOSPlatform("windows")]
    internal static byte[]? Render(byte[] emf, int w, int h)
    {
        var picture = SetEnhMetaFileBits((uint)emf.Length, emf);
        if (picture == 0) return null;
        nint dc = 0, image = 0, previous = 0;
        try
        {
            dc = CreateCompatibleDC(0);
            if (dc == 0) return null;
            var info = new BitmapInfo
            {
                Size = 40, Width = w, Height = -h, Planes = 1, BitCount = 32,
                XPelsPerMeter = (int)Math.Round(Dpi / .0254), YPelsPerMeter = (int)Math.Round(Dpi / .0254)
            };
            image = CreateDIBSection(dc, in info, 0, out var bits, 0, 0);
            if (image == 0 || bits == 0) return null;
            previous = SelectObject(dc, image);
            if (previous == 0 || previous == -1) return null;
            var pixels = new int[checked(w * h)];
            Array.Fill(pixels, 0xFFFFFF);
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            var bounds = new Rect { Right = w - 1, Bottom = h - 1 };
            if (!PlayEnhMetaFile(dc, picture, in bounds) || !GdiFlush()) return null;
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return EncodeRgb(pixels, w);
        }
        finally
        {
            if (previous != 0 && previous != -1) SelectObject(dc, previous);
            if (image != 0) DeleteObject(image);
            if (dc != 0) DeleteDC(dc);
            DeleteEnhMetaFile(picture);
        }
    }

    private static byte[]? EncodeRgb(int[] pixels, int width)
    {
        var hasInk = false;
        var row = new byte[width * 3];
        using var output = new MemoryStream();
        using (var zip = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            for (var start = 0; start < pixels.Length; start += width)
            {
                var index = 0;
                foreach (var value in pixels.AsSpan(start, width))
                {
                    if ((value & 0xFFFFFF) != 0xFFFFFF) hasInk = true;
                    row[index++] = (byte)(value >> 16);
                    row[index++] = (byte)(value >> 8);
                    row[index++] = (byte)value;
                }
                zip.Write(row);
            }
        }
        return hasInk ? output.ToArray() : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColoursUsed, ColoursImportant;
    }

    [DllImport("gdi32.dll")]
    private static extern nint SetEnhMetaFileBits(uint length, byte[] bytes);
    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint dc, in BitmapInfo header, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")]
    private static extern bool PlayEnhMetaFile(nint dc, nint picture, in Rect bounds);
    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteEnhMetaFile(nint picture);
}
