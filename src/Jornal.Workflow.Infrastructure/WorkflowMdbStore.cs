using System.Text.Json;
using Jornal.Workflow.Core;

namespace Jornal.Workflow.Infrastructure;

public sealed partial class WorkflowMdbStore(string path, IWorkflowAccessTransport? transport = null, Guid? databaseId = null) : IWorkflowQueryStore
{
    private readonly IWorkflowAccessTransport _transport = transport ?? new WorkflowAccessClient();

    public static WorkflowMdbStore OpenOnOfficeServer(string path, IWorkflowAccessTransport? transport = null, Guid? databaseId = null) =>
        new(path, new OfficeTransport(transport ?? new WorkflowAccessClient()), databaseId);

    private sealed class OfficeTransport(IWorkflowAccessTransport inner) : IWorkflowAccessTransport
    {
        public Task<WorkflowAccessResponse> SendAsync(WorkflowAccessRequest request, CancellationToken token = default)
        {
            // Only the desktop client migrates the shared database, including on the first read.
            var inspect = request.Operation == WorkflowAccessOperation.Inspect;
            return inner.SendAsync(request with
            {
                Operation = inspect ? WorkflowAccessOperation.ReadOrders : request.Operation,
                OrderIds = inspect ? [] : request.OrderIds,
                OfficeSchema6 = true,
                SupportsProjectInclusion = true
            }, token);
        }
    }
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WorkflowCatalog? _catalog;
    private bool _inspected;
    private long _catalogVersion = -1;
    private WorkflowWorkspace _snapshot = WorkflowWorkspace.Empty;
    private WorkflowReadQuery _query = new();
    private WorkflowPageState _page = new(new());
    private WorkflowPageState _trashPage = new(new(Limit: 100));
    private Guid? _pendingCreate;
    private bool _unknownPurge;
    public string FilePath { get; } = NormalizePath(path);
    public Guid? DatabaseId { get; private set; } = databaseId;
    public WorkflowReadQuery Query
    {
        get => _query;
        set { _query = value; if (!_page.Matches(value)) _page = new(value); }
    }
    public bool HasMore => _page.HasMore;
    public bool HasMoreTrash => _trashPage.HasMore;
    public int TotalCount => _page.TotalCount;
    public int TrashCount { get; private set; }
    public bool RequiresRefresh { get; private set; }
    public int? OfficeSchemaVersion { get; private set; }
    public const string PlannedChamferUpgradeMessage = "Для отметки фаски до расчёта обновите «Сервер заявок» и один раз откройте эту MDB в обновлённых «Заявках» на рабочем компьютере.";
    internal const string ProjectInclusionUpgradeMessage = "Для отдельной галочки проекта обновите «Сервер заявок» и один раз откройте эту MDB в обновлённых «Заявках» на рабочем компьютере.";
    public Guid? RecoveredOrderId { get; private set; }
    public void AcknowledgeRecovery() { RecoveredOrderId = null; _pendingCreate = null; }
    public Task<WorkflowWorkspace> RecordShopHandoffAsync(Guid orderId, long expectedOrderVersion, Guid actor, DateTimeOffset at, CancellationToken token = default) => Locked(async () =>
    {
        if (RequiresRefresh) throw new WorkflowValidationException("Исход предыдущей записи не подтверждён. Сначала обновите журнал (F5).");
        try
        {
            var result = await _transport.SendAsync(new(1, WorkflowAccessOperation.RecordShopHandoff, FilePath, DatabaseId,
                ShopHandoff: new(orderId, expectedOrderVersion, actor, at), KnownCatalogVersion: _catalogVersion), token).ConfigureAwait(false);
            var order = result.Orders?.SingleOrDefault(o => o.Id == orderId);
            if (order?.ShopHandoff is not { } stamp || stamp.ContentHash != WorkflowShopHandoff.Hash(order) ||
                stamp.OrderVersion != expectedOrderVersion || stamp.ActorId != actor || stamp.At != DateTimeOffset.FromUnixTimeSeconds(at.ToUnixTimeSeconds()))
                throw new WorkflowOutcomeUnknownException();
            if (order.IncludedProjects.Any(p => p.ShopHandoff is not { } mark ||
                mark.ActorId != actor || mark.OrderVersion != expectedOrderVersion || mark.At != stamp.At || mark.ContentHash != WorkflowShopHandoff.ProjectHash(order, p.Id) ||
                mark.ProjectInputs != WorkflowProjectHandoffInputs.Capture(order, p.Id))) throw new WorkflowOutcomeUnknownException();
            return await MergeCommittedAsync(result, [orderId]).ConfigureAwait(false);
        }
        catch (WorkflowOutcomeUnknownException) { RequiresRefresh = true; throw; }
    }, token);
    public Task<WorkflowWorkspace> RecordProjectHandoffsAsync(Guid orderId, long expectedOrderVersion, Guid[] projectIds, Guid actor, DateTimeOffset at, CancellationToken token = default)
    {
        var ids = projectIds.ToArray();
        return Locked(async () =>
        {
            if (RequiresRefresh) throw new WorkflowValidationException("Исход предыдущей записи не подтверждён. Сначала обновите журнал (F5).");
            try
            {
                var result = await _transport.SendAsync(new(1, WorkflowAccessOperation.RecordProjectHandoffs, FilePath, DatabaseId,
                    ProjectHandoffs: new(orderId, expectedOrderVersion, ids, actor, at), KnownCatalogVersion: _catalogVersion), token).ConfigureAwait(false);
                var order = result.Orders?.SingleOrDefault(o => o.Id == orderId);
                if (order is null || order.Version != expectedOrderVersion || ids.Any(id => order.Projects.SingleOrDefault(p => p.Id == id)?.ShopHandoff is not { } mark ||
                    mark.ActorId != actor || mark.OrderVersion != expectedOrderVersion || mark.At != DateTimeOffset.FromUnixTimeSeconds(at.ToUnixTimeSeconds()) || mark.ContentHash != WorkflowShopHandoff.ProjectHash(order, id) ||
                    mark.ProjectInputs != WorkflowProjectHandoffInputs.Capture(order, id)))
                    throw new WorkflowOutcomeUnknownException();
                return await MergeCommittedAsync(result, [orderId]).ConfigureAwait(false);
            }
            catch (WorkflowOutcomeUnknownException) { RequiresRefresh = true; throw; }
        }, token);
    }
    public Task<WorkflowWorkspace> ClearShopHandoffAsync(Guid orderId, long expectedOrderVersion, WorkflowHandoffClearExpected expected, Guid actor, CancellationToken token = default) => Locked(async () =>
    {
        if (RequiresRefresh) throw new WorkflowValidationException("Исход предыдущей записи не подтверждён. Сначала обновите журнал (F5).");
        try
        {
            var result = await _transport.SendAsync(new(1, WorkflowAccessOperation.ClearShopHandoff, FilePath, DatabaseId,
                ClearShopHandoff: new(orderId, expectedOrderVersion, actor, expected), KnownCatalogVersion: _catalogVersion), token).ConfigureAwait(false);
            if (result.Orders?.SingleOrDefault(o => o.Id == orderId) is not { } order || order.Version != expectedOrderVersion || order.ShopHandoff is not null || order.Projects.Any(p => p.ShopHandoff is not null))
                throw new WorkflowOutcomeUnknownException();
            return await MergeCommittedAsync(result, [orderId]).ConfigureAwait(false);
        }
        catch (WorkflowOutcomeUnknownException) { RequiresRefresh = true; throw; }
    }, token);
    public static string NormalizePath(string value)
    {
        if (!Path.IsPathFullyQualified(value) || !Path.GetExtension(value).Equals(".mdb", StringComparison.OrdinalIgnoreCase))
            throw new WorkflowValidationException("Выберите полный путь к MDB программы «Заявки».");
        return Path.GetFullPath(value);
    }
    public Task<WorkflowWorkspace> InspectAsync(CancellationToken token = default) => Locked(async () =>
    {
        var response = await Send(WorkflowAccessOperation.Inspect, token).ConfigureAwait(false);
        var result = await MergeAsync(response, token, reset: true).ConfigureAwait(false); _inspected = true; return result;
    }, token);
    public Task<WorkflowWorkspace> ReadAsync(CancellationToken token = default) => Locked(async () =>
    {
        if (!_inspected)
        {
            await MergeAsync(await Send(WorkflowAccessOperation.Inspect, token).ConfigureAwait(false), token, reset: true).ConfigureAwait(false);
            _inspected = true;
        }
        var page = _page;
        var query = page.Filter with { BeforeUpdated = null, BeforeNumber = null, RetainIds = Retained() };
        var response = await Send(WorkflowAccessOperation.Read, token, query: query).ConfigureAwait(false);
        var accepted = page.Accept(response);
        var result = await MergeAsync(response, token, reset: true).ConfigureAwait(false);
        if (ReferenceEquals(page, _page)) _page = accepted;
        RequiresRefresh = false; _unknownPurge = false;
        RecoveredOrderId = _pendingCreate is { } id && result.Orders.Any(o => o.Id == id) ? id : null;
        return result;
    }, token);
    public Task<WorkflowWorkspace> ReadMoreAsync(CancellationToken token = default) => Locked(async () =>
    {
        var page = _page;
        if (!page.HasMore || page.Cursor is not { } cursor) return _snapshot;
        var retained = Retained();
        var response = await Send(WorkflowAccessOperation.Read, token, query: page.Filter with { BeforeUpdated = cursor.Time, BeforeNumber = cursor.Number, RetainIds = retained }).ConfigureAwait(false);
        var accepted = page.Accept(response);
        var result = await MergeAsync(response, token, requested: retained).ConfigureAwait(false);
        if (ReferenceEquals(page, _page)) _page = accepted;
        return result;
    }, token);
    public Task<WorkflowWorkspace> ReadOrderAsync(Guid id, CancellationToken token = default) => Locked(async () =>
        await MergeAsync(await Send(WorkflowAccessOperation.ReadOrders, token, ids: [id]).ConfigureAwait(false), token, requested: [id]).ConfigureAwait(false), token);
    public Task<WorkflowWorkspace> ReadOrdersAsync(Guid[] ids, CancellationToken token = default) => Locked(async () =>
        await MergeAsync(await Send(WorkflowAccessOperation.ReadOrders, token, ids: ids).ConfigureAwait(false), token, requested: ids).ConfigureAwait(false), token);
    internal Task PublishCalculationFileAsync(WorkflowCalculationFilePublication file, CancellationToken token) =>
        _transport.SendAsync(new(1, WorkflowAccessOperation.PublishCalculationFile, FilePath, DatabaseId) { CalculationFile = file }, token);
    public Task<WorkflowWorkspace> ReadTrashAsync(CancellationToken token = default) => ReadTrash(false, token);
    public Task<WorkflowWorkspace> ReadMoreTrashAsync(CancellationToken token = default) => ReadTrash(true, token);
    private Task<WorkflowWorkspace> ReadTrash(bool more, CancellationToken token) => Locked(async () =>
    {
        var page = _trashPage;
        if (more && (!page.HasMore || page.Cursor is null)) return _snapshot;
        var retained = Retained();
        var response = await Send(WorkflowAccessOperation.ReadTrash, token, query: new(Limit: 100, RetainIds: Retained(),
            BeforeUpdated: more ? page.Cursor?.Time : null, BeforeNumber: more ? page.Cursor?.Number : null)).ConfigureAwait(false);
        var accepted = page.Accept(response);
        var replace = more ? retained : retained.Concat(_snapshot.Orders.Where(o => o.IsDeleted).Select(o => o.Id)).Distinct().ToArray();
        var result = await MergeAsync(response, token, requested: replace).ConfigureAwait(false); _trashPage = accepted;
        if (!more && _unknownPurge) { RequiresRefresh = false; _unknownPurge = false; }
        return result;
    }, token);
    public Task<WorkflowWorkspace> WriteAsync(long expectedVersion, Func<WorkflowWorkspace, WorkflowWorkspace> change, CancellationToken token = default, bool backupBeforeWrite = false) =>
        Write([], expectedVersion, change, token);
    public Task<WorkflowWorkspace> WriteOrderAsync(Guid orderId, long expectedOrderVersion, Func<WorkflowWorkspace, WorkflowWorkspace> change, CancellationToken token = default, bool allowTrashed = false) =>
        WriteOrderAsync(orderId, expectedOrderVersion, change, token, allowTrashed, officeReportVersions: null);

    public Task<WorkflowWorkspace> WriteOfficeCalculationAsync(Guid orderId, long expectedOrderVersion, Func<WorkflowWorkspace, WorkflowWorkspace> change,
        WorkflowOfficeReportVersion[] reportVersions, CancellationToken token = default) =>
        WriteOrderAsync(orderId, expectedOrderVersion, change, token, allowTrashed: false, officeReportVersions: reportVersions);

    private Task<WorkflowWorkspace> WriteOrderAsync(Guid orderId, long expectedOrderVersion, Func<WorkflowWorkspace, WorkflowWorkspace> change,
        CancellationToken token, bool allowTrashed, WorkflowOfficeReportVersion[]? officeReportVersions) =>
        Write([orderId], null, book =>
        {
            var order = book.Orders.SingleOrDefault(o => o.Id == orderId);
            if (order?.Version != expectedOrderVersion) throw new WorkflowConflictException();
            if (order.IsDeleted && !allowTrashed) throw new WorkflowValidationException("Заявка находится в корзине.");
            return change(book);
        }, token, allowTrashed, officeReportVersions: officeReportVersions);
    public Task<WorkflowWorkspace> SaveEmployeeProfileAsync(Employee? expected, string name, uint color, CancellationToken token = default) =>
        Write([], null, w => WorkflowChanges.SaveEmployeeProfile(w, expected, name, color), token);
    public Task<WorkflowWorkspace> ArchiveTechnologistAsync(Employee expected, Guid actor, CancellationToken token = default) =>
        Write([], null, w => WorkflowChanges.ArchiveTechnologist(w, expected, actor), token);
    public Task<WorkflowWorkspace> WriteProjectRootAsync(string? expectedRoot, string? root, CancellationToken token = default) =>
        Write([], null, w =>
        {
            var next = WorkflowProjects.SetRoot(w, root);
            if (w.ProjectRoot != expectedRoot && w.ProjectRoot != next.ProjectRoot) throw new WorkflowConflictException();
            return next;
        }, token);
    public Task<WorkflowWorkspace> PurgeTrashedOrdersAsync(IReadOnlyList<WorkflowTrashTarget> targets, Guid actor, CancellationToken token = default) =>
        Purge(targets.ToArray(), actor, token);
    private Task<WorkflowWorkspace> Purge(WorkflowTrashTarget[] targets, Guid actor, CancellationToken token) => Locked(async () =>
    {
        if (RequiresRefresh) throw new WorkflowValidationException("Исход предыдущей записи не подтверждён. Сначала обновите журнал (F5).");
        if (targets.Length == 0) return _snapshot;
        try
        {
            var response = await _transport.SendAsync(new(1, WorkflowAccessOperation.Purge, FilePath, DatabaseId,
                KnownCatalogVersion: _catalog is null ? null : _catalogVersion, TrashTargets: targets, ActorId: actor), token).ConfigureAwait(false);
            return await MergeCommittedAsync(response, targets.Select(t => t.OrderId).ToArray()).ConfigureAwait(false);
        }
        catch (WorkflowOutcomeUnknownException) { RequiresRefresh = true; _unknownPurge = true; throw; }
    }, token);
    public Task<(WorkflowWorkspace Workspace, Guid OrderId)> CreateOrderFromNamesAsync(string manager, string customer, Guid actor, DateTimeOffset at, CancellationToken token = default) =>
        CreateOrderFromNamesAsync(manager, customer, actor, at, _pendingCreate ?? Guid.NewGuid(), null, token);

    public Task<(WorkflowWorkspace Workspace, Guid OrderId)> CreateOfficeOrderAsync(Guid id, string manager, string customer,
        Guid actor, DateTimeOffset at, Action<long> beforeInsert, CancellationToken token = default) =>
        CreateOrderFromNamesAsync(manager, customer, actor, at, id, beforeInsert, token);

    private async Task<(WorkflowWorkspace Workspace, Guid OrderId)> CreateOrderFromNamesAsync(string manager, string customer,
        Guid actor, DateTimeOffset at, Guid id, Action<long>? beforeInsert, CancellationToken token)
    {
        var recoverInStore = beforeInsert is null;
        var workspace = await Write(recoverInStore ? [] : [id], null, w =>
        {
            if (w.Orders.Any(order => order.Id == id)) return w;
            var next = WorkflowChanges.CreateOrderFromNames(w, manager, customer, actor, at, out var generated);
            return next with { Orders = next.Orders.Select(o => o.Id == generated ? o with { Id = id } : o).ToArray() };
        }, token, creation: recoverInStore ? id : null, beforeOfficeInsert: beforeInsert).ConfigureAwait(false);
        if (recoverInStore) _pendingCreate = null;
        return (workspace, id);
    }
    private Task<WorkflowWorkspace> Write(Guid[] ids, long? expectedVersion, Func<WorkflowWorkspace, WorkflowWorkspace> change, CancellationToken token,
        bool allowTrashed = false, Guid? creation = null, WorkflowOfficeReportVersion[]? officeReportVersions = null,
        Action<long>? beforeOfficeInsert = null) => Locked(async () =>
    {
        if (RequiresRefresh) throw new WorkflowValidationException("Исход предыдущей записи не подтверждён. Сначала обновите журнал (F5) и проверьте результат.");
        var read = await Send(WorkflowAccessOperation.ReadOrders, token, ids: ids).ConfigureAwait(false);
        await MergeAsync(read, token, requested: ids).ConfigureAwait(false);
        var before = _catalog!.WithOrders(read.Revision, read.Orders!);
        if (expectedVersion is { } expected && before.Version != expected) throw new WorkflowConflictException();
        var next = change(before); next.Validate();
        var catalog = SameCatalog(WorkflowCatalog.From(before), WorkflowCatalog.From(next)) ? null : WorkflowCatalog.From(next);
        var changes = before.Orders.Select(o => o.Id).Union(next.Orders.Select(o => o.Id)).Select(id =>
        {
            var old = before.Orders.SingleOrDefault(o => o.Id == id); var value = next.Orders.SingleOrDefault(o => o.Id == id);
            return SameOrder(old, value) ? null : new WorkflowOrderReplacement(id, old?.Version, value, allowTrashed);
        }).OfType<WorkflowOrderReplacement>().ToArray();
        if (catalog is null && changes.Length == 0) return _snapshot;
        if (read.OfficeSchemaVersion is < WorkflowMdbSchema.ProjectInclusionVersion &&
            changes.Any(change => change.Value?.Projects.Any(p => p.Inclusion != ProjectInclusion.Inherited) == true))
            throw new WorkflowValidationException(ProjectInclusionUpgradeMessage);
        if (read.OfficeSchemaVersion is < WorkflowMdbSchema.PlannedChamferVersion &&
            changes.Any(change => change.Value?.Projects.Any(p => p.HasPlannedChamfer) == true))
            throw new WorkflowValidationException(PlannedChamferUpgradeMessage);
        // Persist the same revision that MDB checks inside its write transaction.
        beforeOfficeInsert?.Invoke(read.Revision);
        var patch = new WorkflowAccessPatch(beforeOfficeInsert is null ? expectedVersion : read.Revision,
            read.CatalogVersion, catalog, changes) { OfficeReportVersions = officeReportVersions, SupportsPlannedChamfer = true };
        try
        {
            var result = await Send(WorkflowAccessOperation.Apply, token, patch: patch).ConfigureAwait(false);
            return await MergeCommittedAsync(result, changes.Select(c => c.Id).ToArray()).ConfigureAwait(false);
        }
        catch (WorkflowOutcomeUnknownException) { RequiresRefresh = true; if (creation is { } id) _pendingCreate = id; throw; }
    }, token);
    private static bool SameOrder(WorkflowOrder? a, WorkflowOrder? b) => ReferenceEquals(a, b) || a is not null && b is not null && JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
    private static bool SameCatalog(WorkflowCatalog a, WorkflowCatalog b) =>
        Same(a.Employees, b.Employees) && Same(a.Customers, b.Customers) && Same(a.Machines, b.Machines) && Same(a.Rates, b.Rates) && a.ProjectRoot == b.ProjectRoot &&
        (ReferenceEquals(a.PriceSource, b.PriceSource) || JsonSerializer.Serialize(a.PriceSource) == JsonSerializer.Serialize(b.PriceSource));
    private static bool Same<T>(T[] a, T[] b) => ReferenceEquals(a, b) || a.SequenceEqual(b);
    private Guid[] Retained() => (Query.RetainIds ?? []).Concat(_pendingCreate is { } id ? new[] { id } : Array.Empty<Guid>()).Distinct().ToArray();
    private Task<WorkflowAccessResponse> Send(WorkflowAccessOperation operation, CancellationToken token, WorkflowReadQuery? query = null, Guid[]? ids = null, WorkflowAccessPatch? patch = null) =>
        _transport.SendAsync(new(1, operation, FilePath, DatabaseId, query, ids, patch, _catalog is null ? null : _catalogVersion), token);
    private async Task<WorkflowWorkspace> Locked(Func<Task<WorkflowWorkspace>> action, CancellationToken token)
    { await _gate.WaitAsync(token).ConfigureAwait(false); try { return await action().ConfigureAwait(false); } finally { _gate.Release(); } }
}
