using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Jornal.Workflow.Desktop;

public partial class WorkflowResultReplaceWindow : Window
{
    public WorkflowResultReplaceWindow() => InitializeComponent();

    internal WorkflowResultReplaceWindow(WorkflowResultGeneration draft) : this()
    {
        ReviewedManualText.Text = draft.PreviousText;
        ReviewedCalculatedText.Text = draft.Text;
    }

    protected override void OnOpened(EventArgs e) { base.OnOpened(e); KeepWorkflowResult.Focus(); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close(WorkflowLetterReviewDecision.Cancel);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(WorkflowLetterReviewDecision.Cancel);
    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(WorkflowLetterReviewDecision.KeepManual);
    private void OnReplace(object? sender, RoutedEventArgs e) => Close(WorkflowLetterReviewDecision.Update);
}
