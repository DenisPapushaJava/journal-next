using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed class WorkflowShopFolderAvailabilityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaseOnlyEditKeepsPublishedFolderForOpeningAndResending(bool editManager)
    {
        using var f = new ProjectFixture(); await WorkflowShopAutomationWindowTests.ReadyHans(f);
        Assert.True((await f.Model.PrepareShopTransferAsync(_ => Task.CompletedTask))!.AllPrepared);
        var old = Assert.IsType<string>(Assert.Single(f.Model.Projects).ShopFolderPath);
        if (editManager) f.Model.ManagerName = f.Model.ManagerName.ToUpperInvariant();
        else f.Model.OrderCustomerName = f.Model.OrderCustomerName.ToUpperInvariant();
        await f.Model.SaveHeaderCommand.ExecuteAsync(null);
        Assert.Null(f.Model.Error);
        await f.Model.RefreshShopFolderAvailabilityAsync();
        Assert.Equal(old, await f.Model.ShopFolderToOpenAsync(Assert.Single(f.Model.Projects), Token), ignoreCase: true);

        var transfer = await f.Model.PrepareShopTransferAsync(_ => Task.CompletedTask, reviewOnly: true);
        Assert.NotNull(transfer);
        var choice = Assert.Single(transfer.Projects);
        Assert.Equal(old, choice.Destination, ignoreCase: true);
        Assert.True(Directory.Exists(choice.Destination));
        if (transfer.HasExisting) transfer.AllowReplacement = true;
        await transfer.CopyAsync();
        Assert.True(transfer.AllPrepared, transfer.Error);
        var managerFolder = Path.GetDirectoryName(Path.GetDirectoryName(old)!)!;
        Assert.Single(Directory.EnumerateDirectories(managerFolder));
        Assert.Single(Directory.EnumerateDirectories(Path.GetDirectoryName(managerFolder)!));
    }

    [AvaloniaFact]
    public async Task ReplacingManagerKeepsRecordedFolderAndPlansUnderNewManager()
    {
        using var f = new ProjectFixture(); await WorkflowShopAutomationWindowTests.ReadyHans(f);
        Assert.True((await f.Model.PrepareShopTransferAsync(_ => Task.CompletedTask))!.AllPrepared);
        var row = Assert.Single(f.Model.Projects);
        var old = Assert.IsType<string>(row.ShopFolderPath);
        f.Model.ManagerName = "Другой менеджер";
        await f.Model.SaveHeaderCommand.ExecuteAsync(null); Assert.Null(f.Model.Error);
        await f.Model.RefreshShopFolderAvailabilityAsync(); Assert.Equal(old, await f.Model.ShopFolderToOpenAsync(row, Token));
        var book = await f.Store.ReadAsync(Token);
        var next = Assert.Single(WorkflowShopFolderPaths.Plan(f.Model.ShopRoot!, book.Orders.Single(), book.Employees, book.Customers, book.Machines));
        Assert.Contains("Другой менеджер", next.Path);
    }

    [AvaloniaFact]
    public async Task ChangingCustomerKeepsPublishedShopFolderAndPlansNextTransferUnderNewName()
    {
        using var f = new ProjectFixture(); await WorkflowShopAutomationWindowTests.ReadyHans(f);
        Assert.True((await f.Model.PrepareShopTransferAsync(_ => Task.CompletedTask))!.AllPrepared);
        var oldFolder = Assert.Single(f.Model.Projects).ShopFolderPath;
        var before = (await f.Store.ReadAsync(Token)).Orders.Single();
        f.Model.OrderCustomerName = "Другой заказчик";
        await f.Model.SaveHeaderCommand.ExecuteAsync(null);
        Assert.Null(f.Model.Error);
        var workspace = await f.Store.ReadAsync(Token); var after = workspace.Orders.Single();
        Assert.Equal(before.Id, after.Id); Assert.Equal(before.ReferenceNumber, after.ReferenceNumber);
        Assert.NotEqual(before.CustomerId, after.CustomerId);
        Assert.Equal(before.Projects.Single().NativePath, after.Projects.Single().NativePath);
        Assert.Equal(before.Specifications.Single().Current, after.Specifications.Single().Current);
        Assert.Equal(before.ShopHandoff, after.ShopHandoff);
        var row = Assert.Single(f.Model.Projects); Assert.Equal(oldFolder, row.ShopFolderPath);
        await Until(() => row.CanOpenShopFolder);
        Assert.Equal(oldFolder, await f.Model.ShopFolderToOpenAsync(row, Token));
        var next = WorkflowShopFolderPaths.Plan(f.Model.ShopRoot!, after, workspace.Employees, workspace.Customers, workspace.Machines).Single();
        Assert.Contains("Другой заказчик", next.Path); Assert.NotEqual(oldFolder, next.Path); Assert.False(Directory.Exists(next.Path));

        Assert.True(await f.Model.ClearShopHandoffAsync(f.Model.PrepareHandoffClear()!, Token));
        await f.Model.ReloadCommand.ExecuteAsync(null);
        row = Assert.Single(f.Model.Projects);
        await f.Model.RefreshShopFolderAvailabilityAsync();
        Assert.False(row.HasShopHandoff);
        Assert.Equal(oldFolder, await f.Model.ShopFolderToOpenAsync(row, Token));

        var managerFolder = Path.GetDirectoryName(Path.GetDirectoryName(oldFolder!)!)!;
        var otherFolder = Path.Combine(managerFolder, next.OrderFolderPrefix + "Другая копия", Path.GetFileName(oldFolder!));
        Directory.CreateDirectory(otherFolder);
        var oldReceipt = Path.Combine(oldFolder!, ".journal-next-task.json");
        var otherReceipt = Path.Combine(otherFolder, ".journal-next-task.json");
        var receipt = await File.ReadAllTextAsync(oldReceipt, Token);
        await File.WriteAllTextAsync(otherReceipt, receipt.Replace(before.Id.ToString("D"), Guid.NewGuid().ToString("D")), Token);
        await f.Model.RefreshShopFolderAvailabilityAsync();
        Assert.Equal(oldFolder, await f.Model.ShopFolderToOpenAsync(row, Token));

        File.Copy(oldReceipt, otherReceipt, overwrite: true);
        await f.Model.RefreshShopFolderAvailabilityAsync();
        Assert.False(row.CanOpenShopFolder);
    }

    [AvaloniaFact]
    public async Task MissingFolderDisablesButtonCopyEnablesItAndF5RestoresOrRemovesAvailability()
    {
        using var f = new ProjectFixture(); await WorkflowShopAutomationWindowTests.ReadyHans(f);
        var row = Assert.Single(f.Model.Projects); Assert.True(row.HasShopFolderPath); Assert.False(row.CanOpenShopFolder);
        await f.Model.RefreshShopFolderAvailabilityAsync(); Assert.False(row.CanOpenShopFolder); Assert.Contains("пока не найдена", row.ShopFolderHint);
        var before = await f.Store.ReadAsync(Token);
        var transfer = await f.Model.PrepareShopTransferAsync(_ => Task.CompletedTask); Assert.True(transfer!.AllPrepared);
        Assert.True(row.CanOpenShopFolder); var folder = row.ShopFolderPath!;
        await f.Model.ReloadCommand.ExecuteAsync(null); row = Assert.Single(f.Model.Projects);
        await Until(() => row.CanOpenShopFolder); Assert.Contains(folder, row.ShopFolderHint);
        f.Model.SelectedDraft!.Coefficient = "1,7";
        Directory.Delete(folder, true); await f.Model.RefreshShopFolderAvailabilityAsync();
        Assert.False(row.CanOpenShopFolder); Assert.Equal("1,7", f.Model.SelectedDraft.Coefficient); Assert.True(f.Model.SelectedDraft.IsDirty);
        Assert.Null(f.Model.Error);
        var after = await f.Store.ReadAsync(Token);
        Assert.Equal(before.Version + 1, after.Version);
        Assert.Equal(before.Orders.Single().Version, after.Orders.Single().Version);
        Assert.True(after.Orders.Single().HasCurrentShopHandoff);
    }

    [AvaloniaFact]
    public async Task LateSuccessFromCancelledCheckCannotEnableCurrentButtonAndReadsAreSerialized()
    {
        using var f = new ProjectFixture(); await WorkflowShopAutomationWindowTests.ReadyHans(f);
        await f.Model.RefreshShopFolderAvailabilityAsync(); var row = Assert.Single(f.Model.Projects);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = false; var wronglyEnabled = false;
        row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(row.CanOpenShopFolder) && row.CanOpenShopFolder) wronglyEnabled = true; };
        var first = f.Model.RefreshShopFolderAvailabilityAsync(async (_, _, _, _) => { started.TrySetResult(); return await release.Task; });
        await started.Task.WaitAsync(Token);
        var second = f.Model.RefreshShopFolderAvailabilityAsync((_, _, _, _) => { secondStarted = true; return Task.FromResult(false); });
        Assert.False(secondStarted); Assert.False(f.Model.IsBusy); // A slow share does not disable editing.
        release.TrySetResult(true); await first; await second;
        Assert.True(secondStarted); Assert.False(wronglyEnabled); Assert.False(row.CanOpenShopFolder);
    }

    [AvaloniaFact]
    public async Task ChangedRootInvalidatesPendingResultAndUnchangedNotificationsDoNotRestartProbe()
    {
        using var f = new ProjectFixture(); await WorkflowShopAutomationWindowTests.ReadyHans(f); await f.Model.RefreshShopFolderAvailabilityAsync();
        var root = f.Model.ShopRoot!; var row = Assert.Single(f.Model.Projects);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously); CancellationToken requestToken = default;
        var check = f.Model.RefreshShopFolderAvailabilityAsync(async (_, _, _, token) => { requestToken = token; started.TrySetResult(); return await release.Task; });
        await started.Task.WaitAsync(Token);
        await f.Model.SaveShopRootAsync(root, root, Token); Assert.False(requestToken.IsCancellationRequested);
        var nextRoot = Path.Combine(f.DirectoryPath, "another-shop"); await f.Model.SaveShopRootAsync(root, nextRoot, Token);
        Assert.True(requestToken.IsCancellationRequested); Assert.StartsWith(nextRoot, row.ShopFolderPath);
        release.TrySetResult(true); await check; await f.Model.RefreshShopFolderAvailabilityAsync();
        Assert.False(row.CanOpenShopFolder); Assert.False(Directory.Exists(nextRoot)); Assert.Null(f.Model.Error);
    }

    [AvaloniaFact]
    public async Task UnavailableOrForeignFolderDisablesWithoutAnErrorDialogAndOwnEditedFolderCanBeOpened()
    {
        using var f = new ProjectFixture(); await WorkflowShopAutomationWindowTests.ReadyHans(f);
        var row = Assert.Single(f.Model.Projects);
        await f.Model.RefreshShopFolderAvailabilityAsync((_, _, _, _) => throw new IOException("share unavailable"));
        Assert.False(row.CanOpenShopFolder); Assert.Contains("недоступна", row.ShopFolderHint); Assert.Null(f.Model.Error);
        var transfer = await f.Model.PrepareShopTransferAsync(_ => Task.CompletedTask); Assert.True(transfer!.AllPrepared); Assert.True(row.CanOpenShopFolder);
        var path = row.ShopFolderPath!; await File.WriteAllTextAsync(Path.Combine(path, "operator-note.txt"), "keep", Token);
        await f.Model.RefreshShopFolderAvailabilityAsync(); Assert.True(row.CanOpenShopFolder);
        Assert.Equal(path, await f.Model.ShopFolderToOpenAsync(row, Token));
        var receipt = Path.Combine(path, ".journal-next-task.json");
        await using (var edit = new FileStream(receipt, FileMode.Open, FileAccess.Write, FileShare.None))
        { edit.SetLength(0); await edit.WriteAsync("{}"u8.ToArray(), Token); }
        await f.Model.RefreshShopFolderAvailabilityAsync();
        Assert.False(row.CanOpenShopFolder); Assert.Null(f.Model.Error); Assert.True(File.Exists(Path.Combine(path, "operator-note.txt")));
    }

    [AvaloniaFact]
    public async Task DetachCancelsCheckAndLateResultDoesNotChangeRows()
    {
        using var f = new ProjectFixture(); await WorkflowShopAutomationWindowTests.ReadyHans(f); await f.Model.RefreshShopFolderAvailabilityAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously); var row = Assert.Single(f.Model.Projects);
        var check = f.Model.RefreshShopFolderAvailabilityAsync(async (_, _, _, _) => { started.TrySetResult(); return await release.Task; });
        await started.Task.WaitAsync(Token); f.Model.Detach(); f.Model.Detach(); release.TrySetResult(true); await check;
        Assert.False(row.CanOpenShopFolder);
    }

    private static async Task Until(Func<bool> ready)
    { for (var i = 0; i < 500 && !ready(); i++) { await Task.Delay(10, Token); Dispatcher.UIThread.RunJobs(); } Assert.True(ready()); }
}
