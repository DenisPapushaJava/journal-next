using System.Globalization;
using System.Text.Json.Serialization;

namespace Jornal.Workflow.Core;

public sealed record WorkflowOrderItem(Guid Id, int Number, Guid CurrentProjectId)
{
    public int ReviewedThroughVariant { get; init; } = 1;
    public bool IsIncluded { get; init; } = true;
}
public enum ProjectInclusion { Inherited, Included, Excluded }

// Specification ID equals project ID. A prepared project has no specification until its first accepted calculation.
public sealed record CuttingProject(Guid Id, Guid ItemId, int Variant, Guid MachineId,
    decimal ThicknessMm, string Name, string? NativePath, string? ImportProfile,
    DateTimeOffset CreatedAt)
{
    public bool HasPlannedBending { get; init; }
    public bool HasPlannedChamfer { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ProjectInclusion Inclusion { get; init; }

    internal bool IsIncludedIn(WorkflowOrderItem item) => !IsDeleted && (Inclusion == ProjectInclusion.Included ||
        Inclusion == ProjectInclusion.Inherited && item.IsIncluded && item.CurrentProjectId == Id);
    public DateTimeOffset? DeletedAt { get; init; }
    public Guid? DeletedBy { get; init; }
    public ProjectRename? Rename { get; init; }
    public WorkflowShopHandoff? ShopHandoff { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool IsDeleted => DeletedAt is not null;
}

public sealed record ProjectRename(Guid Id, Guid MachineId, decimal ThicknessMm, string Name,
    string NativePath, string? ImportProfile, Guid ActorId, DateTimeOffset StartedAt)
{
    // Jet dates have lower precision than .NET timestamps; identity and destination must remain exact.
    public bool SameOperation(ProjectRename other) => this with { StartedAt = other.StartedAt } == other;
}

public static class WorkflowProjectNames
{
    public static string Extension(WorkflowMachine machine)
    {
        var extension = machine.ProjectExtension ?? (machine.ImportProfile switch
        {
            "hans-pdf/v1" => ".Dsp", "waterjet-awjc/v1" => ".dig",
            "block-html/v1" => ".rcam", _ => ".aucb"
        });
        if (extension.Length is < 2 or > 12 || extension[0] != '.' || !extension[1..].All(char.IsAsciiLetterOrDigit) ||
            extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || extension.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".htm", StringComparison.OrdinalIgnoreCase))
            throw new WorkflowValidationException("Расширение проекта: точка и латинские буквы/цифры, например .rcam. HTML/PDF — отчёты.");
        return extension;
    }

    public static string Tag(WorkflowMachine machine) => machine.ImportProfile switch
    {
        "hans-pdf/v1" => "HANSLASER", "waterjet-awjc/v1" => "AWJC",
        "block-html/v1" => (machine.LegacyName ?? machine.Name) switch
        {
            "Плазма" => "ПЛАЗМА", "Газо-кислородная" => "ГАЗО-КИСЛОРОДНАЯ", _ => "ЛАЗЕР"
        },
        _ => "ТРУБОРЕЗ"
    };

    public static string Name(WorkflowMachine machine, decimal thickness, DateTimeOffset at) =>
        Name(machine, thickness, at.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture));

    // CreatedAt is an instant and is stored in UTC. The filename's business time must survive that roundtrip.
    public static string Renamed(CuttingProject project, WorkflowMachine machine, decimal thickness)
    {
        var separator = project.Name.LastIndexOf("--", StringComparison.Ordinal);
        if (separator < 17 || !DateTime.TryParseExact(project.Name.AsSpan(separator - 17, 17),
                "yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new WorkflowValidationException("Не удалось определить исходную дату-время из имени проекта. Автоматическое переименование недоступно.");
        var keepCyrillicAwjcUnits = project.ImportProfile == "waterjet-awjc/v1" &&
            project.Name.AsSpan(0, separator - 17).TrimEnd().EndsWith("мм", StringComparison.OrdinalIgnoreCase);
        return Name(machine, thickness, project.Name.Substring(separator - 17, 17), keepCyrillicAwjcUnits);
    }

    private static string Name(WorkflowMachine machine, decimal thickness, string timestamp, bool keepCyrillicAwjcUnits = false)
    {
        var latinUnits = machine.ImportProfile == "hans-pdf/v1" || machine.ImportProfile == "waterjet-awjc/v1" && !keepCyrillicAwjcUnits;
        // Vintech removes decimal points from project names; use a comma consistently for every machine.
        return (machine.ImportProfile is null ? "" : thickness.ToString("0.############################", CultureInfo.GetCultureInfo("ru-RU")) +
            (latinUnits ? " mm " : " мм ")) + timestamp + "--" + Tag(machine);
    }
}

public static partial class WorkflowProjects
{
    public const string PlannedBendingRequiresUpdatedClient =
        "В проекте отмечена гибка. Для первого расчёта обновите программу «Заявки» на этом компьютере.";

    public const string PlannedChamferRequiresUpdatedClient =
        "В проекте отмечена фаска. Для первого расчёта обновите программу «Заявки» на этом компьютере.";

    public static CuttingProject RequireBendingPlanProject(WorkflowOrder order, Guid projectId) =>
        RequirePlannedOperationProject(order, projectId, "гибку");

    public static CuttingProject RequireChamferPlanProject(WorkflowOrder order, Guid projectId) =>
        RequirePlannedOperationProject(order, projectId, "фаску");

    private static CuttingProject RequirePlannedOperationProject(WorkflowOrder order, Guid projectId, string operation)
    {
        if (order.ActiveProjects.SingleOrDefault(p => p.Id == projectId) is not { NativePath: not null } project ||
            order.HasProjectRename || order.Specifications.Any(s => s.Id == projectId))
            throw new WorkflowValidationException($"До первого расчёта {operation} можно изменить только у действующего проекта. Для рассчитанного проекта используйте галочку в расчёте.");
        return project;
    }

    public static WorkflowWorkspace SetPlannedBending(WorkflowWorkspace workspace, Guid orderId, long version,
        Guid projectId, bool bending, Guid actor, DateTimeOffset at) =>
        SetPlannedOperation(workspace, orderId, version, projectId, bending, isChamfer: false, actor, at);

    public static WorkflowWorkspace SetPlannedChamfer(WorkflowWorkspace workspace, Guid orderId, long version,
        Guid projectId, bool chamfer, Guid actor, DateTimeOffset at) =>
        SetPlannedOperation(workspace, orderId, version, projectId, chamfer, isChamfer: true, actor, at);

    private static WorkflowWorkspace SetPlannedOperation(WorkflowWorkspace workspace, Guid orderId, long version,
        Guid projectId, bool enabled, bool isChamfer, Guid actor, DateTimeOffset at)
    {
        var order = WorkflowChanges.RequireActiveOrder(workspace, orderId, version);
        var project = isChamfer ? RequireChamferPlanProject(order, projectId) : RequireBendingPlanProject(order, projectId);
        if (!workspace.Employees.Any(e => e.Id == actor && e.CanWork))
            throw new WorkflowValidationException("Выберите действующего технолога.");
        var updated = isChamfer ? project with { HasPlannedChamfer = enabled } : project with { HasPlannedBending = enabled };
        return project == updated ? workspace : Replace(workspace, order, updated, at);
    }

    public static WorkflowWorkspace SetRoot(WorkflowWorkspace workspace, string? root)
    {
        root = string.IsNullOrWhiteSpace(root) ? null : root.Trim();
        if (root is not null && (!Path.IsPathFullyQualified(root) || root.Any(char.IsControl)))
            throw new WorkflowValidationException("Укажите полный путь к папке проектов.");
        return workspace.ProjectRoot == root ? workspace : workspace with { ProjectRoot = root };
    }

    public static WorkflowWorkspace Add(WorkflowWorkspace workspace, Guid orderId, long version,
        CuttingProject project, Guid actor, DateTimeOffset at)
    {
        var order = WorkflowChanges.RequireActiveOrder(workspace, orderId, version);
        if (!workspace.Employees.Any(e => e.Id == actor && e.CanWork)) throw new WorkflowValidationException("Выберите действующего технолога.");
        if (order.Projects.SingleOrDefault(p => p.Id == project.Id) is { } existing)
        {
            if (existing == project) return workspace;
            throw new WorkflowValidationException("Проект с таким ID уже существует.");
        }
        if (project.ShopHandoff is not null) throw new WorkflowValidationException("Новый проект не может наследовать отметку передачи.");
        var item = order.Items.SingleOrDefault(i => i.Id == project.ItemId);
        if (project.Variant != order.Projects.Where(p => p.ItemId == project.ItemId).Select(p => p.Variant).DefaultIfEmpty().Max() + 1)
            throw new WorkflowConflictException();
        var items = item is null ? [.. order.Items, new WorkflowOrderItem(project.ItemId,
            order.Items.Select(i => i.Number).DefaultIfEmpty().Max() + 1, project.Id)] : order.Items;
        var next = order with { Items = items, Projects = [.. order.Projects, project],
            Version = order.Version + 1, UpdatedAt = at };
        Validate(next, workspace.Machines);
        return workspace with { Orders = workspace.Orders.Select(o => o.Id == orderId ? next : o).ToArray() };
    }

    public static void Validate(WorkflowOrder order, IReadOnlyList<WorkflowMachine> machines)
    {
        if (order.Items is null || order.Projects is null ||
            order.Projects.Count(p => p.Rename is not null) > 1 ||
            order.Items.Select(i => i.Id).Distinct().Count() != order.Items.Length ||
            order.Items.Any(i => i.Id == Guid.Empty || i.Number <= 0 || i.ReviewedThroughVariant <= 0) ||
            order.Items.Select(i => i.Number).Distinct().Count() != order.Items.Length ||
            order.Projects.Select(p => p.Id).Distinct().Count() != order.Projects.Length ||
            order.Projects.Select(p => (p.ItemId, p.Variant)).Distinct().Count() != order.Projects.Length ||
            order.Projects.Any(p => p.Id == Guid.Empty || p.Variant <= 0 || p.ThicknessMm <= 0 || !Enum.IsDefined(p.Inclusion) ||
                string.IsNullOrWhiteSpace(p.Name) || !machines.Any(m => m.Id == p.MachineId) ||
                p.DeletedAt.HasValue != p.DeletedBy.HasValue || p.IsDeleted && p.Rename is not null ||
                p.Rename is { } rename && (rename.Id == Guid.Empty || rename.ThicknessMm <= 0 ||
                    string.IsNullOrWhiteSpace(rename.Name) || string.IsNullOrWhiteSpace(rename.NativePath) ||
                    !machines.Any(m => m.Id == rename.MachineId) || order.Specifications.Any(s => s.Id == p.Id)) ||
                !order.Items.Any(i => i.Id == p.ItemId)) ||
            order.Items.Any(i => !order.Projects.Any(p => p.ItemId == i.Id && p.Id == i.CurrentProjectId)))
            throw new WorkflowValidationException("Нарушены связи позиций и вариантов проектов.");
        foreach (var machine in machines) WorkflowProjectNames.Extension(machine);
    }
}
