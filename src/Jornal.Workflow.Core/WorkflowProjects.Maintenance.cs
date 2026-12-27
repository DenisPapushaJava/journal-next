namespace Jornal.Workflow.Core;

public sealed record WorkflowProjectReplacementSource(CuttingProject Project, SpecificationState? Calculation, bool Included)
{
    public static WorkflowProjectReplacementSource Capture(WorkflowOrder order, CuttingProject project) => new(
        project with { ShopHandoff = null },
        order.Specifications.SingleOrDefault(s => s.Id == project.Id)?.Current,
        order.IncludedProjects.Any(p => p.Id == project.Id));

    public bool Matches(WorkflowOrder order) =>
        order.ActiveProjects.SingleOrDefault(p => p.Id == Project.Id) is { } current && Capture(order, current) == this;
}

public static partial class WorkflowProjects
{
    public static ProjectRename ProposeRename(CuttingProject project, WorkflowMachine machine, decimal thickness,
        Guid actor, DateTimeOffset at)
    {
        if (project.IsDeleted) throw new WorkflowValidationException("Проект находится в корзине.");
        if (thickness <= 0) throw new WorkflowValidationException("Укажите положительную толщину.");
        if (project.NativePath is not { } native || !Path.IsPathFullyQualified(native))
            throw new WorkflowValidationException("У этого проекта нет созданной программой заготовки.");
        var parent = Path.GetDirectoryName(Path.GetDirectoryName(native)) ?? throw new WorkflowValidationException("Не задана папка проекта.");
        var name = WorkflowProjectNames.Renamed(project, machine, thickness);
        return new(Guid.NewGuid(), machine.Id, thickness, name, Path.Combine(parent, name, name + WorkflowProjectNames.Extension(machine)),
            machine.ImportProfile, actor, at);
    }

    public static WorkflowWorkspace BeginRename(WorkflowWorkspace book, Guid orderId, long version, Guid projectId,
        Guid machineId, decimal thickness, Guid actor, DateTimeOffset at)
        => BeginRename(book, orderId, version, projectId, machineId, thickness, actor, at, null);

    public static WorkflowWorkspace BeginRename(WorkflowWorkspace book, Guid orderId, long version, Guid projectId,
        ProjectRename confirmedPlan)
        => BeginRename(book, orderId, version, projectId, confirmedPlan.MachineId, confirmedPlan.ThicknessMm,
            confirmedPlan.ActorId, confirmedPlan.StartedAt, confirmedPlan);

    private static WorkflowWorkspace BeginRename(WorkflowWorkspace book, Guid orderId, long version, Guid projectId,
        Guid machineId, decimal thickness, Guid actor, DateTimeOffset at, ProjectRename? confirmedPlan)
    {
        var order = WorkflowChanges.RequireActiveOrder(book, orderId, version, allowProjectRename: true);
        Actor(book, actor);
        var project = order.Projects.Single(p => p.Id == projectId);
        if (project.IsDeleted || order.Specifications.Any(s => s.Id == projectId))
            throw new WorkflowValidationException("Можно изменять только пустую заготовку без принятой спецификации. Для готового проекта используйте другой вариант.");
        if (project.Rename is { } pending)
        {
            if (confirmedPlan is not null && !pending.SameOperation(confirmedPlan)) throw new WorkflowConflictException();
            if (pending.MachineId != machineId || pending.ThicknessMm != thickness)
                throw new WorkflowValidationException("Сначала завершите начатое переименование проекта.");
            return book;
        }
        if (order.HasProjectRename) throw new WorkflowValidationException("Сначала завершите изменение другого проекта заявки.");
        var machine = book.Machines.SingleOrDefault(m => m.Id == machineId) ?? throw new WorkflowConflictException();
        if (machine.Id == project.MachineId && thickness == project.ThicknessMm) return book;
        var plan = ProposeRename(project, machine, thickness, actor, at);
        if (confirmedPlan is not null)
        {
            if (plan with { Id = confirmedPlan.Id } != confirmedPlan) throw new WorkflowConflictException();
            plan = confirmedPlan;
        }
        return Replace(book, order, project with { Rename = plan }, at);
    }

    public static WorkflowWorkspace CompleteRename(WorkflowWorkspace book, Guid orderId, long version, Guid projectId, Guid operationId)
    {
        var order = WorkflowChanges.RequireActiveOrder(book, orderId, version, allowProjectRename: true);
        var project = order.Projects.Single(p => p.Id == projectId);
        var plan = project.Rename;
        if (plan is null || plan.Id != operationId) throw new WorkflowConflictException();
        return Replace(book, order, project with
        {
            MachineId = plan.MachineId, ThicknessMm = plan.ThicknessMm, Name = plan.Name,
            NativePath = plan.NativePath, ImportProfile = plan.ImportProfile, Rename = null
        }, DateTimeOffset.UtcNow);
    }

    public static WorkflowWorkspace CancelUnstartedRename(WorkflowWorkspace book, Guid orderId, long version, Guid projectId, Guid operationId)
    {
        var order = WorkflowChanges.RequireActiveOrder(book, orderId, version, allowProjectRename: true);
        var project = order.Projects.Single(p => p.Id == projectId);
        if (project.Rename?.Id != operationId) throw new WorkflowConflictException();
        return Replace(book, order, project with { Rename = null }, DateTimeOffset.UtcNow);
    }

    public static WorkflowWorkspace ReplaceProject(WorkflowWorkspace book, Guid orderId, long version,
        WorkflowProjectReplacementSource expected, CuttingProject prepared, Guid actor, DateTimeOffset at)
    {
        var order = WorkflowChanges.RequireActiveOrder(book, orderId, version);
        Actor(book, actor);
        if (order.Projects.SingleOrDefault(p => p.Id == prepared.Id) is { } saved)
        {
            if (saved.ItemId == expected.Project.ItemId) return book;
            throw new WorkflowConflictException();
        }
        if (!expected.Matches(order) || prepared.ItemId != expected.Project.ItemId || prepared.Id == expected.Project.Id ||
            prepared.IsDeleted || prepared.Rename is not null || prepared.ShopHandoff is not null ||
            string.IsNullOrWhiteSpace(prepared.NativePath))
            throw new WorkflowConflictException();

        var old = order.ActiveProjects.Single(p => p.Id == expected.Project.Id);
        var item = order.Items.Single(i => i.Id == old.ItemId);
        var next = order with
        {
            Version = order.Version + 1,
            UpdatedAt = at,
            Items = item.CurrentProjectId == old.Id
                ? order.Items.Select(i => i.Id == item.Id ? i with { CurrentProjectId = prepared.Id } : i).ToArray()
                : order.Items,
            Projects = [.. order.Projects.Select(p => p.Id == old.Id ? old with
            {
                DeletedAt = at,
                DeletedBy = actor,
                Inclusion = old.Inclusion == ProjectInclusion.Included ? ProjectInclusion.Excluded : old.Inclusion
            } : p), prepared with
            {
                Variant = order.Projects.Where(p => p.ItemId == old.ItemId).Max(p => p.Variant) + 1,
                Inclusion = old.Inclusion
            }]
        };
        Validate(next, book.Machines);
        return book with { Orders = book.Orders.Select(o => o.Id == orderId ? next : o).ToArray() };
    }

    public static WorkflowWorkspace SetTrash(WorkflowWorkspace book, Guid orderId, long version, Guid projectId,
        bool deleted, Guid actor, DateTimeOffset at)
    {
        var order = WorkflowChanges.RequireActiveOrder(book, orderId, version);
        Actor(book, actor);
        var project = order.Projects.Single(p => p.Id == projectId);
        if (project.IsDeleted == deleted) return book;
        var changed = project with { DeletedAt = deleted ? at : null, DeletedBy = deleted ? actor : null };
        if (!deleted && order.Projects.Any(p => p.ItemId == project.ItemId && p.Id != project.Id))
        {
            var item = order.Items.Single(i => i.Id == project.ItemId);
            if (changed.IsIncludedIn(item))
                return SaveInclusion(book, order, changed, item, false, at);
        }
        return Replace(book, order, changed, at);
    }

    public static WorkflowWorkspace SetIncluded(WorkflowWorkspace book, Guid orderId, long version, Guid projectId,
        bool included, Guid actor, DateTimeOffset at)
    {
        var order = WorkflowChanges.RequireActiveOrder(book, orderId, version); Actor(book, actor);
        var project = order.ActiveProjects.SingleOrDefault(p => p.Id == projectId)
            ?? throw new WorkflowValidationException("Проект недоступен. Обновите заявку.");
        var item = order.Items.Single(i => i.Id == project.ItemId);
        return project.IsIncludedIn(item) == included ? book : SaveInclusion(book, order, project, item, included, at);
    }

    private static WorkflowWorkspace SaveInclusion(WorkflowWorkspace book, WorkflowOrder order, CuttingProject project,
        WorkflowOrderItem item, bool included, DateTimeOffset at)
    {
        // The legacy flag affects only its selected project, even when other variants have explicit membership.
        if (project.Inclusion != ProjectInclusion.Inherited || item.CurrentProjectId != project.Id)
            return Replace(book, order, project with { Inclusion = included ? ProjectInclusion.Included : ProjectInclusion.Excluded }, at);

        var changed = order with { Items = order.Items.Select(i => i.Id == item.Id ? i with { IsIncluded = included } : i).ToArray() };
        return Replace(book, changed, project, at);
    }

    private static void Actor(WorkflowWorkspace book, Guid actor)
    { if (!book.Employees.Any(e => e.Id == actor && e.CanWork)) throw new WorkflowValidationException("Выберите действующего технолога в настройках."); }

    private static WorkflowWorkspace Replace(WorkflowWorkspace book, WorkflowOrder order, CuttingProject project,
        DateTimeOffset at)
    {
        var next = order with
        {
            Projects = order.Projects.Select(p => p.Id == project.Id ? project : p).ToArray(),
            Version = order.Version + 1, UpdatedAt = at
        };
        return book with { Orders = book.Orders.Select(o => o.Id == order.Id ? next : o).ToArray() };
    }
}
