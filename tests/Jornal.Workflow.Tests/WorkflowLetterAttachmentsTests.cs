using System.IO.Compression;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Jornal.Workflow.Core;
using Jornal.Workflow.Desktop;
using Jornal.Workflow.Infrastructure;
using PdfSharp.Pdf;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed class WorkflowLetterAttachmentsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CopiesTheAcceptedSpecAndOnlyTheCurrentProjectsMapWithoutCncFiles()
    {
        using var fixture = new ProjectFixture();
        await fixture.InitializeAsync();
        var current = await fixture.AddAsync();
        var excluded = await fixture.AddAsync();
        await ProjectFixture.WriteAsync(current);
        await ProjectFixture.WriteAsync(excluded);
        await fixture.AcceptAsync();
        var book = await fixture.Store.ReadAsync(Token);
        var saved = Assert.Single(book.Orders);
        var order = saved with
        {
            CreatedAt = saved.CreatedAt.AddDays(1),
            Items = saved.Items.Select(i => i.CurrentProjectId == excluded.Id ? i with { IsIncluded = false } : i).ToArray()
        };
        var working = ProjectFixture.ReportPath(current);
        var expected = await File.ReadAllBytesAsync(working, Token);
        await ProjectFixture.WriteAsync(current, 99999);
        var folder = Path.GetDirectoryName(working)!;
        var map = Path.Combine(folder, "Карта.pdf");
        ShopSigningTestData.WriteBlockMap(current, map, cnc: "*not saved*");
        ShopSigningTestData.WriteBlockMap(excluded, Path.Combine(folder, "Карта другого проекта.pdf"));
        using (var scan = new PdfDocument()) { scan.AddPage(); scan.Save(Path.Combine(folder, "Скан.pdf")); }

        var package = await WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], false, _ => Task.CompletedTask, Token, customer: "Вектор/Сервис");
        Assert.Null(package.Warning);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(folder)!, WorkflowLetterAttachments.FolderName,
            $"Вектор_Сервис ({saved.ReferenceNumber[..10]}) Спецификации и раскрои"), package.Path);
        Assert.Equal(expected, await File.ReadAllBytesAsync(Path.Combine(package.Path, Path.GetFileName(working)), Token));
        Assert.Equal(await File.ReadAllBytesAsync(map, Token), await File.ReadAllBytesAsync(Path.Combine(package.Path, "Карта.pdf"), Token));
        Assert.Equal(2, Directory.GetFiles(package.Path).Length);
        Assert.Null((await fixture.Store.ReadAsync(Token)).Orders.Single().ShopHandoff);
        Assert.False(WorkflowLetterAttachments.SameSources(order, saved));
    }

    [Fact]
    public async Task SameNamedSpecificationsStaySeparateAndAnOutdatedBuildCannotReplaceTheLastPackage()
    {
        using var fixture = new ProjectFixture();
        await fixture.InitializeAsync();
        var first = await fixture.AddAsync();
        var second = await fixture.AddAsync();
        await ProjectFixture.WriteAsync(first);
        await ProjectFixture.WriteAsync(second);
        await fixture.AcceptAsync();
        var book = await fixture.Store.ReadAsync(Token);
        var saved = Assert.Single(book.Orders);
        var order = saved with { Specifications = saved.Specifications.Select(spec => spec with
        {
            Current = spec.Current with { Report = spec.Current.Report! with { FileName = "Спецификация.html" } }
        }).ToArray() };
        var package = await WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], false, _ => Task.CompletedTask, Token);
        var attachments = Directory.GetFiles(package.Path, "*.html");
        Assert.Equal(2, attachments.Length);
        Assert.Contains(attachments, path => Path.GetFileName(path) == "Спецификация.html");
        foreach (var project in new[] { first, second })
            Assert.Contains(attachments, path => File.ReadAllText(path) == ProjectFixture.Html(project));

        await Assert.ThrowsAsync<WorkflowConflictException>(() =>
            WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], true, _ => throw new WorkflowConflictException(), Token));
        Assert.Equal(attachments.Order(), Directory.GetFiles(package.Path, "*.html").Order());
        Assert.Empty(Directory.GetFiles(package.Path, "*.zip"));
    }

    [Theory]
    [InlineData("Вложения для письма.zip")]
    [InlineData("Спецификации и раскрои.zip")]
    public async Task RenamesAnExistingZipAndKeepsItsContents(string oldName)
    {
        using var fixture = new ProjectFixture();
        await fixture.InitializeAsync();
        var project = await fixture.AddAsync();
        await ProjectFixture.WriteAsync(project);
        await fixture.AcceptAsync();
        var book = await fixture.Store.ReadAsync(Token);
        var order = Assert.Single(book.Orders);
        Task<WorkflowLetterAttachments.Package> Build(string customer, Func<CancellationToken, Task>? validate = null) =>
            WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], true, validate ?? (_ => Task.CompletedTask), Token, customer: customer);
        var initial = await Build("Вектор");
        var expected = await File.ReadAllBytesAsync(initial.Path, Token);
        var folder = Path.GetDirectoryName(initial.Path)!;
        var oldArchive = Path.Combine(folder, oldName);
        File.Move(initial.Path, oldArchive);
        var marker = Path.Combine(folder, ".workflow-attachments.json");
        var receipt = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(marker, Token))!;
        var archiveReceipt = receipt["Archive"]!.AsObject();
        archiveReceipt["RelativePath"] = oldName;
        archiveReceipt.Remove("LastWriteUtc");
        archiveReceipt["Sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expected));
        File.Delete(marker);
        await File.WriteAllTextAsync(marker, receipt.ToJsonString(), Token);
        File.Delete(Assert.Single(order.Specifications).Current.Report!.ArchivePath);
        await ProjectFixture.WriteAsync(project, 40000);

        var updated = await Build("Вектор");
        Assert.Equal(initial.Path, updated.Path);
        Assert.Equal(expected, await File.ReadAllBytesAsync(updated.Path, Token));
        Assert.False(File.Exists(oldArchive));
        var state = Path.Combine(Path.GetDirectoryName(folder)!, ".workflow-letter");
        var previous = Directory.CreateDirectory(Path.Combine(state, "previous")).FullName;
        Directory.CreateDirectory(Path.Combine(state, "rename-previous"));
        await File.WriteAllTextAsync(Path.Combine(previous, "Примечание.txt"), "Сохранить", Token);
        await Assert.ThrowsAsync<WorkflowConflictException>(() => Build("Вектор Сервис", _ => throw new WorkflowConflictException()));
        Assert.Equal(expected, await File.ReadAllBytesAsync(updated.Path, Token));
        var renamed = await Build("Вектор Сервис");
        Assert.Equal(Path.Combine(folder, $"Вектор Сервис ({order.ReferenceNumber[..10]}) Спецификации и раскрои.zip"), renamed.Path);
        Assert.Equal(expected, await File.ReadAllBytesAsync(renamed.Path, Token));
        Assert.False(File.Exists(updated.Path));
        var kept = Assert.Single(Directory.GetFiles(state, "Примечание.txt", SearchOption.AllDirectories));
        Assert.Equal("Сохранить", await File.ReadAllTextAsync(kept, Token));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RebuildsAManuallyChangedZipFromTheAcceptedSpecification(bool changeLength, bool legacyReceipt)
    {
        using var fixture = new ProjectFixture();
        await fixture.InitializeAsync();
        var project = await fixture.AddAsync();
        await ProjectFixture.WriteAsync(project);
        await fixture.AcceptAsync();
        var book = await fixture.Store.ReadAsync(Token);
        var order = Assert.Single(book.Orders);
        var report = Assert.Single(order.Specifications).Current.Report!;
        Task<WorkflowLetterAttachments.Package> Build() =>
            WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], true, _ => Task.CompletedTask, Token);
        var original = await Build();
        if (legacyReceipt)
        {
            var marker = Path.Combine(Path.GetDirectoryName(original.Path)!, ".workflow-attachments.json");
            var receipt = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(marker, Token))!;
            var archiveReceipt = receipt["Archive"]!.AsObject();
            Assert.True(archiveReceipt.Remove("LastWriteUtc"));
            var bytes = await File.ReadAllBytesAsync(original.Path, Token);
            archiveReceipt["Sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            File.Delete(marker);
            await File.WriteAllTextAsync(marker, receipt.ToJsonString(), Token);
        }
        var stamp = File.GetLastWriteTimeUtc(original.Path);
        var length = changeLength ? 1 : (int)new FileInfo(original.Path).Length;
        await File.WriteAllBytesAsync(original.Path, new byte[length], Token);
        File.SetLastWriteTimeUtc(original.Path, changeLength ? stamp : stamp.AddMinutes(1));

        var rebuilt = await Build();
        Assert.Equal(original.Path, rebuilt.Path);
        using var archive = ZipFile.OpenRead(rebuilt.Path);
        var entry = Assert.Single(archive.Entries);
        Assert.Equal(report.FileName, entry.FullName);
        await using var specification = entry.Open();
        Assert.Equal(report.Sha256, Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(specification, Token)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoversZipWhenAnInterruptedRenameHasAlreadyMovedItToStaging(bool moved)
    {
        using var fixture = new ProjectFixture();
        await fixture.InitializeAsync();
        var project = await fixture.AddAsync();
        await ProjectFixture.WriteAsync(project);
        await fixture.AcceptAsync();
        var book = await fixture.Store.ReadAsync(Token);
        var order = Assert.Single(book.Orders);
        Task<WorkflowLetterAttachments.Package> Build(string customer) =>
            WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], true, _ => Task.CompletedTask, Token, customer: customer);
        var original = await Build("Вектор");
        var originalBytes = await File.ReadAllBytesAsync(original.Path, Token);
        var container = Path.GetDirectoryName(original.Path)!;
        var state = Path.Combine(Path.GetDirectoryName(container)!, ".workflow-letter");
        var previous = Path.Combine(state, "previous");
        var staged = Directory.CreateDirectory(Path.Combine(state, "rename")).FullName;
        const string marker = ".workflow-attachments.json";
        var receipt = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(container, marker), Token))!;
        var newName = $"Сервис ({order.ReferenceNumber[..10]}) Спецификации и раскрои.zip";
        receipt["Archive"]!["RelativePath"] = newName;
        await File.WriteAllTextAsync(Path.Combine(staged, marker), receipt.ToJsonString(), Token);
        Directory.Move(container, previous);
        if (moved) File.Move(Path.Combine(previous, Path.GetFileName(original.Path)), Path.Combine(staged, newName));
        File.Delete(Assert.Single(order.Specifications).Current.Report!.ArchivePath);
        await ProjectFixture.WriteAsync(project, 40000);

        var recovered = await Build("Сервис");
        Assert.Equal(Path.Combine(container, newName), recovered.Path);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(recovered.Path, Token));
        Assert.False(Directory.Exists(staged));
    }

    [Fact]
    public async Task MigratesTheOldFlatFolderUsingItsVerifiedFiles()
    {
        using var fixture = new ProjectFixture();
        await fixture.InitializeAsync();
        var project = await fixture.AddAsync();
        await ProjectFixture.WriteAsync(project);
        await fixture.AcceptAsync();
        var book = await fixture.Store.ReadAsync(Token);
        var order = Assert.Single(book.Orders);
        var report = Assert.Single(order.Specifications).Current.Report!;
        Task<WorkflowLetterAttachments.Package> Build() =>
            WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], false, _ => Task.CompletedTask, Token, customer: "Вектор");
        var initial = await Build();
        var folder = Path.GetDirectoryName(initial.Path)!;
        var oldFile = Path.Combine(folder, report.FileName);
        File.Move(Path.Combine(initial.Path, report.FileName), oldFile);
        Directory.Delete(initial.Path);
        var marker = Path.Combine(folder, ".workflow-attachments.json");
        var receipt = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(marker, Token))!.AsObject();
        Assert.True(receipt.Remove("Folder"));
        File.Delete(marker);
        await File.WriteAllTextAsync(marker, receipt.ToJsonString(), Token);
        File.Delete(report.ArchivePath);
        await ProjectFixture.WriteAsync(project, 40000);

        var restored = await Build();
        Assert.Equal(initial.Path, restored.Path);
        Assert.Equal(ProjectFixture.Html(project), await File.ReadAllTextAsync(Path.Combine(restored.Path, report.FileName), Token));
        Assert.False(File.Exists(oldFile));
    }

    [Fact]
    public async Task RebuildsDeletedZipWithOrWithoutItsFolder()
    {
        using var fixture = new ProjectFixture();
        await fixture.InitializeAsync();
        var project = await fixture.AddAsync();
        await ProjectFixture.WriteAsync(project);
        await fixture.AcceptAsync();
        var book = await fixture.Store.ReadAsync(Token);
        var original = Assert.Single(book.Orders);
        Task<WorkflowLetterAttachments.Package> Build(WorkflowOrder order) =>
            WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], true, _ => Task.CompletedTask, Token);
        var initial = await Build(original);
        var folder = Path.GetDirectoryName(initial.Path)!;
        await ProjectFixture.WriteAsync(project, 40000);
        await fixture.AcceptAsync();
        var latest = Assert.Single((await fixture.Store.ReadAsync(Token)).Orders);
        var report = Assert.Single(latest.Specifications).Current.Report!;
        Assert.NotEqual(Assert.Single(original.Specifications).Current.Report!.Sha256, report.Sha256);

        File.Delete(initial.Path);
        await CheckArchive();
        Directory.Delete(folder, recursive: true);
        await CheckArchive();
        Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
        await CheckArchive();

        async Task CheckArchive()
        {
            var rebuilt = await Build(latest);
            Assert.Equal(initial.Path, rebuilt.Path);
            using var archive = ZipFile.OpenRead(rebuilt.Path);
            var file = Assert.Single(archive.Entries);
            Assert.Equal(report.FileName, file.FullName);
            await using var entry = file.Open();
            Assert.Equal(report.Sha256, Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(entry, Token)));
        }
    }

    [Fact]
    public async Task UsesMatchingWorkingCopyAndProtectsTheExistingPackageOnFailure()
    {
        using var fixture = new ProjectFixture();
        await fixture.InitializeAsync();
        var project = await fixture.AddAsync();
        await ProjectFixture.WriteAsync(project);
        await fixture.AcceptAsync();
        var book = await fixture.Store.ReadAsync(Token);
        var order = Assert.Single(book.Orders);
        var spec = Assert.Single(order.Specifications).Current.Report!;
        File.Delete(spec.ArchivePath);
        var zip = await WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], true, _ => Task.CompletedTask, Token);
        using (var archive = ZipFile.OpenRead(zip.Path))
        {
            var file = Assert.Single(archive.Entries);
            Assert.Equal(spec.FileName, file.FullName);
            await using var entry = file.Open();
            Assert.Equal(spec.Sha256, Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(entry, Token)));
        }
        var path = Path.GetDirectoryName(zip.Path)!;
        var previous = Path.Combine(Path.GetDirectoryName(path)!, ".workflow-letter", "previous");
        Directory.Move(path, previous);
        Assert.Equal(zip.Path, (await WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], true, _ => Task.CompletedTask, Token)).Path);
        Assert.False(Directory.Exists(previous));

        await ProjectFixture.WriteAsync(project, 40000);
        var error = await Assert.ThrowsAsync<WorkflowValidationException>(() =>
            WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], false, _ => Task.CompletedTask, Token));
        Assert.Contains(spec.FileName, error.Message);
        Assert.True(File.Exists(zip.Path));
        var manual = Path.Combine(path, "Примечание.txt");
        await File.WriteAllTextAsync(manual, "Сохранить", Token);
        await Assert.ThrowsAsync<WorkflowValidationException>(() =>
            WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], true, _ => Task.CompletedTask, Token));
        File.Delete(zip.Path);
        await Assert.ThrowsAsync<WorkflowValidationException>(() =>
            WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], true, _ => Task.CompletedTask, Token));
        Assert.Equal("Сохранить", await File.ReadAllTextAsync(manual, Token));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task LeftoverBackupDoesNotBlockOpeningOrRebuilding(bool publishedFolderMissing, bool zip)
    {
        using var fixture = new ProjectFixture();
        await fixture.InitializeAsync();
        var project = await fixture.AddAsync();
        await ProjectFixture.WriteAsync(project);
        await fixture.AcceptAsync();
        var book = await fixture.Store.ReadAsync(Token);
        var order = Assert.Single(book.Orders);
        var report = Assert.Single(order.Specifications).Current.Report!;
        Task<WorkflowLetterAttachments.Package> Build(bool archive) =>
            WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], archive, _ => Task.CompletedTask, Token);
        var folder = (await Build(false)).Path;
        var container = Path.GetDirectoryName(folder)!;
        var state = Path.Combine(Path.GetDirectoryName(container)!, ".workflow-letter");
        var previous = Path.Combine(state, "previous");
        if (publishedFolderMissing)
        {
            Directory.Move(container, previous);
            File.Delete(Path.Combine(previous, Path.GetFileName(folder), report.FileName));
        }
        else
        {
            Directory.CreateDirectory(previous);
            File.Copy(Path.Combine(container, ".workflow-attachments.json"), Path.Combine(previous, ".workflow-attachments.json"));
        }
        const string extraFile = "Примечание.txt";
        await File.WriteAllTextAsync(Path.Combine(previous, extraFile), "Сохранить", Token);
        if (!publishedFolderMissing && !zip)
        {
            File.Delete(report.ArchivePath);
            await ProjectFixture.WriteAsync(project, 40000);
        }

        var ready = await Build(zip);
        Assert.Null(ready.Warning);
        if (zip)
        {
            using var archive = ZipFile.OpenRead(ready.Path);
            Assert.Equal(report.FileName, Assert.Single(archive.Entries).FullName);
        }
        else
        {
            Assert.Equal(folder, ready.Path);
            Assert.Equal(ProjectFixture.Html(project), await File.ReadAllTextAsync(Path.Combine(folder, report.FileName), Token));
        }
        var kept = Assert.Single(Directory.GetFiles(state, extraFile, SearchOption.AllDirectories));
        Assert.Equal("Сохранить", await File.ReadAllTextAsync(kept, Token));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CalculationPreparesAttachmentsAndTheResultButtonRevealsTheSavedFormat(bool zip)
    {
        using var fixture = new ProjectFixture();
        await fixture.InitializeAsync();
        var project = await fixture.AddAsync();
        await ProjectFixture.WriteAsync(project);
        using (var settings = fixture.Model.CreateGeneralSettings())
        {
            Assert.False(settings.ZipLetterAttachments);
            if (zip)
            {
                settings.ZipLetterAttachments = true;
                await settings.SaveCommand.ExecuteAsync(null);
                Assert.Null(settings.Error);
            }
        }
        var preferences = new WorkflowPreferencesStore(Path.Combine(fixture.DirectoryPath, "preferences.json"));
        Assert.Equal(zip, preferences.Load().ZipLetterAttachments);
        var window = new RecordingWindow(preferences) { DataContext = fixture.Model };
        try
        {
            window.Show();
            await Until(() => fixture.Model.CanCalculateOrder);
            window.FindControl<Button>("RefreshWorkflowReports")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var directory = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(project.NativePath!)!)!, WorkflowLetterAttachments.FolderName);
            await Until(() => Directory.Exists(directory) && fixture.Model.CanOpenLetterAttachments);
            Assert.Equal(0, fixture.Model.OrderTabIndex);
            fixture.Model.OpenResultCommand.Execute(null);
            var button = window.FindControl<Button>("OpenWorkflowLetterAttachments")!;
            Assert.True(button.IsEnabled);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => window.Revealed is not null);
            var book = await fixture.Store.ReadAsync(Token);
            var order = Assert.Single(book.Orders);
            var customer = book.Customers.Single(c => c.Id == order.CustomerId).Name;
            var title = $"{customer} ({order.ReferenceNumber[..10]}) Спецификации и раскрои";
            Assert.Equal(Path.Combine(directory, zip ? title + ".zip" : title), window.Revealed);
        }
        finally { WorkflowTestWindows.Close(window); }
    }

    private sealed class RecordingWindow(WorkflowPreferencesStore preferences) : WorkflowWindow(preferences)
    {
        public string? Revealed { get; private set; }
        protected override Task<bool> RevealLetterAttachmentsAsync(string path) { Revealed = path; return Task.FromResult(true); }
    }

    private static async Task Until(Func<bool> ready)
    {
        for (var attempt = 0; attempt < 400 && !ready(); attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, Token);
        }
        Assert.True(ready());
    }
}
