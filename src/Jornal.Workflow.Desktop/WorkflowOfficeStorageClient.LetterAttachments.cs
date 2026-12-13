using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;

namespace Jornal.Workflow.Desktop;

internal sealed partial class WorkflowOfficeStorageClient
{
    internal async Task<(WorkflowOrder Order, string Folder, string? Warning, IReadOnlyDictionary<Guid, IReadOnlySet<string>> ExcludedCards)>
        PrepareLetterInputsAsync(WorkflowOrder order, string? copiesRoot, bool downloadCopies, CancellationToken token)
    {
        var projects = order.Projects.ToArray();
        var specifications = order.Specifications.ToArray();
        var excludedCards = new Dictionary<Guid, IReadOnlySet<string>>();
        var drives = downloadCopies ? Array.Empty<DriveInfo>() : DriveInfo.GetDrives();
        string? localOrderFolder = null;
        var sharedOrderFolder = true;
        string? warning = null;
        foreach (var spec in order.ActiveSpecifications)
        {
            token.ThrowIfCancellationRequested();
            var index = Array.FindIndex(projects, p => p.Id == spec.Id && !p.IsDeleted);
            if (index < 0 && spec.Current.Report is null && spec.Current.SourcePath is null) continue;
            if (index < 0 || projects[index].NativePath is not { } native)
                throw new WorkflowValidationException("Для вложений нужна рабочая папка проекта.");
            var project = projects[index];
            var nativeName = WorkflowOfficeProjectPaths.FileName(native);
            var report = spec.Current.Report;
            var reportName = spec.Current.SourcePath is { } source ? WorkflowOfficeProjectPaths.FileName(source) : report?.FileName;
            string? folder;
            if (downloadCopies)
            {
                var sources = await DownloadLetterSourcesAsync(order, project, copiesRoot, report, reportName, token);
                folder = sources.Folder;
                warning ??= sources.Warning;
                if (sources.ExcludedCards is { } cards) excludedCards.Add(project.Id, cards);
            }
            else folder = FindDownloadedFolder(project.Id, drives);

            if (folder is null)
                throw new WorkflowValidationException($"Папка проекта «{project.Name}» ещё не скачана. Нажмите «Открыть вложения», чтобы скачать её.");
            projects[index] = project with { NativePath = Child(folder, nativeName) };
            if (sharedOrderFolder)
            {
                // Flat copies only have a project ID under a shared index directory.
                var parent = string.Equals(Path.GetFileName(folder), project.Id.ToString("N"), StringComparison.OrdinalIgnoreCase)
                    ? null : Path.GetDirectoryName(folder);
                sharedOrderFolder = parent is not null && (localOrderFolder is null || PathsEqual(localOrderFolder, parent));
                localOrderFolder = sharedOrderFolder ? parent : null;
            }
            if (report is null) continue;
            var specIndex = Array.FindIndex(specifications, s => s.Id == spec.Id);
            specifications[specIndex] = spec with
            {
                Current = spec.Current with { SourcePath = null, Report = report with { ArchivePath = Child(folder, reportName!) } }
            };
        }

        // Keep generated files outside the project's working copy and its sync manifest.
        if (localOrderFolder is null)
        {
            var root = Path.Combine(profileDirectory, ".office-letters");
            localOrderFolder = Path.Combine(root, settings.DatabaseId.ToString("N"), order.Id.ToString("N"));
            WorkflowOfficeProjectPaths.RequireOrdinaryCopyPath(localOrderFolder);
            Directory.CreateDirectory(localOrderFolder);
            WorkflowServiceFiles.TryHide(root);
        }
        return (order with { Projects = projects, Specifications = specifications }, localOrderFolder, warning, excludedCards);
    }

    private async Task<(string Folder, string? Warning, HashSet<string>? ExcludedCards)> DownloadLetterSourcesAsync(WorkflowOrder order, CuttingProject project,
        string? copiesRoot, AcceptedReport? report, string? reportName, CancellationToken token)
    {
        var hans = project.ImportProfile == "hans-pdf/v1";
        var pdfMaps = project.ImportProfile is "block-html/v1" or "waterjet-awjc/v1";
        bool IsReportName(string name) => string.Equals(name, reportName, StringComparison.OrdinalIgnoreCase);
        bool IsCard(string name) => !IsReportName(name) && (hans
            ? name.EndsWith(".doc", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("~$", StringComparison.Ordinal) &&
                !WorkflowManagerMapBundle.IsDocBundleName(name)
            : pdfMaps && name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
        bool IsNative(string name) => hans && name.EndsWith(".dsp", StringComparison.OrdinalIgnoreCase);
        bool Includes(string name) => !name.Contains('/') && (IsReportName(name) || IsCard(name) || IsNative(name));
        bool IsAccepted(ProjectFile file) => IsReportName(file.Path) && report is not null && MatchesAcceptedReport(file, report);
        var listedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task<ProjectManifest> ReadSources(string route, CancellationToken cancellation)
        {
            var manifest = hans
                ? await ReadShopManifestAsync(order, project.Id, cancellation, workingFiles: true)
                : await ManifestAsync(route, cancellation, reportProfile: "", workingFiles: true);
            // A file filtered out by the download size limit is still present in the office.
            listedFiles.UnionWith(manifest.Files.Select(file => file.Path));
            var needsDsp = hans && manifest.Files.Any(file => Includes(file.Path) && IsCard(file.Path) &&
                file.Length is > 0 and <= WorkflowLetterAttachments.MaximumMapBytes);
            return manifest with
            {
                Files = manifest.Files.Where(file => IsAccepted(file) ||
                    (IsCard(file.Path) && file.Length is > 0 and <= WorkflowLetterAttachments.MaximumMapBytes) ||
                    needsDsp && IsNative(file.Path)).ToArray()
            };
        }

        try
        {
            string? conflict = null;
            string? editedMissing = null;
            HashSet<string>? excludedCards = null;
            var result = await OpenPartialCopyAsync(order.Id, project, copiesRoot, ReadSources, Includes, token,
                name => { if (IsCard(name)) conflict ??= name; },
                (name, unchanged) =>
                {
                    if (!IsCard(name) || listedFiles.Contains(name)) return;
                    if (unchanged) (excludedCards ??= new(StringComparer.OrdinalIgnoreCase)).Add(name);
                    else editedMissing ??= name;
                });
            var missingCard = result.UnavailableReports.FirstOrDefault(name => Includes(name) && IsCard(name));
            var warning = conflict is not null
                ? $"Карту «{conflict}» изменили и дома, и в офисе. Локальная версия сохранена. Проверьте вложения перед отправкой."
                : editedMissing is not null
                    ? $"Файла «{editedMissing}» больше нет в офисной папке. Домашняя версия сохранена. Проверьте вложения перед отправкой."
                    : missingCard is null ? null : $"Карта «{missingCard}» недоступна в офисной папке.";
            return (result.Folder, warning, excludedCards);
        }
        catch (WorkflowValidationException) when (report is not null && reportName is not null)
        {
            // A service error for optional maps must not prevent downloading the accepted report.
            var folder = await DownloadLetterReportAsync(order.Id, project, copiesRoot, report, reportName, token);
            return (folder, $"Карты проекта «{project.Name}» не удалось скачать из офиса.", null);
        }
    }

    private async Task<string> DownloadLetterReportAsync(Guid orderId, CuttingProject project, string? copiesRoot,
        AcceptedReport report, string reportName, CancellationToken token)
    {
        async Task<ProjectManifest> ReadReport(string route, CancellationToken cancellation)
        {
            var manifest = await ManifestAsync(route, cancellation, project.ImportProfile ?? "", reportName, workingFiles: true);
            return manifest with { Files = manifest.Files.Where(file => MatchesAcceptedReport(file, report)).ToArray() };
        }
        return (await OpenPartialCopyAsync(orderId, project, copiesRoot, ReadReport,
            name => name.Equals(reportName, StringComparison.OrdinalIgnoreCase), token)).Folder;
    }

    private static bool MatchesAcceptedReport(ProjectFile file, AcceptedReport report) =>
        file.Length == report.Length && file.Sha256.Equals(report.Sha256, StringComparison.OrdinalIgnoreCase);
}
