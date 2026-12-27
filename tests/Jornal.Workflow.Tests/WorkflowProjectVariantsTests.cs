using System.IO.Compression;
using Jornal.Workflow.Core;
using Jornal.Workflow.Desktop;
using Jornal.Workflow.Infrastructure;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed class WorkflowProjectVariantsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<(CuttingProject First, CuttingProject Second)> AddVariants(ProjectFixture f)
    {
        await f.InitializeAsync();
        var first = await f.AddAsync();
        await ProjectFixture.WriteAsync(first);
        await f.AcceptAsync();
        var second = await f.AddAsync("Плазма", redo: true);
        f.Model.Blcb = "БЛЦБ-000012";
        await f.Model.SaveHeaderCommand.ExecuteAsync(null);
        Assert.Null(f.Model.Error);
        return (first, second);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task EarlierOrderKeepsOnlyThePreviouslyCountedVariant(bool positionIncluded, bool selectSecond)
    {
        using var f = new ProjectFixture();
        var (first, second) = await AddVariants(f);
        var book = await f.Store.ReadAsync(Token);
        var original = Assert.Single(book.Orders);
        var chosen = selectSecond ? second.Id : first.Id;
        var legacy = original with { Items = [original.Items[0] with { CurrentProjectId = chosen, IsIncluded = positionIncluded }] };
        var rows = WorkflowMdbMapping.Flatten(book with { Orders = [legacy] });
        foreach (var row in rows["cutting_projects"].Values)
        {
            Assert.Null(row.Values["project_inclusion"]);
            row.Values.Remove("project_inclusion");
        }

        var loaded = Assert.Single(WorkflowMdbMapping.Orders(rows));
        Assert.Equal(positionIncluded ? [chosen] : [], loaded.IncludedProjects.Select(p => p.Id));
        Assert.All(loaded.Projects, p => Assert.Equal(ProjectInclusion.Inherited, p.Inclusion));
    }

    [Fact]
    public async Task BothVariantsContributeToTheSameLetterZipAndWorkshopPlan()
    {
        using var f = new ProjectFixture();
        var (first, second) = await AddVariants(f);
        var rows = f.Model.Projects.ToDictionary(p => p.Project.Id);
        Assert.Equal("1-1", rows[first.Id].Position);
        Assert.Equal("1-2", rows[second.Id].Position);
        Assert.All(rows.Values, row => Assert.True(row.ShowInclusionToggle));
        Assert.True(rows[first.Id].DisplayedIncluded);
        Assert.False(rows[second.Id].DisplayedIncluded);
        Assert.True(f.Model.CanSendToWork);
        Assert.True(f.Model.CanGenerateResult);

        await ProjectFixture.WriteAsync(second, 20000);
        await f.Model.SetProjectIncludedAsync(second.Id, true);
        Assert.Null(f.Model.Error);
        Assert.True(rows[first.Id].DisplayedIncluded);
        Assert.True(rows[second.Id].DisplayedIncluded);
        Assert.False(f.Model.CanSendToWork);
        var review = Assert.IsType<WorkflowReportReviewViewModel>(await f.Model.CalculateOrderAsync(Token));
        Assert.True(f.Model.CompleteCalculation(review), f.Model.CalculationNotice);
        f.Model.GenerateResultCommand.Execute(null);
        Assert.Contains("ЛАЗЕР", f.Model.ResultText);
        Assert.Contains("ПЛАЗМА", f.Model.ResultText);

        var book = await f.Store.ReadAsync(Token);
        var order = Assert.Single(book.Orders);
        Assert.Equal(3210, order.CuttingTotal);
        var package = await WorkflowLetterAttachments.BuildAsync(order, book.Machines, [], true, _ => Task.CompletedTask, Token);
        using (var zip = ZipFile.OpenRead(package.Path))
            Assert.Equal(new[] { Path.GetFileName(ProjectFixture.ReportPath(first)), Path.GetFileName(ProjectFixture.ReportPath(second)) }.Order(),
                zip.Entries.Select(e => e.Name).Order());
        var folders = WorkflowShopFolderPaths.Plan(Path.Combine(f.DirectoryPath, "shop"), order, book.Employees, book.Customers, book.Machines);
        Assert.Equal(new[] { first.Id, second.Id }, folders.Select(folder => folder.ProjectId));
        var marked = WorkflowChanges.RecordShopHandoff(book, order.Id, order.Version, order.TechnologistId, DateTimeOffset.UtcNow).Orders.Single();
        Assert.All(marked.Projects, p => Assert.NotNull(p.ShopHandoff));

        await f.Model.SetProjectIncludedAsync(first.Id, false);
        await f.Model.ReloadCommand.ExecuteAsync(null);
        Assert.False(f.Model.Projects.Single(p => p.Project.Id == first.Id).DisplayedIncluded);
        Assert.True(f.Model.Projects.Single(p => p.Project.Id == second.Id).DisplayedIncluded);
        Assert.Equal(2105, (await f.Store.ReadAsync(Token)).Orders.Single().CuttingTotal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoringAVariantLeavesItUncheckedAndKeepsTheOtherProjectAndZip(bool previouslyIncluded)
    {
        using var f = new ProjectFixture();
        var (first, second) = await AddVariants(f);
        if (previouslyIncluded) await f.Model.SetProjectIncludedAsync(second.Id, true);
        await f.Model.SetProjectTrashAsync(second.Id, true);
        f.Model.GenerateResultCommand.Execute(null);
        var text = f.Model.ResultText;
        Assert.NotEmpty(text);
        var book = await f.Store.ReadAsync(Token);
        var before = Assert.Single(book.Orders);
        var zip = await WorkflowLetterAttachments.BuildAsync(before, book.Machines, [], true, _ => Task.CompletedTask, Token);
        var contents = await File.ReadAllBytesAsync(zip.Path, Token);

        await f.Model.SetProjectTrashAsync(second.Id, false);
        var after = Assert.Single((await f.Store.ReadAsync(Token)).Orders);
        Assert.Null(f.Model.Error);
        Assert.Equal(first.Id, Assert.Single(after.IncludedProjects).Id);
        Assert.False(f.Model.Projects.Single(p => p.Project.Id == second.Id).DisplayedIncluded);
        Assert.Equal(text, f.Model.ResultText);
        Assert.False(f.Model.ResultIsStale);
        Assert.True(f.Model.CanOpenLetterAttachments);
        var opened = await WorkflowLetterAttachments.BuildAsync(after, book.Machines, [], true, _ => Task.CompletedTask, Token);
        Assert.Equal(zip.Path, opened.Path);
        Assert.Equal(contents, await File.ReadAllBytesAsync(opened.Path, Token));
        Assert.Equal(WorkflowShopHandoff.Hash(before), WorkflowShopHandoff.Hash(after));
    }

    [Fact]
    public async Task EarlierRemoteSchemaRejectsIndependentChangeBeforeSendingWrite()
    {
        using var f = new ProjectFixture();
        var (first, second) = await AddVariants(f);
        var book = await f.Store.ReadAsync(Token);
        var original = Assert.Single(book.Orders);
        var remote = new ReadOnlyLegacyTransport(book);
        var store = new WorkflowMdbStore(Path.Combine(f.DirectoryPath, "mock.mdb"), remote, remote.DatabaseId);
        var error = await Assert.ThrowsAsync<WorkflowValidationException>(() => store.WriteOrderAsync(original.Id,
            original.Version, w => WorkflowProjects.SetIncluded(w, original.Id, original.Version, second.Id,
                true, original.TechnologistId, DateTimeOffset.UtcNow), Token));
        Assert.Contains("Обновите", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, remote.Writes);
        Assert.Equal(first.Id, Assert.Single(original.IncludedProjects).Id);
    }

    private sealed class ReadOnlyLegacyTransport(WorkflowWorkspace book) : IWorkflowAccessTransport
    {
        public Guid DatabaseId { get; } = Guid.NewGuid();
        public int Writes { get; private set; }

        public Task<WorkflowAccessResponse> SendAsync(WorkflowAccessRequest request, CancellationToken token = default)
        {
            if (request.Operation == WorkflowAccessOperation.Apply) Writes++;
            Assert.Equal(WorkflowAccessOperation.ReadOrders, request.Operation);
            return Task.FromResult(new WorkflowAccessResponse(1, DatabaseId, book.Version, book.Version,
                WorkflowCatalog.From(book), book.Orders, OfficeSchemaVersion: WorkflowMdbSchema.PlannedBendingVersion));
        }
    }

    [Fact]
    public void SchemaUpgradeAndOperationFiltersSupportBothOldAndIndividualMembership()
    {
        Assert.Contains("ALTER TABLE [cutting_projects] ADD COLUMN [project_inclusion] LONG",
            WorkflowMdbSchema.UpgradeSql(WorkflowMdbSchema.PlannedBendingVersion));
        var filter = new WorkflowReadQuery(Filter: new(WithBending: true, WithChamfer: true));
        Assert.DoesNotContain("project_inclusion", WorkflowMdbQueries.Build(filter, schemaVersion: WorkflowMdbSchema.PlannedBendingVersion).Count);
        var updated = WorkflowMdbQueries.Build(filter).Count;
        Assert.Contains("fp.[project_inclusion]=1", updated);
        Assert.Contains("fp.[project_inclusion] IS NULL", updated);
        Assert.Contains("sel.[project_id]=fs.[id]", updated);
    }
}
