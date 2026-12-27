using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;

namespace Jornal.Workflow.Desktop;

public partial class WorkflowProjectEditorViewModel : ObservableObject
{
    private readonly IWorkflowWorkspaceStore _store;
    private readonly Action<WorkflowWorkspace, Guid?> _snapshot;
    private readonly WorkflowProjectReplacement _replacement;
    private readonly bool _remote;
    private readonly bool _hasPendingFiles;
    private PendingProjectReplacement? _pending;
    private WorkflowProjectReplacementSource _source;
    private bool _filled;
    private readonly Guid _orderId;
    private readonly Guid _actor;
    private long _version;
    private CuttingProject _project;
    public IReadOnlyList<WorkflowMachine> Machines { get; }
    [ObservableProperty] private WorkflowMachine? _machine;
    [ObservableProperty] private string _thickness = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _error;
    public bool WasSaved { get; private set; }
    public ProjectFileFailure? FileFailure { get; private set; }
    public bool UsesReplacement => _project.Rename is null && (_remote || _filled || _source.Calculation is not null || _pending is not null);
    public bool CanEdit => !IsBusy && !_project.IsDeleted && _project.Rename is null && _pending is null;
    public bool CanSave => !IsBusy && !_project.IsDeleted && Machine is not null &&
        (_project.Rename is not null || _pending is not null || Machine.Id != _project.MachineId ||
            !decimal.TryParse(Thickness.Replace(',', '.'), System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var thickness) || thickness != _project.ThicknessMm);
    public string CurrentName => _project.Name;
    public string PreviewTitle => UsesReplacement ? "Новая заготовка" : "Новое название папки и файла";
    public string SaveCaption => _pending is not null ? "Продолжить замену" : UsesReplacement ? "Заменить проект" : "Сохранить";
    public string PreviewName
    {
        get
        {
            if (_project.Rename is { } pending) return pending.Name;
            if (Machine is null) return "Выберите станок";
            try
            {
                var thickness = SpecificationDraft.Decimal(Thickness, "толщину");
                return UsesReplacement ? $"{Machine.Name} · {SpecificationDraft.N(thickness)} мм" :
                    WorkflowProjectNames.Renamed(_project, Machine, thickness);
            }
            catch (WorkflowValidationException) { return "Укажите положительную толщину"; }
        }
    }
    public string PreviewPath
    {
        get
        {
            if (UsesReplacement) return "";
            try { return _project.Rename?.NativePath ?? (Machine is null ? "" : WorkflowProjects.ProposeRename(_project, Machine,
                SpecificationDraft.Decimal(Thickness, "толщину"), _actor, DateTimeOffset.UtcNow).NativePath); }
            catch (WorkflowValidationException) { return ""; }
        }
    }
    public string Notice
    {
        get
        {
            if (_project.Rename is not null)
                return "Переименование не завершено. Продолжите с указанными параметрами. Программа проверит расположение файлов.";
            if (!UsesReplacement)
                return "Пустая заготовка будет переименована вместе с папкой. Если в проекте уже есть раскрой, создадим новую заготовку, а прежний проект отправим в корзину.";
            var message = "Создадим новую заготовку. Прежний проект с его файлами и расчётом останется в корзине.";
            if (_project.ShopHandoff is not null)
                message += " Прежний раскрой передан в цех. После расчёта передайте обновлённое задание.";
            if (_hasPendingFiles)
                message += " Неотправленные файлы прежнего проекта останутся на этом компьютере.";
            return message;
        }
    }
    public IReadOnlyList<string> ThicknessSuggestions { get; private set; }
    private readonly CuttingRate[] _rates;

    internal WorkflowProjectEditorViewModel(IWorkflowWorkspaceStore store, WorkflowWorkspace book, WorkflowOrder order,
        CuttingProject project, Guid actor, Action<WorkflowWorkspace, Guid?> snapshot, WorkflowProjectReplacement replacement,
        bool remote, bool hasPendingFiles)
    {
        _store = store;
        _snapshot = snapshot;
        _replacement = replacement;
        _remote = remote;
        _hasPendingFiles = hasPendingFiles;
        _orderId = order.Id;
        _actor = actor;
        _version = order.Version;
        _project = project;
        _source = WorkflowProjectReplacementSource.Capture(order, project);
        _pending = project.Rename is null ? replacement.ReadPending() : null;
        Machines = book.Machines;
        _rates = book.Rates;
        _machine = Machines.SingleOrDefault(m => m.Id == (project.Rename?.MachineId ?? _pending?.MachineId ?? project.MachineId))
            ?? throw new WorkflowValidationException("Станок проекта больше недоступен. Обновите заявку.");
        _thickness = SpecificationDraft.N(project.Rename?.ThicknessMm ?? _pending?.Thickness ?? project.ThicknessMm);
        ThicknessSuggestions = Suggestions();
    }
    partial void OnMachineChanged(WorkflowMachine? value)
    { ThicknessSuggestions = Suggestions(); OnPropertyChanged(nameof(ThicknessSuggestions)); Changed(); }
    partial void OnThicknessChanged(string value) => Changed();
    partial void OnIsBusyChanged(bool value) => Changed();
    private IReadOnlyList<string> Suggestions() => _rates.Where(r => r.MachineId == Machine?.Id)
        .Select(r => r.ThicknessMm).Distinct().Order().Select(SpecificationDraft.N).ToArray();
    private void Changed()
    {
        foreach (var name in new[] { nameof(PreviewName), nameof(PreviewPath), nameof(CanEdit), nameof(CanSave), nameof(Notice), nameof(PreviewTitle), nameof(SaveCaption), nameof(CurrentName) }) OnPropertyChanged(name);
        SaveCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (!CanSave) return;
        IsBusy = true; Error = null; FileFailure = null;
        try
        {
            var thickness = SpecificationDraft.Decimal(Thickness, "толщину");
            if (!UsesReplacement)
            {
                try
                {
                    var book = await new WorkflowProjectMaintenance(_store).RenameAsync(_orderId, _version, _project.Id,
                        Machine!.Id, thickness, _actor);
                    _snapshot(book, _project.Id);
                    WasSaved = true;
                    return;
                }
                catch (ProjectFileFailure ex) when (ex.Kind == ProjectFileFailureKind.Filled)
                { _filled = true; }
            }

            var result = await _replacement.SaveAsync(_source, Machine!, thickness, CancellationToken.None);
            _pending = null;
            _snapshot(result.Workspace, result.ProjectId);
            WasSaved = result.Confirmed;
            if (!WasSaved)
            {
                RefreshSource(result.Workspace);
                Error = "Проект изменился. Проверьте текущие параметры перед повторным сохранением.";
            }
        }
        catch (ProjectFileFailure ex)
        {
            FileFailure = ex; Error = ex.Message;
            try
            {
                var book = await _store.ReadOrderAsync(_orderId);
                RefreshSource(book);
                _snapshot(book, _project.Id);
            }
            catch (Exception readError) when (readError is IOException or UnauthorizedAccessException or WorkflowValidationException)
            { Error += " Не удалось проверить сохранённое состояние. Закройте редактор и обновите заявку через F5."; }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Error = ex is WorkflowConflictException or WorkflowValidationException or WorkflowOfficeSyncUnavailableException or
                WorkflowOutcomeUnknownException or WorkflowOfficeProjectNotStartedException ? ex.Message : "Не удалось сохранить параметры. Проверьте доступ к папке проекта.";
            if (UsesReplacement)
            {
                try { _pending = _replacement.ReadPending(); }
                catch (Exception readError) when (readError is IOException or UnauthorizedAccessException or WorkflowValidationException) { }
                if (_pending is not null) Error += " Можно продолжить замену с теми же параметрами.";
            }
        }
        finally { IsBusy = false; Changed(); }
    }

    private void RefreshSource(WorkflowWorkspace book)
    {
        var order = book.Orders.Single(o => o.Id == _orderId);
        _project = order.Projects.SingleOrDefault(p => p.Id == _project.Id) is { } current && !order.IsDeleted
            ? current : _project with { DeletedAt = DateTimeOffset.UtcNow };
        _version = order.Version;
        _source = WorkflowProjectReplacementSource.Capture(order, _project);
    }
}
