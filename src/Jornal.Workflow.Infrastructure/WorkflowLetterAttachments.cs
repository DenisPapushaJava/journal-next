using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Jornal.Workflow.Core;
using UglyToad.PdfPig;

namespace Jornal.Workflow.Infrastructure;

public static class WorkflowLetterAttachments
{
    public const string FolderName = "Вложения для письма";
    public const int MaximumMapBytes = 50 * 1024 * 1024;
    private const string ZipName = "Спецификации и раскрои.zip";
    private const string Marker = ".workflow-attachments.json";
    private sealed record Attachment(ShopTreeFile File, string Source, string? WorkingReport = null, bool IsReport = false);
    private sealed record Receipt(ShopTreeFile[] Files, ShopTreeFile? Archive);
    public sealed record Package(string Path, string? Warning);

    public static bool SameSources(WorkflowOrder expected, WorkflowOrder current, bool compareOrderFolder = true) =>
        !current.IsDeleted && !current.HasProjectRename && current.PendingProjectCount == 0 &&
        (!compareOrderFolder || OrderFolder(expected) == OrderFolder(current)) &&
        Selection(expected).SequenceEqual(Selection(current));

    private static string OrderFolder(WorkflowOrder order) => WorkflowProjectFiles.OrderLocation("", order, "").Folder;

    private static IEnumerable<(Guid Id, string? Native, Guid? Machine, string? Working, AcceptedReport? Report)> Selection(WorkflowOrder order) =>
        from spec in order.ActiveSpecifications.OrderBy(spec => spec.Id)
        let project = order.ActiveProjects.FirstOrDefault(project => project.Id == spec.Id)
        select (spec.Id, project?.NativePath, project?.MachineId, spec.Current.SourcePath, spec.Current.Report);

    public static async Task<Package> BuildAsync(WorkflowOrder order, IReadOnlyList<WorkflowMachine> machines,
        IReadOnlyList<(Guid ProjectId, string Path)> hansMaps, bool zip, Func<CancellationToken, Task> validate, CancellationToken token,
        string? localOrderFolder = null, IReadOnlyDictionary<Guid, IReadOnlySet<string>>? excludedCards = null)
    {
        var folder = localOrderFolder ?? OrderFolder(order);
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new WorkflowValidationException("Рабочая папка заявки недоступна.");
        var destination = Path.Combine(folder, FolderName);
        var state = Path.Combine(folder, ".workflow-letter");
        ShopFileSystem.RequireOrdinaryPath(destination);
        ShopFileSystem.RequireOrdinaryPath(state);

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Marker, ZipName };
        var attachments = new List<Attachment>();
        var selection = Selection(order).ToArray();
        foreach (var spec in selection)
        {
            if (spec.Report is null && spec.Working is null) continue;
            if (spec.Report is not { } report)
                throw new WorkflowValidationException($"Нет сохранённой копии спецификации «{Path.GetFileName(spec.Working) ?? order.Specifications.Single(s => s.Id == spec.Id).Current.DocumentNumber}». Пересчитайте проект.");
            report.Validate();
            if (!WorkflowReportFiles.IsReport(report.FileName))
                throw new WorkflowValidationException($"Неподдерживаемый формат спецификации «{report.FileName}».");
            var name = UniqueName(report.FileName, spec.Native, used);
            attachments.Add(new(new(name, report.Length, report.Sha256), report.ArchivePath, spec.Working, IsReport: true));
        }
        if (attachments.Count == 0) throw new WorkflowValidationException("В заявке нет сохранённых спецификаций.");

        string? warning = null;
        var projectIds = selection.Select(s => s.Id).ToHashSet();
        foreach (var project in order.ActiveProjects.Where(p => projectIds.Contains(p.Id)).OrderBy(p => p.Id))
        {
            var machine = machines.FirstOrDefault(m => m.Id == project.MachineId);
            if (machine is null || project.NativePath is not { } native || !Path.IsPathFullyQualified(native)) continue;
            try
            {
                var rule = WorkflowShopDiscovery.MachineRule(machine);
                if (rule == WorkflowShopDiscovery.Rule.Hans)
                {
                    foreach (var (_, path) in hansMaps.Where(map => map.ProjectId == project.Id))
                    {
                        var (length, hash) = await ShopFileSystem.FingerprintAsync(path, token);
                        attachments.Add(new(new(UniqueName(Path.GetFileName(path), native, used), length, hash), path));
                    }
                }
                else if (rule != WorkflowShopDiscovery.Rule.Unknown)
                    attachments.AddRange(await FindPdfMapsAsync(project, rule, used, excludedCards?.GetValueOrDefault(project.Id), token));
            }
            catch (Exception ex) when (IsFileProblem(ex))
            { warning ??= $"Не удалось прочитать карты проекта «{project.Name}»."; }
        }

        Directory.CreateDirectory(state);
        WorkflowServiceFiles.TryHide(state);
        var staged = Path.Combine(state, Guid.NewGuid().ToString("N"));
        var previous = Path.Combine(state, "previous");
        var gatePath = Path.Combine(state, "publish.lock");
        ShopFileSystem.RequireOrdinaryPath(gatePath);
        using var gate = new FileStream(gatePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var (replaceFolder, existing) = await ReadOwnedAsync(destination, token, allowMissingZip: zip);
        if (!replaceFolder)
        {
            existing = await RestorePreviousAsync(previous, destination, token);
            replaceFolder = existing is not null;
        }
        var files = attachments.Select(a => a.File).ToArray();
        var existingArchive = existing?.Archive;
        var sameFiles = existing?.Files.SequenceEqual(files) == true;
        if (sameFiles && (zip ? existingArchive?.RelativePath == ZipName : existingArchive is null))
        {
            await validate(token);
            return new(zip ? Path.Combine(destination, ZipName) : destination, warning);
        }

        Directory.CreateDirectory(staged);
        try
        {
            ShopTreeFile? archive = null;
            if (zip && sameFiles && existingArchive is not null)
            {
                archive = existingArchive with { RelativePath = ZipName };
                await WorkflowShopTransfer.CopyFileAsync(Path.Combine(destination, existingArchive.RelativePath),
                    Path.Combine(staged, ZipName), archive, token);
            }
            else
            {
                foreach (var attachment in attachments)
                {
                    var target = Path.Combine(staged, attachment.File.RelativePath);
                    try { await CopyAsync(attachment, target, token); }
                    catch (Exception ex) when (!attachment.IsReport && IsFileProblem(ex))
                    {
                        File.Delete(target);
                        warning ??= $"Карта «{Path.GetFileName(attachment.Source)}» недоступна или изменилась.";
                    }
                }
                files = files.Where(file => File.Exists(Path.Combine(staged, file.RelativePath))).ToArray();
                if (zip)
                {
                    var path = Path.Combine(staged, ZipName);
                    await WriteZipAsync(path, staged, files, token);
                    var (length, hash) = await ShopFileSystem.FingerprintAsync(path, token);
                    archive = new(ZipName, length, hash);
                }
            }
            var receipt = Path.Combine(staged, Marker);
            await File.WriteAllTextAsync(receipt, JsonSerializer.Serialize(new Receipt(files, archive)), token);
            WorkflowServiceFiles.TryHide(receipt);

            await validate(token);
            token.ThrowIfCancellationRequested();
            if (replaceFolder)
            {
                // Keep unverified remnants and free the rollback path for this replacement.
                if (Directory.Exists(previous)) Directory.Move(previous, staged + "-previous");
                Directory.Move(destination, previous);
            }
            try
            {
                if (replaceFolder) await ReadOwnedAsync(previous, token, allowMissingZip: zip);
                token.ThrowIfCancellationRequested();
                Directory.Move(staged, destination);
            }
            catch
            {
                if (replaceFolder && !Directory.Exists(destination)) Directory.Move(previous, destination);
                throw;
            }
            if (replaceFolder) TryRemove(previous);
            return new(zip ? Path.Combine(destination, ZipName) : destination, warning);
        }
        finally { TryRemove(staged); }
    }

    private static async Task<List<Attachment>> FindPdfMapsAsync(CuttingProject project, WorkflowShopDiscovery.Rule rule,
        HashSet<string> used, IReadOnlySet<string>? excludedCards, CancellationToken token)
    {
        var folder = Path.GetDirectoryName(project.NativePath!)!;
        ShopFileSystem.RequireOrdinaryPath(folder);
        var paths = ShopFileSystem.CandidateFiles(folder, [".pdf"])
            .Where(path => excludedCards?.Contains(Path.GetFileName(path)) != true).Take(2001).ToArray();
        if (paths.Length > 2000) throw new WorkflowValidationException("Слишком много PDF в папке проекта.");
        var result = new List<Attachment>();
        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                ShopFileSystem.RequireOrdinaryPath(path);
                // Parse and fingerprint the same PDF snapshot. Large unrelated files are skipped before reading.
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                if (stream.Length is <= 0 or > MaximumMapBytes) continue;
                var bytes = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(bytes, token);
                using var pdf = PdfDocument.Open(bytes);
                var document = WorkflowShopDiscovery.ReadMap(pdf, token);
                var name = Path.GetFileName(path);
                if (rule == WorkflowShopDiscovery.Rule.Waterjet)
                {
                    var map = WorkflowWaterjetShopMaps.Analyze(new(name, path, bytes.LongLength, "", ShopFileKind.Map, false, ""), document, token, forShop: false);
                    if (map.Type != WorkflowWaterjetShopMaps.Kind.Postprocessor || map.InvalidFields ||
                        map.Drawings.Any(d => WorkflowShopDiscovery.Key(d) != WorkflowShopDiscovery.Key(project.NativePath!))) continue;
                }
                else if (WorkflowShopDiscovery.BlockReferences(document, project, rule, forShop: false) is null ||
                    !document.Pages.Any(page => page.Words.Any(word => word.Text.TrimEnd(':').Equals("CNC", StringComparison.OrdinalIgnoreCase)))) continue;
                result.Add(new(new(UniqueName(name, project.NativePath, used), bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))), path));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                // Unreadable PDFs cannot be identified as cutting maps.
            }
        }
        return result;
    }

    private static async Task CopyAsync(Attachment attachment, string target, CancellationToken token)
    {
        try { await WorkflowShopTransfer.CopyFileAsync(attachment.Source, target, attachment.File, token); }
        catch (Exception ex) when (attachment.IsReport && IsFileProblem(ex))
        {
            File.Delete(target);
            try
            {
                if (attachment.WorkingReport is { } path && Path.IsPathFullyQualified(path))
                {
                    await WorkflowShopTransfer.CopyFileAsync(path, target, attachment.File, token);
                    return;
                }
            }
            catch (Exception fallback) when (IsFileProblem(fallback)) { }
            throw new WorkflowValidationException($"Не удалось найти версию спецификации «{attachment.File.RelativePath}», по которой выполнен расчёт. Проверьте файл или пересчитайте проект.");
        }
    }

    private static string UniqueName(string name, string? native, HashSet<string> used)
    {
        if (!WorkflowWindowsFolderName.IsValid(name)) throw new WorkflowValidationException("У вложения недопустимое имя файла.");
        if (used.Add(name)) return name;
        var title = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var project = Path.GetFileNameWithoutExtension(native);
        // Keep the extension and the collision suffix even when the source has a long name.
        for (var index = 1; ; index++)
        {
            var label = string.IsNullOrEmpty(project) ? "" : $" — {project[..Math.Min(45, project.Length)]}";
            var suffix = label + (index == 1 && label.Length > 0 ? "" : $" ({index})");
            var candidate = title[..Math.Min(title.Length, 255 - extension.Length - suffix.Length)] + suffix + extension;
            if (used.Add(candidate)) return candidate;
        }
    }

    private static async Task WriteZipAsync(string path, string folder, ShopTreeFile[] files, CancellationToken token)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var source = Path.Combine(folder, file.RelativePath);
            await using (var output = zip.CreateEntry(file.RelativePath, CompressionLevel.Fastest).Open())
            await using (var input = File.OpenRead(source))
                await input.CopyToAsync(output, token);
            File.Delete(source);
        }
    }

    private static async Task<(bool Exists, Receipt? Receipt)> ReadOwnedAsync(string path, CancellationToken token, bool allowMissingZip = false)
    {
        ShopFileSystem.RequireOrdinaryPath(path);
        if (!Directory.Exists(path)) return (false, null);
        var names = Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        if (allowMissingZip && names.Count == 0) return (true, null);
        if (!names.Remove(Marker)) throw CannotReplace();
        var marker = Path.Combine(path, Marker);
        ShopFileSystem.RequireOrdinaryPath(marker);
        var info = new FileInfo(marker);
        if (!info.Exists || info.Length is <= 0 or > 2 * 1024 * 1024) throw CannotReplace();
        Receipt? saved;
        try { saved = JsonSerializer.Deserialize<Receipt>(await File.ReadAllTextAsync(marker, token)); }
        catch (JsonException) { throw CannotReplace(); }
        if (saved?.Files is not { Length: > 0 }) throw CannotReplace();
        if (allowMissingZip && saved.Archive is not null && names.Count == 0) return (true, null);
        var expected = saved.Archive is { } zip ? [zip] : saved.Files;
        if (names.Count != expected.Length) throw CannotReplace();
        foreach (var file in expected)
        {
            if (file is null || !WorkflowWindowsFolderName.IsValid(file.RelativePath) || !names.Remove(file.RelativePath))
                throw CannotReplace();
            var original = Path.Combine(path, file.RelativePath);
            if (!File.Exists(original) || await ShopFileSystem.FingerprintAsync(original, token) != (file.Length, file.Sha256))
                throw CannotReplace();
        }
        return (true, saved);
    }

    private static async Task<Receipt?> RestorePreviousAsync(string previous, string current, CancellationToken token)
    {
        Receipt? saved;
        try { (_, saved) = await ReadOwnedAsync(previous, token); }
        catch (Exception ex) when (IsFileProblem(ex)) { return null; }
        if (saved is not null) Directory.Move(previous, current);
        return saved;
    }

    private static WorkflowValidationException CannotReplace() =>
        new($"Папка «{FolderName}» содержит добавленные или изменённые файлы. Переименуйте папку, чтобы собрать новые вложения.");

    private static bool IsFileProblem(Exception ex) => ex is IOException or UnauthorizedAccessException or WorkflowValidationException;

    private static void TryRemove(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (IsFileProblem(ex)) { }
    }
}
