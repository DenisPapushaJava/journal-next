using Jornal.Parsing.Documents;
using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;

namespace Jornal.Workflow.Desktop;

public partial class WorkflowViewModel
{
    // Keep one bounded scan in memory so a partial acceptance or a trip to prices
    // does not discard the remaining choices/conflicts. F5 explicitly starts over.
    private (Guid OrderId, WorkflowReportReviewViewModel Review)? _reportReview;
    private Guid? _reportImportOrderId;
    private int _acceptedReports;
    private bool HasPendingReportEdits => _reportReview?.Review.Candidates.Any(c => !c.WasAccepted && c.Draft?.IsDirty == true) == true;
    // A newer order version must not hide its retained review draft.
    private WorkflowReportReviewViewModel? CurrentReportReview => _reportReview is { } session &&
        CurrentOrder is { } order && session.OrderId == order.Id ? session.Review : null;
    public bool HasReportImportNotice => CurrentOrder is { } order && _reportImportOrderId == order.Id && _acceptedReports > 0;
    public string AcceptedReportsCaption => $"Обновлено {_acceptedReports}";
    public string ReportImportNotice => !HasReportImportNotice ? "" : $"Обновлено {_acceptedReports}" +
        (WaitingProjectCount > 0 ? $", ещё {WaitingProjectCount} ожидают спецификацию" : "") +
        (ReviewProjectCount > 0 ? $", требуют проверки: {ReviewProjectCount}" : "");
    internal void ReportReviewClosed() { ++_closeRevision; NotifyCompleteness(); NotifyNavigation(); }

    public async Task<WorkflowReportReviewViewModel?> CreateReportReviewAsync(CancellationToken token = default, WorkflowReportReviewViewModel? previous = null, bool calculation = false)
    {
        if (!CanUse || !IsCurrentOrderActive || CurrentOrder is not { IsDeleted: false } order) return null;
        if (calculation ? !CheckCalculationInputs() : HasCurrentCardEdits) { Error = "Сохраните или отмените текущие изменения перед подбором отчётов."; return null; }
        if (order.Projects.Length == 0) { Error = "Сначала подготовьте проекты в заявке."; return null; }
        if (order.HasProjectRename) { Error = "Завершите изменение параметров проекта перед подбором отчётов."; return null; }
        if (!calculation && !CheckPendingCalculationReview()) { Error = CalculationNotice; return null; }
        previous ??= CurrentReportReview;
        var source = _store; var requestedOrderId = order.Id;
        var remote = _connection.RemoteClient;
        var localDrafts = Drafts.Where(d => d.IsDirty).ToDictionary(d => d.Id);
        WorkflowReportReviewViewModel? review = null;
        await RunAsync(async () =>
        {
            var useDownloaded = calculation && remote is not null && ShowOfflineJournal;
            var latest = _workspace;
            if (!useDownloaded)
            {
                try
                {
                    if (remote is not null)
                        await remote.RequireCalculationSupportAsync(token, identifyConnectionLoss: calculation);
                    latest = await source.ReadOrderAsync(order.Id, token);
                }
                catch (WorkflowOfficeSyncUnavailableException) when (calculation && remote is not null)
                {
                    useDownloaded = true;
                    await ShowOfficeOutageAsync(remote, token);
                }
            }
            var latestOrder = latest.Orders.SingleOrDefault(o => o.Id == order.Id) ?? throw new WorkflowConflictException();
            if (!calculation && previous is not null && latestOrder.Version != previous.PreviewOrderVersion)
            {
                // Reopen the original draft for inspection; never rebase it silently.
                previous.MarkOrderChanged(); review = previous; return;
            }
            if (!ReferenceEquals(source, _store) || CurrentOrder?.Id != order.Id) throw new WorkflowConflictException();
            if (!calculation) RequireUnchangedReportDrafts(latestOrder);
            var actorForHistory = ActorId();
            if (calculation)
            {
                foreach (var local in localDrafts.Values.Where(d => CalculationProjectIds(latestOrder).Contains(d.Id)))
                    await PreservePendingCalculationAsync(order, local.Id, actorForHistory, local, local.SourcePath, remote, token, useDownloaded);
                if (previous is not null)
                    foreach (var candidate in previous.Candidates.Where(c => !c.WasAccepted && c.HasUnpreservedEdits && c.Draft is not null))
                        await PreservePendingCalculationAsync(order, candidate.Project.Id, actorForHistory, candidate.Draft!, candidate.Snapshot?.SourcePath, remote, token, useDownloaded);
            }
            if (calculation && _reportReview is { } other && other.OrderId != order.Id)
            {
                foreach (var candidate in other.Review.Candidates.Where(c => !c.WasAccepted && c.HasUnpreservedEdits && c.Draft is not null))
                    await Task.Run(() => WorkflowCalculationSnapshots.PreserveAsync(
                        Path.GetDirectoryName(remote is null ? candidate.Project.NativePath ?? candidate.Draft!.SourcePath : candidate.Snapshot?.SourcePath),
                        other.OrderId, candidate.Project.Id, actorForHistory, remote is null ? candidate.Draft!.Saved : null,
                        candidate.Draft, token, other.Review.PreviewOrderVersion, localDraftOnly: remote is not null), token);
            }
            _workspace = latest; order = latestOrder; RefreshOrders(preserveRows: true); LoadReportOrder(order);
            if (order.IsDeleted || order.HasProjectRename) throw new WorkflowValidationException("Подбор недоступен: заявка в корзине или изменение проекта не завершено.");
            var snapshot = _workspace; var actor = ActorId();
            review = new(async (candidates, cancellation) =>
                {
                    if (calculation) CanRetryCalculation = false;
                    var (error, queued) = await ApplyReportReviewAsync(order, actor, candidates, source, cancellation, calculation, useDownloaded);
                    review!.QueuedForOffice = queued;
                    review!.NeedsOfficeComparison = error is not null && _officeReportConflict is { } conflict && conflict.Conflict.OrderId == order.Id;
                    if (error is not null && calculation && CanRetryCalculation)
                    {
                        review!.MarkOrderChanged();
                        error = "Заявка сейчас обновляется. Нажмите «Продолжить» — введённые данные сохранены.";
                    }
                    if (error is null)
                    {
                        order = CurrentOrder!; review!.PreviewOrderVersion = order.Version;
                        foreach (var candidate in candidates) candidate.MarkAccepted();
                        if (review.Candidates.All(candidate => !candidate.NeedsAttention)) _reportReview = null;
                        if (!queued) { _reportImportOrderId = order.Id; _acceptedReports = candidates.Count; }
                        NotifyCompleteness();
                    }
                    return error;
                },
                async (prior, cancellation) =>
                {
                    var renewed = await CreateReportReviewAsync(cancellation, prior, calculation);
                    return (renewed, renewed is null ? Error : null);
                }, () => _workspace) { OfflineBatch = useDownloaded, MaterialSuggestions = MaterialSuggestions, PreviewOrderVersion = order.Version, CurrentOrderVersion = () => CurrentOrder?.Version, IsContextCurrent = () => ReferenceEquals(source, _store) && CurrentOrder?.Id == requestedOrderId && !_cuttingTaskDetached };
            var scopes = await Task.Run(async () =>
            {
            var result = new List<(CuttingProject Project, ReportFileSnapshot[] Files, string State, bool RetryRequired)>();
                var profiles = new Dictionary<string, Dictionary<string, (ReportFileSnapshot[] Files, string State, List<(string Path, bool HasNoReportFormat)> RejectedPdfs)>>(StringComparer.Ordinal);
                static string IncompleteReport(string path) =>
                    $"Часть отчётов недоступна или не распознана: «{Path.GetFileName(path)}». Закройте файл или завершите сохранение в CAM и повторите расчёт.";
                long totalBytes = 0;
                foreach (var project in order.ActiveProjects.Where(p => order.Items.Any(i => i.Id == p.ItemId && i.IsIncluded) &&
                    (order.Items.Any(i => i.CurrentProjectId == p.Id) || !calculation &&
                    p.Variant == order.ActiveProjects.Where(other => other.ItemId == p.ItemId).Max(other => other.Variant))))
                {
                    token.ThrowIfCancellationRequested();
                    var existing = order.Specifications.SingleOrDefault(s => s.Id == project.Id);
                    string? folder;
                    HashSet<string>? skipped = null;
                    string[] unavailable = [];
                    try
                    {
                        if (useDownloaded && remote is not null)
                            folder = remote.DownloadedCalculationFolder(project.Id);
                        else if (remote is not null && project.NativePath is not null)
                            (folder, skipped, unavailable) = await remote.OpenCalculationFolderAsync(order.Id, project, OfficeCopiesRoot, token);
                        else folder = remote is null ? WorkflowCalculationSnapshots.ProjectFolder(order, project.Id) : null;
                    }
                    catch (Exception ex) when (ex is WorkflowValidationException or IOException or UnauthorizedAccessException or HttpRequestException)
                    { result.Add((project, [], ex is WorkflowValidationException ? ex.Message : "Не удалось обновить локальную папку проекта.", remote is not null)); continue; }
                    if (folder is null) { result.Add((project, [], useDownloaded ? "Папка проекта ещё не скачана" : "Папка проекта не задана", useDownloaded)); continue; }
                    if (calculation && existing is null && !localDrafts.ContainsKey(project.Id) && previous?.Candidates.SingleOrDefault(c => c.Project.Id == project.Id)?.Draft is null)
                    {
                        var history = await WorkflowCalculationHistory.ReadAsync(folder, order.Id, project.Id, token);
                        if (history.Warning is not null) throw new WorkflowValidationException("Не удалось прочитать прежние ручные настройки проекта. Проверьте историю в папке проекта.");
                        if (history.Snapshots.Where(s => s.State is null && s.Draft is not null).OrderByDescending(s => s.CapturedAt).FirstOrDefault()?.Draft is { } pending)
                            localDrafts[project.Id] = new SpecificationDraft { Id = project.Id, Coefficient = pending.Coefficient,
                                HasBending = pending.HasBending, HasChamfer = pending.HasChamfer, Comment = pending.Comment,
                                PlannedBendingBaseline = pending.PlannedBendingBaseline };
                    }
                    // A shared folder can contain projects with different specification formats.
                    if (!profiles.TryGetValue(project.ImportProfile ?? "", out var folders))
                    {
                        folders = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                        profiles.Add(project.ImportProfile ?? "", folders);
                    }
                    if (!folders.TryGetValue(folder, out var scanned))
                    {
                        var files = new List<ReportFileSnapshot>(); var state = "Отчётов пока нет";
                        var rejectedPdfs = new List<(string Path, bool HasNoReportFormat)>();
                        try
                        {
                            var candidates = WorkflowReportFiles.ListReports(folder, project.ImportProfile)
                                .Where(file => skipped?.Contains(Path.GetFileName(file.Path)) != true).Take(101).ToArray();
                            if (candidates.Length > 100) state = "В папке больше 100 отчётов. Уточните папку проекта.";
                            else foreach (var candidate in candidates)
                            {
                                var path = candidate.Path;
                                token.ThrowIfCancellationRequested();
                                try
                                {
                                    if (totalBytes + new FileInfo(path).Length > 128 * 1024 * 1024)
                                    { state = "Подбор больше 128 МБ. Обновляйте проекты меньшими наборами."; break; }
                                    if (await WorkflowReportFiles.ReadAsync(candidate, token) is { } file)
                                    { files.Add(file); totalBytes += file.Bytes.LongLength; }
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                                {
                                    if (ex is not DocumentRejectedException { Reason: DocumentRejection.AmbiguousSpecification } &&
                                        Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                                        rejectedPdfs.Add((path, ex is DocumentRejectedException
                                            { Reason: DocumentRejection.UnrecognizedSpecification or DocumentRejection.MissingTextLayer }));
                                    else state = IncompleteReport(path);
                                }
                            }
                            if (files.Count > 0 && state == "Отчётов пока нет") state = "Не найден отчёт с именем этого проекта в заголовке";
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { state = "Папка проекта недоступна"; }
                        scanned = (files.ToArray(), state, rejectedPdfs); folders.Add(folder, scanned);
                    }
                    var preferred = existing?.Current.SourcePath ?? previous?.Candidates.SingleOrDefault(c => c.Project.Id == project.Id)?.Snapshot?.SourcePath;
                    if (remote is not null && preferred is not null)
                        preferred = Path.Combine(folder, WorkflowOfficeProjectPaths.FileName(preferred));
                    var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                    var matched = scanned.Files.Where(file => WorkflowReportFiles.Matches(file, project, existing,
                            snapshot.Machines.Single(m => m.Id == project.MachineId)))
                        .OrderByDescending(file => preferred is not null && pathComparer.Equals(preferred, file.SourcePath))
                        .GroupBy(file => file.Sha256).Select(group => group.First()).ToArray();
                    var projectStem = project.NativePath is { } native
                        ? Path.GetFileNameWithoutExtension(WorkflowOfficeProjectPaths.FileName(native)) : "";
                    var pdfProblem = scanned.RejectedPdfs.FirstOrDefault(pdf => pathComparer.Equals(preferred, pdf.Path) ||
                        !pdf.HasNoReportFormat && (matched.Length == 0 || projectStem.Length > 0 &&
                            Path.GetFileNameWithoutExtension(pdf.Path).Contains(projectStem, StringComparison.OrdinalIgnoreCase))).Path;
                    var unavailableName = preferred is { } preferredPath && unavailable.Contains(Path.GetFileName(preferredPath), StringComparer.OrdinalIgnoreCase)
                        ? Path.GetFileName(preferredPath) : matched.Length == 0 ? unavailable.FirstOrDefault() : null;
                    if (unavailableName is not null)
                        result.Add((project, [], $"Спецификация «{unavailableName}» недоступна в офисной папке. Повторите расчёт после сохранения файла.", true));
                    else if (calculation && preferred is not null && matched.FirstOrDefault(file => pathComparer.Equals(preferred, file.SourcePath)) is { } bound)
                        result.Add((project, [bound], "", false));
                    else result.Add((project, matched, pdfProblem is null ? scanned.State : IncompleteReport(pdfProblem), false));
                }
                return result;
            }, token);
            foreach (var scope in scopes)
                review.Candidates.Add(new(snapshot, scope.Project, order.Items.Single(i => i.Id == scope.Project.ItemId).Number,
                    scope.Files, scope.State, review.Changed, previous?.Candidates.SingleOrDefault(c => c.Project.Id == scope.Project.Id && !c.WasAccepted),
                    calculation, calculation ? localDrafts.GetValueOrDefault(scope.Project.Id) : null) { RetryRequired = scope.RetryRequired });
            review.Selected = review.Candidates.FirstOrDefault(c => c.Draft is not null) ?? review.Candidates.FirstOrDefault();
            review.Changed();
            previous = null; localDrafts.Clear();
            _reportReview = (order.Id, review);
            if (review.Candidates.Any(c => CalculationProjectIds(order).Contains(c.Project.Id) && c.NeedsAttention)) MarkResultStale();
            NotifyCompleteness();
        });
        return Error is null ? review : null;
    }

    private async Task PreservePendingCalculationAsync(WorkflowOrder order, Guid projectId, Guid actor,
        SpecificationDraft draft, string? sourcePath, WorkflowOfficeStorageClient? remote, CancellationToken token, bool useDownloaded = false)
    {
        if (remote is null)
        {
            await Task.Run(() => WorkflowCalculationSnapshots.PreserveAsync(order, projectId, actor, draft.Saved, draft, sourcePath, token), token);
            return;
        }
        if (order.ActiveProjects.SingleOrDefault(project => project.Id == projectId) is not { NativePath: not null } project) return;
        var folder = useDownloaded ? remote.DownloadedCalculationFolder(project.Id) :
            (await remote.OpenCalculationFolderAsync(order.Id, project, OfficeCopiesRoot, token)).Folder;
        if (folder is null) return;
        await Task.Run(() => WorkflowCalculationSnapshots.PreserveAsync(folder, order.Id, projectId, actor, null, draft,
            token, order.Version, localDraftOnly: true), token);
    }

    private void RequireUnchangedReportDrafts(WorkflowOrder order)
    {
        if (Drafts.Any(d => d.IsDirty && d.Saved != order.Specifications.SingleOrDefault(s => s.Id == d.Id)?.Current))
            throw new WorkflowValidationException("Заявка изменена другим пользователем. Ручные правки сохранены; проверьте изменения (F5).");
    }
    private void LoadReportOrder(WorkflowOrder order, IReadOnlySet<Guid>? replaced = null)
    {
        var drafts = Drafts.Where(d => d.IsDirty && replaced?.Contains(d.Id) != true).ToArray();
        var selected = SelectedProject?.Project.Id;
        LoadOrder(order);
        foreach (var draft in drafts)
        {
            var index = Drafts.ToList().FindIndex(d => d.Id == draft.Id);
            if (index >= 0) Drafts[index] = draft;
        }
        RefreshProjects(selected); NotifyOrder();
    }

    private async Task<(string? Error, bool Queued)> ApplyReportReviewAsync(WorkflowOrder previewOrder, Guid actor,
        IReadOnlyList<WorkflowReportCandidate> candidates, IWorkflowWorkspaceStore source, CancellationToken token, bool calculation, bool offline)
    {
        var saved = false; var applied = false; var queued = false;
        await RunAsync(async () =>
        {
            if (!ReferenceEquals(source, _store) || CurrentOrder?.Id != previewOrder.Id || _cuttingTaskDetached) throw new WorkflowConflictException();
            var changes = candidates.Select(candidate =>
            {
                if (!candidate.Ready || candidate.Snapshot is null || candidate.Baseline is null || candidate.Draft is not { } draft)
                    throw new WorkflowValidationException("Проверьте выбранные отчёты.");
                return (candidate.Snapshot, candidate.Baseline, Draft: draft, Parameters: draft.Parameters(),
                    Rate: draft.Rate(), Date: draft.DocumentDate(), Number: draft.Number);
            }).ToArray();
            if (changes.Length == 0) throw new WorkflowValidationException("Нет готовых отчётов для сохранения.");
            var remote = _connection.RemoteClient;
            if (!calculation) RequireUnchangedReportDrafts(previewOrder);
            foreach (var change in changes)
                await Task.Run(() => WorkflowReportFiles.RevalidateAsync(change.Snapshot, token), token);
            WorkflowWorkspace savedWorkspace;
            if (remote is not null && source is WorkflowMdbStore mdb)
            {
                var inputs = changes.Select(change => new WorkflowOfficeCalculationInput(change.Draft.Id, change.Number, change.Date,
                    change.Parameters, change.Rate, change.Draft.ImportProfile, change.Snapshot, change.Baseline)).ToArray();
                var result = await SaveOfficeCalculationAsync(remote, mdb, previewOrder, actor, inputs, token, offline);
                if (result is null) { queued = true; return; }
                savedWorkspace = result;
            }
            else
            {
                var accepted = new List<(SpecificationDraft Draft, CuttingParameters Parameters, CuttingRate Rate,
                    DateOnly Date, string Number, AcceptedReport Report)>();
                foreach (var change in changes)
                {
                    var prior = change.Draft.Saved?.Report;
                    var report = prior?.Sha256 == change.Snapshot.Sha256 ? prior :
                        await Task.Run(() => WorkflowReportFiles.ArchiveAsync(change.Snapshot, change.Baseline, token), token);
                    accepted.Add((change.Draft, change.Parameters, change.Rate, change.Date, change.Number, report));
                }
                foreach (var candidate in candidates)
                {
                    var prior = previewOrder.Specifications.SingleOrDefault(s => s.Id == candidate.Project.Id)?.Current;
                    await Task.Run(() => WorkflowCalculationSnapshots.PreserveAsync(previewOrder, candidate.Project.Id, actor, prior, null,
                        candidate.Snapshot!.SourcePath, token), token);
                    if (candidate.HasUnpreservedEdits && candidate.Draft is { } edited)
                        await PreservePendingCalculationAsync(previewOrder, candidate.Project.Id, actor, edited, candidate.Snapshot!.SourcePath, null, token);
                }
                WorkflowWorkspace Update(WorkflowWorkspace book)
                {
                    var next = book;
                    foreach (var entry in accepted)
                        next = WorkflowChanges.SaveSpecification(next, previewOrder.Id, next.Orders.Single(o => o.Id == previewOrder.Id).Version,
                            entry.Draft.Id, entry.Parameters, entry.Number, entry.Date, actor, DateTimeOffset.UtcNow,
                            entry.Draft.SourcePath, entry.Draft.ImportProfile, entry.Rate, entry.Report);
                    return next;
                }
                try { savedWorkspace = await source.WriteOrderAsync(previewOrder.Id, previewOrder.Version, Update, token); }
                catch (WorkflowConflictException) { if (calculation) CanRetryCalculation = true; throw; }
            }
            saved = true;
            if (!ReferenceEquals(source, _store) || CurrentOrder?.Id != previewOrder.Id || _cuttingTaskDetached)
                throw new WorkflowValidationException("Расчёты сохранены. Откройте прежнюю заявку и обновите журнал (F5), чтобы увидеть результат.");
            _workspace = savedWorkspace; RefreshOrders(preserveRows: true); LoadReportOrder(_workspace.Orders.Single(o => o.Id == previewOrder.Id), candidates.Select(c => c.Project.Id).ToHashSet()); applied = true;
            var bending = changes.Where(entry => entry.Parameters.HasBending && entry.Draft.Saved?.Parameters.HasBending != true).Select(entry => entry.Draft.Id).ToArray();
            if (remote is null && bending.Length > 0) await EnsureSavedBendingFoldersAsync(CurrentOrder!, bending, token);
        });
        if (!saved && !queued && Error is null) token.ThrowIfCancellationRequested();
        return (queued || saved && applied ? null : Error ?? "Отчёты не сохранены; подбор остался в окне.", queued);
    }
}
