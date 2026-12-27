using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jornal.Desktop.ViewModels;
using Jornal.Infrastructure.Diagnostics;
using Jornal.Parsing.Documents;
using Jornal.Parsing.Specifications;
using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;

namespace Jornal.Workflow.Desktop;

public sealed partial class WorkflowOrderRow(WorkflowOrder order, string customer, string manager, string technologist) : ObservableObject
{
    public WorkflowOrder Order { get; private set; } = order;
    public string Customer { get; private set; } = customer;
    public string Manager { get; private set; } = manager;
    public string Technologist { get; private set; } = technologist;
    public Employee? Creator { get; set; }
    public IBrush? CreatorBrush => Creator?.ColorArgb is { } color ? new SolidColorBrush(Color.FromUInt32(color)) : null;
    public string CreatorDescription => Creator is { } creator ? "Создал: " + creator.Name +
        (creator.ColorArgb is null ? " · цвет не выбран" : "") : "Автор создания не указан";
    public Employee? ShopHandoffActor { get; set; }
    private bool _handoffChanged = order.HasShopHandoff && !order.HasCurrentShopHandoff;
    public bool HasShopHandoff => !IsMissing && Order.HasShopHandoff;
    public bool HasShopHandoffChanges => HasShopHandoff && _handoffChanged;
    public string ShopHandoffHint => HasShopHandoff && Order.ShopHandoff is { } stamp ?
        "Передано в цех · " + stamp.At.ToLocalTime().ToString("dd.MM.yyyy HH:mm") + "\nТехнолог: " + (ShopHandoffActor?.Name ?? "не указан") +
         (HasShopHandoffChanges ? "\nПосле передачи были изменения." : "\nПосле передачи значимых изменений нет.") : "";
    private uint _shopHandoffColor = 0xFF80FFFF;
    public IBrush ShopHandoffBrush => new SolidColorBrush(Color.FromUInt32(_shopHandoffColor));
    internal void ApplyShopHandoffColor(uint color)
    { if (_shopHandoffColor != color) { _shopHandoffColor = color; OnPropertyChanged(nameof(ShopHandoffBrush)); } }
    public string Number => Order.DisplayNumber;
    public string NumberDate => Number[..10];
    public string NumberTime => Number[11..13] + ":" + Number[13..15] + ":" + Number[15..17] + Number[17..];
    public string NumberCaption => "Заявка " + Number;
    public string NumberHint => NumberCaption + "\n" + CreatorDescription + (HasShopHandoff ? "\n" + ShopHandoffHint : "");
    public string Blcb => Order.Blcb ?? "—";
    public int SpecificationCount => Order.ActiveSpecifications.Count();
    public string Total => !Order.ActiveSpecifications.Any() ? "—" : SpecificationDraft.Money(Order.CuttingTotal);
    public string Updated => Order.UpdatedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    public bool HasDraft { get; set; }
    public bool IsMissing { get; set; }
    public string SearchDetail { get; set; } = "";
    public bool HasSearchDetail => SearchDetail.Length > 0;
    public string Details => (IsMissing ? "Удалена · локальный черновик · " : HasDraft ? "Черновик · " : "") + Manager + " · БЛЦБ " + Blcb;
    internal void ApplyDraftState(bool value)
    {
        if (HasDraft == value) return;
        HasDraft = value; OnPropertyChanged(nameof(HasDraft)); OnPropertyChanged(nameof(Details));
    }
    internal void Apply(WorkflowOrderRow incoming)
    {
        var changed = Order.Version != incoming.Order.Version || Customer != incoming.Customer || Manager != incoming.Manager ||
            Technologist != incoming.Technologist || Creator != incoming.Creator || HasDraft != incoming.HasDraft ||
            IsMissing != incoming.IsMissing || SearchDetail != incoming.SearchDetail || Order.ShopHandoff != incoming.Order.ShopHandoff || ShopHandoffActor != incoming.ShopHandoffActor;
        Order = incoming.Order; Customer = incoming.Customer; Manager = incoming.Manager; Technologist = incoming.Technologist;
        Creator = incoming.Creator; HasDraft = incoming.HasDraft; IsMissing = incoming.IsMissing; SearchDetail = incoming.SearchDetail;
        _handoffChanged = incoming._handoffChanged; ShopHandoffActor = incoming.ShopHandoffActor; ApplyShopHandoffColor(incoming._shopHandoffColor);
        if (!changed) return;
        OperationBadges = incoming.OperationBadges;
        foreach (var name in new[] { nameof(Order), nameof(Customer), nameof(Manager), nameof(Technologist), nameof(Creator),
            nameof(CreatorBrush), nameof(CreatorDescription), nameof(Number), nameof(NumberDate), nameof(NumberTime), nameof(NumberCaption),
            nameof(NumberHint), nameof(Blcb), nameof(SpecificationCount), nameof(Total), nameof(Updated), nameof(HasDraft), nameof(IsMissing),
            nameof(SearchDetail), nameof(HasSearchDetail), nameof(Details), nameof(HasShopHandoff), nameof(HasShopHandoffChanges), nameof(ShopHandoffHint),
            nameof(OperationBadges), nameof(HasOperationBadges) }) OnPropertyChanged(name);
    }
}
public partial class WorkflowViewModel : ObservableObject
{
    private WorkflowConnection _connection;
    private IWorkflowWorkspaceStore _store => _connection.Store;
    private WorkflowWorkspace _workspace = WorkflowWorkspace.Empty;
    private Guid? _openOrderId;
    private long? _loadedOrderVersion;
    private WorkflowOrder? _loadedOrderSnapshot;
    private string _loadedManagerName = "";
    private string _loadedCustomerName = "";
    private bool _refreshing;
    public AppUpdatesViewModel Updates { get; }
    public DiagnosticService? Diagnostics { get; }
    public ObservableCollection<WorkflowOrderRow> Orders { get; } = [];
    public ObservableCollection<Employee> Employees { get; } = [];
    public ObservableCollection<SpecificationDraft> Drafts { get; } = [];
    public static IReadOnlyList<string> KnownMaterialGroups { get; } = ["Базовая", "Нержавеющая сталь", "Цветные металлы"];
    public IReadOnlyList<string> MaterialGroups => KnownMaterialGroups;
    [ObservableProperty] private WorkflowOrderRow? _selectedOrder;
    [ObservableProperty] private SpecificationDraft? _selectedDraft;
    [ObservableProperty] private Employee? _currentEmployee;
    [ObservableProperty] private string _managerName = "";
    [ObservableProperty] private string _orderCustomerName = "";
    [ObservableProperty] private Employee? _technologist;
    [ObservableProperty] private string _newCustomer = "";
    [ObservableProperty] private string _newManager = "";
    [ObservableProperty] private string? _blcb;
    [ObservableProperty] private bool _isCreating;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _error;
    public bool HasError => !string.IsNullOrWhiteSpace(Error);
    partial void OnErrorChanged(string? value) { OnPropertyChanged(nameof(HasError)); NotifyNavigation(); }
    [ObservableProperty] private string _resultText = "";
    [ObservableProperty] private string _search = "";
    public bool IsJournal => _openOrderId is null;
    public bool IsOrderOpen => _openOrderId is not null;
    public bool HasSelectedDraft => SelectedDraft is not null;
    internal string? SpecificationSourcePath => SelectedDraft?.Saved?.SourcePath is { } path &&
        (IsRemoteStorage ? SelectedProject?.Project.NativePath is not null : Path.IsPathFullyQualified(path)) &&
        WorkflowReportFiles.IsReport(WorkflowOfficeProjectPaths.FileName(path)) ? path : null;
    public bool CanOpenSpecificationSource => SpecificationSourcePath is not null;
    [ObservableProperty] private string? _specificationSourceWarning;
    public bool HasSpecificationSourceWarning => SpecificationSourceWarning is not null;
    internal AcceptedReport? CalculationArchiveToOpen => !IsRemoteStorage && HasSpecificationSourceWarning ? SelectedDraft?.Saved?.Report : null;
    partial void OnSpecificationSourceWarningChanged(string? value) => OnPropertyChanged(nameof(HasSpecificationSourceWarning));
    public bool CanUse => !IsBusy && !_readingDatabase && !_savingProjectInclusion && !Updates.IsApplying;
    public bool CanBrowseWorkspace => (!IsBusy || _savingProjectInclusion) && !Updates.IsApplying;
    public bool HasPendingEdits => HasCurrentCardEdits || HasPendingReportEdits || _workspace.Orders.Any(o => o.HasProjectRename) ||
        _cards.Any(pair => ((pair.Key != _openOrderId || IsCreating) && pair.Value.HasEdits) ||
            !_workspace.Orders.Any(o => o.Id == pair.Key) && pair.Value.Result.Length > 0);
    public string OrderTitle => CurrentOrder is { } o ? $"Заявка {o.DisplayNumber} · {CustomerName(o.CustomerId)}" : "Заявки";
    public string TotalText => CurrentOrder is { } o && o.ActiveSpecifications.Any() ? "Резка: " + SpecificationDraft.Money(o.CuttingTotal) + " ₽" +
        (o.PendingProjectCount > 0 ? " · частично" : "") : "Резка не рассчитана";
    public string BendingText => CurrentOrder is { } o ? $"Гибка: {o.ActiveSpecifications.Count(s => s.Current.Parameters.HasBending)} спецификаций · цена отдельно" : "";
    private WorkflowOrder? CurrentOrder => _openOrderId is { } id ? _workspace.Orders.SingleOrDefault(o => o.Id == id) ??
        (_loadedOrderSnapshot?.Id == id ? _loadedOrderSnapshot : null) : null;

    public WorkflowViewModel(IWorkflowWorkspaceStore store, AppUpdatesViewModel updates, DiagnosticService? diagnostics = null,
        WorkflowPreferencesStore? preferences = null, IWorkflowDatabaseService? databases = null, WorkflowPreferences? initialPreferences = null,
        IWorkflowWordMapEditor? wordMapEditor = null, IWorkflowAccessTransport? remoteTransport = null)
    {
        _connection = new(store, Office: initialPreferences?.ActiveOfficeStorage, RemoteClient: remoteTransport as WorkflowOfficeStorageClient);
        Updates = updates; Diagnostics = diagnostics;
        _wordMapEditor = wordMapEditor ?? new WorkflowWordMapProcess(Environment.ProcessPath!,
            string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase) ? typeof(Program).Assembly.Location : null);
        _preferences = preferences ?? new(store is WorkflowMdbStore ? WorkflowIdentity.PreferencesPath : Path.Combine(Path.GetDirectoryName(store.FilePath)!, "preferences.json"));
        _databases = databases ?? new WorkflowDatabaseService();
        _startupProfile = new WorkflowStartupProfileStore(_preferences.ProfileCachePath).Load();
        try
        {
            ApplyLocalPreferences(_preferences, initialPreferences ?? _preferences.Load());
            _startupPreferencesPrepared = initialPreferences is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException or WorkflowValidationException)
        { /* Reload reports local settings errors while keeping connection recovery available. */ }
    }

    [RelayCommand]
    private async Task ReloadAsync(CancellationToken token)
    {
        if (HasCurrentCardEdits && !RequiresDatabaseRefresh && !ShowOfflineJournal) { Error = "Сохраните или отмените изменения текущей карточки перед обновлением."; return; }
        CancelDatabaseSearch();
        await RunAsync(async () =>
        {
            CaptureCard(); var restore = (RequiresDatabaseRefresh || ShowOfflineJournal) && _openOrderId is { } oldId ? _cards.GetValueOrDefault(oldId) : null;
            _loadedOrderSnapshot = CurrentOrder; ConfigureDatabaseQuery();
            try { if (!_startupPreferencesPrepared) LoadLocalPreferences(_preferences); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
            { Error = "Не удалось прочитать локальные настройки. Данные заявок доступны; проверьте профиль и списки."; }
            finally { _startupPreferencesPrepared = false; }
            RefreshOfficeOrderQueue();
            _initialProfileReadFinished = false; NotifyProfile();
            WorkflowWorkspace workspace;
            try { workspace = await _store.ReadAsync(token); }
            catch (WorkflowOfficeConnectionLostException) when (!token.IsCancellationRequested && _connection.RemoteClient is { } remote)
            {
                await ShowOfficeOutageAsync(remote, token);
                if (!ShowOfflineJournal && _hasLoadedOrders) throw;
                return;
            }
            catch (Exception) when (ShowOfflineJournal) { ClearOfflineOfficeFolders(); throw; }
            finally { _initialProfileReadFinished = true; NotifyProfile(); }
            token.ThrowIfCancellationRequested();
            ClearOfflineOfficeFolders();
            _reportReview = null; _reportImportOrderId = null;
            ResetCuttingTask();
            _workspace = workspace; _hasLoadedOrders = true; _orderQueryFailed = false; RecordListedSnapshot(workspace);
            if (IsCurrentOrderMissing && string.IsNullOrEmpty(ResultText) && restore?.HasEdits != true) ForgetOpenCard();
            RefreshEmployees(_connection.EmployeeId);
            Technologist ??= CurrentEmployee;
            RefreshOrders();
            NotifyPriceCatalog();
            await RememberOfflineJournalAsync(workspace, token);
            token.ThrowIfCancellationRequested();
            if (!await RecoverOfficeOrderAsync(token))
            {
                if (_store is WorkflowMdbStore { RecoveredOrderId: { } recovered } mdb && _workspace.Orders.SingleOrDefault(o => o.Id == recovered) is { } created)
                { IsCreating = false; LoadOrder(created); mdb.AcknowledgeRecovery(); }
                else if (CurrentOrder is { } order) { LoadOrder(order); if (restore is not null) RestoreCard(order, restore); }
                else if (SelectedOrder is { } selected) LoadOrder(selected.Order);
            }
            NotifyDatabase();
            await RememberStartupProfileAsync();
        });
    }
    [RelayCommand(CanExecute = nameof(CanStartNewOrder))]
    private void NewOrder()
    {
        if (!CanUse || IsCreating) return;
        if (OrderCreationAuthorProblem is { } problem) { Error = problem; return; }
        CaptureCard();
        IsCreating = true; NewCustomer = ""; NewManager = ""; Error = null;
        TryRestoreOfficeCreation(RestoreOfficeOrderForm);
    }
    [RelayCommand]
    private void CancelNewOrder()
    {
        IsCreating = false; Error = null;
        if (CurrentOrder is { } order && _cards.TryGetValue(order.Id, out var state)) RestoreCard(order, state);
    }
    [RelayCommand(CanExecute = nameof(CanCreateOrder), AllowConcurrentExecutions = true)]
    private async Task CreateOrderAsync()
    {
        if (!CanUse) return;
        if (_connection.RemoteClient is { } client)
        {
            if (IsCreating && CanCreateOrder && (OfflineOrderActor ?? ActiveEmployee?.Id) is { } actor)
                await QueueNewOfficeOrderAsync(client, actor);
            return;
        }
        await RunAsync(async () =>
        {
            var customer = NewCustomer; var manager = NewManager; var actorId = ActorId();
            var created = await _store.CreateOrderFromNamesAsync(manager, customer, actorId, DateTimeOffset.Now);
            _workspace = created.Workspace;
            ShowCreatedOrder(_workspace.Orders.Single(o => o.Id == created.OrderId), actorId);
        });
    }
    private void ShowCreatedOrder(WorkflowOrder created, Guid actor)
    {
        RefreshEmployees(actor);
        IsCreating = false; IsPlanning = false; _preparedProject = null; Search = "";
        if (!IsInPeriod(created)) FilterDate = null;
        RefreshOrders();
        LoadOrder(created);
        RefreshOrders();
        if (created.IsDeleted) Error = "Заявка была сохранена и сейчас находится в корзине.";
    }
    [RelayCommand]
    private void OpenOrder()
    {
        if (SelectedOrder is null || !CanUse) return;
        SwitchCard(SelectedOrder.Order);
    }
    [RelayCommand]
    private void Back()
    {
        if (HasCurrentCardEdits) { Error = "Сохраните или отмените изменения спецификаций."; return; }
        _openOrderId = null; ResetResultPresentation(); Drafts.Clear(); SelectedDraft = null; Projects.Clear(); SelectedProject = null; ResultText = ""; IsResultExpanded = false; ResultIsStale = false; NotifyOrder();
    }
    internal void AddLegacySpecificationDraft()
    {
        if (!CanUse || !IsCurrentOrderActive) return;
        var draft = new SpecificationDraft(); Drafts.Add(draft); SelectedDraft = draft; RefreshProjects(draft.Id);
    }
    [RelayCommand(CanExecute = nameof(CanCancelDraft))]
    private void CancelDraft()
    {
        if (SelectedDraft is not { } draft || !CanUse) return;
        var saved = CurrentOrder?.Specifications.SingleOrDefault(s => s.Id == draft.Id);
        var index = Drafts.IndexOf(draft);
        if (saved is null) { Drafts.Remove(draft); SelectedDraft = Drafts.FirstOrDefault(); RefreshProjects(SelectedDraft?.Id); }
        else { Drafts[index] = CreateDraft(saved); SelectedDraft = Drafts[index]; }
        Error = null; NotifyCompleteness();
    }
    [RelayCommand(CanExecute = nameof(CanSaveHeader))]
    private async Task SaveHeaderAsync()
    {
        if (!CanUse || !IsCurrentOrderActive || CurrentOrder is not { IsDeleted: false } order) return;
        await RunAsync(async () =>
        {
            var managerName = HasManagerEdit ? ManagerName : null; var customerName = HasCustomerEdit ? OrderCustomerName : null;
            var technologistId = Technologist?.Id ?? Guid.Empty;
            var actorId = ActorId(); var blcb = Blcb; var expected = CardVersion;
            _workspace = await _store.WriteOrderAsync(order.Id, expected, book => WorkflowChanges.UpdateOrderFromManagerName(book, order.Id, expected,
                managerName, technologistId, blcb, actorId, DateTimeOffset.UtcNow, customerName, updateManagerSpelling: true));
            var saved = CurrentOrder!;
            _loadedOrderVersion = saved.Version; _loadedOrderSnapshot = saved;
            RefreshEmployees(actorId); LoadOrderNames(saved);
            RefreshOrders(); NotifyOrder();
        });
    }
    internal async Task SaveLegacyRateAsync()
    {
        if (!CanUse || SelectedDraft is not { } draft) return;
        await RunAsync(async () =>
        {
            var rate = draft.NewRate();
            _workspace = await _store.WriteAsync(_workspace.Version, book => WorkflowChanges.SetRate(book, rate));
            draft.ApplyRate(_workspace.Rates.Single(r => r.MachineId == draft.MachineId && r.MaterialGroup == rate.MaterialGroup && r.ThicknessMm == rate.ThicknessMm));
        });
    }
    [RelayCommand(CanExecute = nameof(CanRefreshRate))]
    private void RefreshRate()
    {
        if (!CanUse || SelectedDraft is not { } draft) return;
        try { draft.ApplyRate(_workspace.Rates.SingleOrDefault(r => r.MachineId == draft.MachineId && r.MaterialGroup == draft.MaterialGroup && r.ThicknessMm == SpecificationDraft.Decimal(draft.Thickness, "толщину"))); }
        catch (WorkflowValidationException ex) { Error = ex.Message; }
    }
    [RelayCommand(CanExecute = nameof(CanSaveSpecification))]
    private async Task SaveSpecificationAsync()
    {
        if (!CanUse || !IsCurrentOrderActive || CurrentOrder is not { IsDeleted: false } order || SelectedDraft is not { } draft || !draft.IsDirty) return;
        if (order.HasProjectRename) { Error = "Сначала завершите изменение параметров проекта."; return; }
        var source = _store;
        WorkflowOrder? commentSaved = null;
        await RunAsync(async () =>
        {
            var parameters = draft.Parameters(); var date = draft.DocumentDate(); var actorId = ActorId();
            var expected = CardVersion;
            var before = order.Specifications.SingleOrDefault(s => s.Id == draft.Id)?.Current;
            var commentOnly = before is not null && draft.ChangesOnlyComment(before, parameters, date);
            if (commentOnly)
            {
                _workspace = await source.WriteOrderAsync(order.Id, expected, book => WorkflowChanges.SaveSpecificationComment(
                    book, order.Id, expected, draft.Id, parameters.Comment, actorId, DateTimeOffset.UtcNow));
            }
            else
            {
                var rate = draft.Rate(); var documentNumber = draft.Number;
                var sourcePath = draft.SourcePath;
                var remote = _connection.RemoteClient;
                var incoming = draft.IncomingReport;
                if (incoming is not null) await WorkflowReportFiles.RevalidateAsync(incoming);
                if (remote is not null && source is WorkflowMdbStore mdb)
                {
                    var values = incoming is null ? null : WorkflowReportCandidate.Values(FromReport(incoming.Parsed, incoming.SourcePath, _workspace.Machines));
                    var input = new WorkflowOfficeCalculationInput(draft.Id, documentNumber, date, parameters, rate, draft.ImportProfile, incoming, values);
                    var result = await SaveOfficeCalculationAsync(remote, mdb, order with { Version = expected }, actorId, [input], CancellationToken.None);
                    if (result is null) return;
                    _workspace = result;
                }
                else
                {
                    AcceptedReport? report = null;
                    if (incoming is not null)
                        report = draft.Saved?.Report?.Sha256 == incoming.Sha256 ? draft.Saved.Report :
                            await WorkflowReportFiles.ArchiveAsync(incoming, WorkflowReportCandidate.Values(FromReport(incoming.Parsed, incoming.SourcePath, _workspace.Machines)));
                    if (before is not null && order.Projects.Any(p => p.Id == draft.Id && p.NativePath is not null) &&
                        WorkflowCalculationSnapshots.ProjectFolder(order, draft.Id, draft.SourcePath) is not null)
                        await Task.Run(() => WorkflowCalculationSnapshots.PreserveAsync(order, draft.Id, actorId, before, null, draft.SourcePath, CancellationToken.None));
                    _workspace = await source.WriteOrderAsync(order.Id, expected, book => WorkflowChanges.SaveSpecification(book,
                        order.Id, expected, draft.Id, parameters, documentNumber, date, actorId, DateTimeOffset.UtcNow, sourcePath, draft.ImportProfile, rate, report));
                }
            }
            var savedOrder = CurrentOrder!;
            _loadedOrderVersion = savedOrder.Version;
            var specification = savedOrder.Specifications.Single(s => s.Id == draft.Id); var index = Drafts.IndexOf(draft);
            Drafts[index] = CreateDraft(specification); SelectedDraft = Drafts[index];
            if (commentOnly)
            {
                if (savedOrder.ActiveSpecifications.Any(s => s.Id == draft.Id)) commentSaved = savedOrder;
            }
            else MarkResultStale();
            RefreshProjects(draft.Id); RefreshOrders(); NotifyOrder();
            if (!IsRemoteStorage && !commentOnly && parameters.HasBending && draft.Saved?.Parameters.HasBending != true)
                await EnsureSavedBendingFoldersAsync(savedOrder, [draft.Id]);
        });
        if (commentSaved is not null && ReferenceEquals(source, _store))
            RefreshResultAfterCommentSave(order, commentSaved);
    }
    [RelayCommand(CanExecute = nameof(CanGenerateResult))]
    private void GenerateResult()
    {
        if (PrepareResultGeneration() is not { } draft) return;
        if (draft.NeedsConfirmation) { SetResultFeedback("В тексте есть ручные правки. Подтвердите формирование заново.", true); return; }
        ApplyResultGeneration(draft);
    }

    internal async Task ImportLegacyFilesAsync(IReadOnlyList<string> paths, CancellationToken token)
    {
        if (!CanUse || CurrentOrder is null) { Error = "Сначала создайте или откройте заявку."; return; }
        if (paths.Count > 100) { Error = "В одном пакете — до 100 спецификаций."; return; }
        await RunAsync(async () =>
        {
            var failures = new List<string>();
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var snapshot = await Task.Run(() => WorkflowReportFiles.ReadAsync(path, token), token);
                    if (CurrentOrder!.Projects.Any(project => WorkflowReportFiles.Matches(snapshot, project,
                        CurrentOrder.Specifications.SingleOrDefault(s => s.Id == project.Id), _workspace.Machines.Single(m => m.Id == project.MachineId))))
                        throw new WorkflowValidationException("Этот отчёт относится к подготовленному проекту. Нажмите «Загрузить спецификации».");
                    var draft = FromReport(snapshot.Parsed, path, _workspace.Machines); draft.IncomingReport = snapshot;
                    ConfigurePriceSuggestions(draft); TryApplyCatalogRate(draft);
                    Drafts.Add(draft); SelectedDraft ??= draft;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                { failures.Add(Path.GetFileName(path) + ": " + (ex is DocumentRejectedException or WorkflowValidationException ? ex.Message : "не удалось прочитать файл")); }
            }
            if (failures.Count > 0) Error = string.Join("\n", failures.Take(4)) + (failures.Count > 4 ? $"\nЕщё файлов с ошибками: {failures.Count - 4}" : "");
            RefreshProjects(SelectedDraft?.Id);
        });
    }
    internal static SpecificationDraft FromReport(SpecificationParseResult report, string path, IReadOnlyList<WorkflowMachine>? machines = null, Guid? id = null)
    {
        var (thickness, blankSize) = ReportBlankSize(report);
        var review = report.Issues.Any(i => i.Code == "MaterialNeedsReview") ||
            report.Profile == WaterjetPdfSpecificationParser.Profile && !report.IsComplete;
        string Number(decimal? n) => n is { } v ? SpecificationDraft.N(v) : "";
        var machineName = report.Profile == WaterjetPdfSpecificationParser.Profile ? "ГАР" : report.CuttingType?.Value ?? "";
        var matches = machines?.Where(m => m.ImportProfile == report.Profile).ToArray() ?? [];
        var bound = matches.Where(m => m.LegacyKey == "legacy:" + machineName).ToArray();
        if (bound.Length == 0) bound = matches.Where(m => m.LegacyName == machineName).ToArray();
        if (bound.Length == 0) bound = matches.Where(m => m.Name == machineName).ToArray();
        var ambiguousMachine = bound.Length > 1 || bound.Length == 0 && matches.Length > 1;
        if (bound.Length == 1) machineName = bound[0].Name;
        else if (matches.Length == 1) machineName = matches[0].Name;
        if (ambiguousMachine) machineName = "";
        var draft = new SpecificationDraft(report.Material?.Value, review)
        {
            Id = id ?? Guid.NewGuid(),
            SourcePath = Path.GetFullPath(path),
            ImportProfile = report.Profile,
            ImportNotice = string.Join("\n", report.Issues.Where(i => i.Code != "MaterialNeedsReview").Take(4).Select(i => i.Message)
                .Concat(ambiguousMachine ? ["Формат подходит нескольким станкам. Выберите станок для расчёта."] : Array.Empty<string>())),
            Number = report.Header?.Value.JournalNumber ?? "",
            Date = report.Header?.Value.OrderDate.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) ?? "",
            Machine = machineName,
            Material = report.Material?.Value ?? "",
            Thickness = Number(thickness),
            BlankSize = blankSize,
            Quantity = report.SheetCount?.Value.ToString(CultureInfo.InvariantCulture) ?? "",
            Length = report.CutLengthMillimeters is { } length ? SpecificationProfileCatalog.Default.NormalizeCutLengthMeters(report.Profile, length.Value).ToString(CultureInfo.InvariantCulture) : "",
            Pierces = report.PunchCount?.Value.ToString(CultureInfo.InvariantCulture) ?? "",
            Weight = Number(report.WeightKilograms?.Value),
            Duration = report.CuttingDuration is { } t ? SpecificationDraft.FormatDuration((long)Math.Ceiling(t.Value.TotalSeconds)) : "",
            UsesMaterialCategories = report.Profile == HansPdfSpecificationParser.Profile,
            MaterialGroup = report.Profile == HansPdfSpecificationParser.Profile ? report.MaterialId?.Value switch
            { "1" => "Нержавеющая сталь", "2" => "Цветные металлы", "0" or "-1" => "Базовая", _ => "" } : "Базовая"
        };
        // Не используем прежний SpecificationImportPreview: он вычисляет коэффициент по пробивкам.
        draft.MaterialNeedsReview = review; draft.MaterialConfirmed = false;
        return draft;
    }

    private static (decimal? Thickness, string Description) ReportBlankSize(SpecificationParseResult report)
    {
        var groups = report.SheetLayouts.GroupBy(layout => layout.Value.Dimensions).ToArray();
        if (groups.Length <= 1)
        {
            var size = report.Dimensions?.Value ?? groups.FirstOrDefault()?.Key;
            return size is null ? (null, "") : (size.ThicknessMillimeters,
                $"Лист {SpecificationDraft.N(size.ThicknessMillimeters)}×{SpecificationDraft.N(size.WidthMillimeters)}×{SpecificationDraft.N(size.LengthMillimeters)}");
        }

        if (report.Profile != HansPdfSpecificationParser.Profile)
            throw new WorkflowValidationException("В спецификации разные размеры заготовок. Этот случай будет добавлен следующим этапом.");
        var thickness = groups[0].Key.ThicknessMillimeters;
        if (groups.Any(group => group.Key.ThicknessMillimeters != thickness))
            throw new WorkflowValidationException("В спецификации HansLaser листы разной толщины. Разделите их по проектам.");

        var sizes = groups.Select(group =>
        {
            var dimensions = $"{SpecificationDraft.N(group.Key.LengthMillimeters)}×{SpecificationDraft.N(group.Key.WidthMillimeters)}";
            if (group.Any(layout => layout.Value.SheetCount is null)) return dimensions;
            var quantity = group.Sum(layout => (long)layout.Value.SheetCount!.Value);
            return $"{dimensions} ({quantity.ToString(CultureInfo.InvariantCulture)} шт.)";
        });
        return (thickness, $"Листы {SpecificationDraft.N(thickness)} мм: {string.Join("; ", sizes)}");
    }

    private SpecificationDraft CreateDraft(WorkflowSpecification specification) =>
        new(specification, CurrentOrder?.Projects.SingleOrDefault(p => p.Id == specification.Id)?.NativePath);

    private void LoadOrder(WorkflowOrder order, Guid? selectProject = null)
    {
        _cardClosedManually = false;
        var sameOrder = _openOrderId == order.Id;
        if (sameOrder && _loadedOrderVersion != order.Version && !SameLetterInputs(_loadedOrderSnapshot, order)) MarkResultStale();
        else if (!sameOrder) { ResetResultPresentation(); ResultText = ""; IsResultExpanded = false; OrderTabIndex = 0; ResultIsStale = false; }
        _loadedOrderVersion = order.Version; _loadedOrderSnapshot = order;
        _openOrderId = order.Id; Drafts.Clear();
        foreach (var specification in order.Specifications.Where(s => !order.Projects.Any(p => p.Id == s.Id && p.IsDeleted))) Drafts.Add(CreateDraft(specification));
        _refreshing = true;
        try { SelectedOrder = Orders.SingleOrDefault(row => row.Order.Id == order.Id); }
        finally { _refreshing = false; }
        SelectedDraft = Drafts.FirstOrDefault(); Technologist = Employees.Single(e => e.Id == order.TechnologistId);
        LoadOrderNames(order);
        Blcb = order.Blcb; Error = null; RefreshProjects(selectProject); NotifyOrder();
        if (!sameOrder && !HasCalculationNotice && _connection.RemoteClient?.HasCalculationDraft(order.Id) == true)
            SetCalculationNotice("Есть незавершённый расчёт. «Рассчитать» запустит сверку с офисом.", CalculationTarget.Recalculate);
    }
    private void LoadOrderNames(WorkflowOrder order, string? managerEdit = null, string? customerEdit = null)
    {
        _loadedManagerName = EmployeeName(order.ManagerId);
        _loadedCustomerName = CustomerName(order.CustomerId);
        ManagerName = managerEdit ?? _loadedManagerName;
        OrderCustomerName = customerEdit ?? _loadedCustomerName;
    }
    private void RefreshOrders(bool preserveRows = false)
    {
        var selected = _openOrderId ?? SelectedOrder?.Order.Id; _refreshing = true;
        try
        {
            var query = new WorkflowSearchQuery(Search); var index = OrderSearchIndex;
            var exactId = index.FindExactOrder(query); _isExactNumberSearch = exactId is not null;
            foreach (var id in _cards.Where(pair => !_workspace.Orders.Any(o => o.Id == pair.Key) &&
                !pair.Value.HasEdits && pair.Value.Result.Length == 0 && pair.Value.TaskEdit is null).Select(pair => pair.Key).ToArray()) _cards.Remove(id);
            var rows = new List<WorkflowOrderRow>();
            if (!preserveRows) Orders.Clear();
            var filter = CurrentOrderFilter;
            foreach (var order in _workspace.Orders.Where(o => !o.IsDeleted && IsInPeriod(o) && filter.Matches(o)).OrderByDescending(o => o.UpdatedAt).ThenByDescending(o => o.Number))
            {
                var detail = "";
                if (exactId is { } exact ? order.Id != exact : !index.Documents[order.Id].Matches(query, out detail)) continue;
                var row = new WorkflowOrderRow(order, CustomerName(order.CustomerId), EmployeeName(order.ManagerId), EmployeeName(order.TechnologistId))
                {
                    HasDraft = HasWorkForOrder(order.Id),
                    SearchDetail = detail,
                    Creator = _workspace.Employees.SingleOrDefault(e => e.Id == order.CreatedById),
                    ShopHandoffActor = _workspace.Employees.SingleOrDefault(e => e.Id == order.ShopHandoff?.ActorId)
                };
                row.ApplyShopHandoffColor(ShopHandoffColorArgb);
                if (preserveRows) rows.Add(row); else Orders.Add(row);
            }
            foreach (var state in _cards.Where(pair => !_workspace.Orders.Any(o => o.Id == pair.Key) &&
                (pair.Value.HasEdits || pair.Value.Result.Length > 0 || pair.Value.TaskEdit is not null)).Select(pair => pair.Value))
            {
                if (state.SourceOrder is not { } source || !IsInPeriod(source) || !filter.Matches(source)) continue;
                if (exactId is not null || !index.CreateDocument(source).Matches(query, out var detail)) continue;
                var row = new WorkflowOrderRow(source, CustomerName(source.CustomerId), EmployeeName(source.ManagerId), EmployeeName(source.TechnologistId))
                { HasDraft = true, IsMissing = true, SearchDetail = detail, Creator = _workspace.Employees.SingleOrDefault(e => e.Id == source.CreatedById) };
                if (preserveRows) rows.Add(row); else Orders.Add(row);
            }
            if (preserveRows) SynchronizeOrderRows(rows);
            SelectedOrder = Orders.FirstOrDefault(o => o.Order.Id == selected) ?? (_openOrderId is null && !_cardClosedManually ? Orders.FirstOrDefault() : null);
            if (!preserveRows) NotifyProfile();
            OnPropertyChanged(nameof(TrashCaption));
            NotifyOrderList();
        }
        finally { _refreshing = false; }
    }
    partial void OnSearchChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchText)); OnPropertyChanged(nameof(HasSearchQuery));
        if (_refreshing) return;
        if (_store is IWorkflowQueryStore) ScheduleDatabaseSearch();
        else RefreshOrders();
        if (!IsOrderOpen) SelectedOrder = null;
    }
    partial void OnManagerNameChanged(string value) => NotifyHeaderEdit();
    partial void OnOrderCustomerNameChanged(string value) => NotifyHeaderEdit();
    partial void OnTechnologistChanged(Employee? value) => NotifyHeaderEdit();
    partial void OnBlcbChanged(string? value) => NotifyHeaderEdit();
    partial void OnNewCustomerChanged(string value) { OnPropertyChanged(nameof(HasPendingEdits)); NotifyNewOrderActions(); }
    partial void OnNewManagerChanged(string value) { OnPropertyChanged(nameof(HasPendingEdits)); NotifyNewOrderActions(); }
    partial void OnIsCreatingChanged(bool value) { if (!value) { _openedSavedOrderDraft = null; _replacingQueuedOrder = null; } OnPropertyChanged(nameof(HasPendingEdits)); OnPropertyChanged(nameof(IsCardVisible)); OnPropertyChanged(nameof(IsNoCardSelected)); NotifyOfflineCardVisibility(); NotifyActionAvailability(); }
    partial void OnSelectedDraftChanged(SpecificationDraft? oldValue, SpecificationDraft? newValue)
    {
        SpecificationSourceWarning = null;
        if (oldValue is not null) oldValue.PropertyChanged -= DraftChanged;
        if (newValue is not null) { newValue.PropertyChanged += DraftChanged; ConfigurePriceSuggestions(newValue); }
        if (newValue is not null) Projects.SingleOrDefault(p => p.Project.Id == newValue.Id)?.ApplyLocalChanges(newValue.IsDirty);
        if (!_refreshingProjects && newValue is not null && Projects.SingleOrDefault(p => p.Project.Id == newValue.Id) is { } row &&
            !ReferenceEquals(SelectedProject, row))
        {
            _refreshingProjects = true;
            try { SelectedProject = row; } finally { _refreshingProjects = false; }
        }
        NotifyProjectCalculation();
        OnPropertyChanged(nameof(CanOpenSpecificationSource)); OnPropertyChanged(nameof(HasPendingEdits)); OnPropertyChanged(nameof(HasSelectedDraft)); NotifyActionAvailability();
    }
    private void DraftChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SpecificationDraft.MaterialSuggestions)) return;
        ++_closeRevision;
        if (e.PropertyName == nameof(SpecificationDraft.IsDirty))
        {
            NotifyCurrentDraftIndicator();
            OnPropertyChanged(nameof(HasPendingEdits));
            if (sender is SpecificationDraft changed)
                Projects.SingleOrDefault(p => p.Project.Id == changed.Id)?.ApplyLocalChanges(changed.IsDirty);
            NotifyCompleteness();
        }
        if (e.PropertyName == nameof(SpecificationDraft.CanSave)) SaveSpecificationCommand.NotifyCanExecuteChanged();
        if (sender is SpecificationDraft draft && e.PropertyName is nameof(SpecificationDraft.Machine) or nameof(SpecificationDraft.MaterialGroup) or nameof(SpecificationDraft.Thickness))
        {
            if (_catalogUpdating) return;
            if (e.PropertyName == nameof(SpecificationDraft.Machine)) draft.UseMachine(_workspace.Machines.SingleOrDefault(m => m.Name == draft.Machine));
            ConfigurePriceSuggestions(draft);
            if (draft.Saved is null) TryApplyCatalogRate(draft);
        }
    }
    private Guid ActorId() => ActiveEmployee?.Id ?? throw new WorkflowValidationException("Выберите себя: Настройки → Общие → Технолог.");
    private string CustomerName(Guid id) => _workspace.Customers.SingleOrDefault(c => c.Id == id)?.Name ??
        Orders.FirstOrDefault(r => r.Order.CustomerId == id)?.Customer ?? "Заказчик недоступен";
    private string EmployeeName(Guid id) => _workspace.Employees.SingleOrDefault(e => e.Id == id)?.Name ??
        Orders.FirstOrDefault(r => r.Order.ManagerId == id)?.Manager ?? Orders.FirstOrDefault(r => r.Order.TechnologistId == id)?.Technologist ?? "Сотрудник недоступен";
    private void NotifyOrder()
    {
        NotifyOfflineCardVisibility();
        NotifyManagerMapsNotice();
        NotifyProjectHandoffs();
        NotifyNavigation();
        NotifyResultState();
        NotifyShopFolderPaths();
        NotifyCompleteness();
        NotifyBendingFolders();
        foreach (var name in new[] { nameof(IsJournal), nameof(IsOrderOpen), nameof(IsCardVisible), nameof(IsNoCardSelected), nameof(HeaderSummary),
            nameof(OrderTitle), nameof(TotalText), nameof(BendingText), nameof(ProjectsStatus), nameof(IsCurrentOrderActive), nameof(IsCurrentCardStale),
            nameof(HasCardReview), nameof(CardReviewText), nameof(TrashCaption), nameof(IsCurrentOrderMissing), nameof(HasPendingEdits), nameof(HasRecordedShopHandoff),
            nameof(CanClearShopHandoff), nameof(HasOrderOfficeFiles) }) OnPropertyChanged(name);
        SaveSpecificationCommand.NotifyCanExecuteChanged();
    }
    partial void OnIsBusyChanged(bool value)
    { if (value) DismissPreviousMapSigningNotice(); OnPropertyChanged(nameof(CanUse)); OnPropertyChanged(nameof(CanBrowseWorkspace)); OnPropertyChanged(nameof(CanEditPlan)); SaveSpecificationCommand.NotifyCanExecuteChanged(); NotifyNewOrderActions(); NotifyOrderList(); NotifyCuttingTask(); NotifyResultState(); }
    private async Task RunAsync(Func<Task> action, string? fileError = null, bool projectInclusion = false)
    {
        if (IsBusy || _readingDatabase || _savingProjectInclusion && !projectInclusion) return; CancelBackgroundRefresh(); IsBusy = true; Error = null;
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Error = ex switch
            {
                WorkflowValidationException or WorkflowConflictException or WorkflowOutcomeUnknownException or WorkflowOfficeSyncUnavailableException => ex.Message,
                IOException => fileError ?? (_store is WorkflowMdbStore ? "База данных недоступна или занята. Проверьте сеть и обновите журнал. Введённые параметры остались в форме." : "Локальные данные недоступны или заняты. Введённые параметры остались в форме."),
                UnauthorizedAccessException when fileError is not null => fileError,
                _ => "Не удалось выполнить действие. Введённые параметры остались в форме."
            };
            Jornal.Infrastructure.Diagnostics.AppDiagnostics.Capture(Jornal.Infrastructure.Diagnostics.DiagnosticOperation.Unexpected, ex);
        }
        finally { IsBusy = false; NotifyDatabase(); }
    }
    public void Detach() { _cuttingTaskDetached = true; _officeOrderSync?.Cancel(); CancelOfficeFileCheck(); ResetOfficePendingFiles(); CancelManagerMapJobs(); StopShopFolderChecks(); ResetShopTransfer(); _copiedCuttingTask = null; _cuttingTaskPreview = null; _bendingFolderFailures = null; CancelDatabaseSearch(); _reportReview = null; if (SelectedDraft is { } draft) draft.PropertyChanged -= DraftChanged; NotifyMapSigning(); }
    public WorkflowRestartDraft CreateRestartDraft()
    {
        CaptureCard();
        return new(1, _openOrderId, ResultText)
        {
            DatabaseId = _store.DatabaseId,
            Results = _cards.Where(pair => pair.Value.Result.Length > 0)
                .Select(pair => new WorkflowRestartResult(pair.Key, pair.Value.Version, pair.Value.Result,
                    pair.Value.ResultExpanded, pair.Value.ResultStale)
                {
                    WasGenerated = pair.Value.Result == pair.Value.GeneratedResult
                }).ToArray()
        };
    }
    public void RestoreRestartDraft(WorkflowRestartDraft draft)
    {
        if (draft.DatabaseId != _store.DatabaseId) return;
        foreach (var result in draft.Results ?? [])
            if (_workspace.Orders.Any(o => o.Id == result.OrderId))
                _cards[result.OrderId] = new(result.Version, false, [], null, null, null, null, null, null,
                    result.Text, result.Expanded, result.Stale, new(false, null, "", null, null), LetterOnly: true,
                    GeneratedResult: result.WasGenerated ? result.Text : null);
        if (draft.OrderId is { } id && _workspace.Orders.SingleOrDefault(o => o.Id == id) is { } order)
        {
            LoadOrder(order);
            if (_cards.TryGetValue(id, out var state)) RestoreCard(order, state);
        }
        ResultText = draft.ResultText;
    }
}
