using Jornal.Workflow.Core;

namespace Jornal.Workflow.Desktop;

public partial class WorkflowViewModel
{
    private bool CanMaintainProject()
    {
        if (!CanUse || !IsCurrentOrderActive || CurrentOrder is not { IsDeleted: false }) return false;
        if (HasCurrentCardEdits || IsCurrentCardStale)
        { Error = "Сохраните или отмените черновик и обновите заявку перед изменением проектов."; return false; }
        return true;
    }

    public WorkflowProjectEditorViewModel? CreateProjectEditor(Guid projectId)
    {
        if (!CanMaintainProject() || CurrentOrder is not { } order) return null;
        try
        {
            var project = order.Projects.Single(p => p.Id == projectId);
            if (project.IsDeleted || project.NativePath is null)
                throw new WorkflowValidationException("Этот проект недоступен для изменения параметров.");
            if (_connection.Office is { CanWrite: false })
                throw new WorkflowValidationException("Удалённое сохранение выключено в панели сервера.");
            if (IsRemoteStorage && _connection.RemoteClient is null)
                throw new WorkflowValidationException("Подключитесь к офисному серверу, чтобы изменить параметры проекта.");
            var actor = ActorId();
            var replacement = new WorkflowProjectReplacement(_store, _connection.RemoteClient, _preferences.DirectoryPath,
                order.Id, project.Id, actor);
            var editor = new WorkflowProjectEditorViewModel(_store, _workspace, order, project, actor, ApplyProjectSnapshot,
                replacement, IsRemoteStorage, Projects.Any(row => row.Project.Id == project.Id && row.HasPendingOfficeFiles));
            Error = null;
            return editor;
        }
        catch (WorkflowValidationException ex) { Error = ex.Message; return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Error = "Не удалось открыть сохранённые параметры замены. Проверьте доступ к локальным настройкам."; return null; }
    }

    private void ApplyProjectSnapshot(WorkflowWorkspace book, Guid? selectProject = null)
    {
        var id = _openOrderId; _workspace = book; RefreshOrders(preserveRows: true);
        if (id is { } orderId && book.Orders.SingleOrDefault(o => o.Id == orderId) is { } order) LoadOrder(order, selectProject);
        OnPropertyChanged(nameof(HasPendingEdits));
    }

    public async Task SetProjectTrashAsync(Guid projectId, bool deleted)
    {
        if (!CanMaintainProject() || CurrentOrder is not { } order) return;
        await RunAsync(async () =>
        {
            var expected = CardVersion; var actor = ActorId();
            var book = await _store.WriteOrderAsync(order.Id, expected, w =>
                WorkflowProjects.SetTrash(w, order.Id, expected, projectId, deleted, actor, DateTimeOffset.UtcNow));
            if (!deleted) ShowTrashedProjects = false;
            ApplyProjectSnapshot(book, deleted ? null : projectId);
        });
    }

}
