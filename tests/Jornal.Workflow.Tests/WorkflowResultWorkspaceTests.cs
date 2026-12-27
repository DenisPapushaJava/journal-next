using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jornal.Core.Results;
using Jornal.Desktop.Clipboard;
using Jornal.Desktop.ViewModels;
using Jornal.Workflow.Desktop;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed class WorkflowResultWorkspaceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static async Task Ready(ProjectFixture f)
    { await f.InitializeAsync(); var p = await f.AddAsync(); await ProjectFixture.WriteAsync(p); await f.AcceptAsync(); }
    private sealed class RecordingWindow(WorkflowPreferencesStore prefs) : WorkflowWindow(prefs)
    {
        internal ResultClipboardContent? Copied;
        internal bool Fail;
        protected override Task WriteResultClipboardAsync(ResultClipboardContent content)
        { if (Fail) throw new IOException("test"); Copied = content; return Task.CompletedTask; }
    }
    private sealed class Clipboard(Func<ResultClipboardContent, Task> write) : IResultClipboard
    { public Task WriteAsync(ResultClipboardContent content) => write(content); }

    [AvaloniaFact]
    public async Task LocalTemplatesAppendToTheSelectedSpecificationAndReachTheLetterAfterSave()
    {
        using var log = new WorkflowWindowTests.BindingLog();
        using var fixture = new ProjectFixture();
        await Ready(fixture);
        var preferences = new WorkflowPreferencesStore(Path.Combine(fixture.DirectoryPath, "preferences.json"));
        var window = new WorkflowWindow(preferences) { DataContext = fixture.Model };
        try
        {
            window.Show();
            await Until(() => !fixture.Model.IsBusy);
            Click(window.FindControl<Button>("WorkflowSettings")!);
            var settings = Assert.Single(window.OwnedWindows.OfType<WorkflowSettingsWindow>());
            Click(settings.FindControl<Button>("WorkflowCommentTemplatesButton")!);
            var editor = Assert.Single(settings.OwnedWindows.OfType<WorkflowCommentTemplatesWindow>());
            var longTemplate = "Подробности " + new string('Ж', 320) + ".";
            editor.FindControl<TextBox>("CommentTemplatesInput")!.Text = "Упаковать отдельно.\r\n\r\n" + longTemplate;
            Click(editor.FindControl<Button>("SaveCommentTemplates")!);
            await Until(() => !editor.IsVisible);
            Assert.Equal("Упаковать отдельно.\n" + longTemplate, preferences.Load().CommentTemplates);
            settings.Close();

            var draft = fixture.Model.SelectedDraft!;
            draft.Comment = "Ручная пометка.";
            Click(window.FindControl<Button>("ChooseWorkflowCommentTemplates")!);
            var picker = Assert.Single(window.OwnedWindows.OfType<WorkflowCommentTemplatePicker>());
            Pump();
            var choices = picker.GetVisualDescendants().OfType<CheckBox>().ToArray();
            Assert.Equal(2, choices.Length);
            var preview = Assert.IsType<TextBlock>(choices[1].Content);
            Assert.Equal(longTemplate, preview.Text);
            Assert.Equal(TextWrapping.NoWrap, preview.TextWrapping);
            Assert.Equal(TextTrimming.CharacterEllipsis, preview.TextTrimming);
            Assert.Equal(1, preview.MaxLines);
            Assert.InRange(preview.Bounds.Width, 1, picker.Bounds.Width);
            ToolTip.SetIsOpen(choices[1], true);
            Pump();
            Assert.Equal(longTemplate, Assert.IsType<TextBlock>(ToolTip.GetTip(choices[1])).Text);
            ToolTip.SetIsOpen(choices[1], false);
            var insert = picker.FindControl<Button>("ApplyCommentTemplates")!;
            Assert.False(insert.IsEnabled);
            foreach (var choice in choices) choice.IsChecked = true;
            Assert.True(insert.IsEnabled);
            Click(insert);
            await Until(() => !picker.IsVisible);
            var comment = "Ручная пометка.\nУпаковать отдельно.\n" + longTemplate;
            Assert.Equal(comment, draft.Comment);
            Assert.Null((await fixture.Store.ReadAsync(Token)).Orders.Single().Specifications.Single().Current.Parameters.Comment);
            await fixture.Model.SaveSpecificationCommand.ExecuteAsync(null);
            Assert.Equal(comment, (await fixture.Store.ReadAsync(Token)).Orders.Single().Specifications.Single().Current.Parameters.Comment);
            Assert.Contains("6 мм, Ст3: Ручная пометка. Упаковать отдельно.", fixture.Model.ResultText);
            Assert.Equal(0, fixture.Model.OrderTabIndex);

            Click(window.FindControl<Button>("ChooseWorkflowCommentTemplates")!);
            var reopened = Assert.Single(window.OwnedWindows.OfType<WorkflowCommentTemplatePicker>());
            Pump();
            var alreadyInserted = reopened.GetVisualDescendants().OfType<CheckBox>().ToArray();
            Assert.Equal(2, alreadyInserted.Length);
            Assert.All(alreadyInserted, choice =>
            {
                Assert.False(choice.IsEnabled);
                Assert.True(choice.IsChecked);
            });
            Assert.False(reopened.FindControl<Button>("ApplyCommentTemplates")!.IsEnabled);
            Click(reopened.GetVisualDescendants().OfType<Button>().First(button => button.Name == "RemoveInsertedCommentTemplate"));
            Assert.True(reopened.FindControl<Button>("ApplyCommentTemplates")!.IsEnabled);
            Assert.Equal(comment, fixture.Model.SelectedDraft!.Comment);
            Click(reopened.FindControl<Button>("CloseCommentTemplatePicker")!);
            await Until(() => !reopened.IsVisible);
            Assert.Equal(comment, fixture.Model.SelectedDraft!.Comment);

            Click(window.FindControl<Button>("ChooseWorkflowCommentTemplates")!);
            reopened = Assert.Single(window.OwnedWindows.OfType<WorkflowCommentTemplatePicker>());
            Pump();
            var removeFirst = reopened.GetVisualDescendants().OfType<Button>().First(button => button.Name == "RemoveInsertedCommentTemplate");
            Click(removeFirst);
            var firstChoice = reopened.GetVisualDescendants().OfType<CheckBox>().First();
            Assert.True(firstChoice.IsEnabled);
            Click(firstChoice);
            Assert.False(reopened.FindControl<Button>("ApplyCommentTemplates")!.IsEnabled);
            Click(removeFirst);
            Click(reopened.FindControl<Button>("ApplyCommentTemplates")!);
            await Until(() => !reopened.IsVisible);
            var remaining = "Ручная пометка.\n" + longTemplate;
            Assert.Equal(remaining, fixture.Model.SelectedDraft!.Comment);

            var clear = window.FindControl<Button>("ClearWorkflowComment")!;
            var undo = window.FindControl<Button>("UndoClearWorkflowComment")!;
            Assert.True(clear.IsVisible);
            Assert.False(undo.IsVisible);
            Click(clear);
            Assert.Empty(fixture.Model.SelectedDraft!.Comment!);
            Assert.False(clear.IsVisible);
            Assert.True(undo.IsVisible);
            Assert.Equal(comment, (await fixture.Store.ReadAsync(Token)).Orders.Single().Specifications.Single().Current.Parameters.Comment);
            Click(undo);
            Assert.Equal(remaining, fixture.Model.SelectedDraft!.Comment);
            Assert.False(undo.IsVisible);

            await fixture.Model.SaveSpecificationCommand.ExecuteAsync(null);
            Assert.EndsWith("\n\n6 мм, Ст3: Ручная пометка. " + longTemplate + "\n\n", fixture.Model.ResultText);
            Assert.Empty(log.Errors);
        }
        finally
        {
            foreach (var child in window.OwnedWindows.ToArray())
            {
                foreach (var modal in child.OwnedWindows.ToArray()) modal.Close();
                child.Close();
            }
            WorkflowTestWindows.Close(window);
        }
    }

    [AvaloniaFact]
    public async Task ManuallyEditedLetterCanBeUpdatedFromSavedCommentsWithoutRecalculation()
    {
        using var f = new ProjectFixture();
        await Ready(f);
        var window = new WorkflowWindow(new(Path.Combine(f.DirectoryPath, "preferences.json"))) { DataContext = f.Model };
        try
        {
            window.Show();
            await Until(() => !f.Model.IsBusy);
            var project = f.Model.SelectedProject!.Project;
            var originalCalculation = f.Model.SelectedDraft!.Saved!.Calculation;
            f.Model.ResultText = "Исправленный вручную текст";
            await ProjectFixture.WriteAsync(project, 20_000);
            f.Model.SelectedDraft.Comment = "Промаркировать.";
            await f.Model.SaveSpecificationCommand.ExecuteAsync(null);
            Assert.Equal("Исправленный вручную текст", f.Model.ResultText);
            f.Model.OrderTabIndex = 1;
            Pump();
            var update = window.FindControl<Button>("UpdateWorkflowLetter")!;
            Assert.True(update.IsEffectivelyVisible);
            Click(update);
            var confirmation = Assert.Single(window.OwnedWindows.OfType<WorkflowResultReplaceWindow>());
            Click(confirmation.FindControl<Button>("KeepWorkflowResult")!);
            Assert.Equal("Исправленный вручную текст", f.Model.ResultText);
            Click(update);
            confirmation = Assert.Single(window.OwnedWindows.OfType<WorkflowResultReplaceWindow>());
            Click(confirmation.FindControl<Button>("ReplaceWorkflowResult")!);
            await Until(() => !confirmation.IsVisible && !f.Model.ResultIsStale);
            Assert.EndsWith("6 мм, Ст3: Промаркировать.\n\n", f.Model.ResultText);
            Assert.Equal(originalCalculation, f.Model.SelectedDraft!.Saved!.Calculation);
        }
        finally { WorkflowTestWindows.Close(window); }
    }

    [Fact]
    public void TemplateRemovalChangesOnlyExactLinesAndKeepsManualSpacing()
    {
        const string comment = "Примечание.\r\n\r\nУдалить.\r\nУдалить. Дополнение.\r\nПоследняя строка.";
        var updated = WorkflowViewModel.ApplyCommentTemplateChanges(comment, new(["Последняя строка."], ["Удалить."]));
        Assert.Equal("Примечание.\r\n\r\nУдалить. Дополнение.\r\nПоследняя строка.", updated);
        Assert.Empty(WorkflowViewModel.ApplyCommentTemplateChanges("Удалить.", new([], ["Удалить."])));
    }

    [AvaloniaTheory]
    [InlineData(false, 1180)] [InlineData(true, 1180)] [InlineData(false, 1366)] [InlineData(true, 1366)]
    public async Task WorkspaceFitsKeepsManualTextAndCopiesChosenStyle(bool dark, int width)
    {
        using var log = new WorkflowWindowTests.BindingLog(); using var f = new ProjectFixture(); await Ready(f);
        var prefs = new WorkflowPreferencesStore(Path.Combine(f.DirectoryPath, "preferences.json"));
        var window = new RecordingWindow(prefs) { DataContext = f.Model, Width = width, Height = 768, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
        try
        {
            window.Show(); await Until(() => !f.Model.IsBusy); f.Model.OrderTabIndex = 0; Pump();
            var before = JsonSerializer.Serialize(await f.Store.ReadAsync(Token));
            Click(window.FindControl<Button>("OpenWorkflowResult")!); Assert.Equal(1, f.Model.OrderTabIndex); Assert.NotEmpty(f.Model.ResultText);
            var generated = f.Model.ResultText; Assert.EndsWith("\n\n", generated);
            Click(window.FindControl<Button>("CopyWorkflowResult")!); await Until(() => window.Copied is not null);
            var firstCopy = window.Copied; Assert.Equal(generated, firstCopy!.Text);
            Click(window.FindControl<Button>("CopyWorkflowResult")!); Pump();
            Assert.Equal(firstCopy, window.Copied); Assert.Equal(generated, f.Model.ResultText);
            var editor = window.FindControl<TextBox>("WorkflowResultEditor")!; var toolbar = window.FindControl<Grid>("WorkflowResultToolbar")!;
            Assert.False(editor.IsReadOnly); Assert.Equal(10m * 96 / 72, (decimal)editor.FontSize, 8);
            var paper = window.FindControl<Border>("WorkflowResultPaper")!;
            window.FindControl<TextBox>("WorkflowSearchInput")!.Focus(); window.MouseMove(new Point(5, 5)); Pump();
            PaperState(editor, paper, "#F1F2F4", f.Model.ResultTextColor); Frame(window, $"result-idle-{width}-{dark}");
            window.MouseMove(editor.TranslatePoint(new Point(30, 30), window)!.Value); Pump(); Assert.True(editor.IsPointerOver);
            PaperState(editor, paper, "#F1F2F4", f.Model.ResultTextColor); Frame(window, $"result-hover-{width}-{dark}");
            editor.Focus(); Pump(); Assert.True(editor.IsFocused);
            PaperState(editor, paper, "#F1F2F4", f.Model.ResultTextColor);
            Assert.Equal(Color.Parse("#8297B0"), Assert.IsAssignableFrom<ISolidColorBrush>(paper.BorderBrush).Color);
            Frame(window, $"result-focus-{width}-{dark}");
            Assert.False(window.FindControl<Button>("OpenWorkflowResult")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Button>("CopyWorkflowResultCompact")!.IsEffectivelyVisible);
            foreach (var name in new[] { "GenerateWorkflowResult", "CopyWorkflowResult", "OpenWorkflowLetterAttachments", "ClearWorkflowResult", "WorkflowResultFontSize", "WorkflowResultColor" })
            { var c = window.FindControl<Control>(name)!; var b = Bounds(c, window); Assert.True(b.Left >= Bounds(toolbar, window).Left && b.Right <= Bounds(toolbar, window).Right); }
            var attachments = window.FindControl<Button>("OpenWorkflowLetterAttachments")!;
            var attachmentsBounds = Bounds(attachments, window);
            Assert.True(attachments.IsEffectivelyVisible && attachments.IsEnabled);
            Assert.Same(toolbar, attachments.Parent);
            Assert.True(attachmentsBounds.Left >= Bounds(window.FindControl<Button>("CopyWorkflowResult")!, window).Right);
            Assert.True(attachmentsBounds.Right <= Bounds(window.FindControl<Button>("ClearWorkflowResult")!, window).Left);
            var geometry = Geometry(window);
            window.FindControl<ComboBox>("WorkflowResultFontSize")!.SelectedItem = 14m; Pump();
            var color = window.FindControl<Button>("WorkflowResultColor")!; Click(color); Assert.True(color.Flyout!.IsOpen);
            Frame(window, $"result-palette-{width}-{dark}");
            var content = Assert.IsType<Flyout>(color.Flyout).Content as Control;
            var blue = content!.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is ResultColorOption { Hex: "#2F5496" });
            Click(blue); Assert.False(color.Flyout.IsOpen); Assert.Equal("#2F5496", f.Model.ResultTextColor);
            Assert.Equal(new ResultTextStyle { FontSizePoints = 14, ColorHex = "#2F5496" }, prefs.Load().ResultFormatting);
            editor.Focus(); editor.SelectAll(); TopLevel.GetTopLevel(editor)!.KeyTextInput("Мой исправленный текст\n"); Pump();
            Assert.Equal("Мой исправленный текст\n", f.Model.ResultText);
            Click(window.FindControl<Button>("CopyWorkflowResult")!); await Until(() => window.Copied is not null);
            Assert.Equal(f.Model.ResultText, window.Copied!.Text); Assert.Contains("font-size:14pt", window.Copied.Html); Assert.Contains("color:#2F5496", window.Copied.Html); Assert.Contains(@"\fs28", window.Copied.Rtf);
            Assert.Equal(geometry, Geometry(window));
            window.Fail = true; Click(window.FindControl<Button>("CopyWorkflowResult")!); await Until(() => f.Model.HasResultStatusError);
            Assert.Null(f.Model.Error); Assert.Equal("Мой исправленный текст\n", f.Model.ResultText); Assert.Equal(geometry, Geometry(window)); window.Fail = false;
            Frame(window, $"result-ready-{width}-{dark}");
            Click(window.FindControl<Button>("ClearWorkflowResult")!); Assert.Empty(f.Model.ResultText); Assert.True(f.Model.CanUndoClearResult);
            Assert.False(f.Model.CanCopyResult); Assert.Equal(geometry, Geometry(window)); Frame(window, $"result-cleared-{width}-{dark}");
            Click(window.FindControl<Button>("UndoWorkflowResultClear")!); Assert.Equal("Мой исправленный текст\n", f.Model.ResultText); Assert.Equal(geometry, Geometry(window));
            Assert.Equal(before, JsonSerializer.Serialize(await f.Store.ReadAsync(Token)));
            await ProjectFixture.WriteAsync(f.Model.SelectedProject!.Project, 20_000);
            Click(window.FindControl<Button>("GenerateWorkflowResult")!); await Until(() => window.OwnedWindows.OfType<WorkflowResultReplaceWindow>().Any());
            var afterCalculation = JsonSerializer.Serialize(await f.Store.ReadAsync(Token));
            var dialog = window.OwnedWindows.OfType<WorkflowResultReplaceWindow>().Single(); Frame(dialog, $"result-confirm-{width}-{dark}");
            dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); await Until(() => !dialog.IsVisible); Assert.Equal("Мой исправленный текст\n", f.Model.ResultText);
            Click(window.FindControl<Button>("GenerateWorkflowResult")!); await Until(() => window.OwnedWindows.OfType<WorkflowResultReplaceWindow>().Any());
            dialog = window.OwnedWindows.OfType<WorkflowResultReplaceWindow>().Single();
            f.Model.ResultText = "Изменено во время подтверждения"; Click(dialog.FindControl<Button>("ReplaceWorkflowResult")!); await Until(() => !dialog.IsVisible);
            Assert.Equal("Изменено во время подтверждения", f.Model.ResultText); Assert.True(f.Model.HasResultStatusError);
            Click(window.FindControl<Button>("GenerateWorkflowResult")!); await Until(() => window.OwnedWindows.OfType<WorkflowResultReplaceWindow>().Any());
            dialog = window.OwnedWindows.OfType<WorkflowResultReplaceWindow>().Single(); Click(dialog.FindControl<Button>("ReplaceWorkflowResult")!); await Until(() => !dialog.IsVisible);
            Assert.Contains("Резка:", f.Model.ResultText); Assert.False(f.Model.HasResultStatusError);
            f.Model.OrderTabIndex = 0; Pump(); var current = f.Model.ResultText; Click(window.FindControl<Button>("OpenWorkflowResult")!); Assert.Equal(current, f.Model.ResultText);
            var menu = editor.ContextFlyout!; menu.ShowAt(editor); Pump(); Assert.True(menu.IsOpen);
            window.FindControl<MenuItem>("ResultMenuSelectAll")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(editor.Text, editor.SelectedText); menu.Hide();
            // Recalculation publishes attachments on a background task that owns publish.lock until completion.
            await Until(() => f.Model.CanOpenLetterAttachments);
            Assert.Equal(afterCalculation, JsonSerializer.Serialize(await f.Store.ReadAsync(Token))); Assert.Empty(log.Errors);
        }
        finally { foreach (var child in window.OwnedWindows.ToArray()) child.Close(); WorkflowTestWindows.Close(window); }
    }

    [Fact]
    public async Task FormattingIsLocalNormalizesOldPreferencesAndDoesNotChangeTextOrBusinessData()
    {
        using var f = new ProjectFixture(); await Ready(f); f.Model.ResultText = "Ручной текст";
        var before = JsonSerializer.Serialize(await f.Store.ReadAsync(Token));
        var prefs = new WorkflowPreferencesStore(Path.Combine(f.DirectoryPath, "preferences.json"));
        f.Model.ResultFontSizePoints = 12; f.Model.ResultTextColor = "#ffffff";
        Assert.Equal("#FFFFFF", f.Model.ResultTextColor); Assert.Equal(Color.Parse("#202124"), Assert.IsAssignableFrom<ISolidColorBrush>(f.Model.ResultPaperBrush).Color);
        var restarted = new WorkflowViewModel(f.Store, new AppUpdatesViewModel(new WorkflowAppUpdater()));
        try { Assert.Equal(f.Model.CaptureResultStyle(), restarted.CaptureResultStyle()); } finally { restarted.Detach(); }
        using (File.Open(Path.Combine(f.DirectoryPath, "preferences.json.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            f.Model.ResultTextColor = "#2F5496";
        Assert.True(f.Model.HasResultStatusError); Assert.Equal("#FFFFFF", f.Model.ResultTextColor);
        Assert.Equal("Ручной текст", f.Model.ResultText); Assert.Equal(before, JsonSerializer.Serialize(await f.Store.ReadAsync(Token)));
        prefs.Update(p => p with { ResultFormatting = new() { FontSizePoints = 1000, ColorHex = "broken" } });
        Assert.Equal(new ResultTextStyle(), prefs.Load().ResultFormatting);
    }

    [AvaloniaFact]
    public async Task EditorUndoDoesNotRestoreTextFromAnotherOrder()
    {
        using var f = new ProjectFixture(); await Ready(f);
        var window = new RecordingWindow(new WorkflowPreferencesStore(Path.Combine(f.DirectoryPath, "preferences.json"))) { DataContext = f.Model };
        try
        {
            window.Show(); await Until(() => !f.Model.IsBusy); f.Model.OpenResultCommand.Execute(null); Pump();
            var editor = window.FindControl<TextBox>("WorkflowResultEditor")!;
            editor.Focus(); editor.SelectAll(); window.KeyTextInput("Ручной текст первой заявки"); Pump();
            Assert.Equal("Ручной текст первой заявки", f.Model.ResultText);
            var original = f.Model.SelectedOrder!.Order.Id;
            f.Model.NewOrderCommand.Execute(null); f.Model.NewManager = "Другой"; f.Model.NewCustomer = "Вторая заявка";
            await f.Model.CreateOrderCommand.ExecuteAsync(null); f.Model.OrderTabIndex = 1; Pump();
            Assert.Empty(f.Model.ResultText); editor.Undo(); Pump(); Assert.Empty(f.Model.ResultText);
            f.Model.SelectedOrder = f.Model.Orders.Single(o => o.Order.Id == original); Pump();
            Assert.Equal("Ручной текст первой заявки", f.Model.ResultText);
        }
        finally { WorkflowTestWindows.Close(window); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LetterCopyFlowRebuildsAutomaticTextFromSavedCalculations(bool compact)
    {
        using var f = new ProjectFixture(); await Ready(f);
        var first = f.Model.SelectedProject!.Project;
        var second = await f.AddAsync("Плазма"); await ProjectFixture.WriteAsync(second, 20_000); await f.AcceptAsync();
        f.Model.GenerateResultCommand.Execute(null);
        var old = f.Model.ResultText;
        var window = new RecordingWindow(new(Path.Combine(f.DirectoryPath, "preferences.json"))) { DataContext = f.Model };
        try
        {
            window.Show(); await Until(() => !f.Model.IsBusy);
            await f.Model.SetProjectIncludedAsync(first.Id, false);
            var expected = f.Model.PrepareResultGeneration()!.Text;
            Assert.NotEqual(old, expected);
            File.Delete(ProjectFixture.ReportPath(second));
            f.Model.OrderTabIndex = compact ? 0 : 1;
            var button = window.FindControl<Button>(compact ? "CopyWorkflowResultCompact" : "CopyWorkflowResult")!;
            Click(button);
            Assert.Equal(ResultClipboardContent.FromText(expected), window.Copied);
            Assert.Equal(expected, f.Model.ResultText);
            Assert.False(f.Model.ResultIsStale);
            Assert.Equal(compact ? 0 : 1, f.Model.OrderTabIndex);
            Assert.Empty(window.OwnedWindows);
        }
        finally { WorkflowTestWindows.Close(window); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LetterCopyFlowStopsAtAnIncludedProjectWithoutCalculation(bool replace)
    {
        using var f = new ProjectFixture(); await Ready(f); f.Model.GenerateResultCommand.Execute(null);
        var old = f.Model.ResultText;
        var clipboard = ResultClipboardContent.FromText("Текст из другого приложения");
        var window = new RecordingWindow(new(Path.Combine(f.DirectoryPath, "preferences.json")))
            { DataContext = f.Model, Copied = clipboard };
        try
        {
            window.Show(); await Until(() => !f.Model.IsBusy);
            if (replace)
            {
                var editor = f.Model.CreateProjectEditor(f.Model.SelectedProject!.Project.Id)!;
                editor.Machine = editor.Machines.Single(machine => machine.Name == "HansLaser");
                await editor.SaveCommand.ExecuteAsync(null);
                Assert.True(editor.WasSaved, editor.Error);
            }
            else await f.AddAsync();
            var pending = f.Model.SelectedProject!.Project.Name;
            f.Model.OrderTabIndex = 0;
            var copy = window.FindControl<Button>("CopyWorkflowResultCompact")!;
            Click(copy);
            Assert.Same(clipboard, window.Copied);
            Assert.Equal(old, f.Model.ResultText);
            Assert.Equal(1, f.Model.OrderTabIndex);
            Assert.Contains(pending, f.Model.ResultStatus);
            Assert.Contains("Рассчитать", f.Model.ResultStatus);
            Assert.Contains(pending, f.Model.CopyResultHint);
        }
        finally { WorkflowTestWindows.Close(window); }
    }

    [AvaloniaFact]
    public async Task LetterCopyFlowChecksTheWholeTextFromTheKeyboardButAllowsSelectedFragments()
    {
        using var f = new ProjectFixture(); await Ready(f); f.Model.GenerateResultCommand.Execute(null);
        var original = f.Model.ResultText;
        var window = new WorkflowWindow(new(Path.Combine(f.DirectoryPath, "preferences.json"))) { DataContext = f.Model };
        try
        {
            window.Show(); await Until(() => !f.Model.IsBusy);
            await f.AddAsync();
            f.Model.OrderTabIndex = 1; Pump();
            var clipboard = window.Clipboard!;
            await clipboard.SetTextAsync("Текст из другого приложения");
            var editor = window.FindControl<TextBox>("WorkflowResultEditor")!;
            editor.Focus(); editor.SelectAll(); Pump();
            window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, null); Pump();
            Assert.Equal("Текст из другого приложения", await clipboard.TryGetTextAsync());
            Assert.Contains("ждёт расчёта", f.Model.ResultStatus);
            editor.SelectionStart = 0; editor.SelectionEnd = 4;
            window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, null); Pump();
            Assert.Equal(original[..4], await clipboard.TryGetTextAsync());
        }
        finally { WorkflowTestWindows.Close(window); }
    }

    [AvaloniaTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LetterCopyFlowReviewsManualPriceOnlyWhenGeneratedLinesChange(bool changed, bool keepManualText)
    {
        using var f = new ProjectFixture(); await Ready(f); var first = f.Model.SelectedProject!.Project;
        var second = await f.AddAsync("Плазма"); await ProjectFixture.WriteAsync(second, 20_000); await f.AcceptAsync();
        f.Model.GenerateResultCommand.Execute(null);
        var old = f.Model.ResultText;
        var manual = old.Replace("1105 ₽", "999 ₽", StringComparison.Ordinal) + "Согласовано с менеджером.";
        f.Model.ResultText = manual;
        var window = new RecordingWindow(new(Path.Combine(f.DirectoryPath, "preferences.json"))) { DataContext = f.Model };
        try
        {
            window.Show(); await Until(() => !f.Model.IsBusy);
            await f.Model.SetProjectIncludedAsync(first.Id, false);
            if (!changed) await f.Model.SetProjectIncludedAsync(first.Id, true);
            Assert.True(f.Model.ResultIsStale);
            f.Model.OrderTabIndex = 1;
            var button = window.FindControl<Button>("CopyWorkflowResult")!;
            Click(button);
            Assert.Equal(manual, f.Model.ResultText);
            if (!changed)
            {
                Assert.Equal(manual, window.Copied!.Text);
                Assert.False(f.Model.ResultIsStale);
                return;
            }

            Assert.Null(window.Copied);
            Assert.True(f.Model.ResultIsStale);
            var confirmation = Assert.Single(window.OwnedWindows.OfType<WorkflowResultReplaceWindow>());
            Assert.Equal(manual, confirmation.FindControl<TextBlock>("ReviewedManualText")!.Text);
            var calculated = confirmation.FindControl<TextBlock>("ReviewedCalculatedText")!.Text!;
            Assert.Contains("ПЛАЗМА", calculated);
            Assert.DoesNotContain("ЛАЗЕР", calculated);
            Click(confirmation.FindControl<Button>("KeepWorkflowResult")!);
            Assert.Equal(manual, f.Model.ResultText);
            Assert.Null(window.Copied);
            Click(button);
            confirmation = Assert.Single(window.OwnedWindows.OfType<WorkflowResultReplaceWindow>());
            Click(confirmation.FindControl<Button>(keepManualText ? "ConfirmWorkflowResult" : "ReplaceWorkflowResult")!);
            await Until(() => !f.Model.ResultIsStale && window.Copied is not null);
            var expected = keepManualText ? manual : calculated;
            Assert.Equal(expected, window.Copied!.Text);
            Assert.Equal(expected, f.Model.ResultText);
            window.Copied = null;
            Click(button);
            Assert.Empty(window.OwnedWindows);
            Assert.Equal(expected, window.Copied!.Text);
        }
        finally { WorkflowTestWindows.Close(window); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LetterCopyFlowDistinguishesAHandwrittenLetterWhenAddingAProjectOrVariant(bool alternative)
    {
        using var f = new ProjectFixture(); await Ready(f);
        const string manual = "Согласованная цена 999 ₽";
        f.Model.ResultText = manual;
        await f.AddAsync(redo: alternative);
        ResultClipboardContent? copied = null;
        await f.Model.CopyResultAsync(new Clipboard(content => { copied = content; return Task.CompletedTask; }));
        Assert.Equal(manual, f.Model.ResultText);
        if (alternative)
        {
            Assert.Equal(manual, copied!.Text);
            Assert.False(f.Model.ResultIsStale);
        }
        else
        {
            Assert.Null(copied);
            Assert.True(f.Model.ResultIsStale);
            Assert.Contains(f.Model.SelectedProject!.Project.Name, f.Model.ResultStatus);
        }
    }

    [Fact]
    public async Task LetterCopyFlowStopsWhenTheLastIncludedProjectIsExcluded()
    {
        using var f = new ProjectFixture(); await Ready(f); f.Model.GenerateResultCommand.Execute(null);
        var original = f.Model.ResultText;
        await f.Model.SetProjectIncludedAsync(f.Model.SelectedProject!.Project.Id, false);
        var copied = false;
        await f.Model.CopyResultAsync(new Clipboard(_ => { copied = true; return Task.CompletedTask; }));
        Assert.False(copied);
        Assert.Equal(original, f.Model.ResultText);
        Assert.Contains("включите проект", f.Model.ResultStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LetterCopyFlowRetainsAutomaticOrManualProvenanceAcrossRestart(bool manual)
    {
        using var f = new ProjectFixture(); await Ready(f);
        var first = f.Model.SelectedProject!.Project;
        var second = await f.AddAsync("Плазма"); await ProjectFixture.WriteAsync(second); await f.AcceptAsync();
        f.Model.GenerateResultCommand.Execute(null);
        if (manual) f.Model.ResultText += "Договорная цена 999 ₽.";
        var old = f.Model.ResultText;
        await f.Model.SetProjectIncludedAsync(first.Id, false);
        var restart = JsonSerializer.Deserialize<WorkflowRestartDraft>(JsonSerializer.Serialize(f.Model.CreateRestartDraft()))!;
        var other = new WorkflowViewModel(f.Store, new AppUpdatesViewModel(new WorkflowAppUpdater()),
            preferences: new WorkflowPreferencesStore(Path.Combine(f.DirectoryPath, "preferences.json")));
        try
        {
            await other.ReloadCommand.ExecuteAsync(null);
            other.RestoreRestartDraft(restart);
            Assert.True(other.ResultIsStale);
            Assert.Equal(old, other.ResultText);
            string? copied = null;
            await other.CopyResultAsync(new Clipboard(content => { copied = content.Text; return Task.CompletedTask; }));
            if (manual)
            {
                Assert.Null(copied);
                Assert.Equal(old, other.ResultText);
            }
            else
            {
                Assert.NotNull(copied);
                Assert.Contains("ПЛАЗМА", copied);
                Assert.DoesNotContain("ЛАЗЕР", copied);
                Assert.False(other.ResultIsStale);
            }
        }
        finally { other.Detach(); }
    }

    [Fact]
    public async Task LetterCopyFlowConfirmsManualPriceOnlyForTheReviewedCalculation()
    {
        using var f = new ProjectFixture(); await Ready(f);
        var first = f.Model.SelectedProject!.Project;
        var second = await f.AddAsync("Плазма"); await ProjectFixture.WriteAsync(second, 20_000); await f.AcceptAsync();
        f.Model.GenerateResultCommand.Execute(null);
        var manual = f.Model.ResultText.Replace("1105 ₽", "999 ₽", StringComparison.Ordinal);
        Assert.Contains("999 ₽", manual);
        f.Model.ResultText = manual;
        await f.Model.SetProjectIncludedAsync(first.Id, false);
        var reviewed = f.Model.PrepareResultGeneration()!;
        Assert.True(reviewed.NeedsConfirmation);
        Assert.True(f.Model.ApplyResultGeneration(reviewed, openResult: false, keepManualText: true));
        Assert.False(f.Model.ResultIsStale);
        string? copied = null;
        var clipboard = new Clipboard(content => { copied = content.Text; return Task.CompletedTask; });
        await f.Model.CopyResultAsync(clipboard);
        Assert.Equal(manual, copied);

        await f.Model.SetProjectIncludedAsync(first.Id, true);
        Assert.False(f.Model.ApplyResultGeneration(reviewed, openResult: false, keepManualText: true));
        copied = null;
        await f.Model.CopyResultAsync(clipboard);
        Assert.Null(copied);
        Assert.Equal(manual, f.Model.ResultText);

        await f.AddAsync();
        Assert.Null(f.Model.PrepareResultGeneration());
        Assert.False(f.Model.ApplyResultGeneration(reviewed, openResult: false, keepManualText: true));
        Assert.Equal(manual, f.Model.ResultText);
    }

    [Fact]
    public async Task CopyUsesSnapshotBlocksDuplicatesAndDoesNotReportLateSuccessOnChangedText()
    {
        using var f = new ProjectFixture(); await Ready(f); f.Model.ResultText = "Исходный текст";
        var started = new TaskCompletionSource(); var finish = new TaskCompletionSource(); ResultClipboardContent? copied = null;
        var action = f.Model.CopyResultAsync(new Clipboard(c => { copied = c; started.SetResult(); return finish.Task; })); await started.Task;
        Assert.False(f.Model.CanEditResult); Assert.False(f.Model.CanCopyCuttingTask); var duplicate = false;
        await f.Model.CopyResultAsync(new Clipboard(_ => { duplicate = true; return Task.CompletedTask; })); Assert.False(duplicate);
        f.Model.ResultText = "Новый текст"; finish.SetResult(); await action;
        Assert.Equal("Исходный текст", copied!.Text); Assert.Equal("Новый текст", f.Model.ResultText); Assert.DoesNotContain("Скопировано", f.Model.ResultStatus); Assert.True(f.Model.CanEditResult);
    }

    [Fact]
    public async Task StyleWritesPreserveOtherPreferencesAndRejectACompetingStyle()
    {
        using var f = new ProjectFixture(); await Ready(f);
        var prefs = new WorkflowPreferencesStore(Path.Combine(f.DirectoryPath, "preferences.json"));
        var other = new WorkflowViewModel(f.Store, new AppUpdatesViewModel(new WorkflowAppUpdater()), preferences: prefs);
        try
        {
            await other.ReloadCommand.ExecuteAsync(null); other.OpenOrderCommand.Execute(null);
            prefs.Update(p => p with { DarkTheme = true, ShopHandoffColorArgb = 0xFF123456 });
            f.Model.ResultFontSizePoints = 12;
            Assert.True(prefs.Load().DarkTheme); Assert.Equal(0xFF123456u, prefs.Load().ShopHandoffColorArgb);
            other.ResultTextColor = "#2F5496"; Assert.True(other.HasResultStatusError);
            Assert.Equal(new ResultTextStyle { FontSizePoints = 12 }, prefs.Load().ResultFormatting);
            other.LoadLocalPreferences(prefs); other.ResultTextColor = "#2F5496";
            Assert.False(other.HasResultStatusError); Assert.Equal(new ResultTextStyle { FontSizePoints = 12, ColorHex = "#2F5496" }, prefs.Load().ResultFormatting);
        }
        finally { other.Detach(); }
    }

    [Fact]
    public async Task GeneratedBaselineSurvivesReloadAndCardNavigationWithoutUnnecessaryConfirmation()
    {
        using var f = new ProjectFixture(); await Ready(f); var original = f.Model.SelectedOrder!.Order.Id;
        f.Model.GenerateResultCommand.Execute(null); var text = f.Model.ResultText;
        await f.Model.ReloadCommand.ExecuteAsync(null); Assert.False(f.Model.PrepareResultGeneration()!.NeedsConfirmation);
        f.Model.NewOrderCommand.Execute(null); f.Model.NewManager = "Другой"; f.Model.NewCustomer = "Другой заказчик"; await f.Model.CreateOrderCommand.ExecuteAsync(null);
        f.Model.SelectedOrder = f.Model.Orders.Single(o => o.Order.Id == original);
        Assert.Equal(text, f.Model.ResultText); Assert.False(f.Model.PrepareResultGeneration()!.NeedsConfirmation);
    }

    [Fact]
    public async Task ClearUndoAndPreparedReplacementNeverOverwriteAnotherCardOrNewInput()
    {
        using var f = new ProjectFixture(); await Ready(f); f.Model.ResultText = "Сохранить правки";
        f.Model.GenerateResultCommand.Execute(null); Assert.Equal("Сохранить правки", f.Model.ResultText);
        f.Model.ClearResultCommand.Execute(null); Assert.True(f.Model.CanUndoClearResult); f.Model.ResultText = "Ввод после очистки";
        f.Model.UndoClearResultCommand.Execute(null); Assert.Equal("Ввод после очистки", f.Model.ResultText);
        var prepared = f.Model.PrepareResultGeneration()!;
        f.Model.NewOrderCommand.Execute(null); f.Model.NewManager = "Другой"; f.Model.NewCustomer = "Другой"; await f.Model.CreateOrderCommand.ExecuteAsync(null);
        Assert.False(f.Model.ApplyResultGeneration(prepared)); Assert.Empty(f.Model.ResultText); Assert.False(f.Model.CanUndoClearResult);
    }

    private static void Pump() => Dispatcher.UIThread.RunJobs();
    private static void PaperState(TextBox editor, Border paper, string background, string text)
    {
        Assert.Equal(Color.Parse(background), Assert.IsAssignableFrom<ISolidColorBrush>(paper.Background).Color);
        var inner = editor.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_BorderElement");
        Assert.Equal((byte)0, Assert.IsAssignableFrom<ISolidColorBrush>(inner.Background).Color.A);
        Assert.Equal(new Thickness(0), inner.BorderThickness);
        Assert.Equal(Color.Parse(text), Assert.IsAssignableFrom<ISolidColorBrush>(editor.Foreground).Color);
    }
    private static async Task Until(Func<bool> ready)
    { for (var i = 0; i < 500; i++) { Pump(); if (ready()) return; await Task.Delay(10, Token); } Assert.True(ready()); }
    private static Rect Bounds(Control c, Window w) => new(c.TranslatePoint(default, w)!.Value, c.Bounds.Size);
    private static Rect[] Geometry(Window w) => new[] { "WorkflowResultEditor", "WorkflowResultWorkspace", "WorkflowOrderTotal" }.Select(n => Bounds(w.FindControl<Control>(n)!, w)).ToArray();
    private static void Click(Control c)
    { Pump(); var root = TopLevel.GetTopLevel(c)!; var p = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), root)!.Value; root.MouseDown(p, MouseButton.Left); root.MouseUp(p, MouseButton.Left); Pump(); }
    private static void Frame(Window w, string name)
    {
        if (Environment.GetEnvironmentVariable("WORKFLOW_RESULT_SCREENSHOTS") is not { } output) return;
        Directory.CreateDirectory(output); w.CaptureRenderedFrame()!.Save(Path.Combine(output, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }
}
