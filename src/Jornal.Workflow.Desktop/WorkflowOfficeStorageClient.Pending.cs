using System.Text.Json;
using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;

namespace Jornal.Workflow.Desktop;

internal sealed record WorkflowOfficePendingFiles(Guid[] Projects, Guid[] Unavailable, bool IndexUnavailable = false)
{
    public bool Incomplete => IndexUnavailable || Unavailable.Length > 0;
    internal WorkflowOfficePendingCopy[] Details { get; init; } = [];

    internal WorkflowOfficePendingFiles Update(IReadOnlySet<Guid> scope, WorkflowOfficePendingFiles latest) => latest.IndexUnavailable
        ? this with { IndexUnavailable = true }
        : new(Projects.Where(id => !scope.Contains(id)).Concat(latest.Projects).ToArray(),
            Unavailable.Where(id => !scope.Contains(id)).Concat(latest.Unavailable).ToArray(), IndexUnavailable)
        { Details = Details.Where(copy => !scope.Contains(copy.ProjectId)).Concat(latest.Details).ToArray() };
}

internal sealed class WorkflowOfficePendingCopy(Guid projectId)
{
    internal Guid ProjectId { get; } = projectId;
    internal string? Folder { get; set; }
    internal string? AcceptedReport { get; set; }
    internal List<string> ChangedFiles { get; } = [];
    internal List<string> UnreadableFiles { get; } = [];
    internal bool Incomplete { get; set; }
    internal string? Problem { get; set; }
}

internal sealed record WorkflowOfficeFileBatch(int Completed, int Sent, string[] Problems);

internal sealed partial class WorkflowOfficeStorageClient
{
    private const string CopyReportSuffix = ".accepted-report.json";
    private sealed record CopyReport(long OrderVersion, string? Name);

    internal void RememberCopyReport(WorkflowOrder order, Guid project)
    {
        var original = DefaultCopyFolder(project);
        var location = original + ".location";
        if (!Directory.Exists(original) && !File.Exists(location)) return;
        var file = original + CopyReportSuffix;
        var name = WorkflowOfficeProjectPaths.AcceptedReportName(order, project);
        if (name is not null && !WorkflowWindowsFolderName.IsValid(name)) return;
        try
        {
            WorkflowOfficeProjectPaths.RequireOrdinaryCopyPath(original + ".lock");
            using var lease = LockCopy(original);
            if (!Directory.Exists(original) && !File.Exists(location)) return;
            var saved = ReadCopyReport(file);
            if (saved is not null && saved.OrderVersion >= order.Version || saved is null && name is null) return;
            WriteLocalState(file, JsonSerializer.SerializeToUtf8Bytes(new CopyReport(order.Version, name), JsonOptions));
        }
        catch (Exception ex) when (IsCopyUnavailable(ex)) { /* The report name is only a local hint. */ }
    }

    private static CopyReport? ReadCopyReport(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            WorkflowOfficeProjectPaths.RequireOrdinaryCopyPath(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > 4096) return null;
            var report = JsonSerializer.Deserialize<CopyReport>(file, JsonOptions);
            return report is { OrderVersion: > 0 } && (report.Name is null || WorkflowWindowsFolderName.IsValid(report.Name))
                ? report : null;
        }
        catch (Exception ex) when (IsCopyUnavailable(ex)) { return null; }
    }

    private static void ForgetCopyReport(string original)
    {
        var path = original + CopyReportSuffix;
        if (!File.Exists(path)) return;
        try
        {
            WorkflowOfficeProjectPaths.RequireOrdinaryCopyPath(path);
            File.Delete(path);
        }
        catch (Exception ex) when (IsCopyUnavailable(ex)) { /* This hint can be refreshed on the next download. */ }
    }

    internal async Task<WorkflowOfficePendingFiles> ScanPendingFilesAsync(CancellationToken token, IReadOnlySet<Guid>? scope = null,
        CuttingProject[]? orderProjects = null, string? copiesRoot = null, bool includeDetails = false)
    {
        IEnumerable<(Guid Id, string? NativePath)> copies;
        try
        {
            copies = orderProjects is not null ? orderProjects.Select(project => (project.Id, project.NativePath)) :
                FindLocalCopies(token).Where(id => scope is null || scope.Contains(id)).Select(id => (id, (string?)null));
        }
        catch (Exception ex) when (IsCopyUnavailable(ex)) { return new([], [], IndexUnavailable: true); }

        var pending = new List<Guid>();
        var unavailable = new List<Guid>();
        var details = includeDetails ? new List<WorkflowOfficePendingCopy>() : null;
        foreach (var (id, nativePath) in copies)
        {
            token.ThrowIfCancellationRequested();
            var detail = details is null ? null : new WorkflowOfficePendingCopy(id);
            bool? changed;
            try
            {
                changed = await HasPendingFilesAsync(id, copiesRoot, nativePath, token, indexedCopy: orderProjects is null, detail: detail);
            }
            catch (Exception ex) when (IsCopyUnavailable(ex))
            {
                changed = null;
                if (detail is not null && ex is WorkflowValidationException) detail.Problem = ex.Message;
            }
            var incomplete = changed is null || detail is { Incomplete: true };
            if (changed is true) pending.Add(id);
            if (incomplete) unavailable.Add(id);
            if (detail is not null && (changed is true || incomplete))
            {
                detail.Incomplete = incomplete;
                if (orderProjects is null && detail.ChangedFiles.Count > 0)
                    detail.AcceptedReport = ReadCopyReport(DefaultCopyFolder(id) + CopyReportSuffix)?.Name;
                details!.Add(detail);
            }
        }
        return new(pending.ToArray(), unavailable.ToArray()) { Details = details?.ToArray() ?? [] };
    }

    private Guid[] FindLocalCopies(CancellationToken token)
    {
        var copies = new HashSet<Guid>();
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(CopyIndexFolder))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(entry);
                if (name.EndsWith(".location", StringComparison.Ordinal))
                    name = Path.GetFileNameWithoutExtension(name);
                else if (name.EndsWith(CleanupMoveSuffix, StringComparison.Ordinal))
                    name = name[..^CleanupMoveSuffix.Length];
                if (Guid.TryParseExact(name, "N", out var id) && id != Guid.Empty)
                    copies.Add(id);
            }
        }
        catch (DirectoryNotFoundException) { return []; }
        return copies.Order().ToArray();
    }

    internal async Task<WorkflowOfficeFileBatch> PublishPendingFilesAsync(Guid[] projects, WorkflowOrder[] visibleOrders,
        IProgress<int> progress, CancellationToken token, WorkflowOrder? orderScope = null, string? copiesRoot = null)
    {
        if (!settings.CanWrite) throw new WorkflowValidationException("На сервере выключено удалённое сохранение.");
        var missing = projects.ToHashSet();
        var targets = new Dictionary<Guid, (WorkflowOrder Order, CuttingProject Project)>();
        var problems = new List<string>();
        var failedLookup = false;
        try { await FindOfficeProjectsAsync(missing, visibleOrders, targets, token, orderScope?.Id); }
        catch (WorkflowOfficeSyncUnavailableException ex) { return new(0, 0, [ex.Message]); }
        catch (Exception ex) when (IsCopyUnavailable(ex) || ex is WorkflowConflictException) { failedLookup = true; }

        var completed = 0;
        var sent = 0;
        var checkedProjects = 0;
        foreach (var project in projects)
        {
            token.ThrowIfCancellationRequested();
            if (targets.TryGetValue(project, out var target))
            {
                try
                {
                    RememberCopyReport(target.Order, project);
                    var publication = await PublishCopyAsync(target.Order.Id, project, token, copiesRoot, target.Project.NativePath,
                        reportName: WorkflowOfficeProjectPaths.AcceptedReportName(target.Order, project), verifyProject: target.Project);
                    sent += publication.Sent;
                    problems.AddRange(publication.Problems.Select(message => $"{target.Project.Name} — {message}"));
                    if (publication.StopReason is { } stop)
                    {
                        problems.Add(stop);
                        return new(completed, sent, problems.ToArray());
                    }
                    if (publication.Problems.Length == 0) completed++;
                }
                catch (Exception ex) when (IsCopyUnavailable(ex) || ex is WorkflowConflictException or HttpRequestException ||
                    ex is OperationCanceledException && !token.IsCancellationRequested)
                {
                    var message = ex is WorkflowValidationException ? ex.Message : "Не удалось подтвердить отправку. Проверьте связь и закройте файлы проекта.";
                    problems.Add($"{target.Project.Name} — {message}");
                }
            }
            progress.Report(++checkedProjects);
        }
        if (missing.Count > 0 && orderScope is not null && !failedLookup)
            problems.AddRange(orderScope.Projects.Where(project => missing.Contains(project.Id)).Select(project =>
                $"{project.Name} — проект недоступен в активной заявке. Обновите журнал и проверьте корзину."));
        else if (missing.Count > 0)
            problems.Add(failedLookup
                ? $"Проектов, для которых не удалось проверить офисную заявку: {missing.Count}. Проверьте связь и повторите отправку."
                : $"Проектов, которых нет в активных заявках сервера: {missing.Count}. Проверьте корзину заявок и проектов.");
        return new(completed, sent, problems.ToArray());
    }

    private async Task FindOfficeProjectsAsync(HashSet<Guid> missing, WorkflowOrder[] visibleOrders,
        Dictionary<Guid, (WorkflowOrder Order, CuttingProject Project)> targets, CancellationToken token, Guid? orderScope = null)
    {
        void FindTargets(IEnumerable<WorkflowOrder> orders)
        {
            foreach (var order in orders.Where(o => !o.IsDeleted && (orderScope is null || o.Id == orderScope)))
                foreach (var project in order.ActiveProjects)
                    if (missing.Remove(project.Id))
                        targets.Add(project.Id, (order, project));
        }

        var query = new WorkflowReadQuery();
        long? catalogVersion = null;
        // The visible list may predate edits made on another computer.
        IEnumerable<Guid> knownOrders = orderScope is { } id ? [id] : visibleOrders
            .Where(order => !order.IsDeleted && order.ActiveProjects.Any(project => missing.Contains(project.Id))).Select(order => order.Id);
        foreach (var ids in knownOrders.Distinct().Chunk(query.Limit))
        {
            var current = await SendStorageAsync(new(1, WorkflowAccessOperation.ReadOrders, "", OrderIds: ids,
                KnownCatalogVersion: catalogVersion), token, workingFiles: true);
            catalogVersion = current.CatalogVersion;
            FindTargets(current.Orders!);
        }
        // Old copies only store the project ID. Search beyond the current date and filters.
        while (orderScope is null && missing.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var page = await SendStorageAsync(new(1, WorkflowAccessOperation.Read, "", Query: query, KnownCatalogVersion: catalogVersion), token, workingFiles: true);
            catalogVersion = page.CatalogVersion;
            FindTargets(page.Orders!);
            if (!page.HasMore || missing.Count == 0) break;
            var lastId = page.PageIds?.LastOrDefault();
            var last = page.Orders!.SingleOrDefault(o => o.Id == lastId);
            if (last is null || query.BeforeUpdated is { } before &&
                (last.UpdatedAt > before || last.UpdatedAt == before && last.Number >= query.BeforeNumber))
                throw new InvalidDataException("Сервер не вернул следующую страницу заявок.");
            query = query with { BeforeUpdated = last.UpdatedAt, BeforeNumber = last.Number };
        }
    }

    private static bool IsCopyUnavailable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or WorkflowValidationException or InvalidDataException or JsonException;

    internal async Task<WorkflowOrder> ReadActiveOrderForWorkingFilesAsync(Guid order, CancellationToken token)
    {
        var snapshot = await SendStorageAsync(new(1, WorkflowAccessOperation.ReadOrders, "", OrderIds: [order]), token, workingFiles: true);
        return snapshot.Orders!.SingleOrDefault(candidate => candidate.Id == order && !candidate.IsDeleted)
            ?? throw new WorkflowValidationException("Заявка недоступна на сервере. Обновите журнал и проверьте корзину.");
    }
}
