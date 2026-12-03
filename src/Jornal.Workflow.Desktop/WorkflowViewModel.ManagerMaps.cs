using Avalonia.Threading;
using Jornal.Infrastructure.Diagnostics;
using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;

namespace Jornal.Workflow.Desktop;

public partial class WorkflowViewModel
{
    private sealed record ManagerMapJob(CancellationTokenSource Cancellation, bool Maps, bool Attachments);
    private readonly Dictionary<(IWorkflowWorkspaceStore Source, Guid OrderId), ManagerMapJob> _managerMapJobs = [];
    private (IWorkflowWorkspaceStore Source, Guid OrderId, string Text)? _managerMapsNotice;
    private ManagerMapJob? CurrentManagerMapJob => CurrentOrder is { } order ? _managerMapJobs.GetValueOrDefault((_store, order.Id)) : null;
    public bool IsPreparingManagerMaps => CurrentManagerMapJob?.Maps == true;
    public string ManagerMapsNotice => IsPreparingManagerMaps ? "Собираем карты для менеджера…" : _managerMapsNotice is { } notice &&
        ReferenceEquals(notice.Source, _store) && notice.OrderId == CurrentOrder?.Id ? notice.Text : "";
    public bool HasManagerMapsNotice => ManagerMapsNotice.Length > 0;
    private void NotifyManagerMapsNotice()
    {
        OnPropertyChanged(nameof(IsPreparingManagerMaps));
        OnPropertyChanged(nameof(ManagerMapsNotice));
        OnPropertyChanged(nameof(HasManagerMapsNotice));
        NotifyLetterAttachments();
    }

    internal void CancelCurrentManagerMaps()
    {
        if (CurrentOrder is { } order && _managerMapJobs.TryGetValue((_store, order.Id), out var job))
            job.Cancellation.Cancel();
    }
    private void CancelManagerMapJobs()
    {
        foreach (var job in _managerMapJobs.Values.ToArray()) job.Cancellation.Cancel();
    }

    internal bool ManagerMapsAsPdf => _localPreferences.ManagerMapsAsPdf;
    internal bool ZipLetterAttachments => _localPreferences.ZipLetterAttachments;
    internal async Task<string?> SaveLetterFileSettingsAsync(bool pdf, bool zip, CancellationToken token)
    {
        if (Updates.IsApplying) return "Дождитесь завершения обновления.";
        try
        {
            var saved = await Task.Run(() => _preferences.Update(current =>
                current.ManagerMapsAsPdf == pdf && current.ZipLetterAttachments == zip ? current :
                    current with { ManagerMapsAsPdf = pdf, ZipLetterAttachments = zip }), token);
            var formatChanged = ManagerMapsAsPdf != saved.ManagerMapsAsPdf;
            var zipChanged = ZipLetterAttachments != saved.ZipLetterAttachments;
            _localPreferences = _localPreferences with { ManagerMapsAsPdf = saved.ManagerMapsAsPdf, ZipLetterAttachments = saved.ZipLetterAttachments };
            foreach (var pending in _managerMapJobs.Values.ToArray())
                if (formatChanged || zipChanged && pending.Attachments) pending.Cancellation.Cancel();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        { return "Не удалось сохранить настройки файлов для письма на этом компьютере."; }
    }

    internal Task MergeManagerMapsAsync(WorkflowProjectRow row, CancellationToken token) =>
        CanUse && CurrentManagerMapJob is null && IsCurrentOrderActive && CurrentOrder is { } order && Projects.Contains(row) && row.HasManagerMapAction
            ? MergeManagerMapsAsync(order, [row.Project], automatic: false, token)
            : Task.CompletedTask;

    internal Task MergeManagerMapsAfterCalculationAsync(WorkflowReportReviewViewModel review, CancellationToken token)
    {
        if (!CanUse || CurrentOrder is not { } order || review.IsContextCurrent?.Invoke() != true ||
            review.PreviewOrderVersion != order.Version) return Task.CompletedTask;
        var prepareAttachments = CanPrepareLetterAttachments;
        if (IsRemoteStorage && !prepareAttachments) return Task.CompletedTask;
        var included = CalculationProjectIds(order);
        var projects = order.ActiveProjects.Where(p => included.Contains(p.Id) && order.Specifications.Any(s => s.Id == p.Id)).ToArray();
        return MergeManagerMapsAsync(order, projects, automatic: true, token, prepareAttachments);
    }

    private async Task<string?> MergeManagerMapsAsync(WorkflowOrder order, CuttingProject[] projects, bool automatic, CancellationToken token,
        bool prepareAttachments = false, bool downloadCopies = false)
    {
        var snapshot = _workspace;
        var remote = prepareAttachments ? _connection.RemoteClient : null;
        var copiesRoot = OfficeCopiesRoot;
        var jobs = (from project in projects
                    join machine in snapshot.Machines on project.MachineId equals machine.Id
                    where remote is null ? WorkflowManagerMapBundle.Supports(project, machine) :
                        project.ImportProfile == "hans-pdf/v1" && machine.ImportProfile == project.ImportProfile
                    select (project, machine)).ToArray();
        if (jobs.Length == 0 && !prepareAttachments || token.IsCancellationRequested || _cuttingTaskDetached) return null;
        var source = _store;
        var key = (source, order.Id);
        var format = ManagerMapsAsPdf ? ShopMapBundle.Pdf : ShopMapBundle.Doc;
        var zip = ZipLetterAttachments;
        using var job = CancellationTokenSource.CreateLinkedTokenSource(token);
        var state = new ManagerMapJob(job, jobs.Length > 0, prepareAttachments);
        var previous = _managerMapJobs.GetValueOrDefault(key);
        _managerMapJobs[key] = state;
        previous?.Cancellation.Cancel();
        if (prepareAttachments) SetLetterAttachmentsNotice(source, order, null);
        NotifyManagerMapsNotice();
        void Notice(string text)
        {
            if (_cuttingTaskDetached || !ReferenceEquals(source, _store)) return;
            _managerMapsNotice = (source, order.Id, text);
        }
        try
        {
            var inputOrder = order;
            string? localOrderFolder = null;
            string? downloadWarning = null;
            IReadOnlyDictionary<Guid, IReadOnlySet<string>>? excludedCards = null;
            if (remote is not null)
                (inputOrder, localOrderFolder, downloadWarning, excludedCards) = await Task.Run(() =>
                    remote.PrepareLetterInputsAsync(order, copiesRoot, downloadCopies, job.Token), job.Token);
            var completed = 0;
            string? lastFile = null;
            string? problem = null;
            var attachments = new List<(Guid ProjectId, string Path)>();
            foreach (var (savedProject, machine) in jobs)
            {
                job.Token.ThrowIfCancellationRequested();
                var project = remote is null ? savedProject : inputOrder.ActiveProjects.Single(p => p.Id == savedProject.Id);
                var excluded = excludedCards?.GetValueOrDefault(project.Id);
                var mapOutput = localOrderFolder is null ? null : Path.Combine(localOrderFolder, ".workflow-letter", project.Id.ToString("N"));
                async Task Validate(CancellationToken cancellation)
                {
                    var fresh = await source.ReadOrderAsync(order.Id, cancellation);
                    var current = fresh.Orders.SingleOrDefault(o => o.Id == order.Id && !o.IsDeleted);
                    if (current?.ActiveProjects.SingleOrDefault(p => p.Id == project.Id) is not { } latest ||
                        latest.NativePath != savedProject.NativePath || latest.Name != savedProject.Name || latest.Rename is not null ||
                        latest.MachineId != machine.Id || latest.ImportProfile != machine.ImportProfile ||
                        (automatic && (!current.Items.Any(i => i.IsIncluded && i.CurrentProjectId == project.Id) ||
                            !current.Specifications.Any(s => s.Id == project.Id))))
                        throw new WorkflowValidationException("Проект изменился. Обновите заявку и объедините карты повторно.");
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (_cuttingTaskDetached || !ReferenceEquals(source, _store) ||
                            ManagerMapsAsPdf != (format == ShopMapBundle.Pdf))
                            throw new OperationCanceledException();
                    });
                }
                foreach (var gnf in new[] { false, true })
                {
                    try
                    {
                        var file = await Task.Run(() => gnf
                            ? WorkflowManagerMapBundle.CreateGnfAsync(project, machine, _wordMapEditor, Validate, job.Token, mapOutput, excluded)
                            : WorkflowManagerMapBundle.CreateAsync(project, machine, format, _wordMapEditor, Validate, job.Token,
                                includeSingleDoc: prepareAttachments, outputFolder: mapOutput, excludedCards: excluded), job.Token);
                        if (file is null) continue;
                        if (prepareAttachments) attachments.Add((project.Id, file));
                        if (!gnf && !Path.GetFileNameWithoutExtension(file).EndsWith(WorkflowManagerMapBundle.FileSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                        completed++;
                        lastFile = Path.GetFileName(file);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        var variant = gnf ? " · Gnf" : "";
                        problem ??= $"«{project.Name}»{variant}: " + (ex is WorkflowValidationException ? ex.Message : "Проверьте доступ к папке проекта и закройте занятые файлы.");
                        AppDiagnostics.Capture(DiagnosticOperation.Unexpected, ex);
                    }
                }
            }
            job.Token.ThrowIfCancellationRequested();
            if (_managerMapJobs.GetValueOrDefault(key) != state) return null;
            if (problem is not null) Notice((automatic ? "Расчёт сохранён. " : "") +
                (completed > 0 ? $"Готовых файлов: {completed}. " : "") + "Карты для менеджера: " + problem);
            else if (completed == 1) Notice("Карты для менеджера готовы · " + lastFile);
            else if (completed > 1) Notice($"Карты для менеджера готовы · файлов {completed}");
            else if (jobs.Length > 0) Notice(automatic ? "" :
                format == ShopMapBundle.Pdf ? "Сохраните карту раскроя рядом с проектом." : "Сохраните хотя бы две карты раскроя рядом с проектом.");
            if (prepareAttachments)
                return await BuildLetterAttachmentsAsync(source, order, inputOrder, snapshot.Machines, attachments, zip,
                    downloadWarning ?? (problem is null ? null : "Карты HansLaser: " + problem), localOrderFolder, excludedCards, job.Token);
        }
        catch (OperationCanceledException)
        {
            if (_managerMapJobs.GetValueOrDefault(key) == state && jobs.Length > 0)
                Notice("Сборка карт отменена.");
        }
        catch (Exception ex) when (prepareAttachments && ex is not OutOfMemoryException)
        {
            SetLetterAttachmentsNotice(source, order, ex is WorkflowValidationException ? ex.Message :
                ex is WorkflowOfficeSyncUnavailableException ? ex.Message :
                "Не удалось собрать вложения. Проверьте доступ к файлам заявки и закройте занятые файлы.", error: true);
            if (ex is not WorkflowValidationException and not WorkflowOfficeSyncUnavailableException)
                AppDiagnostics.Capture(DiagnosticOperation.Unexpected, ex);
        }
        finally
        {
            if (_managerMapJobs.GetValueOrDefault(key) == state)
            {
                _managerMapJobs.Remove(key);
                if (!_cuttingTaskDetached) NotifyManagerMapsNotice();
            }
        }
        return null;
    }
}
