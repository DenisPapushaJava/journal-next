using System.Security.Cryptography;
using System.Text.Json;
using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed class ProjectMaintenanceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DirectoryMoveHasNoOwnOpenNativeHandleAndRevalidatesTheFileBeforeCommitting()
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); var project = await f.AddAsync();
        var book = await f.Store.ReadAsync(Token); var order = book.Orders.Single(); var moved = false;
        var service = new WorkflowProjectMaintenance(f.Store, (source, target) =>
        {
            var native = Directory.GetFiles(source).Single(p => Path.GetExtension(p) == ".rcam");
            // An exclusive open proves that the service released its own handle before moving the folder.
            using (var external = new FileStream(native, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                external.WriteByte(42);
            Directory.Move(source, target); moved = true;
        });
        var error = await Assert.ThrowsAsync<ProjectFileFailure>(() => service.RenameAsync(order.Id, order.Version, project.Id,
            project.MachineId, 8, order.TechnologistId, Token));
        Assert.True(moved); Assert.Equal(ProjectFileFailureKind.Unsafe, error.Kind);
        var pending = (await f.Store.ReadAsync(Token)).Orders.Single().Projects.Single();
        Assert.NotNull(pending.Rename); Assert.Equal(project.Name, pending.Name);
        Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(pending.Rename.NativePath, Token));
    }

    [Theory]
    [InlineData("Лазер", 8, ".rcam")]
    [InlineData("Плазма", 6, ".rcam")]
    [InlineData("Газо-кислородная", 6, ".rcam")]
    [InlineData("HansLaser", 4, ".Dsp")]
    [InlineData("ГАР", 6, ".dig")]
    [InlineData("Труборез", 6, ".aucb")]
    public async Task EmptyProjectWithAttachmentsCanChangeParametersAndKeepsIdentityAndFiles(string machine, int thickness, string extension)
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); var original = await f.AddAsync();
        await f.Model.SetPlannedProjectBendingAsync(original.Id, true); Assert.Null(f.Model.Error);
        var source = Path.GetDirectoryName(original.NativePath!)!;
        var drawing = Path.Combine("Чертежи", "Деталь.dxf");
        var bending = Path.Combine(WorkflowBendingFiles.FolderName, "Эскиз.txt");
        Directory.CreateDirectory(Path.Combine(source, "Чертежи"));
        await File.WriteAllTextAsync(Path.Combine(source, drawing), "Чертёж", Token);
        await File.WriteAllTextAsync(Path.Combine(source, bending), "Гибка", Token);
        await ProjectFixture.WriteAsync(original);
        var report = Path.GetFileName(ProjectFixture.ReportPath(original));
        var reportBytes = await File.ReadAllBytesAsync(ProjectFixture.ReportPath(original), Token);
        var book = await f.Store.ReadAsync(Token); var order = book.Orders[0]; var target = book.Machines.Single(m => m.Name == machine);
        var changed = await new WorkflowProjectMaintenance(f.Store).RenameAsync(order.Id, order.Version, original.Id,
            target.Id, thickness, order.TechnologistId, Token);
        var project = Assert.Single(changed.Orders[0].Projects);
        Assert.Equal(original.Id, project.Id); Assert.Equal(original.ItemId, project.ItemId); Assert.Equal(original.CreatedAt, project.CreatedAt);
        Assert.Equal(original.Variant, project.Variant); Assert.Equal(thickness, project.ThicknessMm); Assert.Equal(target.Id, project.MachineId);
        Assert.Null(project.Rename); Assert.Equal(WorkflowProjectNames.Name(target, thickness, original.CreatedAt), project.Name);
        Assert.Equal(project.Name, Path.GetFileName(Path.GetDirectoryName(project.NativePath)));
        Assert.Equal(project.Name + extension, Path.GetFileName(project.NativePath));
        Assert.Equal(0, new FileInfo(project.NativePath!).Length);
        Assert.True(project.HasPlannedBending);
        var newFolder = Path.GetDirectoryName(project.NativePath!)!;
        Assert.Equal("Чертёж", await File.ReadAllTextAsync(Path.Combine(newFolder, drawing), Token));
        Assert.Equal("Гибка", await File.ReadAllTextAsync(Path.Combine(newFolder, bending), Token));
        Assert.Equal(reportBytes, await File.ReadAllBytesAsync(Path.Combine(newFolder, report), Token));
        Assert.False(File.Exists(Path.Combine(newFolder, Path.GetFileName(original.NativePath!))));
        Assert.False(Directory.Exists(Path.GetDirectoryName(original.NativePath)));
        Assert.Single(Directory.GetFiles(Path.Combine(book.ProjectRoot!, ".workflow-names")));
        // The persistent ownership receipt permits a second correction, without fabricating another project.
        changed = await new WorkflowProjectMaintenance(f.Store).RenameAsync(order.Id, changed.Orders[0].Version,
            original.Id, target.Id, thickness + 1, order.TechnologistId, Token);
        Assert.Single(changed.Orders[0].Projects); Assert.Equal(thickness + 1, changed.Orders[0].Projects[0].ThicknessMm);
    }

    [Fact]
    public async Task NonemptyNativeFileCannotBeRenamedAndDoesNotLeaveAnIntent()
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); var project = await f.AddAsync();
        await File.WriteAllBytesAsync(project.NativePath!, [42], Token);
        var before = await f.Store.ReadAsync(Token); var order = before.Orders[0];
        var error = await Assert.ThrowsAsync<ProjectFileFailure>(() => new WorkflowProjectMaintenance(f.Store).RenameAsync(
            order.Id, order.Version, project.Id, project.MachineId, 8, order.TechnologistId, Token));
        Assert.Equal(ProjectFileFailureKind.Unsafe, error.Kind);
        var after = await f.Store.ReadAsync(Token); Assert.Equal(before.Version, after.Version);
        Assert.Null(after.Orders[0].Projects[0].Rename);
        Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(project.NativePath!, Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingEntryWithNewNativeNameBlocksBeforeWritingIntent(bool directory)
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); var project = await f.AddAsync();
        var before = await f.Store.ReadAsync(Token); var order = before.Orders[0];
        var machine = before.Machines.Single(m => m.Name == "ГАР");
        var plan = WorkflowProjects.ProposeRename(project, machine, project.ThicknessMm, order.TechnologistId, DateTimeOffset.UtcNow);
        var collision = Path.Combine(Path.GetDirectoryName(project.NativePath!)!, Path.GetFileName(plan.NativePath));
        if (directory) Directory.CreateDirectory(collision);
        var preserved = directory ? Path.Combine(collision, "Чертёж.dxf") : collision;
        await File.WriteAllTextAsync(preserved, "Существующий файл", Token);
        var error = await Assert.ThrowsAsync<ProjectFileFailure>(() => new WorkflowProjectMaintenance(f.Store).RenameAsync(
            order.Id, order.Version, project.Id, machine.Id, project.ThicknessMm, order.TechnologistId, Token));
        Assert.Equal(ProjectFileFailureKind.Collision, error.Kind);
        Assert.Equal("Существующий файл", await File.ReadAllTextAsync(preserved, Token));
        Assert.Equal(0, new FileInfo(project.NativePath!).Length);
        Assert.Equal(before.Version, (await f.Store.ReadAsync(Token)).Version);
    }

    [Fact]
    public async Task ExistingDestinationIsNeverOverwritten()
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); var project = await f.AddAsync();
        var before = await f.Store.ReadAsync(Token); var order = before.Orders[0];
        var plan = WorkflowProjects.ProposeRename(project, before.Machines.Single(m => m.Id == project.MachineId), 8, order.TechnologistId, DateTimeOffset.UtcNow);
        var target = Path.GetDirectoryName(plan.NativePath)!; Directory.CreateDirectory(target);
        var sentinel = Path.Combine(target, "чужой файл.txt"); await File.WriteAllTextAsync(sentinel, "Не менять", Token);
        var error = await Assert.ThrowsAsync<ProjectFileFailure>(() => new WorkflowProjectMaintenance(f.Store).RenameAsync(
            order.Id, order.Version, project.Id, project.MachineId, 8, order.TechnologistId, Token));
        Assert.Equal(ProjectFileFailureKind.Collision, error.Kind);
        Assert.Equal("Не менять", await File.ReadAllTextAsync(sentinel, Token)); Assert.True(File.Exists(project.NativePath));
        Assert.Equal(before.Version, (await f.Store.ReadAsync(Token)).Version);
    }

    [Fact]
    public async Task OpenNativeFileBlocksBeforeAnyIntentAndExplicitRetryWorksAfterItCloses()
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); var project = await f.AddAsync();
        var book = await f.Store.ReadAsync(Token); var order = book.Orders[0];
        using (var opened = new FileStream(project.NativePath!, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var failure = await Assert.ThrowsAsync<ProjectFileFailure>(() => new WorkflowProjectMaintenance(f.Store).RenameAsync(
                order.Id, order.Version, project.Id, project.MachineId, 8, order.TechnologistId, Token));
            if (OperatingSystem.IsWindows()) Assert.Equal(ProjectFileFailureKind.Busy, failure.Kind);
            Assert.Equal(book.Version, (await f.Store.ReadAsync(Token)).Version);
        }
        var saved = await new WorkflowProjectMaintenance(f.Store).RenameAsync(order.Id, order.Version, project.Id,
            project.MachineId, 8, order.TechnologistId, Token);
        Assert.Equal(8, saved.Orders[0].Projects[0].ThicknessMm); Assert.Null(saved.Orders[0].Projects[0].Rename);
    }

    [Fact]
    public async Task SharingViolationAfterFileRenameHasDurableIntentAndCanResumeAfterReopening()
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); var project = await f.AddAsync();
        const string attachment = "Чертёж.dxf";
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(project.NativePath!)!, attachment), "Рабочие данные", Token);
        var before = await f.Store.ReadAsync(Token); var order = before.Orders[0]; var attempts = 0;
        var service = new WorkflowProjectMaintenance(f.Store, (_, _) =>
        {
            // Prove that filesystem work does not hold the workspace lease.
            using var lease = new FileStream(f.Store.FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            attempts++; throw new IOException("Synthetic Windows sharing violation", unchecked((int)0x80070020));
        });
        var failure = await Assert.ThrowsAsync<ProjectFileFailure>(() => service.RenameAsync(order.Id, order.Version,
            project.Id, project.MachineId, 8, order.TechnologistId, Token));
        Assert.Equal(ProjectFileFailureKind.Busy, failure.Kind); Assert.Equal(1, attempts);
        var interrupted = await f.Store.ReadAsync(Token); var old = interrupted.Orders[0]; var pending = old.Projects[0].Rename!;
        Assert.Equal(project.Name, old.Projects[0].Name); Assert.NotNull(pending);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(project.NativePath)!, Path.GetFileName(pending.NativePath))));
        Assert.Throws<WorkflowValidationException>(() => WorkflowProjects.SetTrash(interrupted, old.Id, old.Version, project.Id, true, old.TechnologistId, DateTimeOffset.UtcNow));
        Assert.Throws<WorkflowValidationException>(() => WorkflowChanges.MoveOrderToTrash(interrupted, old.Id, old.Version, old.TechnologistId, DateTimeOffset.UtcNow));
        await f.Model.ReloadCommand.ExecuteAsync(null); Assert.True(f.Model.HasPendingEdits);
        var editor = f.Model.CreateProjectEditor(project.Id)!; Assert.False(editor.CanEdit); Assert.Equal("8", editor.Thickness);
        await editor.SaveCommand.ExecuteAsync(null); Assert.True(editor.WasSaved); Assert.Null(editor.Error);
        var after = await f.Store.ReadAsync(Token); Assert.Null(after.Orders[0].Projects[0].Rename);
        Assert.True(File.Exists(after.Orders[0].Projects[0].NativePath)); Assert.False(f.Model.HasPendingEdits);
        var savedFolder = Path.GetDirectoryName(after.Orders[0].Projects[0].NativePath!)!;
        Assert.Equal("Рабочие данные", await File.ReadAllTextAsync(Path.Combine(savedFolder, attachment), Token));
        Assert.Single(after.Orders[0].Projects);
    }

    [Fact]
    public async Task FailureAfterFolderMoveRecoversUsingOwnershipReceiptWithoutMovingAgain()
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); var project = await f.AddAsync();
        var book = await f.Store.ReadAsync(Token); var order = book.Orders[0]; FileStream? blockedCommit = null;
        try
        {
            var service = new WorkflowProjectMaintenance(f.Store, (source, target) =>
            {
                Directory.Move(source, target);
                blockedCommit = new(f.Store.FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            });
            await Assert.ThrowsAsync<ProjectFileFailure>(() => service.RenameAsync(order.Id, order.Version, project.Id,
                project.MachineId, 8, order.TechnologistId, Token));
        }
        finally { blockedCommit?.Dispose(); }
        book = await f.Store.ReadAsync(Token); order = book.Orders[0]; Assert.NotNull(order.Projects[0].Rename);
        Assert.False(Directory.Exists(Path.GetDirectoryName(project.NativePath)));
        var finished = await new WorkflowProjectMaintenance(f.Store, (_, _) => throw new InvalidOperationException("Must not move twice"))
            .RenameAsync(order.Id, order.Version, project.Id, project.MachineId, 8, order.TechnologistId, Token);
        Assert.Null(finished.Orders[0].Projects[0].Rename); Assert.True(File.Exists(finished.Orders[0].Projects[0].NativePath));
    }

    [Fact]
    public async Task StaleEditorCannotTouchFilesAndCalculatedProjectCannotBeRenamed()
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); var project = await f.AddAsync();
        var editor = f.Model.CreateProjectEditor(project.Id)!; editor.Thickness = "8";
        var book = await f.Store.ReadAsync(Token); var order = book.Orders[0];
        await f.Store.WriteOrderAsync(order.Id, order.Version, w => WorkflowChanges.UpdateOrder(w, order.Id, order.Version,
            order.ManagerId, order.TechnologistId, "123", order.TechnologistId, DateTimeOffset.UtcNow), Token);
        await editor.SaveCommand.ExecuteAsync(null); Assert.False(editor.WasSaved); Assert.Contains("изменились", editor.Error);
        Assert.Equal("8", editor.Thickness); Assert.True(File.Exists(project.NativePath));
        await f.Model.ReloadCommand.ExecuteAsync(null); await ProjectFixture.WriteAsync(project); await f.AcceptAsync();
        Assert.Null(f.Model.CreateProjectEditor(project.Id));
    }

    [Fact]
    public async Task TrashPreservesEveryFileAndHistoryAndDoesNotSilentlyChooseAnAlternative()
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); var a = await f.AddAsync(); await ProjectFixture.WriteAsync(a); await f.AcceptAsync();
        var b = await f.AddAsync("Плазма", redo: true); await ProjectFixture.WriteAsync(b, 20000); await f.AcceptAsync();
        var before = await f.Store.ReadAsync(Token); var hashes = Hashes(before.ProjectRoot!);
        f.Model.ResultText = "Ручной текст письма\n";
        await f.Model.SetProjectTrashAsync(a.Id, true); Assert.Null(f.Model.Error);
        var order = (await f.Store.ReadAsync(Token)).Orders[0]; Assert.Equal(0, order.CuttingTotal);
        Assert.Equal(1, order.PendingProjectCount); Assert.Equal(a.Id, order.Items[0].CurrentProjectId);
        Assert.Equal(2, order.Specifications.Length); Assert.Single(f.Model.Drafts); Assert.True(f.Model.ResultIsStale);
        Assert.Equal("Ручной текст письма\n", f.Model.ResultText); Assert.Equal(hashes, Hashes(before.ProjectRoot!));
        var review = await f.ReviewAsync(); Assert.DoesNotContain(review.Candidates, c => c.Project.Id == a.Id);
        f.Model.SelectedProject = f.Model.Projects.Single(p => p.Project.Id == b.Id);
        await f.Model.SelectProjectForTotalCommand.ExecuteAsync(null); Assert.Null(f.Model.Error);
        await f.Model.SetProjectTrashAsync(a.Id, false); Assert.Null(f.Model.Error);
        order = (await f.Store.ReadAsync(Token)).Orders[0]; Assert.Equal(b.Id, order.Items[0].CurrentProjectId); Assert.Equal(2105, order.CuttingTotal);
        Assert.Equal(hashes, Hashes(before.ProjectRoot!)); Assert.Equal(2, f.Model.Drafts.Count);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task TrashAndRestoreDoNotNeedThePhysicalFolderAndTrashIsNeverIncluded(bool included)
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); var p = await f.AddAsync();
        if (!included) await f.Model.SetProjectIncludedAsync(p.Id, false);
        var source = Path.GetDirectoryName(p.NativePath)!; var moved = source + "-перемещено-вручную"; Directory.Move(source, moved);
        await f.Model.SetProjectTrashAsync(p.Id, true); Assert.Null(f.Model.Error); Assert.Empty(f.Model.Projects);
        f.Model.ShowTrashedProjects = true;
        var trashed = Assert.Single(f.Model.Projects);
        Assert.False(trashed.IsIncluded); Assert.False(trashed.DisplayedIncluded); Assert.False(trashed.CanHitToggle);
        await f.Model.SetProjectTrashAsync(p.Id, false); Assert.Null(f.Model.Error); Assert.Single(f.Model.Projects);
        Assert.Equal(included, f.Model.Projects[0].IsIncluded); Assert.Equal(included, f.Model.Projects[0].DisplayedIncluded);
        Assert.False(Directory.Exists(source)); Assert.True(Directory.Exists(moved)); Assert.Equal(p.NativePath, f.Model.Projects[0].Project.NativePath);
    }

    [Fact]
    public async Task InclusionChangesTotalsCompletenessAndReportSearchWithoutDeletingOrLosingManualText()
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); var ready = await f.AddAsync();
        await ProjectFixture.WriteAsync(ready); await f.AcceptAsync(); var waiting = await f.AddAsync("Плазма");
        f.Model.ResultText = "Ручной результат";
        await f.Model.SetProjectIncludedAsync(waiting.Id, false); Assert.Null(f.Model.Error);
        var order = (await f.Store.ReadAsync(Token)).Orders[0]; Assert.Equal(0, order.PendingProjectCount); Assert.Equal(1105, order.CuttingTotal);
        Assert.Equal(2, f.Model.Projects.Count); Assert.Contains(f.Model.Projects, p => p.State == "Исключён из состава заявки");
        Assert.True(f.Model.ResultIsStale); Assert.Equal("Ручной результат", f.Model.ResultText);
        Assert.Single((await f.ReviewAsync()).Candidates);
        f.Model.GenerateResultCommand.Execute(null); Assert.Null(f.Model.Error); Assert.NotEmpty(f.Model.ResultText);
        await f.Model.SetProjectIncludedAsync(ready.Id, false); order = (await f.Store.ReadAsync(Token)).Orders[0];
        Assert.Equal(0, order.CuttingTotal); Assert.Equal(0, order.PendingProjectCount); Assert.Single(order.Specifications);
        Assert.True(File.Exists(ready.NativePath)); Assert.True(File.Exists(waiting.NativePath));
        await f.Model.SetProjectIncludedAsync(ready.Id, true); order = (await f.Store.ReadAsync(Token)).Orders[0]; Assert.Equal(1105, order.CuttingTotal);
        await f.Model.SetProjectIncludedAsync(waiting.Id, true); Assert.Equal(1, (await f.Store.ReadAsync(Token)).Orders[0].PendingProjectCount);
    }

    [Fact]
    public async Task SchemaSevenUpgradeKeepsProjectsAndSelectedVariantsAndBacksUpOriginal()
    {
        using var f = new ProjectFixture(); await f.InitializeAsync(); await f.AddAsync();
        var before = await f.Store.ReadAsync(Token); var path = Path.Combine(f.DirectoryPath, "schema7.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(before with { SchemaVersion = 7 }))!;
        foreach (var order in node["Orders"]!.AsArray())
        {
            foreach (var item in order!["Items"]!.AsArray()) item!.AsObject().Remove("IsIncluded");
            foreach (var project in order["Projects"]!.AsArray())
            { project!.AsObject().Remove("DeletedAt"); project.AsObject().Remove("DeletedBy"); project.AsObject().Remove("Rename"); }
        }
        var json = node.ToJsonString(); await File.WriteAllTextAsync(path, json, Token);
        var after = await new LocalWorkflowWorkspaceStore(path).ReadAsync(Token);
        Assert.Equal(WorkflowWorkspace.CurrentSchema, after.SchemaVersion); Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Orders[0].Projects[0], after.Orders[0].Projects[0]); Assert.True(after.Orders[0].Items[0].IsIncluded);
        Assert.Equal(json, await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(f.DirectoryPath, "schema7.json.*.bak")), Token));
    }

    private static string[] Hashes(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .Order().Select(path => Path.GetRelativePath(root, path) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
}
