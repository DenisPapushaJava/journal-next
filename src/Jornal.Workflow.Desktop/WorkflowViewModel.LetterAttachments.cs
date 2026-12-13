using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;

namespace Jornal.Workflow.Desktop;

public partial class WorkflowViewModel
{
    private (IWorkflowWorkspaceStore Source, Guid Order, long Version, string Text, bool Error)? _attachmentsNotice;
    private bool IsPreparingLetterAttachments => CurrentManagerMapJob?.Attachments == true;
    private string? LetterAttachmentsProblem => ResultGenerationProblem ??
        (IsRemoteStorage && _connection.RemoteClient is null ? "Подключитесь к серверу, чтобы собрать вложения." :
        ResultIsStale ? "Нажмите «Обновить письмо», чтобы вложения соответствовали расчёту." :
        CurrentOrder?.ActiveSpecifications.Any(s => s.Current.Report is not null) != true
            ? "Для вложений нужен расчёт по файлу спецификации." : null);
    private bool CanPrepareLetterAttachments => LetterAttachmentsProblem is null;
    public bool CanOpenLetterAttachments => CanPrepareLetterAttachments && CurrentManagerMapJob is null;
    public string LetterAttachmentsCaption => IsPreparingLetterAttachments ? "Собираем вложения…" : "Открыть вложения";
    public string LetterAttachmentsHint => IsPreparingLetterAttachments ? "Вложения готовятся. Можно продолжать работу." :
        CurrentManagerMapJob is not null ? "Дождитесь сборки карт HansLaser." : LetterAttachmentsProblem ??
        "Открыть файлы, по которым выполнен расчёт, и карты раскроя";
    private bool HasCurrentAttachmentsNotice => _attachmentsNotice is { } notice && ReferenceEquals(notice.Source, _store) &&
        CurrentOrder?.Id == notice.Order && CurrentOrder.Version == notice.Version;

    private void NotifyLetterAttachments()
    {
        OnPropertyChanged(nameof(CanOpenLetterAttachments));
        OnPropertyChanged(nameof(LetterAttachmentsCaption));
        OnPropertyChanged(nameof(LetterAttachmentsHint));
        OnPropertyChanged(nameof(ResultStatus));
        OnPropertyChanged(nameof(HasResultStatusError));
    }

    private void SetLetterAttachmentsNotice(IWorkflowWorkspaceStore source, WorkflowOrder order, string? text, bool error = false)
    {
        if (_cuttingTaskDetached || !ReferenceEquals(source, _store) || CurrentOrder?.Id != order.Id) return;
        if (text is not null) _attachmentsNotice = (source, order.Id, order.Version, text, error);
        else if (_attachmentsNotice is { } notice && ReferenceEquals(notice.Source, source) && notice.Order == order.Id) _attachmentsNotice = null;
        NotifyLetterAttachments();
    }

    internal async Task<string?> OpenLetterAttachmentsAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested || !CanOpenLetterAttachments || CurrentOrder is not { } order) return null;
        if (_resultFeedback.Length > 0) SetResultFeedback("");
        var source = _store;
        var ids = order.ActiveSpecifications.Select(s => s.Id).ToHashSet();
        var path = await MergeManagerMapsAsync(order, order.ActiveProjects.Where(p => ids.Contains(p.Id)).ToArray(),
            automatic: true, token, prepareAttachments: true, downloadCopies: true);
        return !_cuttingTaskDetached && !token.IsCancellationRequested && ReferenceEquals(source, _store) &&
            CurrentOrder is { } current && current.Id == order.Id && current.Version == order.Version && CanPrepareLetterAttachments ? path : null;
    }

    private async Task<string> BuildLetterAttachmentsAsync(IWorkflowWorkspaceStore source, WorkflowOrder order, WorkflowOrder inputOrder,
        IReadOnlyList<WorkflowMachine> machines, IReadOnlyList<(Guid ProjectId, string Path)> maps, bool zip, string? inputWarning, string? localOrderFolder,
        IReadOnlyDictionary<Guid, IReadOnlySet<string>>? excludedCards, CancellationToken token)
    {
        var customer = CustomerName(order.CustomerId);
        var package = await Task.Run(() => WorkflowLetterAttachments.BuildAsync(inputOrder, machines, maps, zip, async cancellation =>
        {
            var latest = await source.ReadOrderAsync(order.Id, cancellation);
            if (latest.Orders.SingleOrDefault(o => o.Id == order.Id) is not { } current ||
                current.CustomerId != order.CustomerId ||
                latest.Customers.Any(c => c.Id == current.CustomerId && c.Name != customer) ||
                !WorkflowLetterAttachments.SameSources(order, current, compareOrderFolder: localOrderFolder is null))
                throw new WorkflowValidationException("Данные заявки изменились. Обновите её и откройте вложения повторно.");
        }, token, localOrderFolder, excludedCards, customer), token);
        token.ThrowIfCancellationRequested();
        SetLetterAttachmentsNotice(source, order, package.Warning ?? inputWarning);
        return package.Path;
    }
}
