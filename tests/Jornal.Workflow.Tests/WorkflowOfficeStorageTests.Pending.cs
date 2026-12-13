using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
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
    [InlineData(false, true)]
    public async Task ChangedAcceptedSpecificationShowsRecalculationBeforeOfficeUpload(bool fromOrder, bool outsideFilter)
    {
        using var sample = new ProjectFixture();
        await sample.InitializeAsync();
        var token = TestContext.Current.CancellationToken;
        var project = await sample.AddAsync();
        await ProjectFixture.WriteAsync(project);
        await sample.AcceptAsync();
        var book = await sample.Store.ReadAsync(token);
        var order = Assert.Single(book.Orders);
        var office = new MemoryMdb { Book = book };
        using var files = new WorkingFiles(office.Id);
        var hideOrder = false;
        files.ReadDatabase = request =>
        {
            var result = office.SendAsync(request, token).GetAwaiter().GetResult();
            return hideOrder && request.Operation == WorkflowAccessOperation.Read
                ? result with { Orders = [], PageIds = [], HasMore = false } : result;
        };
        var specification = Path.GetFileName(ProjectFixture.ReportPath(project));
        files.Office[specification] = ProjectFixture.Html(project);
        var copy = await files.Client.OpenWorkingCopyAsync(order.Id, project.Id, token);
        await File.WriteAllTextAsync(Path.Combine(copy.Folder, specification), ProjectFixture.Html(project, 20000), token);
        await File.WriteAllTextAsync(Path.Combine(copy.Folder, "Чертёж.pdf"), "Вспомогательный файл", token);
        var prefs = new WorkflowPreferences
        {
            OfficeStorage = files.Client.Settings, UseOfficeStorage = true, AutomaticJournalRefresh = false,
            EmployeeId = order.TechnologistId
        };
        var preferences = new WorkflowPreferencesStore(Path.Combine(files.DirectoryPath, "preferences.json"));
        preferences.Save(prefs);
        WorkflowViewModel CreateModel(WorkflowOfficeStorageClient client) => new(client.CreateStore(), new(new WorkflowAppUpdater()),
            preferences: preferences, initialPreferences: prefs, remoteTransport: client);
        if (outsideFilter)
        {
            var previous = CreateModel(files.Client);
            try
            {
                await previous.ReloadCommand.ExecuteAsync(null);
                previous.SelectedOrder = Assert.Single(previous.Orders);
                previous.OpenOrderCommand.Execute(null);
                Assert.NotNull(await previous.OpenOfficeProjectAsync(Assert.Single(previous.Projects), token));
            }
            finally { previous.Detach(); }
            hideOrder = true;
        }
        var model = CreateModel(outsideFilter ? files.ReopenClient() : files.Client);
        var window = new WorkflowWindow(preferences, prefs) { DataContext = model };
        try
        {
            window.Show();
            await WaitUntil(() => model.OfficePendingFilesNotice is not null && model.Orders.Count == (outsideFilter ? 0 : 1) && model.CanUse);
            if (fromOrder)
            {
                model.SelectedOrder = Assert.Single(model.Orders);
                model.OpenOrderCommand.Execute(null);
            }
            var reads = office.Requests.Count;
            Click(window, fromOrder ? "WorkflowSendOrderFiles" : "WorkflowOfficePendingNotice");
            await WaitUntil(() => window.OwnedWindows.OfType<WorkflowOfficePendingWindow>().Any());
            var dialog = Assert.Single(window.OwnedWindows.OfType<WorkflowOfficePendingWindow>());
            var item = Assert.Single(dialog.FindControl<StackPanel>("ProjectChecks")!.Children);
            var expected = specification + " · Нужно пересчитать";
            if (fromOrder)
                Assert.Contains(expected, Assert.IsType<TextBlock>(Assert.IsType<CheckBox>(item).Content).Text);
            else
            {
                var lines = Assert.IsType<StackPanel>(item).Children.OfType<TextBlock>().SelectMany(text => text.Text!.Split('\n'));
                Assert.Contains(expected, lines);
                Assert.Contains("Чертёж.pdf", lines);
            }
            Assert.Equal(reads, office.Requests.Count);
            Assert.Empty(files.Uploads);
        }
        finally { WorkflowTestWindows.Close(window); }
    }

    [AvaloniaTheory]
    [InlineData("выбор", false)]
    [InlineData("конфликт", true)]
    [InlineData("обрыв", false)]
    [InlineData("остановка", true)]
    [InlineData("корзина", true)]
    [InlineData("нет записи пути", false)]
    [InlineData("занятая копия", true)]
    [InlineData("общая проверка", false)]
    [InlineData("без изменений", true)]
    [InlineData("локальная база", false)]
    public async Task OrderFilesSendsOnlyCheckedProjectsAndKeepsTheRest(string scenario, bool dark)
    {
        using var data = new ProjectFixture();
        using var files = new WorkingFiles();
        using var log = new WorkflowWindowTests.BindingLog();
        var token = TestContext.Current.CancellationToken;
        await data.InitializeAsync();
        var first = await data.AddAsync();
        var second = await data.AddAsync("Плазма");
        var third = await data.AddAsync("ГАР");
        var order = (await data.Store.ReadAsync(token)).Orders.Single();
        data.Model.NewManager = "Иванов";
        data.Model.NewCustomer = "Другая заявка";
        await data.Model.CreateOrderCommand.ExecuteAsync(null);
        var otherProject = await data.AddAsync();
        var book = await data.Store.ReadAsync(token);
        var otherOrder = book.Orders.Single(o => o.Id != order.Id);
        var office = new MemoryMdb { Book = book };
        var remote = scenario != "локальная база";
        var copiesRoot = scenario == "нет записи пути"
            ? Directory.CreateDirectory(Path.Combine(files.DirectoryPath, "Папки проектов")).FullName : null;
        var prefs = new WorkflowPreferences(dark)
        { OfficeStorage = files.Client.Settings, UseOfficeStorage = remote, AutomaticJournalRefresh = false, OfficeCopiesRoot = copiesRoot };
        var preferences = new WorkflowPreferencesStore(Path.Combine(files.DirectoryPath, "preferences.json"));
        preferences.Save(prefs);
        files.ReadDatabase = request => office.SendAsync(request with { DatabaseId = office.Id }, token).GetAwaiter().GetResult()
            with { DatabaseId = files.Client.Settings.DatabaseId };
        const string firstFile = "Первая УП.nc";
        var localPaths = new Dictionary<Guid, string>();
        if (remote && scenario != "без изменений")
        {
            files.Office[firstFile] = "Старая версия";
            foreach (var (orderId, project, name) in new[] { (order.Id, first, firstFile), (order.Id, second, "Вторая УП.nc"),
                (order.Id, third, "Третья УП.nc"), (otherOrder.Id, otherProject, "Другая заявка.nc") })
            {
                if (copiesRoot is not null && project.Id != first.Id) continue;
                var copy = await files.Client.OpenWorkingCopyAsync(orderId, project.Id, token, copiesRoot, copiesRoot is null ? null : project.NativePath);
                var path = Path.Combine(copy.Folder, name);
                await File.WriteAllTextAsync(path, "Домашняя версия", token);
                localPaths.Add(project.Id, path);
                if (copiesRoot is not null)
                {
                    var index = Path.Combine(files.DirectoryPath, "office-projects", files.Client.Settings.DatabaseId.ToString("N"), project.Id.ToString("N") + ".location");
                    Assert.True(File.Exists(index));
                    File.Delete(index);
                }
            }
        }
        var model = new WorkflowViewModel(remote ? files.Client.CreateStore() : data.Store, new(new WorkflowAppUpdater()), preferences: preferences,
            initialPreferences: prefs, remoteTransport: remote ? files.Client : null);
        var window = new WorkflowWindow(preferences, prefs) { DataContext = model, Width = 1180, Height = 768 };
        using var busyFile = scenario == "занятая копия" ? File.Open(localPaths[second.Id], FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        using var hold = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<WorkflowOfficeFilePublication>? heldPublication = null;
        try
        {
            if (scenario == "общая проверка")
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                files.BeforeUpload = async cancellation =>
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellation);
                };
                heldPublication = files.Client.PublishCopyAsync(otherOrder.Id, otherProject.Id, hold.Token);
                await WaitUntil(() => started.Task.IsCompleted);
            }
            window.Show();
            await WaitUntil(() => model.Orders.Any(row => row.Order.Id == order.Id) && model.CanUse);
            model.SelectedOrder = model.Orders.Single(row => row.Order.Id == order.Id);
            model.OpenOrderCommand.Execute(null);
            var send = window.FindControl<Button>("WorkflowSendOrderFiles")!;
            Assert.Equal(remote, send.IsEffectivelyVisible);
            if (!remote) return;
            if (scenario == "выбор") await WaitUntil(() => model.OfficePendingFilesNotice == "Проекты с неотправленными файлами · 4");

            var initialCheck = heldPublication is not null ? model.RefreshOfficePendingFilesAsync(token) : null;
            Click(window, "WorkflowSendOrderFiles");
            if (initialCheck is not null)
            {
                await WaitUntil(() => initialCheck.IsCompleted);
                Assert.Null(await initialCheck);
                hold.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => heldPublication!);
                heldPublication = null;
            }
            await WaitUntil(() => window.OwnedWindows.OfType<WorkflowOfficePendingWindow>().Any());
            var dialog = Assert.Single(window.OwnedWindows.OfType<WorkflowOfficePendingWindow>());
            if (scenario == "без изменений")
            {
                Assert.Equal("Неотправленных файлов нет.", dialog.FindControl<TextBlock>("PendingSummary")!.Text);
                Assert.False(dialog.FindControl<Button>("SendPendingFiles")!.IsVisible);
                Assert.Empty(files.Uploads);
                return;
            }
            var checks = dialog.FindControl<StackPanel>("ProjectChecks")!;
            CheckBox Check(CuttingProject project) => checks.Children.OfType<CheckBox>().Single(item =>
                Assert.IsType<TextBlock>(item.Content).Text == project.Name);
            var sendSelected = dialog.FindControl<Jornal.Desktop.Controls.JournalButton>("SendPendingFiles")!;
            if (scenario == "нет записи пути")
            {
                Assert.Single(checks.Children);
                Assert.True(Check(first).IsChecked);
                Click(dialog, "SendPendingFiles");
                await WaitUntil(() => checks.Children.Count == 0 && files.Uploads.Count == 1);
                Assert.Equal(firstFile, Assert.Single(files.Uploads));
                return;
            }
            if (scenario == "общая проверка")
            {
                Assert.Equal(3, checks.Children.Count);
                Click(dialog, "KeepWorking");
                await WaitUntil(() => model.OfficePendingFilesNotice == "Проекты с неотправленными файлами · 4");
                Assert.Empty(files.Uploads);
                return;
            }
            if (scenario == "занятая копия")
            {
                Assert.Equal(2, checks.Children.Count);
                Assert.Contains("недоступны или заняты", dialog.FindControl<TextBlock>("PendingSummary")!.Text);
                foreach (var check in checks.Children.OfType<CheckBox>()) check.IsChecked = false;
                Assert.True(sendSelected.IsEnabled);
                Assert.Equal("Проверить снова", sendSelected.Label);
                busyFile!.Dispose();
                Click(dialog, "SendPendingFiles");
                await WaitUntil(() => checks.Children.Count == 3 && sendSelected.IsVisible);
                Assert.All(checks.Children.OfType<CheckBox>(), check => Assert.False(check.IsChecked));
                Assert.Empty(files.Uploads);
                return;
            }
            Assert.Equal(3, checks.Children.Count);
            Assert.All(checks.Children.OfType<CheckBox>(), item => Assert.True(item.IsChecked));
            Assert.Equal("Отправить выбранные (3)", sendSelected.Label);
            if (scenario != "обрыв")
            {
                foreach (var check in checks.Children.OfType<CheckBox>()) check.IsChecked = false;
                Assert.False(sendSelected.IsEnabled);
                Check(first).IsChecked = Check(second).IsChecked = true;
                Assert.Equal("Отправить выбранные (2)", sendSelected.Label);
            }
            Assert.Empty(files.Uploads);
            if (scenario == "остановка")
            {
                var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                files.BeforeUpload = async cancellation =>
                {
                    if (files.Uploads.Count == 0) return;
                    secondStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellation);
                };
                Click(dialog, "SendPendingFiles");
                await WaitUntil(() => secondStarted.Task.IsCompleted);
                Click(dialog, "KeepWorking");
                await WaitUntil(() => dialog.FindControl<TextBlock>("PendingSummary")!.Text!.StartsWith("Отправка остановлена.", StringComparison.Ordinal));
                Assert.Same(dialog, Assert.Single(window.OwnedWindows.OfType<WorkflowOfficePendingWindow>()));
                Assert.Equal(firstFile, Assert.Single(files.Uploads));
                Assert.Equal(2, checks.Children.Count);
                Assert.True(Check(second).IsChecked);
                Assert.False(Check(third).IsChecked);
                files.BeforeUpload = null;
                Click(dialog, "SendPendingFiles");
                await WaitUntil(() => checks.Children.Count == 1 && files.Uploads.Count == 2);
                Assert.Equal(new[] { firstFile, "Вторая УП.nc" }, files.Uploads);
                return;
            }
            if (scenario == "конфликт") files.Office[firstFile] = "Свежая версия в офисе";
            if (scenario == "корзина") office.Book = book with
            {
                Orders = [order with { Projects = [first with { DeletedAt = DateTimeOffset.UtcNow }, second, third] }, otherOrder]
            };
            var attempts = 0;
            if (scenario == "обрыв") files.BeforeUpload = _ => ++attempts == 1 ? Task.CompletedTask :
                Task.FromException(new HttpRequestException("Нет связи с офисом."));
            using var unselected = scenario == "выбор" ? File.Open(localPaths[third.Id], FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
            var before = office.Requests.Count;
            Click(dialog, "SendPendingFiles");
            await WaitUntil(() => dialog.FindControl<TextBlock>("PendingSummary")!.Text!.StartsWith("Отправлено файлов:", StringComparison.Ordinal));
            var lookup = Assert.Single(office.Requests.Skip(before));
            Assert.Equal(WorkflowAccessOperation.ReadOrders, lookup.Operation);
            Assert.Equal(order.Id, Assert.Single(lookup.OrderIds!));
            Assert.Equal(scenario switch
            {
                "обрыв" => [firstFile], "выбор" => [firstFile, "Вторая УП.nc"], _ => new[] { "Вторая УП.nc" }
            }, files.Uploads.ToArray());
            Assert.Equal(scenario == "обрыв", Check(third).IsChecked == true);
            Assert.False(files.Office.ContainsKey("Другая заявка.nc"));
            if (scenario == "конфликт")
            {
                Assert.Equal("Свежая версия в офисе", files.Office[firstFile]);
                Assert.True(Check(first).IsChecked);
                Assert.Contains(firstFile, dialog.FindControl<TextBlock>("PendingProblems")!.Text);
            }
            if (scenario == "корзина") Assert.Contains("корзину", dialog.FindControl<TextBlock>("PendingProblems")!.Text);
            if (scenario == "выбор")
            {
                Assert.False(sendSelected.IsEnabled);
                Assert.Equal("Проекты с неотправленными файлами · 2", model.OfficePendingFilesNotice);
            }
            if (scenario == "обрыв")
            {
                Assert.Equal(2, attempts);
                Assert.True(Check(second).IsChecked);
                files.BeforeUpload = null;
                Click(dialog, "SendPendingFiles");
                await WaitUntil(() => checks.Children.Count == 0 && files.Uploads.Count == 3);
                Assert.Equal(new[] { firstFile, "Вторая УП.nc", "Третья УП.nc" }, files.Uploads);
            }
            Assert.Empty(log.Errors);
        }
        finally
        {
            if (heldPublication is not null)
            {
                hold.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => heldPublication);
            }
            WorkflowTestWindows.Close(window);
            if (remote) await files.Client.HasPendingFilesAsync(first.Id, null, null, CancellationToken.None);
        }
    }

    [AvaloniaTheory]
    [InlineData("отправить", false)]
    [InlineData("конфликт", true)]
    [InlineData("закрыть без отправки", true)]
    [InlineData("остановить", false)]
    [InlineData("нет правок", false)]
    [InlineData("пропустить сверку", true)]
    [InlineData("отменить выход", false)]
    [InlineData("проверка из уведомления", true)]
    public async Task RemoteExitOffersCopiesOutsideTheFilterAndKeepsFilesOnFailure(string scenario, bool dark)
    {
        using var fixture = new WorkingFiles();
        using var log = new WorkflowWindowTests.BindingLog();
        var token = TestContext.Current.CancellationToken;
        var remote = fixture.Client.Settings;
        var other = new Guid("00000000-0000-0000-0000-000000000001");
        fixture.Office.Add("Раскрой.nc", "Офис");
        var defaults = await fixture.OpenAsync(token);
        var customRoot = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "Домашние проекты")).FullName;
        var custom = await fixture.Client.OpenWorkingCopyAsync(fixture.Order, other, token, customRoot,
            @"D:\Projects\2026\11\16\Заявка\Проект\Проект.rcam");
        if (scenario != "нет правок")
        {
            await File.WriteAllTextAsync(Path.Combine(custom.Folder, "Раскрой.nc"), "Исправлено дома", token);
            await File.WriteAllTextAsync(Path.Combine(defaults.Folder, "Новая УП.nc"), "Добавлено дома", token);
        }
        if (scenario == "конфликт") fixture.Office["Раскрой.nc"] = "Исправлено в офисе";

        var unrelated = Path.Combine(fixture.DirectoryPath, "office-projects", Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(unrelated);
        await File.WriteAllTextAsync(Path.Combine(unrelated, ".office-copy.json"), "{}", token);
        await File.WriteAllTextAsync(Path.Combine(unrelated, "Чужой файл.txt"), "Другая база", token);

        var today = DateTimeOffset.UtcNow;
        var head = new WorkflowOrder(Guid.NewGuid(), 2, Guid.Empty, Guid.Empty, Guid.Empty, null, 1, today, today, []);
        var work = head with { Id = fixture.Order, Number = 1, UpdatedAt = today.AddDays(-1), Projects =
        [
            new(other, Guid.NewGuid(), 1, Guid.Empty, 4m, "Старый проект", "first.rcam", null, today),
            new(fixture.Project, Guid.NewGuid(), 1, Guid.Empty, 6m, "Второй проект", "second.rcam", null, today)
        ] };
        var lookup = false;
        var archivedPages = 0;
        fixture.ReadDatabase = request =>
        {
            var empty = new WorkflowAccessResponse(1, remote.DatabaseId, Orders: [], PageIds: [],
                Catalog: request.KnownCatalogVersion is null ? WorkflowCatalog.From(WorkflowWorkspace.Empty) : null);
            if (!lookup || request.Operation != WorkflowAccessOperation.Read) return empty;
            archivedPages++;
            return request.Query!.BeforeUpdated is null ? empty with { Orders = [head], PageIds = [head.Id], HasMore = true } :
                empty with { Orders = [work], PageIds = [work.Id] };
        };
        var prefs = new WorkflowPreferences(dark) { OfficeStorage = remote, UseOfficeStorage = true };
        var store = new WorkflowPreferencesStore(Path.Combine(fixture.DirectoryPath, "preferences.json"));
        store.Save(prefs);
        var model = new WorkflowViewModel(fixture.Client.CreateStore(), new(new WorkflowAppUpdater()), preferences: store,
            initialPreferences: prefs, remoteTransport: fixture.Client);
        var window = new WorkflowWindow(store, prefs) { DataContext = model, Width = 1180, Height = 768 };
        var uploadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeUpload = async uploadToken =>
        {
            uploadStarted.TrySetResult();
            await release.Task.WaitAsync(uploadToken);
        };
        try
        {
            window.Show();
            if (scenario == "нет правок")
            {
                await WaitUntil(() => !model.IsBusy);
                window.Close();
                await WaitUntil(() => !window.IsVisible);
                Assert.Empty(window.OwnedWindows);
                Assert.Empty(fixture.Uploads);
                Assert.Equal(0, archivedPages);
                return;
            }
            await WaitUntil(() => model.OfficePendingFilesNotice == "Проекты с неотправленными файлами · 2" && !model.IsBusy);
            Assert.Empty(model.Orders);
            Assert.True(window.FindControl<Button>("WorkflowOfficePendingNotice")!.IsEffectivelyVisible);
            if (scenario is "пропустить сверку" or "отменить выход" or "проверка из уведомления")
            {
                using var blocked = CancellationTokenSource.CreateLinkedTokenSource(token);
                var publishing = fixture.Client.PublishCopyAsync(fixture.Order, fixture.Project, blocked.Token);
                try
                {
                    await WaitUntil(() => uploadStarted.Task.IsCompleted);
                    if (scenario == "проверка из уведомления")
                    {
                        Click(window, "WorkflowOfficePendingNotice");
                        var cancel = window.FindControl<Button>("SkipOfficeFilesCheck")!;
                        await WaitUntil(() => cancel.IsEffectivelyVisible && Equals(cancel.Content, "Отменить проверку"));
                        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                        await WaitUntil(() => !cancel.IsEffectivelyVisible);
                        Click(window, "WorkflowOfficePendingNotice");
                        await WaitUntil(() => cancel.IsEffectivelyVisible && Equals(cancel.Content, "Отменить проверку"));
                    }
                    window.Close();
                    await WaitUntil(() => window.FindControl<Button>("SkipOfficeFilesCheck")!.IsEffectivelyVisible);
                    if (scenario is "пропустить сверку" or "проверка из уведомления")
                    {
                        await WaitUntil(() => Equals(window.FindControl<Button>("SkipOfficeFilesCheck")!.Content, "Закрыть без отправки"));
                        Click(window, "SkipOfficeFilesCheck");
                        await WaitUntil(() => !window.IsVisible);
                    }
                    else
                    {
                        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                        await WaitUntil(() => !window.FindControl<Button>("SkipOfficeFilesCheck")!.IsEffectivelyVisible);
                        Assert.True(window.IsVisible);
                    }
                    Assert.Empty(fixture.Uploads);
                }
                finally
                {
                    blocked.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publishing);
                }
                return;
            }
            if (scenario == "отправить")
            {
                using var busy = File.Open(Path.Combine(defaults.Folder, "Раскрой.nc"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Click(window, "WorkflowOfficePendingNotice");
                await WaitUntil(() => window.OwnedWindows.OfType<WorkflowOfficePendingWindow>().Any());
                var fromHeader = Assert.Single(window.OwnedWindows.OfType<WorkflowOfficePendingWindow>());
                Assert.False(fromHeader.FindControl<Button>("ExitWithoutSending")!.IsVisible);
                var details = fromHeader.FindControl<StackPanel>("ProjectChecks")!.Children.OfType<StackPanel>().ToArray();
                Assert.Equal(2, details.Length);
                var named = details.Single(row => row.Children.OfType<TextBlock>().Any(text => text.Text == "Проект"));
                Assert.Contains(named.Children.OfType<TextBlock>(), text => text.Text == "Раскрой.nc");
                var legacy = details.Single(row => row.Children.OfType<TextBlock>().Any(text => text.Text == "Новая УП.nc"));
                Assert.Contains(legacy.Children.OfType<TextBlock>(), text => text.Text?.Contains("Не удалось прочитать эти файлы", StringComparison.Ordinal) == true &&
                    text.Text.EndsWith("Раскрой.nc", StringComparison.Ordinal));
                Assert.Equal(0, archivedPages);
                Click(fromHeader, "KeepWorking");
                await WaitUntil(() => window.OwnedWindows.Count == 0);
            }
            window.Close();
            await WaitUntil(() => window.OwnedWindows.OfType<WorkflowOfficePendingWindow>().Any());
            var prompt = Assert.Single(window.OwnedWindows.OfType<WorkflowOfficePendingWindow>());
            Assert.Contains("2", prompt.FindControl<TextBlock>("PendingSummary")!.Text);
            Click(prompt, "KeepWorking");
            await WaitUntil(() => window.OwnedWindows.Count == 0);
            Assert.True(window.IsVisible);
            Assert.Empty(fixture.Uploads);
            Assert.Equal(0, archivedPages);

            window.Close();
            await WaitUntil(() => window.OwnedWindows.OfType<WorkflowOfficePendingWindow>().Any());
            prompt = Assert.Single(window.OwnedWindows.OfType<WorkflowOfficePendingWindow>());
            if (scenario == "закрыть без отправки")
            {
                Click(prompt, "ExitWithoutSending");
                await WaitUntil(() => !window.IsVisible);
                Assert.Empty(fixture.Uploads);
                Assert.Equal(0, archivedPages);
                return;
            }
            lookup = true;
            Click(prompt, "SendPendingFiles");
            await WaitUntil(() => uploadStarted.Task.IsCompleted);
            Assert.True(prompt.FindControl<ProgressBar>("PendingProgress")!.IsEffectivelyVisible);
            Assert.Equal(2, archivedPages);
            if (scenario == "остановить")
            {
                Click(prompt, "KeepWorking");
                await WaitUntil(() => window.OwnedWindows.Count == 0);
                Assert.True(window.IsVisible);
                Assert.Empty(fixture.Uploads);
                return;
            }
            release.TrySetResult();
            if (scenario == "конфликт")
            {
                await WaitUntil(() => !string.IsNullOrEmpty(prompt.FindControl<TextBlock>("PendingProblems")!.Text));
                Assert.True(prompt.FindControl<ScrollViewer>("PendingDetails")!.IsEffectivelyVisible);
                Assert.Contains("Старый проект", prompt.FindControl<TextBlock>("PendingProblems")!.Text);
                Assert.Contains("Раскрой.nc", prompt.FindControl<TextBlock>("PendingProblems")!.Text);
                Assert.True(window.IsVisible);
                Assert.Equal("Исправлено в офисе", fixture.Office["Раскрой.nc"]);
                Assert.Equal("Исправлено дома", await File.ReadAllTextAsync(Path.Combine(custom.Folder, "Раскрой.nc"), token));
                Assert.Equal("Новая УП.nc", Assert.Single(fixture.Uploads));
                Assert.Equal("Проекты с неотправленными файлами · 1", model.OfficePendingFilesNotice);
                Click(prompt, "ExitWithoutSending");
                await WaitUntil(() => !window.IsVisible);
            }
            else
            {
                await WaitUntil(() => !window.IsVisible);
                Assert.Equal(new[] { "Раскрой.nc", "Новая УП.nc" }, fixture.Uploads);
            }
            Assert.Empty(log.Errors);
        }
        finally
        {
            release.TrySetResult();
            WorkflowTestWindows.Close(window);
        }
    }

    [Theory]
    [InlineData("спецификация")]
    [InlineData("занятый PDF")]
    [InlineData("уже переданная версия")]
    [InlineData("офисная правка")]
    [InlineData("свежий расчёт в офисе")]
    public async Task ProjectPublishesIndependentFilesAndKeepsTheRestForReview(string scenario)
    {
        using var fixture = new WorkingFiles();
        using var map = new MapSigningFixture();
        var token = TestContext.Current.CancellationToken;
        const string report = "Исходная спецификация.html";
        const string drawing = "Чертёж.pdf";
        const string program = "УП.nc";
        fixture.Office.Add(report, "Ранее принят в расчёт");
        fixture.Office.Add(drawing, "Чертёж уже есть в офисе");
        var home = (await fixture.OpenAsync(token)).Folder;
        fixture.ManifestUnavailable = true;
        await File.WriteAllTextAsync(Path.Combine(home, program), "Программа подготовлена дома", token);
        if (scenario is "спецификация" or "свежий расчёт в офисе")
            await File.WriteAllTextAsync(Path.Combine(home, report), "Изменена дома, ещё не рассчитана", token);
        if (scenario == "уже переданная версия") fixture.Office[program] = "Программа подготовлена дома";
        if (scenario == "офисная правка")
        {
            fixture.Office[drawing] = "Офисная правка";
            await File.WriteAllTextAsync(Path.Combine(home, drawing), "Домашняя правка", token);
        }
        using var locked = scenario == "занятый PDF"
            ? File.Open(Path.Combine(home, drawing), FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        var saved = map.Order.Specifications.Single();
        var order = map.Order with
        {
            Id = fixture.Order,
            Specifications = [saved with { Id = fixture.Project, Current = saved.Current with { SourcePath = @"D:\Заказ\Исходная спецификация.html" } }],
            Projects = [map.Project with { Id = fixture.Project }]
        };
        var reads = 0;
        fixture.ReadDatabase = request =>
        {
            Assert.Equal(WorkflowAccessOperation.ReadOrders, request.Operation);
            Assert.Equal(order.Id, Assert.Single(request.OrderIds!));
            var current = ++reads == 1 && scenario == "свежий расчёт в офисе" ? order with { Specifications = [] } : order;
            return new(1, fixture.Client.Settings.DatabaseId, Orders: [current]);
        };
        var pending = await fixture.Client.ScanPendingFilesAsync(token);
        var result = await fixture.Client.PublishPendingFilesAsync(pending.Projects, [order with { Specifications = [] }], new Progress<int>(), token);
        Assert.Equal("Ранее принят в расчёт", fixture.Office[report]);
        Assert.Equal("Программа подготовлена дома", fixture.Office[program]);
        if (scenario == "уже переданная версия")
        {
            Assert.Equal(0, result.Sent);
            Assert.Equal(1, result.Completed);
            Assert.Empty(fixture.Uploads);
            Assert.Empty(result.Problems);
            Assert.False(await fixture.PendingAsync(token));
        }
        else
        {
            Assert.Equal(1, result.Sent);
            Assert.Equal(program, Assert.Single(fixture.Uploads));
            Assert.Equal(0, result.Completed);
            Assert.Contains(scenario is "спецификация" or "свежий расчёт в офисе" ? "Рассчитать" : drawing, Assert.Single(result.Problems));
            if (scenario == "офисная правка") Assert.Equal("Офисная правка", fixture.Office[drawing]);
            Assert.NotEqual(false, await fixture.PendingAsync(token));
        }
    }

    [Theory]
    [InlineData("правка во время загрузки")]
    [InlineData("другой хеш в ответе")]
    [InlineData("истёк ключ")]
    public async Task FilePublicationConfirmsSnapshotAndStopsOnSharedFailure(string scenario)
    {
        using var fixture = new ProjectFixture();
        var token = TestContext.Current.CancellationToken;
        var attempts = 0;
        string? folder = null;
        var staged = new List<string>();
        using var http = new HttpClient(new Handler(async (request, cancellation) =>
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { directories = Array.Empty<string>(), files = Array.Empty<object>() }) };
            Assert.Equal("1", Assert.Single(request.Headers.GetValues(WorkflowOfficeProjectPaths.WorkingFileUploadHeader)));
            var name = Uri.UnescapeDataString(request.RequestUri!.Query["?path=".Length..]);
            if (++attempts == 2 && scenario == "истёк ключ") return new(HttpStatusCode.Unauthorized);
            if (scenario == "правка во время загрузки")
                await File.WriteAllTextAsync(Path.Combine(folder!, name), "Новая локальная версия", cancellation);
            var bytes = await request.Content!.ReadAsByteArrayAsync(cancellation);
            staged.Add(System.Text.Encoding.UTF8.GetString(bytes));
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { path = name, sha256 = scenario == "другой хеш в ответе"
                    ? new string('A', 64) : Convert.ToHexString(SHA256.HashData(bytes)) })
            };
        }));
        var client = new WorkflowOfficeStorageClient(new(Address, Guid.NewGuid(), Guid.NewGuid(), true),
            StorageToken, fixture.DirectoryPath, http, http);
        var order = Guid.NewGuid(); var project = Guid.NewGuid();
        folder = await client.OpenCopyAsync(order, project, token);
        for (var i = 0; i < (scenario == "истёк ключ" ? 3 : 1); i++)
            await File.WriteAllTextAsync(Path.Combine(folder, $"{i}.nc"), "Подготовленная версия", token);
        var result = await client.PublishCopyAsync(order, project, token);
        Assert.Equal("Подготовленная версия", Assert.Single(staged));
        Assert.True(await client.HasPendingFilesAsync(project, null, null, token));
        if (scenario == "другой хеш в ответе")
        {
            Assert.Equal(0, result.Sent);
            Assert.Contains("не подтвердил", Assert.Single(result.Problems));
        }
        else
        {
            Assert.Equal(1, result.Sent);
            Assert.Empty(result.Problems);
            if (scenario == "истёк ключ")
            {
                Assert.Equal(2, attempts);
                Assert.Contains("подключитесь заново", result.StopReason);
            }
        }
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(folder, ".office-sync"), "*.tmp"));
    }

    private static void Click(Window window, string button) =>
        window.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task WaitUntil(Func<bool> ready)
    {
        for (var i = 0; i < 500; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (ready()) return;
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(ready());
    }
}
