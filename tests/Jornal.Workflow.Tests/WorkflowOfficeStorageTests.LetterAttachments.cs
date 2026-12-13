using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Jornal.Workflow.Core;
using Jornal.Workflow.Desktop;
using Jornal.Workflow.Infrastructure;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed partial class WorkflowOfficeStorageTests
{
    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RemoteLetterUsesAWorkingCopyWithoutSendingThePackageOrManagerMaps(bool zip, bool legacyCopy)
    {
        var token = TestContext.Current.CancellationToken;
        using var office = new MapSigningFixture("HansLaser");
        using var files = new WorkingFiles();
        var nativeName = Path.GetFileName(office.Project.NativePath!);
        var officeFolder = legacyCopy ? $@"\\server\Projects\{office.Project.Name}" :
            $@"\\server\Projects\2026\10\29\2026-10-29-121314 ЗПТО\{office.Project.Name}";
        var project = office.Project with { NativePath = officeFolder + "\\" + nativeName };
        var specification = Assert.Single(office.Order.Specifications);
        const string reportName = "Спецификация.pdf";
        const string reportContents = "Принятая спецификация";
        var reportBytes = Encoding.UTF8.GetBytes(reportContents);
        var report = new AcceptedReport(Guid.NewGuid(), Convert.ToHexString(SHA256.HashData(reportBytes)), reportBytes.Length,
            reportName, officeFolder + @"\.workflow-reports\archive\" + reportName,
            new("1029-121314", "29.10.2026", "Ст3", "Базовая", "4", "Лист", "1", "10", "2", "12", "00:01"));
        var order = office.Order with
        {
            ReferenceNumber = "2026-10-29-121314",
            Projects = [project],
            Specifications = [specification with { Current = specification.Current with { Report = report, SourcePath = officeFolder + "\\" + reportName } }]
        };
        var book = office.Book with
        {
            Orders = [order],
            Employees = [office.Book.Employees.Single() with { IsTechnologist = true }]
        };
        files.Office[nativeName] = "DSP from office";
        files.Office[reportName] = reportContents;
        files.Office["Лист-1.DOC"] = "First sheet";
        files.Office["Лист-2.DOC"] = "Second sheet";
        files.Office["Чертёж.dxf"] = "Unrelated drawing";
        files.Office["Лист-1.GNC"] = "CNC program";
        files.RejectFullManifest = true;
        var oldBundleName = project.Name + "-Блок-Карта.doc";
        files.Office[oldBundleName] = "Previous office bundle";
        var database = new MemoryMdb { Book = book };
        files.ReadDatabase = request =>
        {
            Assert.Contains(request.Operation, new[] { WorkflowAccessOperation.Inspect, WorkflowAccessOperation.Read,
                WorkflowAccessOperation.ReadOrders, WorkflowAccessOperation.ReadRevision });
            return database.SendAsync(request with { DatabaseId = database.Id }, token).GetAwaiter().GetResult()
                with { DatabaseId = files.Client.Settings.DatabaseId };
        };
        var preferences = new WorkflowPreferencesStore(Path.Combine(files.DirectoryPath, "preferences.json"));
        var settings = new WorkflowPreferences
        {
            UseOfficeStorage = true, OfficeStorage = files.Client.Settings, EmployeeId = order.TechnologistId,
            ZipLetterAttachments = zip, ManagerMapsAsPdf = zip
        };
        preferences.Save(settings);
        var word = new ShopWordEditor();
        var model = new WorkflowViewModel(files.Client.CreateStore(), new(new WorkflowAppUpdater()), preferences: preferences,
            initialPreferences: settings, remoteTransport: files.Client, wordMapEditor: word);
        var window = new RemoteLetterWindow(preferences, settings) { DataContext = model };
        try
        {
            window.Show();
            await WaitUntil(() => !model.IsBusy);
            Assert.Null(model.Error);
            model.SelectedOrder = Assert.Single(model.Orders);
            model.OpenOrderCommand.Execute(null);
            await WaitUntil(() => model.CanOpenResult);
            model.OpenResultCommand.Execute(null);
            var button = window.FindControl<Button>("OpenWorkflowLetterAttachments")!;
            await WaitUntil(() => button.IsEffectivelyVisible && button.IsEnabled);
            Assert.Null(files.Client.DownloadedCalculationFolder(project.Id));

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntil(() => window.Revealed is not null);
            var package = window.Revealed!;
            var copy = Assert.IsType<string>(files.Client.DownloadedCalculationFolder(project.Id));
            var attachments = legacyCopy
                ? Path.Combine(files.DirectoryPath, ".office-letters", files.Client.Settings.DatabaseId.ToString("N"), order.Id.ToString("N"))
                : Path.GetDirectoryName(copy)!;
            var customer = book.Customers.Single(c => c.Id == order.CustomerId).Name;
            var title = $"{customer} (2026-10-29) Спецификации и раскрои";
            Assert.Equal(Path.Combine(attachments, WorkflowLetterAttachments.FolderName, zip ? title + ".zip" : title), package);
            var bundleName = zip ? project.Name + "-Блок-Карта.pdf" : oldBundleName;
            if (zip)
            {
                using var archive = ZipFile.OpenRead(package);
                Assert.Equal(new[] { bundleName, reportName }.Order(), archive.Entries.Select(e => e.FullName).Order());
                using var reader = new StreamReader(archive.GetEntry(bundleName)!.Open());
                Assert.Contains("Second sheet", await reader.ReadToEndAsync(token));
            }
            else
            {
                Assert.Equal(reportContents, await File.ReadAllTextAsync(Path.Combine(package, reportName), token));
                Assert.Contains("First sheet", await File.ReadAllTextAsync(Path.Combine(package, bundleName), token));
            }
            Assert.Equal("Previous office bundle", files.Office[oldBundleName]);
            Assert.False(File.Exists(Path.Combine(copy, oldBundleName)));
            Assert.Equal(new[] { nativeName, reportName, "Лист-1.DOC", "Лист-2.DOC" }.Order(), files.Downloads.Order());
            Assert.False(Directory.Exists(Path.Combine(copy, WorkflowLetterAttachments.FolderName)));
            Assert.False(await files.Client.HasPendingFilesAsync(project.Id, null, project.NativePath, token));
            Assert.Empty(files.Uploads);
            Assert.Equal(1, word.BundleCalls);
            Assert.Equal(0, word.Calls);

            files.Downloads.Clear();
            Assert.Equal(package, await model.OpenLetterAttachmentsAsync(token));
            Assert.Empty(files.Downloads);
            Assert.Equal(1, word.BundleCalls);

            const string changedCard = "Лист-2.DOC";
            files.Office[changedCard] = "Updated office sheet";
            Assert.Equal(package, await model.OpenLetterAttachmentsAsync(token));
            Assert.Equal(changedCard, Assert.Single(files.Downloads));
            Assert.Equal(2, word.BundleCalls);
            Assert.Contains("Updated office sheet", await ReadBundleAsync());

            files.Downloads.Clear();
            await File.WriteAllTextAsync(Path.Combine(copy, changedCard), "Edited home sheet", token);
            Assert.Equal(package, await model.OpenLetterAttachmentsAsync(token));
            Assert.Empty(files.Downloads);
            Assert.DoesNotContain("изменили и дома, и в офисе", model.ResultStatus);

            files.Office[changedCard] = "Another office edit";
            model.SetResultFeedback("Результат сформирован", transient: true);
            Assert.Equal(package, await model.OpenLetterAttachmentsAsync(token));
            Assert.Empty(files.Downloads);
            Assert.Empty(files.Uploads);
            Assert.Equal("Edited home sheet", await File.ReadAllTextAsync(Path.Combine(copy, changedCard), token));
            Assert.Equal("Another office edit", files.Office[changedCard]);
            Assert.Contains("Edited home sheet", await ReadBundleAsync());
            Assert.Contains(changedCard, model.ResultStatus);
            Assert.Contains("изменили и дома, и в офисе", model.ResultStatus);
            Assert.Contains(changedCard, window.FindControl<TextBlock>("WorkflowResultStatus")!.Text);

            const string renamedCard = "Новый лист.DOC";
            await File.WriteAllTextAsync(Path.Combine(copy, changedCard), "Updated office sheet", token);
            Assert.True(files.Office.Remove(changedCard));
            files.Office[renamedCard] = "Renamed office sheet";
            Assert.Equal(package, await model.OpenLetterAttachmentsAsync(token));
            Assert.Equal(renamedCard, Assert.Single(files.Downloads));
            var renamedBundle = await ReadBundleAsync();
            Assert.Contains("Renamed office sheet", renamedBundle);
            Assert.DoesNotContain("Updated office sheet", renamedBundle);
            Assert.Equal("Updated office sheet", await File.ReadAllTextAsync(Path.Combine(copy, changedCard), token));
            Assert.DoesNotContain(changedCard, model.ResultStatus);

            Directory.Delete(zip ? Path.GetDirectoryName(package)! : package, recursive: true);
            await File.WriteAllTextAsync(Path.Combine(copy, reportName), "Рабочая версия после расчёта", token);
            model.SetResultFeedback("");
            Assert.Null(await model.OpenLetterAttachmentsAsync(token));
            Assert.Contains(reportName, model.ResultStatus);
            Assert.False(File.Exists(package) || Directory.Exists(package));
            Assert.Empty(files.Uploads);

            async Task<string> ReadBundleAsync()
            {
                if (!zip) return await File.ReadAllTextAsync(Path.Combine(package, bundleName), token);
                using var archive = ZipFile.OpenRead(package);
                using var reader = new StreamReader(archive.GetEntry(bundleName)!.Open());
                return await reader.ReadToEndAsync(token);
            }
        }
        finally { WorkflowTestWindows.Close(window); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RemoteLetterIgnoresLockedDrawingInNewAndPartialCopy(bool downloadReportFirst, bool hansMapListUnavailable)
    {
        var token = TestContext.Current.CancellationToken;
        using var office = new MapSigningFixture(hansMapListUnavailable ? "HansLaser" : "Лазер");
        using var home = new ProjectFixture();
        var map = hansMapListUnavailable ? null : office.Create();
        var reportName = hansMapListUnavailable ? "Спецификация.pdf" : "Спецификация.html";
        var reportFile = Path.Combine(office.Root, reportName);
        await File.WriteAllTextAsync(reportFile, "Принятая спецификация", token);
        var report = await WorkflowReportFiles.ArchiveWorkingReportAsync(reportFile,
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(reportFile, token))),
            new("1029-121314", "29.10.2026", "Ст3", "Базовая", "4", "Лист", "1", "10", "2", "12", "00:01"), token);
        var spec = Assert.Single(office.Order.Specifications);
        var order = office.Order with { Specifications = [spec with { Current = spec.Current with { SourcePath = reportFile, Report = report } }] };
        var drawing = Path.Combine(office.Root, "Запертый чертёж.dxf");
        using var locked = File.Open(drawing, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        await Assert.ThrowsAsync<WorkflowValidationException>(() => WorkflowOfficeProjectPaths.ManifestAsync(office.Root, token));
        var requested = new List<string>();
        var manifests = 0;
        var offline = false;
        using var http = new HttpClient(new Handler(async (request, cancellation) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/shop-sources", StringComparison.Ordinal))
            {
                Assert.True(hansMapListUnavailable);
                return new(HttpStatusCode.UnprocessableEntity) { Content = JsonContent.Create(new { error = "operation-rejected" }) };
            }
            if (uri.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                if (offline) throw new HttpRequestException("Нет связи с офисом.");
                manifests++;
                Assert.StartsWith("?reportProfile=", uri.Query);
                var query = uri.Query["?reportProfile=".Length..].Split("&reportName=");
                var profile = Uri.UnescapeDataString(query[0]);
                var reportFilter = query.Length == 2 ? Uri.UnescapeDataString(query[1]) : null;
                var (files, unavailable) = await WorkflowOfficeProjectPaths.ReportManifestAsync(office.Root, profile, reportFilter, cancellation);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                {
                    Directories = Array.Empty<string>(), UnavailableFiles = unavailable,
                    Files = files.Select(file => new { Path = file.RelativePath, file.Length, file.Sha256 })
                }) };
            }
            Assert.EndsWith("/file", uri.AbsolutePath);
            var name = Uri.UnescapeDataString(uri.Query["?path=".Length..]);
            requested.Add(name);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(office.Root, name), cancellation)) };
        }));
        var client = new WorkflowOfficeStorageClient(new(Address, Guid.NewGuid(), Guid.NewGuid(), true), StorageToken, home.DirectoryPath, http, http);
        if (downloadReportFirst) await client.OpenCalculationFolderAsync(order.Id, office.Project, null, token);

        var inputs = await client.PrepareLetterInputsAsync(order, null, downloadCopies: true, token);
        Assert.Equal(hansMapListUnavailable, inputs.Warning is not null);
        var package = await WorkflowLetterAttachments.BuildAsync(inputs.Order, office.Book.Machines, [], false,
            _ => Task.CompletedTask, token, inputs.Folder);
        if (map is null) Assert.Equal([reportName], requested);
        else
        {
            Assert.Equal(new[] { Path.GetFileName(map), reportName }.Order(), requested.Order());
            Assert.Equal(await File.ReadAllBytesAsync(map, token), await File.ReadAllBytesAsync(Path.Combine(package.Path, Path.GetFileName(map)), token));
        }
        Assert.Equal("Принятая спецификация", await File.ReadAllTextAsync(Path.Combine(package.Path, reportName), token));

        if (map is not null && downloadReportFirst)
        {
            var originalMap = await File.ReadAllBytesAsync(map, token);
            // A working copy with an existing CAM file previously bypassed the map check.
            File.Copy(office.Project.NativePath!, Assert.Single(inputs.Order.Projects).NativePath!);
            office.Create(comment: "Свежая карта из офиса");
            requested.Clear();
            var manifestCount = manifests;
            await client.PrepareLetterInputsAsync(order, null, downloadCopies: false, token);
            Assert.Equal(manifestCount, manifests);
            Assert.Empty(requested);

            var updated = await client.PrepareLetterInputsAsync(order, null, downloadCopies: true, token);
            Assert.Null(updated.Warning);
            Assert.Equal(manifestCount + 1, manifests);
            Assert.Equal(Path.GetFileName(map), Assert.Single(requested));
            var refreshed = await WorkflowLetterAttachments.BuildAsync(updated.Order, office.Book.Machines, [], false,
                _ => Task.CompletedTask, token, updated.Folder);
            Assert.Equal(await File.ReadAllBytesAsync(map, token),
                await File.ReadAllBytesAsync(Path.Combine(refreshed.Path, Path.GetFileName(map)), token));

            var oldName = Path.GetFileName(map);
            const string newName = "Раскрой.pdf";
            var renamed = Path.Combine(office.Root, newName);
            File.Move(map, renamed);
            var localOld = Path.Combine(Path.GetDirectoryName(Assert.Single(inputs.Order.Projects).NativePath!)!, oldName);
            var syncedMap = await File.ReadAllBytesAsync(localOld, token);
            requested.Clear();

            offline = true;
            await Assert.ThrowsAsync<WorkflowOfficeConnectionLostException>(
                () => client.PrepareLetterInputsAsync(order, null, downloadCopies: true, token));
            Assert.Equal(syncedMap, await File.ReadAllBytesAsync(localOld, token));
            Assert.True(File.Exists(Path.Combine(refreshed.Path, oldName)));
            offline = false;

            // Listed but unreadable from the office is not proof of removal.
            await using (var lockedMap = File.Open(map, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                var (unavailable, result) = await RebuildAsync();
                Assert.Contains(oldName, unavailable);
                Assert.True(File.Exists(Path.Combine(result.Path, oldName)));
                Assert.True(File.Exists(Path.Combine(result.Path, newName)));
                Assert.Equal(newName, Assert.Single(requested));
            }
            // A present file filtered out by the download size rules is not removed either.
            var (present, presentPackage) = await RebuildAsync();
            Assert.Null(present);
            Assert.True(File.Exists(Path.Combine(presentPackage.Path, oldName)));

            File.Delete(map);
            requested.Clear();
            var (warning, renamedPackage) = await RebuildAsync();
            Assert.Null(warning);
            Assert.False(File.Exists(Path.Combine(renamedPackage.Path, oldName)));
            Assert.Equal(syncedMap, await File.ReadAllBytesAsync(Path.Combine(renamedPackage.Path, newName), token));
            Assert.Equal(syncedMap, await File.ReadAllBytesAsync(localOld, token));
            Assert.Empty(requested);

            await File.WriteAllBytesAsync(localOld, originalMap, token);
            var (editedWarning, editedPackage) = await RebuildAsync();
            Assert.Contains(oldName, editedWarning);
            Assert.Contains("Домашняя версия сохранена", editedWarning);
            Assert.Equal(originalMap, await File.ReadAllBytesAsync(Path.Combine(editedPackage.Path, oldName), token));
            Assert.Equal(originalMap, await File.ReadAllBytesAsync(localOld, token));
            Assert.True(File.Exists(Path.Combine(editedPackage.Path, newName)));

            async Task<(string? Warning, WorkflowLetterAttachments.Package Package)> RebuildAsync()
            {
                var prepared = await client.PrepareLetterInputsAsync(order, null, downloadCopies: true, token);
                return (prepared.Warning, await WorkflowLetterAttachments.BuildAsync(prepared.Order, office.Book.Machines, [], false,
                    _ => Task.CompletedTask, token, prepared.Folder, prepared.ExcludedCards));
            }
        }
    }

    private sealed class RemoteLetterWindow(WorkflowPreferencesStore store, WorkflowPreferences settings) : WorkflowWindow(store, settings)
    {
        public string? Revealed { get; private set; }
        protected override Task<bool> RevealLetterAttachmentsAsync(string path) { Revealed = path; return Task.FromResult(true); }
    }
}
