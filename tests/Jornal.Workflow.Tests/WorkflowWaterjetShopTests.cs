using Avalonia.Headless.XUnit;
using Jornal.Parsing.Documents;
using Jornal.Workflow.Core;
using Jornal.Workflow.Desktop;
using Jornal.Workflow.Infrastructure;
using PdfSharp.Drawing;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed class WorkflowWaterjetShopTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset At = new(2026, 10, 27, 10, 0, 0, TimeSpan.FromHours(3));
    private static readonly CuttingProject Project = new(Guid.NewGuid(), Guid.NewGuid(), 1, WorkflowMachine.Defaults().Single(m => m.Name == "ГАР").Id,
        6, "job", Path.Combine(Path.GetTempPath(), "job.dig"), "waterjet-awjc/v1", At);
    private static ShopFile Up(string name = "sheet.NC") => new(name, name, 10, "up-" + name, ShopFileKind.Program, false, "manual");
    private static ShopFile Map(string name = "map.pdf", string? hash = null) => new(name, name, 10, hash ?? "map-" + name, ShopFileKind.Map, false, "manual");
    private static PdfPage Page(params (string Label, string Value)[] rows)
    {
        var words = new List<PdfWord>(); var y = 760;
        foreach (var (label, value) in rows)
        {
            words.Add(new(label, 25, y, 100, y + 9));
            if (value.Length > 0) words.Add(new(value, 125, y, 390, y + 9));
            y -= 20;
        }
        return new(1, 612, 792, words);
    }
    private static SourceDocument Pp(string program = "sheet.NC", string drawing = "job.dig", params PdfPage[] extra) => new(DocumentKind.Pdf, null, [],
        [Page(("Files", ""), ("CNC file", program), ("Drawing", drawing), ("Sheet size", "1000 x 2000 mm"), ("Tool setup", "")), ..extra]);
    private static SourceDocument Ce(string drawing = "job.dig", bool russian = false) => new(DocumentKind.Pdf, null, [],
        [Page((russian ? "Имя файла" : "Drawing file", drawing), (russian ? "Длинна реза" : "Cutting length", "1000 mm"),
            (russian ? "Толщина" : "Thickness", "6 mm"))]);
    private static ShopFile[] Select(ShopFile[] files, params (ShopFile File, SourceDocument Document)[] maps) => WorkflowWaterjetShopMaps.Select(Project, files,
        maps.Select(pair => WorkflowWaterjetShopMaps.Analyze(pair.File, pair.Document, Token)).ToArray());

    [Fact]
    public void PostprocessorLinksFullNamesAndIgnoresContinuationPagesAndAuthorColumn()
    {
        var up = Up("a long name 123.NC"); var map = Map("arbitrary.pdf");
        var page = Page(("Files", ""), ("CNC file", "a long name 123.NC"), ("Drawing", "job.dig"), ("Sheet size", "1000 x 2000"), ("Tool setup", ""));
        page = page with { Words = [..page.Words, new("author", 500, 740, 550, 749)] };
        var document = new SourceDocument(DocumentKind.Pdf, null, [], [page, Page(("Quantity", "2"), ("Quality", "Medium"))]);
        var evidence = WorkflowWaterjetShopMaps.Analyze(map, document, Token);
        Assert.Equal(WorkflowWaterjetShopMaps.Kind.Postprocessor, evidence.Type); Assert.Equal([up.Name], evidence.Programs); Assert.False(evidence.InvalidFields);
        Assert.All(Select([up, map], (map, document)), f => Assert.True(f.Suggested));
    }

    [Fact]
    public void LetterMapRecognitionRequiresTheDrawingWithoutRequiringACncName()
    {
        var map = Map();
        Assert.True(WorkflowWaterjetShopMaps.Analyze(map, Pp(program: ""), Token).InvalidFields);
        var evidence = WorkflowWaterjetShopMaps.Analyze(map, Pp(program: ""), Token, forShop: false);
        Assert.False(evidence.InvalidFields);
        Assert.Equal(WorkflowWaterjetShopMaps.Kind.Postprocessor, evidence.Type);
        Assert.Equal(["job.dig"], evidence.Drawings);
        Assert.True(WorkflowWaterjetShopMaps.Analyze(map, Pp(drawing: ""), Token, forShop: false).InvalidFields);
    }

    [Fact]
    public void RenamedExternalPairCanResolveStaleMissingCncReference()
    {
        var up = Up("List_3_8mm AMg3.NC"); var map = Map("List_3_8mm  AMg3.pdf");
        Assert.All(Select([up, map], (map, Pp("old internal name.NC"))), f => Assert.True(f.Suggested));
        var mismatched = Select([Up("unknown.NC"), map], (map, Pp("old internal name.NC")));
        Assert.All(mismatched, f => Assert.False(f.Suggested));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void MetadataBelowLayoutPictureIsReadInLowerHalfOfPage(bool calculation)
    {
        var map = Map(calculation ? "sheet_ce.pdf" : "any.pdf"); var document = calculation ? Ce() : Pp();
        document = document with { Pages = document.Pages.Select(p => p with
            { Words = p.Words.Select(w => w with { Bottom = w.Bottom - 420, Top = w.Top - 420 }).ToArray() }).ToArray() };
        var files = Select([Up(), map], (map, document));
        if (calculation)
            Assert.True(files.Single(f => f.Kind == ShopFileKind.Map).Ignored);
        else
            Assert.All(files, f => Assert.True(f.Suggested));
    }

    [Fact]
    public void ExistingHeaderTargetAndDifferentNameTargetRequireReview()
    {
        var original = Up("original.NC"); var newer = Up("new.NC"); var map = Map("new_pp.pdf");
        var files = Select([original, newer, map], (map, Pp("original.NC")));
        Assert.All(files, f => Assert.False(f.Suggested)); Assert.True(new ShopProjectFiles(Project, "target", files, null, null).NeedsReview);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void CeLayoutRemainsASpecificationEvenIfItMatchesTheProjectAndProgram(bool russian)
    {
        var up = Up("job.NC"); var map = Map("job_ce.pdf");
        var files = Select([up, map], (map, Ce(russian: russian))); Assert.All(files, f => Assert.False(f.Suggested));
        Assert.True(files.Single(f => f.Kind == ShopFileKind.Map).Ignored);
        Assert.All(Select([Up("renamed-without-link.NC"), map], (map, Ce(russian: russian))), f => Assert.False(f.Suggested));
    }

    [Fact]
    public async Task UnrelatedScanDoesNotHideMissingPostprocessorMap()
    {
        using var f = new MapSigningFixture("ГАР");
        File.WriteAllText(Path.Combine(f.Root, "Лист.NC"), "УП");
        MapSigningFixture.CreateScan(Path.Combine(f.Root, "Чертёж.pdf"));
        using (var pdf = new PdfSharp.Pdf.PdfDocument())
        {
            using (var graphics = XGraphics.FromPdfPage(pdf.AddPage()))
            {
                var font = WorkflowPdfFont.Create(10);
                graphics.DrawString("Drawing file: " + Path.GetFileName(f.Project.NativePath), font, XBrushes.Black, new XPoint(50, 50));
                graphics.DrawString("Cutting length: 1000 mm", font, XBrushes.Black, new XPoint(50, 70));
                graphics.DrawString("Thickness: 4 mm", font, XBrushes.Black, new XPoint(50, 90));
            }
            pdf.Save(Path.Combine(f.Root, "Расчёт_ce.pdf"));
        }

        var plan = Assert.Single(await WorkflowShopDiscovery.DiscoverAsync(f.Root + "-shop", f.Order, f.Book, Token));
        Assert.Contains("PDF-карту постпроцессора", plan.Problem);
        Assert.DoesNotContain(plan.Files, file => file.Suggested);
    }

    [Fact]
    public void CompletePpSetMakesSameProjectCalculationReportOptionalEvenWithDifferentFileName()
    {
        var up = Up(); var pp = Map("for-shop.pdf"); var ce = Map("calculation.pdf");
        var files = Select([up, pp, ce], (pp, Pp()), (ce, Ce()));
        Assert.True(files.Single(f => f.Name == ce.Name).Ignored); Assert.False(files.Single(f => f.Name == ce.Name).Suggested);
        Assert.False(new ShopProjectFiles(Project, "target", files, null, null).NeedsReview);
        Assert.All(files.Where(f => f.Name != ce.Name), f => Assert.True(f.Suggested));
    }

    [Fact]
    public void UnmappedProgramOrDifferentMapVersionsStillRequireReview()
    {
        var up = Up(); var extra = Up("new.NC"); var a = Map("a.pdf"); var b = Map("b.pdf");
        var extraFiles = Select([up, extra, a], (a, Pp()));
        Assert.False(extraFiles.Single(f => f.Name == extra.Name).Suggested); Assert.True(new ShopProjectFiles(Project, "target", extraFiles, null, null).NeedsReview);
        Assert.All(Select([up, a, b], (a, Pp()), (b, Pp())), f => Assert.False(f.Suggested));
        b = b with { Sha256 = a.Sha256 };
        Assert.All(Select([up, a, b], (a, Pp()), (b, Pp())), f => Assert.True(f.Suggested));
    }

    [Fact]
    public void DifferentProjectIsExcludedButMixedOrIncompleteHeadersAreNotGuessed()
    {
        var up = Up(); var map = Map();
        Assert.All(Select([up, map], (map, Pp(drawing: "other.dig"))), f => Assert.True(f.Ignored));
        var mixed = Pp(extra: [Page(("Files", ""), ("CNC file", up.Name), ("Drawing", "other.dig"), ("Sheet size", "1 x 2"), ("Tool setup", ""))]);
        Assert.All(Select([up, map], (map, mixed)), f => Assert.False(f.Suggested || f.Ignored));
        var missing = Pp(program: ""); Assert.All(Select([up, map], (map, missing)), f => Assert.False(f.Suggested));
    }

    [Fact]
    public void ScannedPdfIsExcludedEvenIfItsNameMatchesTheProject()
    {
        var a = Up("a.NC"); var b = Up("b.NC"); var map = Map();
        var document = Pp("a.NC", extra: [Page(("Files", ""), ("CNC file", "b.NC"), ("Drawing", "job.dig"), ("Sheet size", "1 x 2"), ("Tool setup", ""))]);
        Assert.All(Select([a, b, map], (map, document)), f => Assert.True(f.Suggested));
        var scan = Map("scan.pdf"); var files = Select([a, map, scan], (map, Pp("a.NC")), (scan, new(DocumentKind.Pdf, null, [], [Page()])));
        Assert.False(new ShopProjectFiles(Project, "target", files, null, null).NeedsReview);
        Assert.True(files.Single(f => f.Name == scan.Name).Ignored);
        var namedScan = Map("job_pp.pdf");
        var named = Select([a, map, namedScan], (map, Pp("a.NC")), (namedScan, new(DocumentKind.Pdf, null, [], [Page()])));
        Assert.False(new ShopProjectFiles(Project, "target", named, null, null).NeedsReview);
        Assert.True(Assert.Single(named, f => f.Name == namedScan.Name).Ignored);
    }

    [Fact]
    public void TechnicalDrawingIsNotAnAwjcMapAndFieldLabelsInsideFileNamesAreNotReadAgain()
    {
        var document = new SourceDocument(DocumentKind.Pdf, null, [], [Page(("Масштаб", "1:1"), ("Разраб.", "name"), ("Пров.", "name"), ("Лист", "1"))]);
        Assert.Equal(WorkflowWaterjetShopMaps.Kind.Unrelated, WorkflowWaterjetShopMaps.Analyze(Map(), document, Token).Type);
        var evidence = WorkflowWaterjetShopMaps.Analyze(Map(), Pp(drawing: "New Drawing file job.dig"), Token);
        Assert.Equal(["New Drawing file job.dig"], evidence.Drawings);
    }

    [AvaloniaTheory]
    [InlineData("мм")]
    [InlineData("mm")]
    public async Task PublicDiscoverySignsRealPdfBeforeOneClickCopyAndKeepsOriginalBackup(string units)
    {
        using var f = new ShopFixture("ГАР", true); File.Delete(f.Project.NativePath!); File.Delete(Path.Combine(f.Source, "Лист.nc")); File.Delete(Path.Combine(f.Source, "Карта.pdf"));
        var name = $"6 {units} 2026-10-26-101507--AWJC";
        var native = Path.Combine(f.Source, name + ".dig"); await File.WriteAllTextAsync(native, "synthetic working project", Token);
        var project = f.Project with { Name = name, NativePath = native }; var order = f.Order with { Projects = [project] }; var book = f.Book with { Orders = [order] };
        await File.WriteAllTextAsync(Path.Combine(f.Source, "renamed-sheet.NC"), "mock comments only", Token);
        var pdf = Path.Combine(f.Source, "renamed-sheet_pp.pdf");
        using var maps = new MapSigningFixture("ГАР");
        File.Copy(WaterjetMapFixture.Create(maps, native: Path.GetFileName(native), cnc: "stale.NC"), pdf);
        var original = await File.ReadAllBytesAsync(pdf, Token);
        var before = await ShopFileSystem.TreeAsync(f.Source, Token); string? copied = null;
        var model = new WorkflowShopTransferViewModel(f.ShopRoot, "test-db", order, book, _ => Task.CompletedTask, text => { copied = text; return Task.CompletedTask; });
        await model.RefreshAsync(); Assert.Null(model.Error); Assert.True(model.CanStartAutomatically);
        await model.CopyAsync(); Assert.Null(model.Error); Assert.True(model.AllPrepared); Assert.True(model.TextCopied); Assert.Contains("ГАР", copied);
        Assert.StartsWith(name + " ", Path.GetFileName(model.Projects[0].Destination));
        Assert.True(File.Exists(Path.Combine(model.Projects[0].Destination, "renamed-sheet.NC")));
        var after = await ShopFileSystem.TreeAsync(f.Source, Token);
        foreach (var file in before.Files.Where(file => file.RelativePath != Path.GetFileName(pdf)))
            Assert.Contains(file, after.Files);
        var backup = Assert.Single(Directory.EnumerateFiles(Path.Combine(f.Source, WorkflowMapSigning.BackupFolder), "*.pdf", SearchOption.AllDirectories));
        Assert.Equal(original, await File.ReadAllBytesAsync(backup, Token));
        using var signed = UglyToad.PdfPig.PdfDocument.Open(Path.Combine(model.Projects[0].Destination, Path.GetFileName(pdf)));
        Assert.Contains("БЛЦБ-009337", signed.GetPage(1).Text);
    }
}
