using System.Globalization;
using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed class WorkflowProjectNameTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("en-US")]
    [InlineData("ru-RU")]
    public void FractionalNamesUseCommaForEveryMachineRegardlessOfCurrentCulture(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var at = new DateTimeOffset(2026, 11, 1, 12, 34, 56, TimeSpan.FromHours(3));
            foreach (var machine in WorkflowMachine.Defaults())
            {
                var name = WorkflowProjectNames.Name(machine, 1.250m, at);
                var units = machine.Name is "HansLaser" or "ГАР" ? "mm" : "мм";
                var prefix = machine.ImportProfile is null ? "" : "1,25 " + units + " ";
                Assert.Equal(prefix + "2026-11-01-123456--" + WorkflowProjectNames.Tag(machine), name);
                var integer = WorkflowProjectNames.Name(machine, 2m, at);
                Assert.Equal((machine.ImportProfile is null ? "" : "2 " + units + " ") +
                    "2026-11-01-123456--" + WorkflowProjectNames.Tag(machine), integer);
            }
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("Лазер", "2.5")]
    [InlineData("Лазер", "2,5")]
    [InlineData("Плазма", "2.5")]
    [InlineData("Газо-кислородная", "2.5")]
    [InlineData("HansLaser", "2.5")]
    [InlineData("ГАР", "2.5")]
    public async Task CreationVariantsAndEmptyProjectRenameKeepFolderFileAndDatabaseNamesConsistent(string machineName, string input)
    {
        using var f = new ProjectFixture(); await f.InitializeAsync();
        f.Model.AddProjectCommand.Execute(null);
        var machine = f.Model.ProjectMachines.Single(m => m.Name == machineName);
        f.Model.PlanMachine = machine; f.Model.PlanThickness = input;
        await f.Model.CreateProjectCommand.ExecuteAsync(null); Assert.Null(f.Model.Error);
        var original = f.Model.SelectedProject!.Project;
        Assert.Equal(2.5m, original.ThicknessMm);
        AssertPaths(original, machine, "2,5");

        f.Model.RedoProjectCommand.Execute(null); f.Model.PlanThickness = "1.5";
        await f.Model.CreateProjectCommand.ExecuteAsync(null); Assert.Null(f.Model.Error);
        var variant = f.Model.SelectedProject!.Project;
        Assert.Equal(original.ItemId, variant.ItemId); Assert.Equal(2, variant.Variant);
        Assert.Equal(1.5m, variant.ThicknessMm);
        AssertPaths(variant, machine, "1,5");

        var book = await f.Store.ReadAsync(Token); var order = Assert.Single(book.Orders);
        var changed = await new WorkflowProjectMaintenance(f.Store).RenameAsync(order.Id, order.Version, variant.Id,
            machine.Id, 1.25m, order.TechnologistId, Token);
        var renamed = Assert.Single(changed.Orders[0].Projects, p => p.Id == variant.Id);
        Assert.Equal(variant.CreatedAt, renamed.CreatedAt);
        Assert.Equal(variant.Name[(variant.Name.LastIndexOf("--", StringComparison.Ordinal) - 17)..],
            renamed.Name[(renamed.Name.LastIndexOf("--", StringComparison.Ordinal) - 17)..]);
        AssertPaths(renamed, machine, "1,25");
        Assert.False(Directory.Exists(Path.GetDirectoryName(variant.NativePath)));
        AssertPaths(original, machine, "2,5");
    }

    [Theory]
    [InlineData("мм")]
    [InlineData("mm")]
    public void AwjcRenameKeepsTheUnitsAndTimestampOfAnExistingProject(string units)
    {
        using var f = new MapSigningFixture("ГАР");
        var name = $"4 {units} 2026-10-29-121314--AWJC";
        var project = f.Project with { Name = name, NativePath = Path.Combine(f.Root, name, name + ".dig") };
        var machine = WorkflowMachine.Defaults().Single(m => m.Name == "ГАР");
        var plan = WorkflowProjects.ProposeRename(project, machine, 2.5m, f.Order.TechnologistId, DateTimeOffset.UtcNow);
        Assert.Equal($"2,5 {units} 2026-10-29-121314--AWJC", plan.Name);
        Assert.Equal(Path.Combine(f.Root, plan.Name, plan.Name + ".dig"), plan.NativePath);
    }

    [Fact]
    public async Task ServerPreparationUsesLatinAwjcUnitsAndARepeatKeepsTheOriginalPath()
    {
        using var f = new ProjectFixture(); await f.InitializeAsync();
        var book = await f.Store.ReadAsync(Token);
        var order = Assert.Single(book.Orders);
        var machine = book.Machines.Single(m => m.Name == "ГАР");
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 11, 12, 13, 12, 2, TimeSpan.FromHours(3));
        var project = await WorkflowProjectFiles.PrepareRemoteAsync(book.ProjectRoot!, order, "Заказчик", machine, 2.5m, null, id, at, Token);
        Assert.Equal("2,5 mm 2026-11-12-131202--AWJC", project.Name);
        AssertPaths(project, machine, "2,5");
        var repeated = await WorkflowProjectFiles.PrepareRemoteAsync(book.ProjectRoot!, order, "Заказчик", machine, 2.5m, null, id, at.AddSeconds(1), Token);
        Assert.Equal(project, repeated);
    }

    private static void AssertPaths(CuttingProject project, WorkflowMachine machine, string thickness)
    {
        Assert.StartsWith(thickness + (machine.Name is "HansLaser" or "ГАР" ? " mm " : " мм "), project.Name);
        Assert.Equal(project.Name, Path.GetFileName(Path.GetDirectoryName(project.NativePath)));
        Assert.Equal(project.Name + WorkflowProjectNames.Extension(machine), Path.GetFileName(project.NativePath));
        Assert.Equal(0, new FileInfo(project.NativePath!).Length);
    }
}
