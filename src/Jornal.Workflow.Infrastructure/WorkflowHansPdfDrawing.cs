using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Content;
using PdfSharp.Pdf.Content.Objects;

namespace Jornal.Workflow.Infrastructure;

internal static class WorkflowHansPdfDrawing
{
    private const int MaximumDrawingBytes = 8 * 1024 * 1024;
    private const string Number = @"-?(?:[0-9]{1,10}(?:\.[0-9]{0,12})?|\.[0-9]{1,12})";
    private const string Space = @"[ \t\r\n]+";
    private const string Dimension = @"[0-9]{2,5}\.[0-9]{1,2}";
    private const string Inventory = @" \\\(Inventory ID : [0-9]{1,12}\\\)";
    private static readonly string Matrix = string.Join(Space, Enumerable.Repeat(Number, 6));
    private static readonly Regex DimensionPair = new(
        $@"(?m)^BT{Space}(?<font>/F[0-9]+){Space}(?<size>{Number}){Space}Tf{Space}(?<horizontal>{Matrix}){Space}Tm{Space}1{Space}0{Space}0{Space}rg{Space}(?<hSpacing>{Number}){Space}Tc[ \t]*\[\((?<width>{Dimension})(?<inventory>{Inventory})?\)\][ \t]*TJ{Space}ET{Space}BT{Space}(?<vertical>{Matrix}){Space}Tm{Space}(?:(?<vSpacing>{Number}){Space}Tc[ \t]*)?\[\((?<height>{Dimension})\)\][ \t]*TJ{Space}(?<verticalEnd>ET)(?=\s)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex TextBlock = new(
        @"(?m)^BT\b[\s\S]*?\bET\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    // HansLaser marks 6 and 9 with a dot to distinguish them when the part is rotated.
    private static readonly Regex NumberBlock = new(
        $@"\ABT{Space}(?:(?<font>/F[0-9]+){Space}(?<size>{Number}){Space}Tf{Space})?(?<matrix>{Matrix}){Space}Tm{Space}(?<color>(?:0{Space}[gG]{Space})*)(?:(?<spacing>{Number}){Space}Tc[ \t]*)?(?<array>\[)\((?<text>[0-9]{{1,6}}|[69]\.)\)\][ \t]*TJ{Space}ET\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // The import document is still in memory. Its pages will be copied to the output only after validation.
    internal static void Correct(PdfDocument document, string sourceDoc, Func<byte[], int, int, byte[]?>? render = null)
    {
        if (render is null && OperatingSystem.IsWindows()) render = WorkflowHansPdfRaster.Render;
        IReadOnlyList<WorkflowHansDrawingReference.Drawing>? reference = null;
        var drawings = FindDrawings(document);
        foreach (var (form, placement) in drawings)
        {
            if (!placement.Axes.Positive) continue;
            try
            {
                var content = ReadDrawing(form);
                if (content is null) continue;
                var pair = DimensionPair.Match(content);
                if (!pair.Success || !HorizontalReflection(Coordinates(pair.Groups["horizontal"])) ||
                    !VerticalReflection(Coordinates(pair.Groups["vertical"])))
                    continue;
                reference ??= ReadReference(sourceDoc);
                var width = pair.Groups["width"].Value;
                var inventory = pair.Groups["inventory"];
                // The title text identifies the original drawing, including any inventory number.
                if (inventory.Success)
                    width += inventory.Value.Replace(@"\(", "(", StringComparison.Ordinal).Replace(@"\)", ")", StringComparison.Ordinal);
                var horizontal = new WorkflowHansDrawingReference.Label(width, 0, 255);
                var vertical = new WorkflowHansDrawingReference.Label(pair.Groups["height"].Value, 900, 255);
                foreach (var drawing in reference)
                {
                    if (drawing.Labels[0] != horizontal || drawing.Labels[1] != vertical) continue;
                    if (render is not null && reference.Count == 1 && drawings.Count == 1 && placement.Uses == 1 &&
                        TextBlock.Match(content).Index == pair.Index &&
                        WorkflowHansPdfRaster.TryReplace(document, form, drawing, placement.Axes.Width, placement.Axes.Height, render))
                        break;
                    if (inventory.Success) continue; // Only the native drawing path handles full inventory labels.
                    var corrected = CorrectDrawing(form, content, pair, drawing.Labels);
                    if (corrected is null) continue;
                    WriteDrawing(form, corrected);
                    break;
                }
            }
            catch (Exception exception) when (exception is InvalidDataException or RegexMatchTimeoutException)
            {
                // An unfamiliar Word export is still usable through the existing PDF pipeline.
            }
        }
    }

    private static IReadOnlyList<WorkflowHansDrawingReference.Drawing> ReadReference(string path)
    {
        try { return WorkflowHansDrawingReference.Read(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }

    private readonly record struct Axes(double A, double B, double C, double D)
    {
        internal bool Positive => double.IsFinite(A * D - B * C) && A * D - B * C > 0;
        internal double Width => Math.Sqrt(A * A + B * B);
        internal double Height => Math.Sqrt(C * C + D * D);
        internal Axes Append(CSequence matrix)
        {
            if (matrix.Count != 6) return default;
            var x = Operand(matrix[0]); var y = Operand(matrix[1]);
            var z = Operand(matrix[2]); var t = Operand(matrix[3]);
            return new(A * x + C * y, B * x + D * y, A * z + C * t, B * z + D * t);
        }
    }

    private static Dictionary<PdfDictionary, (Axes Axes, int Uses)> FindDrawings(PdfDocument document)
    {
        var placements = new Dictionary<PdfDictionary, (Axes Axes, int Uses)>(ReferenceEqualityComparer.Instance);
        foreach (var page in document.Pages)
        {
            var objects = page.Elements.GetDictionary("/Resources")?.Elements.GetDictionary("/XObject");
            if (objects is null || !objects.Elements.Keys.Any(IsWordDrawing)) continue;
            CSequence contents;
            try { contents = ContentReader.ReadContent(page); }
            catch (Exception exception) when (exception is ContentReaderException or FormatException or OverflowException)
            {
                // Skip forms whose page coordinates cannot be established.
                foreach (var key in objects.Elements.Keys.Where(IsWordDrawing))
                    if (objects.Elements.GetDictionary(key) is { } form) placements[form] = (default, 1);
                continue;
            }
            var saved = new Stack<Axes>();
            var axes = new Axes(1, 0, 0, 1);
            foreach (var operation in contents.OfType<COperator>())
            {
                switch (operation.Name)
                {
                    case "q": saved.Push(axes); break;
                    case "Q": axes = saved.TryPop(out var previous) ? previous : default; break;
                    case "cm": axes = axes.Append(operation.Operands); break;
                    case "Do" when operation.Operands.Count == 1 && operation.Operands[0] is CName name &&
                        IsWordDrawing(name.Name) && objects.Elements.GetDictionary(name.Name) is { } form:
                        var known = placements.GetValueOrDefault(form);
                        placements[form] = (known.Uses == 0 || known.Axes.Positive ? axes : default, known.Uses + 1);
                        break;
                }
            }
        }
        return placements;
    }

    private static bool IsWordDrawing(string name) => name.StartsWith("/Meta", StringComparison.Ordinal);

    private static double Operand(CObject value) => value switch
    {
        CInteger integer => integer.Value,
        CReal real => real.Value,
        _ => double.NaN
    };

    private static string? ReadDrawing(PdfDictionary form)
    {
        var elements = form.Elements;
        if (elements.GetName("/Subtype") != "/Form" || form.Stream is null ||
            elements.GetName("/Filter") != "/FlateDecode" || elements.ContainsKey("/DecodeParms"))
            return null;
        var matrix = elements.GetArray("/Matrix");
        if (matrix?.Elements.Count != 6 || matrix.Elements.GetReal(0) <= 0 || matrix.Elements.GetReal(3) <= 0 ||
            matrix.Elements.GetReal(1) != 0 || matrix.Elements.GetReal(2) != 0)
            return null;

        using var compressed = new MemoryStream(form.Stream.Value, writable: false);
        using var decoded = new ZLibStream(compressed, CompressionMode.Decompress);
        using var content = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = decoded.Read(buffer)) > 0)
        {
            if (content.Length + read > MaximumDrawingBytes) return null;
            content.Write(buffer, 0, read);
        }
        return Encoding.Latin1.GetString(content.GetBuffer(), 0, (int)content.Length);
    }

    private static string? CorrectDrawing(PdfDictionary form, string content, Match pair,
        IReadOnlyList<WorkflowHansDrawingReference.Label> reference)
    {
        var horizontal = Coordinates(pair.Groups["horizontal"]);
        var vertical = Coordinates(pair.Groups["vertical"]);

        var fonts = form.Elements.GetDictionary("/Resources")?.Elements.GetDictionary("/Font");
        var font = fonts?.Elements.GetDictionary(pair.Groups["font"].Value);
        if (font is null || !IsExpectedFont(font)) return null;
        var labels = pair.Groups["width"].Value + pair.Groups["height"].Value;
        var size = Parse(pair.Groups["size"].Value);
        var advance = GlyphAdvance(font, labels, size);
        if (advance <= 0) return null;

        var hSpacing = Parse(pair.Groups["hSpacing"].Value);
        var verticalSpacing = pair.Groups["vSpacing"];
        var vSpacing = verticalSpacing.Success ? Parse(verticalSpacing.Value) : hSpacing;
        var fixedHSpacing = -2 * advance - hSpacing;
        var fixedVSpacing = -2 * advance - vSpacing;
        if (Math.Abs(fixedHSpacing) > .2 * advance || Math.Abs(fixedVSpacing) > .2 * advance)
            return null;

        var replacements = new List<(Group Group, string Value)>
        {
            (pair.Groups["horizontal"], CorrectedMatrix(horizontal, advance)),
            (pair.Groups["hSpacing"], Format(fixedHSpacing)),
            (pair.Groups["vertical"], CorrectedMatrix(vertical, advance))
        };
        // Word can omit Tc in the second text block if it inherits the first block's spacing.
        if (verticalSpacing.Success)
            replacements.Add((verticalSpacing, Format(fixedVSpacing)));
        replacements.Add((pair.Groups["verticalEnd"], Format(vSpacing) + " Tc\nET"));

        var partBlocks = TextBlock.Matches(content, pair.Index + pair.Length);
        if (partBlocks.Count != reference.Count - 2 || !SharesTextState(content, partBlocks.Count + 2)) return null;
        var black = false;
        var spacing = vSpacing;
        for (var index = 0; index < partBlocks.Count; index++)
        {
            var block = partBlocks[index];
            var number = NumberBlock.Match(block.Value);
            var expected = reference[index + 2];
            var digits = number.Groups["text"].Value;
            if (!number.Success || expected.Color != 0 || digits != expected.Text) return null;

            if (number.Groups["font"].Success)
            {
                font = fonts!.Elements.GetDictionary(number.Groups["font"].Value);
                size = Parse(number.Groups["size"].Value);
            }
            if (font is null || !IsExpectedFont(font, allowBold: true)) return null;
            black |= Regex.IsMatch(number.Groups["color"].Value, @"0\s+g\b");
            var partSpacing = number.Groups["spacing"];
            if (partSpacing.Success) spacing = Parse(partSpacing.Value);
            if (!black) return null;
            var original = number.Groups["matrix"];
            var transform = Coordinates(original);
            if (!IsPartReflection(transform, expected.Escapement)) return null;
            var cellAdvance = GlyphAdvance(font, digits, size);
            if (cellAdvance <= 0) return null;
            var shift = cellAdvance * digits.Length;
            var correctedBlock = block.Value;
            if (!NearZero(spacing))
            {
                // Word uses reverse spacing for the dotted marks, as it does for the dimensions.
                var fixedSpacing = -2 * cellAdvance - spacing;
                if (!digits.EndsWith('.') || Math.Abs(fixedSpacing) > .2 * cellAdvance) return null;
                shift = cellAdvance;
                // Tc is inherited by the next block, so restore its original value after drawing.
                correctedBlock = correctedBlock.Insert(correctedBlock.Length - 2, Format(spacing) + " Tc\n");
                correctedBlock = partSpacing.Success
                    ? correctedBlock.Remove(partSpacing.Index, partSpacing.Length).Insert(partSpacing.Index, Format(fixedSpacing))
                    : correctedBlock.Insert(number.Groups["array"].Index, Format(fixedSpacing) + " Tc");
            }
            replacements.Add((block, correctedBlock.Remove(original.Index, original.Length)
                .Insert(original.Index, CorrectedMatrix(transform, shift))));
        }

        var updated = new StringBuilder(content.Length);
        var copied = 0;
        foreach (var (group, value) in replacements)
        {
            updated.Append(content, copied, group.Index - copied).Append(value);
            copied = group.Index + group.Length;
        }
        updated.Append(content, copied, content.Length - copied);
        return updated.ToString();
    }

    private static bool SharesTextState(string content, int blocks)
    {
        // Tf, Tc and colour are inherited between Word's text blocks.
        var frames = new Stack<int>();
        var frame = 0;
        var next = 0;
        int? textFrame = null;
        var inText = false;
        foreach (Match operation in Regex.Matches(content, @"(?<!\S)(?:q|Q|BT|ET|cm|Tf|Tc|Tz|Tw|Tr|Ts)(?=\s|\[|$)"))
        {
            switch (operation.Value)
            {
                case "q": frames.Push(frame); frame = ++next; break;
                case "Q": if (!frames.TryPop(out frame)) return false; break;
                case "BT":
                    inText = true;
                    textFrame ??= frame;
                    if (textFrame != frame) return false;
                    if (--blocks == 0) return true;
                    break;
                case "ET": inText = false; break;
                case "Tf" or "Tc": if (!inText) return false; break;
                default: return false;
            }
        }
        return false;
    }

    private static void WriteDrawing(PdfDictionary form, string content)
    {
        // PDFsharp's stream Zip path does not emit a reliable Adler-32 for these forms.
        using var encoded = new MemoryStream();
        using (var zlib = new ZLibStream(encoded, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(Encoding.Latin1.GetBytes(content));
        form.Stream!.Value = encoded.ToArray();
    }

    private static bool HorizontalReflection(double[] m) =>
        m[0] < 0 && m[3] > 0 && NearZero(m[1]) && NearZero(m[2]);

    private static bool VerticalReflection(double[] m) =>
        m[1] < 0 && m[2] < 0 && NearZero(m[0]) && NearZero(m[3]);

    private static bool IsPartReflection(double[] m, int angle) => ((angle % 3600 + 3600) % 3600) switch
    {
        0 => HorizontalReflection(m),
        900 => VerticalReflection(m),
        1800 => m[0] > 0 && m[3] < 0 && NearZero(m[1]) && NearZero(m[2]),
        2700 => m[1] > 0 && m[2] > 0 && NearZero(m[0]) && NearZero(m[3]),
        _ => false
    };

    private static bool NearZero(double value) => Math.Abs(value) < .0001;

    private static bool IsExpectedFont(PdfDictionary font, bool allowBold = false)
    {
        var elements = font.Elements;
        var name = elements.GetName("/BaseFont").Split('+')[^1].TrimStart('/');
        return elements.GetName("/Subtype") == "/TrueType" && elements.GetName("/Encoding") == "/WinAnsiEncoding" &&
            (name == "CourierNewPSMT" || (allowBold && name == "CourierNewPS-BoldMT"));
    }

    private static double GlyphAdvance(PdfDictionary font, string labels, double size)
    {
        var first = font.Elements.GetInteger("/FirstChar");
        var widths = font.Elements.GetArray("/Widths");
        if (widths is null || size <= 0) return 0;
        var advance = 0d;
        foreach (var character in labels.Distinct())
        {
            var index = character - first;
            if (index < 0 || index >= widths.Elements.Count) return 0;
            var width = widths.Elements.GetReal(index) * size / 1000;
            if (width <= 0 || (advance != 0 && advance != width)) return 0;
            advance = width;
        }
        return advance;
    }

    // Flip glyphs in their existing cells and keep both the cell origins and character order.
    private static string CorrectedMatrix(double[] m, double advance) =>
        string.Join(" ", new[] { -m[0], -m[1], m[2], m[3], m[4] + m[0] * advance, m[5] + m[1] * advance }.Select(Format));

    private static double[] Coordinates(Group group) => Regex.Split(group.Value, Space).Select(Parse).ToArray();
    private static double Parse(string value) => double.Parse(value, CultureInfo.InvariantCulture);
    private static string Format(double value) => value == 0 ? "0" : value.ToString("0.#########", CultureInfo.InvariantCulture);
}
