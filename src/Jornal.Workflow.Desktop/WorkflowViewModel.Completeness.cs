using CommunityToolkit.Mvvm.Input;

namespace Jornal.Workflow.Desktop;

public partial class WorkflowViewModel
{
    private enum ProjectWork { Ready, Waiting, Review }
    private sealed record ProjectProgress(Guid ProjectId, ProjectWork Work);

    private ProjectProgress[] ProjectProgressItems()
    {
        if (CurrentOrder is not { } order) return [];
        var savedIds = order.Specifications.Select(s => s.Id).ToHashSet();
        var drafts = Drafts.ToDictionary(d => d.Id);
        var reports = CurrentReportReview?.Candidates.ToDictionary(c => c.Project.Id);
        var result = new List<ProjectProgress>();
        foreach (var project in order.IncludedProjects)
        {
            var needsReview = project.Rename is not null || drafts.GetValueOrDefault(project.Id)?.IsDirty == true ||
                reports?.GetValueOrDefault(project.Id)?.NeedsAttention == true;
            result.Add(new(project.Id, needsReview ? ProjectWork.Review :
                savedIds.Contains(project.Id) ? ProjectWork.Ready : ProjectWork.Waiting));
        }
        foreach (var saved in order.Specifications.Where(s => !order.Projects.Any(p => p.Id == s.Id)))
            result.Add(new(saved.Id, drafts.GetValueOrDefault(saved.Id)?.IsDirty == true ? ProjectWork.Review : ProjectWork.Ready));
        return result.ToArray();
    }

    public string CompletenessCaption
    {
        get { var items = ProjectProgressItems(); return $"Готово {items.Count(p => p.Work == ProjectWork.Ready)} из {items.Length}"; }
    }
    public int WaitingProjectCount => ProjectProgressItems().Count(p => p.Work == ProjectWork.Waiting);
    public int ReviewProjectCount => ProjectProgressItems().Count(p => p.Work == ProjectWork.Review);
    public string WaitingProjectsCaption => $"Ожидают спецификацию: {WaitingProjectCount}";
    public string ReviewProjectsCaption => $"Требуют проверки: {ReviewProjectCount}";
    public bool HasWaitingProjects => WaitingProjectCount > 0;
    public bool HasReviewProjects => ReviewProjectCount > 0;
    private void NotifyCompleteness()
    {
        NotifyCuttingTask();
        foreach (var name in new[] { nameof(CompletenessCaption), nameof(WaitingProjectCount), nameof(ReviewProjectCount),
            nameof(WaitingProjectsCaption), nameof(ReviewProjectsCaption), nameof(HasWaitingProjects), nameof(HasReviewProjects),
            nameof(ReportImportNotice), nameof(HasReportImportNotice), nameof(AcceptedReportsCaption), nameof(HasPendingEdits) }) OnPropertyChanged(name);
    }
    [RelayCommand] private void GoToWaitingProject() => GoToProject(ProjectWork.Waiting);
    [RelayCommand] private void GoToReviewProject() => GoToProject(ProjectWork.Review);
    private void GoToProject(ProjectWork work)
    {
        if (!CanUse || !IsCurrentOrderActive || IsPlanning) return;
        var matches = ProjectProgressItems().Where(p => p.Work == work).Select(p => p.ProjectId).ToArray();
        if (matches.Length == 0) return;
        var index = Array.IndexOf(matches, SelectedProject?.Project.Id ?? Guid.Empty);
        OrderTabIndex = 0; ShowTrashedProjects = false;
        SelectedProject = Projects.Single(p => p.Project.Id == matches[(index + 1) % matches.Length]);
    }
}
