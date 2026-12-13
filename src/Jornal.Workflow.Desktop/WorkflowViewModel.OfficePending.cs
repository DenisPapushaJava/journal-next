using Jornal.Infrastructure.Diagnostics;
using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;

namespace Jornal.Workflow.Desktop;

internal sealed record WorkflowOfficeFileScope(WorkflowOrder Order, WorkflowOfficeStorageClient Client, string? CopiesRoot);

public partial class WorkflowViewModel
{
    private (CancellationTokenSource Cancellation, bool IsFull)? _officePendingCheck;
    private WorkflowOfficePendingFiles? _officePendingFiles;
    private readonly HashSet<Guid> _openedOfficeCopies = [];
    public string? OfficePendingFilesNotice => _officePendingFiles switch
    {
        { Projects.Length: > 0 } pending => $"Проекты с неотправленными файлами · {pending.Projects.Length}",
        { Incomplete: true } => "Не удалось проверить локальные файлы",
        _ => null
    };
    public bool HasOfficePendingFilesNotice => !ShowOfflineJournal && OfficePendingFilesNotice is not null;
    public bool HasOrderOfficeFiles => !ShowOfflineJournal && !ShowTrashedProjects && HasOfficeWorkingCopies &&
        CurrentOrder is { IsDeleted: false } order && order.ActiveProjects.Any(project => project.NativePath is not null);
    internal bool CanPublishOfficeFiles => !ShowOfflineJournal && _connection.Office is { CanWrite: true } && _connection.RemoteClient is not null;
    internal bool HasOfficeWorkingCopies => _connection.RemoteClient is not null;
    internal bool NeedsFullOfficePendingCheck { get; private set; } = true;

    internal WorkflowOfficeFileScope? CaptureOfficeFileScope() => HasOrderOfficeFiles &&
        CurrentOrder is { } order && _connection.RemoteClient is { } client ? new(order, client, OfficeCopiesRoot) : null;

    internal bool IsCurrentOfficeFileScope(WorkflowOfficeFileScope scope) => !_cuttingTaskDetached &&
        HasOrderOfficeFiles && CurrentOrder?.Id == scope.Order.Id && ReferenceEquals(_connection.RemoteClient, scope.Client) &&
        OfficeCopiesRoot == scope.CopiesRoot;

    internal async Task<WorkflowOfficePendingFiles?> RefreshOfficePendingFilesAsync(CancellationToken token, bool recentlyOpenedOnly = false,
        WorkflowOfficeFileScope? orderScope = null, IReadOnlySet<Guid>? projectIds = null, bool includeDetails = false)
    {
        if (_cuttingTaskDetached || _connection.RemoteClient is not { } server) return null;
        if (orderScope is not null && !IsCurrentOfficeFileScope(orderScope)) return null;
        var projects = orderScope?.Order.ActiveProjects.Where(project => project.NativePath is not null &&
            (projectIds is null || projectIds.Contains(project.Id))).ToArray();
        var scope = projects?.Select(project => project.Id).ToHashSet();
        if (orderScope is null && recentlyOpenedOnly)
        {
            if (_officePendingCheck is not null) return _officePendingFiles;
            scope = _openedOfficeCopies.Concat(Projects.Where(row => row.CanPublishFiles).Select(row => row.Project.Id)).ToHashSet();
            if (scope.Count == 0) return _officePendingFiles;
        }
        using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (scope is null) NeedsFullOfficePendingCheck = false;
        else if (orderScope is not null && _officePendingCheck is { IsFull: true }) NeedsFullOfficePendingCheck = true;
        _officePendingCheck?.Cancellation.Cancel();
        _officePendingCheck = (check, scope is null);
        try
        {
            WorkflowOfficePendingFiles result;
            try { result = await Task.Run(() => server.ScanPendingFilesAsync(check.Token, scope, projects, orderScope?.CopiesRoot, includeDetails), check.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                AppDiagnostics.Capture(DiagnosticOperation.Unexpected, ex);
                result = new([], [], IndexUnavailable: true);
            }
            if (check.IsCancellationRequested || _cuttingTaskDetached || !ReferenceEquals(server, _connection.RemoteClient) ||
                orderScope is not null && !IsCurrentOfficeFileScope(orderScope)) return null;
            if (!result.IndexUnavailable)
            {
                var pending = result.Projects.ToHashSet();
                var unavailable = result.Unavailable.Except(pending).ToHashSet();
                foreach (var row in Projects.Where(row => row.CanPublishFiles && !unavailable.Contains(row.Project.Id) &&
                    (scope is null || scope.Contains(row.Project.Id))))
                    row.ApplyPendingOfficeFiles(pending.Contains(row.Project.Id));
            }
            var notice = scope is not null && _officePendingFiles is { } previous ? previous.Update(scope, result) : result;
            SetOfficePendingFiles(notice.Details.Length == 0 ? notice : notice with { Details = [] });
            return orderScope is null ? notice : result;
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested) { return null; }
        finally { if (ReferenceEquals(_officePendingCheck?.Cancellation, check)) _officePendingCheck = null; }
    }

    internal Dictionary<Guid, (string Label, string? AcceptedReport)> OfficePendingProjectInfo(IReadOnlySet<Guid> projectIds) => _workspace.Orders
        .SelectMany(order => order.Projects.Where(project => projectIds.Contains(project.Id))
            .Select(project => (project.Id, Label: $"{CustomerName(order.CustomerId)} · {project.Name}",
                AcceptedReport: WorkflowOfficeProjectPaths.AcceptedReportName(order, project.Id))))
        .ToDictionary(project => project.Id, project => (project.Label, project.AcceptedReport));

    internal Task<WorkflowOfficeFileBatch> PublishOfficePendingFilesAsync(Guid[] projects, IProgress<int> progress,
        CancellationToken token, WorkflowOfficeFileScope? scope = null)
    {
        if (scope is not null && !IsCurrentOfficeFileScope(scope))
            throw new WorkflowValidationException("Открытая заявка или подключение изменились. Откройте список файлов заново.");
        if (!CanPublishOfficeFiles || _connection.RemoteClient is not { } server)
            throw new WorkflowValidationException("На сервере выключено удалённое сохранение.");
        var orders = _workspace.Orders;
        return Task.Run(() => server.PublishPendingFilesAsync(projects, orders, progress, token, scope?.Order, scope?.CopiesRoot), token);
    }

    private void SetOfficePendingFiles(WorkflowOfficePendingFiles? files)
    {
        var previous = OfficePendingFilesNotice;
        _officePendingFiles = files;
        if (previous == OfficePendingFilesNotice) return;
        OnPropertyChanged(nameof(OfficePendingFilesNotice));
        OnPropertyChanged(nameof(HasOfficePendingFilesNotice));
    }

    private void ApplyOfficeProjectPending(WorkflowProjectRow row, bool pending)
    {
        row.ApplyPendingOfficeFiles(pending);
        if (_officePendingCheck is not null || _officePendingFiles is not { } files) return;
        var id = row.Project.Id;
        var wasPending = files.Projects.Contains(id);
        if (wasPending == pending && !files.Unavailable.Contains(id)) return;
        var projects = pending ? files.Projects.Append(id).Distinct().ToArray() : files.Projects.Where(p => p != id).ToArray();
        SetOfficePendingFiles(files with { Projects = projects, Unavailable = files.Unavailable.Where(p => p != id).ToArray() });
    }

    private void ResetOfficePendingFiles()
    {
        _officePendingCheck?.Cancellation.Cancel();
        NeedsFullOfficePendingCheck = true;
        _openedOfficeCopies.Clear();
        SetOfficePendingFiles(null);
    }
}
