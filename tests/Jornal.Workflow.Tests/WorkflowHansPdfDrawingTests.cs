using System.IO.Compression;
using System.Text;
using Jornal.Workflow.Infrastructure;
using PdfSharp.Pdf.Content;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed class WorkflowHansPdfDrawingTests
{
    private const string Geometry = "10 10 m\n40 10 l\n30 25 l\nh\nS";
    private const string Drawing = """
        10 10 m
        40 10 l
        30 25 l
        h
        S
        BT
        /F8 10 Tf
        -1 0 0 1 50 90 Tm
        1 0 0 rg
        -12 Tc[(850.0)] TJ
        ET
        BT
        0 -1 -1 0 90 60 Tm
        [(1500.0)] TJ
        ET
        BT
        -1 0 0 1 60 50 Tm
        0 g
        0 Tc[(42)] TJ
        ET
        BT
        0 -1 -1 0 80 75 Tm
        [(7)] TJ
        ET
        BT
        1 0 0 -1 75 45 Tm
        [(3)] TJ
        ET
        BT
        0 1 1 0 60 25 Tm
        [(5)] TJ
        ET

        """;

    [Theory]
    [InlineData("\n", "42")]
    [InlineData("\r\n", "42")]
    [InlineData("\r\n", "6.")]
    public void CorrectsSheetDimensionsAndPartNumbersInTheImportedPageWithoutRewritingGeometry(string lineEnd, string part)
    {
        var folder = Directory.CreateTempSubdirectory("next-hans-pdf-");
        try
        {
            var source = Path.Combine(folder.FullName, "source.doc");
            var export = Path.Combine(folder.FullName, "export.pdf");
            var bundle = Path.Combine(folder.FullName, "bundle.pdf");
            WriteSource(source, part, frameWidth: 100, frameHeight: 100);
            var wordDrawing = (part == "6." ? Drawing.Replace("0 Tc[(42)]", "-12 Tc[(6.)]", StringComparison.Ordinal)
                .Replace("[(7)] TJ", "0 Tc[(7)] TJ", StringComparison.Ordinal) : Drawing).ReplaceLineEndings(lineEnd);
            WriteExport(export, wordDrawing);
            using (var input = PdfReader.Open(export, PdfDocumentOpenMode.Import))
            {
                WorkflowHansPdfDrawing.Correct(input, source, (_, _, _) => null);
                using var output = new PdfDocument();
                output.AddPage(input.Pages[0]);
                Assert.Equal(1, WorkflowMapBundlePdf.Save(output, bundle));
            }
            using var saved = PdfReader.Open(bundle, PdfDocumentOpenMode.Import);
            var corrected = ReadDrawing(saved);
            Assert.StartsWith(Geometry.ReplaceLineEndings(lineEnd), corrected);
            var operators = corrected.ReplaceLineEndings("\n");
            Assert.Contains("1 0 0 1 44 90 Tm\n1 0 0 rg\n0 Tc[(850.0)]", operators);
            Assert.Contains("0 1 -1 0 90 54 Tm\n[(1500.0)]", operators);
            if (part == "6.")
            {
                Assert.Contains("1 0 0 1 54 50 Tm\n0 g\n0 Tc[(6.)] TJ\n-12 Tc\nET", operators);
                Assert.Contains("0 1 -1 0 80 69 Tm\n0 Tc[(7)] TJ", operators);
            }
            else
            {
                Assert.Contains("1 0 0 1 48 50 Tm\n0 g\n0 Tc[(42)]", operators);
                Assert.Contains("0 1 -1 0 80 69 Tm\n[(7)]", operators);
            }
            Assert.Contains("-1 0 0 -1 81 45 Tm\n[(3)]", operators);
            Assert.Contains("0 -1 1 0 60 31 Tm\n[(5)]", operators);
            Assert.Equal(wordDrawing, ReadOriginalExport(export));
            WorkflowHansPdfDrawing.Correct(saved, source);
            Assert.Equal(corrected, ReadDrawing(saved));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("unrelated source")]
    [InlineData("reflected placement")]
    [InlineData("unrelated drawing")]
    [InlineData("already legible")]
    public void KeepsThePriorPdfExportWhenTheDrawingCannotBeSafelyCorrected(string scenario)
    {
        var folder = Directory.CreateTempSubdirectory("next-hans-pdf-");
        try
        {
            var source = Path.Combine(folder.FullName, "source.doc");
            var export = Path.Combine(folder.FullName, "export.pdf");
            var drawing = scenario == "already legible" ? Drawing.Replace("-1 0 0 1 50 90 Tm", "1 0 0 1 50 90 Tm", StringComparison.Ordinal) : Drawing;
            WriteSource(source, scenario == "unrelated source" ? "24" : "42");
            var objectName = scenario == "unrelated drawing" ? "/Background" : "/Meta1";
            WriteExport(export, drawing, objectName, scenario == "reflected placement");
            using var pdf = PdfReader.Open(export, PdfDocumentOpenMode.Import);
            WorkflowHansPdfDrawing.Correct(pdf, source);
            Assert.Equal(drawing, ReadDrawing(pdf, objectName));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("matched", 1, true)]
    [InlineData("render failed", 1, false)]
    [InlineData("inventory mismatch", 0, false)]
    [InlineData("frame mismatch", 0, false)]
    [InlineData("already legible", 0, false)]
    public void ReplacesOnlyTheMatchedMirroredDrawingAndKeepsItsPlacement(string scenario, int expectedRenders, bool replaced)
    {
        var folder = Directory.CreateTempSubdirectory("next-hans-raster-");
        try
        {
            var source = Path.Combine(folder.FullName, "source.doc");
            var export = Path.Combine(folder.FullName, "export.pdf");
            var bundle = Path.Combine(folder.FullName, "bundle.pdf");
            var width = scenario == "inventory mismatch" ? "850.0 (Inventory ID : 999)" : "850.0 (Inventory ID : 2065)";
            WriteSource(source, "Пластина (42)", width, scenario == "frame mismatch" ? 100 : 50, 100);
            var vector = Drawing.Replace("[(850.0)]", @"[(850.0 \(Inventory ID : 2065\))]", StringComparison.Ordinal)
                .Replace("[(42)]", "[<00010002>]", StringComparison.Ordinal);
            if (scenario == "already legible") vector = vector.Replace("-1 0 0 1 50 90", "1 0 0 1 50 90", StringComparison.Ordinal);
            WriteExport(export, vector, transform: "2 0 0 2 3 4 cm\n0 .25 -.5 0 120 0", continuation: true);

            var renders = 0;
            using (var input = PdfReader.Open(export, PdfDocumentOpenMode.Import))
            using (var output = new PdfDocument())
            {
                WorkflowHansPdfDrawing.Correct(input, source, (emf, w, h) =>
                {
                    renders++;
                    Assert.Equal(" EMF"u8.ToArray(), emf[40..44]);
                    Assert.Equal((417, 833), (w, h));
                    return scenario == "render failed" ? null : Compress(new byte[w * h * 3]);
                });
                Assert.Equal(expectedRenders, renders);
                foreach (var page in input.Pages) output.AddPage(page);
                Assert.Equal(2, WorkflowMapBundlePdf.Save(output, bundle));
            }

            using var original = PdfReader.Open(export, PdfDocumentOpenMode.Import);
            using var saved = PdfReader.Open(bundle, PdfDocumentOpenMode.Import);
            for (var i = 0; i < saved.PageCount; i++)
                Assert.Equal(ContentReader.ReadContent(original.Pages[i]).ToString(), ContentReader.ReadContent(saved.Pages[i]).ToString());
            var form = saved.Pages[0].Resources.Elements.GetDictionary("/XObject")!.Elements.GetDictionary("/Meta1")!;
            var raster = form.Elements.GetDictionary("/Resources")?.Elements.GetDictionary("/XObject")?.Elements.GetDictionary("/OriginalDrawing");
            Assert.Equal(replaced, raster is not null);
            Assert.Equal(vector, ReadDrawing(original));
            if (raster is null) Assert.Equal(vector, ReadDrawing(saved));
            else
            {
                Assert.Equal((417, 833), (raster.Elements.GetInteger("/Width"), raster.Elements.GetInteger("/Height")));
                Assert.Equal("/Image", raster.Elements.GetName("/Subtype"));
                Assert.Equal("q\n100 0 0 100 0 0 cm\n/OriginalDrawing Do\nQ\n", ReadDrawing(saved));
                using var compressed = new MemoryStream(raster.Stream!.Value);
                using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
                using var pixels = new MemoryStream();
                zlib.CopyTo(pixels);
                Assert.Equal(417 * 833 * 3, pixels.Length);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    private static void WriteExport(string path, string content, string objectName = "/Meta1", bool reflect = false,
        string? transform = null, bool continuation = false)
    {
        using var doc = new PdfDocument();
        doc.Options.CompressContentStreams = false;
        var page = doc.AddPage();
        var font = new PdfDictionary(doc);
        font.Elements.SetName("/Type", "/Font");
        font.Elements.SetName("/Subtype", "/TrueType");
        font.Elements.SetName("/BaseFont", "/CourierNewPSMT");
        font.Elements.SetName("/Encoding", "/WinAnsiEncoding");
        font.Elements.SetInteger("/FirstChar", 46);
        font.Elements["/Widths"] = new PdfArray(doc, Enumerable.Range(46, 12).Select(_ => new PdfInteger(600)).ToArray());
        var fonts = new PdfDictionary(doc);
        fonts.Elements["/F8"] = font;
        var resources = new PdfDictionary(doc);
        resources.Elements["/Font"] = fonts;

        var form = new PdfDictionary(doc);
        form.Elements.SetName("/Type", "/XObject");
        form.Elements.SetName("/Subtype", "/Form");
        form.Elements["/BBox"] = new PdfArray(doc, new PdfInteger(0), new PdfInteger(0), new PdfInteger(100), new PdfInteger(100));
        form.Elements["/Matrix"] = new PdfArray(doc, new PdfInteger(1), new PdfInteger(0), new PdfInteger(0), new PdfInteger(1), new PdfInteger(0), new PdfInteger(0));
        form.Elements["/Resources"] = resources;
        form.Elements.SetName("/Filter", "/FlateDecode");
        form.CreateStream(Compress(Encoding.Latin1.GetBytes(content)));
        doc.Internals.AddObject(form);
        var objects = new PdfDictionary(doc);
        objects.Elements[objectName] = form.Reference!;
        page.Resources.Elements["/XObject"] = objects;
        var placement = transform ?? (reflect ? "-1 0 0 1 100 0" : "1 0 0 1 0 0");
        page.Contents.ReplaceContent(ContentReader.ReadContent(Encoding.ASCII.GetBytes($"q\n{placement} cm\n{objectName} Do\nQ\n")));
        if (continuation) doc.AddPage().Contents.ReplaceContent(ContentReader.ReadContent("10 10 m 20 20 l S"u8.ToArray()));
        doc.Save(path);
    }

    private static string ReadOriginalExport(string path)
    {
        using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
        return ReadDrawing(doc);
    }

    private static string ReadDrawing(PdfDocument pdf, string name = "/Meta1")
    {
        var form = pdf.Pages[0].Resources.Elements.GetDictionary("/XObject")!.Elements.GetDictionary(name)!;
        using var packed = new MemoryStream(form.Stream!.Value);
        using var unpacked = new ZLibStream(packed, CompressionMode.Decompress);
        using var text = new StreamReader(unpacked, Encoding.Latin1);
        return text.ReadToEnd();
    }

    private static void WriteSource(string path, string firstPart, string width = "850.0", int frameWidth = 0, int frameHeight = 0)
    {
        using var metafile = new MemoryStream();
        using var data = new BinaryWriter(metafile);
        data.Write(1); data.Write(88);
        data.Write(new byte[24]); data.Write(frameWidth); data.Write(frameHeight);
        data.Write(" EMF"u8);
        data.Write(0x10000);
        data.Write(0); // Patched with the complete drawing length below.
        data.Write(new byte[36]);
        WriteLabel(data, width, 0, 255);
        WriteLabel(data, "1500.0", 900, 255);
        WriteLabel(data, firstPart, 0, 0);
        WriteLabel(data, "7", 900, 0);
        WriteLabel(data, "3", 1800, 0);
        WriteLabel(data, "5", 2700, 0);
        data.Write(14); data.Write(20); data.Write(new byte[12]);
        var length = (int)metafile.Length;
        metafile.Position = 48;
        data.Write(length);
        using var file = File.Create(path);
        file.Write([0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1]);
        file.Write(Compress(metafile.ToArray()));
    }

    private static void WriteLabel(BinaryWriter data, string value, int angle, int color)
    {
        data.Write(82); data.Write(32); data.Write(1);
        data.Write(0); data.Write(0); data.Write(angle); data.Write(0); data.Write(400);
        data.Write(37); data.Write(12); data.Write(1);
        data.Write(24); data.Write(12); data.Write(color);
        var label = Encoding.Unicode.GetBytes(value);
        var padding = (4 - label.Length % 4) % 4;
        data.Write(84); data.Write(76 + label.Length + padding);
        data.Write(new byte[36]); data.Write(value.Length); data.Write(76); data.Write(new byte[24]);
        data.Write(label); data.Write(new byte[padding]);
    }

    private static byte[] Compress(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(bytes);
        return output.ToArray();
    }
}
