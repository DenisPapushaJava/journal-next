using System.Text.Json;
using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;

namespace Jornal.Workflow.Desktop;

internal sealed record PendingProjectReplacement(Guid Id, Guid MachineId, decimal Thickness, DateTimeOffset At,
    WorkflowProjectReplacementSource Source);

internal sealed record ProjectReplacementResult(WorkflowWorkspace Workspace, Guid? ProjectId, bool Confirmed);

internal sealed class WorkflowProjectReplacement(IWorkflowWorkspaceStore store, WorkflowOfficeStorageClient? remote,
    string directory, Guid orderId, Guid sourceId, Guid actor)
{
    private string PendingPath { get; } = Path.Combine(directory, ".workflow-replacements",
        $"{store.DatabaseId:N}-{orderId:N}-{sourceId:N}.json");

    public PendingProjectReplacement? ReadPending()
    {
        var path = PendingPath;
        if (!File.Exists(path)) return null;
        WorkflowOfficeProjectPaths.RequireOrdinaryCopyPath(path);
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            var pending = stream.Length <= 64 * 1024 ? JsonSerializer.Deserialize<PendingProjectReplacement>(stream) : null;
            return pending is { Id: var id, Source.Project.Id: var source, MachineId: var machine, Thickness: > 0 } &&
                id != Guid.Empty && source == sourceId && machine != Guid.Empty && pending.At != default ? pending :
                throw new JsonException();
        }
        catch (JsonException)
        { throw new WorkflowValidationException("Не удалось прочитать сохранённую замену проекта."); }
    }

    public async Task<ProjectReplacementResult> SaveAsync(WorkflowProjectReplacementSource expected,
        WorkflowMachine machine, decimal thickness, CancellationToken token)
    {
        var path = PendingPath;
        WorkflowOfficeProjectPaths.RequireOrdinaryCopyPath(path);
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        WorkflowServiceFiles.TryHide(folder);
        var lockPath = path + ".lock";
        WorkflowOfficeProjectPaths.RequireOrdinaryCopyPath(lockPath);
        using var lease = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        WorkflowServiceFiles.TryHide(lockPath);
        var pending = ReadPending();
        var resuming = pending is not null;
        var operation = pending ?? new(Guid.NewGuid(), machine.Id, thickness, DateTimeOffset.Now, expected);
        if (operation.MachineId != machine.Id || operation.Thickness != thickness)
            throw new WorkflowValidationException("Есть начатая замена. Откройте параметры проекта заново, чтобы продолжить.");

        for (var attempt = 0; ; attempt++)
        {
            var book = await ReadLatestAsync(token);
            var order = book.Orders.SingleOrDefault(o => o.Id == orderId) ??
                throw new WorkflowValidationException("Заявка больше недоступна. Обновите журнал.");
            if (FindSaved(order, operation) is { } saved)
                return Finish(book, saved.IsDeleted || order.IsDeleted ? null : saved.Id);

            if (order.IsDeleted || !operation.Source.Matches(order))
                return Finish(book, null, confirmed: false);
            if (order.HasProjectRename)
                throw new WorkflowValidationException("Сначала завершите начатое изменение пустой заготовки.");

            try
            {
                var prepared = await PrepareAsync(book, order, operation, Remember, token);
                var result = await store.WriteOrderAsync(orderId, order.Version, current =>
                    WorkflowProjects.ReplaceProject(current, orderId, order.Version, operation.Source, prepared, actor, DateTimeOffset.UtcNow),
                    token);
                if (result.Orders.SingleOrDefault(o => o.Id == orderId) is not { } written ||
                    FindSaved(written, operation) is not { } confirmed)
                    throw new WorkflowOutcomeUnknownException();
                return Finish(result, confirmed.IsDeleted || written.IsDeleted ? null : confirmed.Id);
            }
            catch (WorkflowOfficeProjectNotStartedException) when (pending is not null && attempt == 0 && !resuming)
            {
                File.Delete(path);
                throw;
            }
            catch (WorkflowConflictException) when (attempt == 0) { /* Re-read before reusing the same prepared ID. */ }
            catch (WorkflowOutcomeUnknownException)
            {
                var latest = await ReadLatestAsync(token);
                var refreshed = latest.Orders.SingleOrDefault(o => o.Id == orderId);
                if (refreshed is not null && FindSaved(refreshed, operation) is { } confirmed)
                    return Finish(latest, confirmed.IsDeleted || refreshed.IsDeleted ? null : confirmed.Id);
                throw;
            }
        }

        void Remember()
        {
            if (pending is not null) return;
            WorkflowOfficeStorageClient.WriteLocalState(path, JsonSerializer.SerializeToUtf8Bytes(operation));
            pending = operation;
        }

        ProjectReplacementResult Finish(WorkflowWorkspace book, Guid? selected, bool confirmed = true)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (confirmed && (ex is IOException or UnauthorizedAccessException))
            { /* The next attempt can still confirm the saved project by ID. */ }
            return new(book, selected, confirmed);
        }
    }

    private async Task<WorkflowWorkspace> ReadLatestAsync(CancellationToken token)
    {
        if (store is WorkflowMdbStore { RequiresRefresh: true }) await store.ReadAsync(token);
        return await store.ReadOrderAsync(orderId, token);
    }

    private static CuttingProject? FindSaved(WorkflowOrder order, PendingProjectReplacement operation) =>
        order.Projects.SingleOrDefault(p => p.Id == operation.Id && p.ItemId == operation.Source.Project.ItemId);

    private async Task<CuttingProject> PrepareAsync(WorkflowWorkspace book, WorkflowOrder order, PendingProjectReplacement operation,
        Action remember, CancellationToken token)
    {
        var item = operation.Source.Project.ItemId;
        var bending = operation.Source.Calculation?.Parameters.HasBending ?? operation.Source.Project.HasPlannedBending;
        var chamfer = operation.Source.Calculation?.Parameters.HasChamfer ?? operation.Source.Project.HasPlannedChamfer;
        if (remote is not null)
            return await remote.PrepareProjectAsync(orderId, new(operation.Id, order.Version, actor, operation.MachineId,
                operation.Thickness, item, bending) { HasPlannedChamfer = chamfer }, token, remember);

        var machine = book.Machines.SingleOrDefault(m => m.Id == operation.MachineId)
            ?? throw new WorkflowValidationException("Станок больше недоступен. Выберите другой.");
        remember();
        var project = await Task.Run(() => WorkflowProjectFiles.PrepareReplacementAsync(book.ProjectRoot, order,
            book.Customers.Single(c => c.Id == order.CustomerId).Name, machine, operation.Thickness, item,
            operation.Id, operation.At, bending, token), token);
        return project with { HasPlannedChamfer = chamfer };
    }
}
