using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Jornal.Core.Results;
using Jornal.Desktop.Clipboard;
using Jornal.Desktop.ViewModels;

namespace Jornal.Workflow.Desktop;

public partial class WorkflowWindow
{
    private readonly TimeProvider _resultFeedbackClock;
    private WorkflowViewModel? _resultFeedbackModel;
    private ITimer? _resultFeedbackTimer;
    private long _resultFeedbackSchedule;
    private bool _resultFeedbackStopped;

    private void InitializeResultFeedback()
    { DataContextChanged += OnResultFeedbackModelChanged; AttachResultFeedbackModel(); }

    private void OnResultFeedbackModelChanged(object? sender, EventArgs e) => AttachResultFeedbackModel();
    private void AttachResultFeedbackModel()
    {
        if (_resultFeedbackModel is { } previous) previous.PropertyChanged -= OnResultFeedbackChanged;
        _resultFeedbackModel = null; CancelResultFeedbackExpiration();
        if (_resultFeedbackStopped) return;
        _resultFeedbackModel = Model;
        if (_resultFeedbackModel is { } model) model.PropertyChanged += OnResultFeedbackChanged;
        ScheduleResultFeedbackExpiration();
    }

    private void OnResultFeedbackChanged(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName == nameof(WorkflowViewModel.ResultFeedbackVersion)) ScheduleResultFeedbackExpiration(); }

    private void ScheduleResultFeedbackExpiration()
    {
        CancelResultFeedbackExpiration();
        if (_resultFeedbackStopped || !IsVisible || _resultFeedbackModel is not { HasTransientResultFeedback: true } model) return;
        var schedule = _resultFeedbackSchedule; var notice = model.ResultFeedbackVersion;
        _resultFeedbackTimer = _resultFeedbackClock.CreateTimer(_ => Dispatcher.UIThread.Post(() =>
        {
            // A queued callback must not dismiss a newer notice or another card's feedback.
            if (_resultFeedbackStopped || schedule != _resultFeedbackSchedule || !ReferenceEquals(Model, model) || notice != model.ResultFeedbackVersion) return;
            CancelResultFeedbackExpiration(); model.DismissResultFeedback(notice);
        }), null, TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
    }

    private void CancelResultFeedbackExpiration()
    { _resultFeedbackSchedule++; _resultFeedbackTimer?.Dispose(); _resultFeedbackTimer = null; }

    private void StopResultFeedback()
    { _resultFeedbackStopped = true; DataContextChanged -= OnResultFeedbackModelChanged; AttachResultFeedbackModel(); }

    private async void OnGenerateResult(object? sender, RoutedEventArgs e)
    {
        if (Model is not { CanGenerateResult: true } model || OwnedWindows.Count > 0) return;
        if (!model.KeepCurrentManualResult()) await GenerateResultAsync(model);
    }

    private async void OnOpenLetterAttachments(object? sender, RoutedEventArgs e)
    {
        if (Model is not { CanOpenLetterAttachments: true } model || OwnedWindows.Count > 0) return;
        var order = model.SelectedOrder?.Order.Id;
        try
        {
            var path = await model.OpenLetterAttachmentsAsync(_lifetime.Token);
            if (path is not null && IsVisible && ReferenceEquals(Model, model) && !await RevealLetterAttachmentsAsync(path) && model.SelectedOrder?.Order.Id == order)
                model.SetResultFeedback("Не удалось открыть вложения. Проверьте доступ к папке заявки.", true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (IsVisible && ReferenceEquals(Model, model) && model.SelectedOrder?.Order.Id == order)
                model.SetResultFeedback("Не удалось открыть вложения. Проверьте доступ к папке заявки.", true);
            Jornal.Infrastructure.Diagnostics.AppDiagnostics.Capture(Jornal.Infrastructure.Diagnostics.DiagnosticOperation.Unexpected, ex);
        }
    }

    protected virtual Task<bool> RevealLetterAttachmentsAsync(string path)
    {
        if (!Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase)) return OpenFolderAsync(path);
        if (!OperatingSystem.IsWindows()) return OpenFolderAsync(Path.GetDirectoryName(path)!);
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        using var explorer = System.Diagnostics.Process.Start(executable, $"/select,\"{path}\"");
        return Task.FromResult(explorer is not null);
    }
    private async Task GenerateResultAsync(WorkflowViewModel model, bool openResult = true)
    {
        try
        {
            if (model.PrepareResultGeneration() is not { } draft) return;
            var decision = draft.NeedsConfirmation ? await ReviewLetterAsync(model, draft) : WorkflowLetterReviewDecision.Update;
            if (decision != WorkflowLetterReviewDecision.Cancel && CanReviewLetter(model))
                model.ApplyResultGeneration(draft, openResult, keepManualText: decision == WorkflowLetterReviewDecision.KeepManual);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            model.SetResultFeedback("Не удалось сформировать результат. Прежний текст сохранён.", true);
            Jornal.Infrastructure.Diagnostics.AppDiagnostics.Capture(Jornal.Infrastructure.Diagnostics.DiagnosticOperation.Unexpected, ex);
        }
    }

    private bool CanReviewLetter(WorkflowViewModel model) =>
        IsVisible && ReferenceEquals(Model, model) && !_lifetime.IsCancellationRequested;

    private async Task<WorkflowLetterReviewDecision> ReviewLetterAsync(WorkflowViewModel model, WorkflowResultGeneration draft)
    {
        if (!CanReviewLetter(model) || OwnedWindows.Count != 0) return WorkflowLetterReviewDecision.Cancel;
        try
        {
            var window = new WorkflowResultReplaceWindow(draft) { RequestedThemeVariant = ActualThemeVariant };
            var decision = await window.ShowDialog<WorkflowLetterReviewDecision>(this);
            return CanReviewLetter(model) ? decision : WorkflowLetterReviewDecision.Cancel;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            model.SetResultFeedback("Не удалось открыть сверку. Ручной текст сохранён.", true);
            Jornal.Infrastructure.Diagnostics.AppDiagnostics.Capture(Jornal.Infrastructure.Diagnostics.DiagnosticOperation.Unexpected, ex);
            return WorkflowLetterReviewDecision.Cancel;
        }
    }

    protected virtual Task WriteResultClipboardAsync(ResultClipboardContent content) => new ResultClipboard(() => Clipboard).WriteAsync(content);
    private sealed class WindowResultClipboard(Func<ResultClipboardContent, Task> write) : IResultClipboard
    { public Task WriteAsync(ResultClipboardContent content) => write(content); }

    private void OnChooseResultColor(object? sender, RoutedEventArgs e)
    {
        if (Model is { CanEditResult: true } model && sender is Control { DataContext: ResultColorOption color }) model.ResultTextColor = color.Hex;
        WorkflowResultColor.Flyout?.Hide(); WorkflowResultColor.Focus();
    }
    private void OnDefaultResultColor(object? sender, RoutedEventArgs e)
    { if (Model is { CanEditResult: true } model) model.ResultTextColor = ResultTextStyle.DefaultColor; WorkflowResultColor.Flyout?.Hide(); WorkflowResultColor.Focus(); }

    private void OnResultTextCopying(object? sender, RoutedEventArgs e)
    {
        if (Model is not { LetterNeedsCopyCheck: true } ||
            sender is not TextBox { Text: { Length: > 0 } text } editor ||
            Math.Abs(editor.SelectionEnd - editor.SelectionStart) != text.Length) return;
        e.Handled = true;
        OnCopyResult(sender, e);
    }

    private void OnResultMenuOpened(object? sender, EventArgs e)
    {
        ResultMenuUndo.IsEnabled = WorkflowResultEditor.CanUndo && Model?.CanEditResult == true;
        ResultMenuCut.IsEnabled = WorkflowResultEditor.CanCut && Model?.CanEditResult == true;
        ResultMenuCopySelection.IsEnabled = WorkflowResultEditor.CanCopy;
        ResultMenuPaste.IsEnabled = WorkflowResultEditor.CanPaste && Model?.CanEditResult == true;
        ResultMenuSelectAll.IsEnabled = WorkflowResultEditor.Text?.Length > 0;
    }
    private void OnResultUndo(object? sender, RoutedEventArgs e) => WorkflowResultEditor.Undo();
    private void OnResultCut(object? sender, RoutedEventArgs e) => WorkflowResultEditor.Cut();
    private void OnResultCopySelection(object? sender, RoutedEventArgs e) => WorkflowResultEditor.Copy();
    private void OnResultPaste(object? sender, RoutedEventArgs e) => WorkflowResultEditor.Paste();
    private void OnResultSelectAll(object? sender, RoutedEventArgs e) => WorkflowResultEditor.SelectAll();
}
