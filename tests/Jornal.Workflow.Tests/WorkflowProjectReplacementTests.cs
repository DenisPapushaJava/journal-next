using Jornal.Workflow.Core;
using Jornal.Workflow.Desktop;
using Jornal.Workflow.Infrastructure;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed class WorkflowProjectReplacementTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EditorReplacesFilledProjectAndRestoreKeepsIndependentCheckboxes(bool calculated)
    {
        using var fixture = new ProjectFixture();
        await fixture.InitializeAsync();
        var original = await fixture.AddAsync();
        await File.WriteAllBytesAsync(original.NativePath!, [42], Token);
        await fixture.Model.SetPlannedProjectBendingAsync(original.Id, true);

        if (calculated)
        {
            await ProjectFixture.WriteAsync(original);
            await fixture.AcceptAsync();
            fixture.Model.Blcb = "010121";
            await fixture.Model.SaveHeaderCommand.ExecuteAsync(null);
            var order = Assert.Single((await fixture.Store.ReadAsync(Token)).Orders);
            await fixture.Store.WriteOrderAsync(order.Id, order.Version, book => WorkflowChanges.RecordProjectHandoffs(
                book, order.Id, order.Version, [original.Id], order.TechnologistId, DateTimeOffset.UtcNow), Token);
            await fixture.Model.ReloadCommand.ExecuteAsync(null);
        }

        var before = Assert.Single((await fixture.Store.ReadAsync(Token)).Orders);
        var old = Assert.Single(before.Projects);
        var editor = Assert.IsType<WorkflowProjectEditorViewModel>(fixture.Model.CreateProjectEditor(original.Id));
        editor.Machine = editor.Machines.Single(machine => machine.Name == "HansLaser");
        editor.Thickness = "8";
        Assert.Equal(calculated, editor.UsesReplacement);
        if (calculated) Assert.Contains("передан в цех", editor.Notice);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(editor.Error);
        Assert.True(editor.WasSaved);

        var orderAfter = Assert.Single((await fixture.Store.ReadAsync(Token)).Orders);
        var next = Assert.Single(orderAfter.IncludedProjects);
        var archived = Assert.Single(orderAfter.Projects, project => project.IsDeleted);
        Assert.Equal(before.Version + 1, orderAfter.Version);
        Assert.Equal(original.Id, archived.Id);
        Assert.NotEqual(original.Id, next.Id);
        Assert.Equal(original.ItemId, next.ItemId);
        Assert.Equal(original.Variant + 1, next.Variant);
        Assert.Equal(editor.Machine.Id, next.MachineId);
        Assert.Equal(8, next.ThicknessMm);
        Assert.EndsWith(".Dsp", next.NativePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.GetDirectoryName(Path.GetDirectoryName(original.NativePath)), Path.GetDirectoryName(Path.GetDirectoryName(next.NativePath)));
        Assert.True(next.HasPlannedBending);
        Assert.True(Directory.Exists(Path.Combine(Path.GetDirectoryName(next.NativePath!)!, WorkflowBendingFiles.FolderName)));
        Assert.Equal(0, new FileInfo(next.NativePath!).Length);
        Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(original.NativePath!, Token));
        Assert.Equal(old.ShopHandoff, archived.ShopHandoff);
        Assert.Null(next.ShopHandoff);
        Assert.Equal(before.Specifications, orderAfter.Specifications);
        Assert.Equal(0, orderAfter.CuttingTotal);
        if (calculated)
        {
            Assert.True(File.Exists(Assert.Single(orderAfter.Specifications).Current.Report!.ArchivePath));
            Assert.True(File.Exists(ProjectFixture.ReportPath(original)));
        }
        Assert.Equal(next.Id, fixture.Model.SelectedProject!.Project.Id);

        await fixture.Model.SetProjectTrashAsync(original.Id, false);
        var restored = Assert.Single((await fixture.Store.ReadAsync(Token)).Orders);
        Assert.Equal(2, restored.ActiveProjects.Count());
        Assert.Equal(next.Id, Assert.Single(restored.IncludedProjects).Id);
        await fixture.Model.SetProjectIncludedAsync(original.Id, true);
        restored = Assert.Single((await fixture.Store.ReadAsync(Token)).Orders);
        Assert.Equal(new[] { original.Id, next.Id }, restored.IncludedProjects.Select(p => p.Id));
        await fixture.Model.SetProjectIncludedAsync(next.Id, false);
        Assert.Equal(original.Id, Assert.Single(Assert.Single((await fixture.Store.ReadAsync(Token)).Orders).IncludedProjects).Id);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("changed")]
    [InlineData("unrelated")]
    public async Task RetryUsesStableIdAndKeepsNewerEdits(string interruption)
    {
        using var fixture = new ProjectFixture();
        await fixture.InitializeAsync();
        var original = await fixture.AddAsync();
        var first = await fixture.Store.ReadAsync(Token);
        var order = Assert.Single(first.Orders);
        var machine = first.Machines.Single(m => m.Name == "ГАР");
        var memory = new MemoryMdb { Book = first };
        var posted = new List<Guid>();

        async Task<WorkflowAccessResponse> Send(WorkflowAccessRequest request, CancellationToken token)
        {
            if (request.Operation != WorkflowAccessOperation.Apply)
                return await memory.SendAsync(request, token);
            var value = Assert.Single(request.Patch!.Orders).Value!;
            posted.Add(Assert.Single(value.ActiveProjects).Id);
            if (posted.Count == 1)
            {
                if (interruption == "before") throw new WorkflowOutcomeUnknownException();
                if (interruption == "after") memory.LoseNextWriteReply = true;
                if (interruption is "changed" or "unrelated")
                {
                    var updated = interruption == "changed"
                        ? WorkflowProjects.SetIncluded(first, order.Id, order.Version, original.Id, false, order.TechnologistId, DateTimeOffset.UtcNow)
                        : WorkflowChanges.UpdateOrder(first, order.Id, order.Version, order.ManagerId, order.TechnologistId,
                            "010122", order.TechnologistId, DateTimeOffset.UtcNow);
                    memory.Book = updated with { Version = first.Version + 1 };
                }
            }
            return await memory.SendAsync(request, token);
        }

        WorkflowProjectReplacement Open() => new(new WorkflowMdbStore(Path.Combine(fixture.DirectoryPath, "test.mdb"),
            new Transport(Send), memory.Id), null, fixture.DirectoryPath, order.Id, original.Id, order.TechnologistId);
        var replacement = Open();
        var source = WorkflowProjectReplacementSource.Capture(order, original);
        ProjectReplacementResult result;
        if (interruption == "before")
        {
            await Assert.ThrowsAsync<WorkflowOutcomeUnknownException>(() => replacement.SaveAsync(source, machine, 8, Token));
            replacement = Open();
            Assert.Equal(Assert.Single(posted), replacement.ReadPending()!.Id);
        }
        result = await replacement.SaveAsync(source, machine, 8, Token);
        Assert.Null(replacement.ReadPending());
        Assert.Single(posted.Distinct());
        Assert.Equal(interruption is "before" or "unrelated" ? 2 : 1, posted.Count);
        var saved = Assert.Single(memory.Book.Orders);
        if (interruption == "changed")
        {
            Assert.False(result.Confirmed);
            Assert.Equal(original.Id, Assert.Single(saved.ActiveProjects).Id);
            Assert.Empty(saved.IncludedProjects);
            return;
        }

        Assert.True(result.Confirmed);
        var next = Assert.Single(saved.ActiveProjects);
        Assert.Equal(result.ProjectId, next.Id);
        Assert.Equal(posted[0], next.Id);
        Assert.Equal(interruption == "unrelated" ? "010122" : order.Blcb, saved.Blcb);
        Assert.Equal(original.Id, Assert.Single(saved.Projects, project => project.IsDeleted).Id);
        Assert.Equal(next.Id, Assert.Single(saved.IncludedProjects).Id);
        Assert.True(File.Exists(next.NativePath));
    }

    private sealed class Transport(Func<WorkflowAccessRequest, CancellationToken, Task<WorkflowAccessResponse>> send)
        : IWorkflowAccessTransport
    {
        public Task<WorkflowAccessResponse> SendAsync(WorkflowAccessRequest request, CancellationToken token = default) => send(request, token);
    }
}
