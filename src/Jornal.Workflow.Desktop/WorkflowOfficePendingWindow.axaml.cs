using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;
using Jornal.Infrastructure.Diagnostics;

namespace Jornal.Workflow.Desktop;

public partial class WorkflowOfficePendingWindow : Window
{
    private readonly WorkflowViewModel? _model;
    private readonly bool _closeApplication;
    private readonly CancellationToken _ownerToken;
    private readonly WorkflowOfficeFileScope? _scope;
    private readonly HashSet<Guid> _selected = [];
    private WorkflowOfficePendingFiles _files = new([], []);
    private CancellationTokenSource? _sending;
    private bool _closeAfterStop;

    public WorkflowOfficePendingWindow() => InitializeComponent();

    internal WorkflowOfficePendingWindow(WorkflowViewModel model, WorkflowOfficePendingFiles files, bool closeApplication,
        CancellationToken ownerToken, WorkflowOfficeFileScope? scope = null) : this()
    {
        _model = model;
        _files = files;
        _closeApplication = closeApplication;
        _ownerToken = ownerToken;
        _scope = scope;
        Title = "Файлы для офиса";
        _selected.UnionWith(files.Projects);
        RenderProjectChoices();
        Render();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        KeepWorking.Focus();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_sending is not null && e.CloseReason != WindowCloseReason.OSShutdown)
        {
            e.Cancel = true;
            _closeAfterStop = true;
            CancelSending();
        }
        base.OnClosing(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape)
        {
            Continue();
            e.Handled = true;
        }
    }

    private void OnContinue(object? sender, RoutedEventArgs e) => Continue();
    private void OnExit(object? sender, RoutedEventArgs e) => Close(true);

    private void Continue()
    {
        if (_sending is not null) CancelSending();
        else Close(false);
    }

    private void CancelSending()
    {
        _sending?.Cancel();
        KeepWorking.IsEnabled = false;
        PendingSummary.Text = "Останавливаем…";
    }

    private async void OnSend(object? sender, RoutedEventArgs e)
    {
        if (_model is not { } model || _sending is not null) return;
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(_ownerToken);
        _sending = sending;
        var requested = _scope is null ? _files.Projects : _scope.Order.ActiveProjects.Select(project => project.Id)
            .Where(id => _selected.Contains(id) && _files.Projects.Contains(id)).ToArray();
        var total = requested.Length;
        var checkedProjects = _scope is not null && total > 0 ? requested.ToHashSet() : null;
        WorkflowOfficeFileBatch? result = null;
        var problems = new List<string>();
        var checkStopped = false;
        Render();
        KeepWorking.Focus();
        try
        {
            if (total > 0)
            {
                var progress = new Progress<int>(completed =>
                {
                    if (!IsVisible || !ReferenceEquals(_sending, sending) || sending.IsCancellationRequested) return;
                    PendingProgress.IsIndeterminate = false;
                    PendingProgress.Value = completed;
                    PendingSummary.Text = $"Обработано проектов: {completed} из {total}.";
                });
                try
                {
                    result = await model.PublishOfficePendingFilesAsync(requested, progress, sending.Token, _scope);
                    problems.AddRange(result.Problems);
                }
                catch (OperationCanceledException) when (sending.IsCancellationRequested) { }
            }
            if (!IsVisible || _ownerToken.IsCancellationRequested) return;
            if (!_closeAfterStop && (!sending.IsCancellationRequested || _scope is not null))
            {
                using var checking = CancellationTokenSource.CreateLinkedTokenSource(_ownerToken);
                _sending = checking;
                KeepWorking.IsEnabled = true;
                PendingSummary.Text = "Проверяем оставшиеся файлы…";
                try
                {
                    var remaining = await model.RefreshOfficePendingFilesAsync(checking.Token, orderScope: _scope,
                        projectIds: checkedProjects, includeDetails: !_closeApplication).WaitAsync(checking.Token);
                    if (remaining is not null)
                    {
                        _files = checkedProjects is null ? remaining : _files.Update(checkedProjects, remaining);
                        RenderProjectChoices();
                    }
                    else if (!checking.IsCancellationRequested) problems.Add("Не удалось повторно проверить файлы.");
                }
                catch (OperationCanceledException) when (checking.IsCancellationRequested) { }
                checkStopped = checking.IsCancellationRequested;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problems.Add(ex is WorkflowValidationException ? ex.Message : "Не удалось завершить отправку. Проверьте связь с офисом.");
            AppDiagnostics.Capture(DiagnosticOperation.Unexpected, ex);
        }
        finally { _sending = null; }
        if (!IsVisible || _ownerToken.IsCancellationRequested) return;
        var stopped = sending.IsCancellationRequested || checkStopped;
        if (_closeAfterStop || _scope is null && stopped)
        {
            _ = model.RefreshOfficePendingFilesAsync(_ownerToken, orderScope: _scope, projectIds: checkedProjects);
            Close(false);
            return;
        }
        if (_closeApplication && problems.Count == 0 && _files is { Projects.Length: 0, Incomplete: false })
        {
            Close(true);
            return;
        }
        var status = result is null ? null : $"Отправлено файлов: {result.Sent}. Проектов без ошибок: {result.Completed} из {total}.";
        if (stopped) status = Join(sending.IsCancellationRequested ? "Отправка остановлена." : "Проверка остановлена.", status ?? "");
        Render(status, problems);
        KeepWorking.Focus();
    }

    private void Render(string? status = null, List<string>? problems = null)
    {
        var running = _sending is not null;
        var count = SelectedCount;
        PendingProgress.IsVisible = running;
        ProjectChoices.IsEnabled = !running;
        if (running)
        {
            PendingProgress.IsIndeterminate = true;
            PendingProgress.Maximum = Math.Max(count, 1);
            PendingProgress.Value = 0;
        }
        PendingProblems.Text = problems is null ? "" : string.Join("\n", problems);
        PendingDetails.IsVisible = !running && problems is { Count: > 0 };
        var available = _files.Projects.Length;
        var summary = available == 0 ? "" : _scope is not null ? "Выберите проекты этой заявки для отправки в офис." :
            $"Проектов с неотправленными файлами: {available}. Файлы хранятся на этом компьютере.";
        if (_files.Incomplete && (_scope is not null || _files.IndexUnavailable || _files.Details.Length == 0))
            summary = Join(summary, "Некоторые локальные копии недоступны или заняты. Проверьте папки и закройте открытые файлы.");
        else if (!_files.Incomplete && available == 0 && status is null)
            summary = "Неотправленных файлов нет.";
        if (available > 0 && _model is { CanPublishOfficeFiles: false } && (_scope is null || _model.IsCurrentOfficeFileScope(_scope)))
            summary = Join(summary, "На сервере выключено удалённое сохранение.");
        PendingSummary.Text = running ? count > 0 ? "Готовим отправку в офис…" : "Проверяем локальные файлы…" : Join(status, summary);
        KeepWorking.Label = running ? "Остановить" : _closeApplication ? "Продолжить работу" : "Закрыть";
        KeepWorking.IsEnabled = true;
        ExitWithoutSending.IsVisible = _closeApplication && !running;
        UpdateSendButton();
    }

    private int SelectedCount => _scope is null ? _files.Projects.Length : _files.Projects.Count(_selected.Contains);

    private void UpdateSendButton()
    {
        var available = _files.Projects.Length > 0;
        var selected = SelectedCount;
        var canCheck = _files.Incomplete && selected == 0;
        var current = _scope is null || _model!.IsCurrentOfficeFileScope(_scope);
        SendPendingFiles.IsVisible = _sending is null && current &&
            (available && _model is { CanPublishOfficeFiles: true } || canCheck);
        SendPendingFiles.IsEnabled = canCheck || selected > 0;
        SendPendingFiles.Label = canCheck ? "Проверить снова" : _closeApplication ? "Отправить и закрыть" :
            _scope is not null ? $"Отправить выбранные ({selected})" : "Отправить в офис";
    }

    private void RenderProjectChoices()
    {
        ProjectChecks.Children.Clear();
        if (_scope is null)
        {
            RenderFileDetails();
            ProjectChoices.IsVisible = ProjectChecks.Children.Count > 0;
            return;
        }
        foreach (var project in _scope.Order.ActiveProjects.Where(project => _files.Projects.Contains(project.Id)))
        {
            var report = WorkflowOfficeProjectPaths.AcceptedReportName(_scope.Order, project.Id);
            var copy = _files.Details.FirstOrDefault(copy => copy.ProjectId == project.Id);
            var label = report is not null && copy?.ChangedFiles.Contains(report, StringComparer.OrdinalIgnoreCase) == true
                ? project.Name + "\n" + RecalculationLabel(report) : project.Name;
            var check = new CheckBox
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                IsChecked = _selected.Contains(project.Id)
            };
            AutomationProperties.SetName(check, label);
            check.IsCheckedChanged += (_, _) =>
            {
                if (check.IsChecked == true) _selected.Add(project.Id);
                else _selected.Remove(project.Id);
                UpdateSendButton();
            };
            ProjectChecks.Children.Add(check);
        }
        ProjectChoices.IsVisible = ProjectChecks.Children.Count > 0;
    }

    private void RenderFileDetails()
    {
        if (_files.Details.Length == 0 || _model is null) return;
        var projects = _model.OfficePendingProjectInfo(_files.Details.Select(copy => copy.ProjectId).ToHashSet());
        foreach (var copy in _files.Details)
        {
            var folderName = copy.Folder is null ? null : Path.GetFileName(Path.TrimEndingDirectorySeparator(copy.Folder));
            var known = projects.TryGetValue(copy.ProjectId, out var project);
            var (label, report) = known ? project : (null, copy.AcceptedReport);
            var title = label ??
                (string.IsNullOrWhiteSpace(folderName) || Guid.TryParse(folderName, out _) ? "Локальная копия проекта" : folderName);
            var row = new StackPanel { Margin = new(0, 0, 0, 10), Spacing = 3 };
            var heading = new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
            if (copy.Folder is not null) ToolTip.SetTip(heading, copy.Folder);
            row.Children.Add(heading);
            if (copy.ChangedFiles.Count > 0)
                row.Children.Add(new TextBlock
                {
                    Text = string.Join('\n', copy.ChangedFiles.Select(file => file.Equals(report, StringComparison.OrdinalIgnoreCase) ? RecalculationLabel(file) : file)),
                    TextWrapping = TextWrapping.Wrap
                });
            if (copy.Incomplete)
            {
                var warning = copy.UnreadableFiles.Count == 0
                    ? copy.Problem ?? "Не удалось проверить папку проекта. Проверьте, доступна ли она."
                    : "Не удалось прочитать эти файлы. Проверьте, открыты ли они.\n" + string.Join('\n', copy.UnreadableFiles);
                row.Children.Add(new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap, Classes = { "muted" } });
            }
            ProjectChecks.Children.Add(row);
        }
    }

    private static string RecalculationLabel(string file) => $"{file} · Нужно пересчитать";

    private static string Join(string? first, string second) => string.IsNullOrEmpty(first) ? second :
        string.IsNullOrEmpty(second) ? first : first + "\n" + second;
}
