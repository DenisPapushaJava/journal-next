using System.Text.RegularExpressions;
using Jornal.Parsing.Documents;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Content;
using PdfSharp.Pdf.Content.Objects;
using PigDocument = UglyToad.PdfPig.PdfDocument;

namespace Jornal.Workflow.Infrastructure;

internal static partial class WorkflowMapPdf
{
    private const string WaterjetSignatureKey = "/JournalNextMapSignature";

    private static List<Cell>? WaterjetCells(PigDocument pdf, SourceDocument document, string nativeKey, CancellationToken token)
    {
        var headers = document.Pages.Select(WorkflowWaterjetShopMaps.AnalyzeHeader).ToArray();
        bool Current(WorkflowWaterjetShopMaps.Header? h) => h is { Type: WorkflowWaterjetShopMaps.Kind.Postprocessor } &&
            h.Drawings.Any(n => WorkflowShopDiscovery.Key(n) == nativeKey);
        if (!headers.Any(Current)) return null;
        var cells = new List<Cell>();
        foreach (var page in pdf.GetPages())
        {
            token.ThrowIfCancellationRequested();
            var header = headers[page.Number - 1];
            if (header is null && cells.Count > 0 && WaterjetContinuation(document.Pages[page.Number - 1])) continue;
            if (!Current(header) || header!.InvalidFields || header.Drawings.Select(WorkflowShopDiscovery.Key).Distinct().Count() != 1)
                throw Problem(page.Number, "карта AWJC другого проекта или страница не распознана как продолжение");
            var words = page.GetWords().ToArray();
            var labels = words.Where(w => Normalize(w.Text).Equals("НОМЕР ЗАКАЗА", StringComparison.OrdinalIgnoreCase)).Select(w => w.BoundingBox).ToList();
            foreach (var start in words.Where(w => w.Text.Equals("НОМЕР", StringComparison.OrdinalIgnoreCase)))
            {
                var end = words.Where(w => w.Text.Equals("ЗАКАЗА", StringComparison.OrdinalIgnoreCase) &&
                    w.BoundingBox.Left > start.BoundingBox.Right && w.BoundingBox.Left - start.BoundingBox.Right < 20 &&
                    Math.Abs(w.BoundingBox.Bottom - start.BoundingBox.Bottom) < 2).ToArray();
                if (end.Length == 1) labels.Add(new(start.BoundingBox.Left, Math.Min(start.BoundingBox.Bottom, end[0].BoundingBox.Bottom),
                    end[0].BoundingBox.Right, Math.Max(start.BoundingBox.Top, end[0].BoundingBox.Top)));
            }
            if (labels.Count != 1) throw Problem(page.Number, "не найдена однозначная графа «НОМЕР ЗАКАЗА»");
            var bounds = FindCellBounds(page, labels[0], true);
            cells.Add(new(page.Number, bounds, ReadCell(page, bounds)));
        }
        return cells;
    }

    private static bool WaterjetContinuation(Jornal.Parsing.Documents.PdfPage page)
    {
        var text = Regex.Replace(string.Join(" ", page.Words.Select(w => w.Text)), @"\s+", "").ToUpperInvariant();
        return !text.Contains("НОМЕРЗАКАЗА", StringComparison.Ordinal) && !text.Contains("DRAWING", StringComparison.Ordinal) &&
            !text.Contains("CNC", StringComparison.Ordinal) && new[] { "QUANTITY", "QUALITY", "CUTTINGLENGTH", "WEIGHT", "SINGLETIME", "TOTALTIME" }.All(s => text.Contains(s, StringComparison.Ordinal));
    }

    private static bool RemoveWaterjetSignatureStream(PdfSharp.Pdf.PdfPage page, string nativeKey, int pageNumber)
    {
        var removed = false;
        for (var i = page.Contents.Elements.Count - 1; i >= 0; i--)
        {
            var content = page.Contents.Elements.GetDictionary(i);
            if (content?.Elements.ContainsKey(WaterjetSignatureKey) != true) continue;
            if (content.Elements.GetString(WaterjetSignatureKey) != nativeKey)
                throw Problem(pageNumber, "поток подписи относится к другому проекту");
            // An external editor can merge page contents while retaining the marker. Never
            // remove such a stream if it also contains drawing/image/clip operations.
            if (content.Stream is null || !SignatureOnly(ContentReader.ReadContent(content.Stream.UnfilteredValue)))
                throw Problem(pageNumber, "подпись объединена с другими элементами карты");
            page.Contents.Elements.RemoveAt(i); removed = true;
        }
        return removed;
    }

    private static bool SignatureOnly(CSequence content)
    {
        var level = 0; var hasText = false;
        foreach (var op in content.OfType<COperator>())
        {
            if (level == 0 && op.Name != "q") return false;
            if (op.Name is not ("q" or "Q" or "cm" or "BT" or "ET" or "Tf" or "Tm" or "Td" or "TD" or "TL" or
                "Tj" or "TJ" or "Tc" or "Tw" or "Tz" or "Ts" or "Tr" or "rg" or "RG" or "g" or "G" or "k" or "K" or "gs")) return false;
            if (op.Name == "q") level++;
            if (op.Name == "Q" && --level < 0) return false;
            hasText |= op.Name is "Tj" or "TJ";
        }
        return hasText && level == 0;
    }
}
