using System.Security.Cryptography;
using Jornal.Workflow.Core;

namespace Jornal.Workflow.Infrastructure;

public enum ShopFileKind { Program, Map }
public sealed record ShopInputProblem(string Caption, string Action);
public sealed record ShopFile(string Name, string SourcePath, long Length, string Sha256, ShopFileKind Kind, bool Suggested, string Reason)
{
    public bool Ignored { get; init; }
    public bool IsReadable { get; init; } = true;
    public bool ConfirmedProjectLink { get; init; }
    internal string[] RequiredPrograms { get; init; } = [];
}
public sealed record ShopTreeFile(string RelativePath, long Length, string Sha256);
public sealed record ShopTree(ShopTreeFile[] Files, string[] Directories);
public sealed record ShopProjectFiles(CuttingProject Project, string Destination, ShopFile[] Files, ShopTree? Bending, string? Problem)
{
    public string? ReviewReason { get; init; }
    public string[]? CandidateExtensions { get; init; }
    public string[]? NativeNames { get; init; }
    public WorkflowMachine? Machine { get; init; }
    public WordMapMatch? WordMatch { get; init; }
    public ShopTreeFile[]? NativeProof { get; init; }
    public bool NeedsReview => ReviewReason is not null || Files.Any(f => !f.IsReadable || !f.Suggested && !f.Ignored);

    public IEnumerable<ShopInputProblem> InputProblems(string[]? unavailable = null)
    {
        if (InputProblem(ShopFileKind.Program, unavailable) is { } program) yield return program;
        if (InputProblem(ShopFileKind.Map, unavailable) is { } map) yield return map;
    }

    private ShopInputProblem? InputProblem(ShopFileKind kind, string[]? unavailable)
    {
        var files = Files.Where(f => f.Kind == kind && !f.Ignored);
        if (files.Any(f => f.IsReadable && f.Length > 0)) return null;
        var isProgram = kind == ShopFileKind.Program;
        var extension = CandidateExtensions?.ElementAtOrDefault(isProgram ? 0 : 1);
        var what = (isProgram ? "УП" : "карты раскроя") + (extension is null ? "" : " " + extension.ToLowerInvariant());
        if (files.Any(f => !f.IsReadable) || extension is not null && unavailable?.Any(name =>
                Path.GetExtension(name).Equals(extension, StringComparison.OrdinalIgnoreCase)) == true)
            return new("Не удалось прочитать " + what, "Проверьте доступ к файлам и нажмите «Обновить подбор».");
        if (files.Any())
            return new(isProgram ? "УП без содержимого" : "Пустые файлы карт раскроя",
                "Сохраните файлы заново в папках проектов и нажмите «Обновить подбор».");
        return new("Не найдены " + what, "Сохраните " + what + " в папках проектов и нажмите «Обновить подбор».");
    }
}
public enum ShopMapBundle { Separate, Doc, Pdf }
public sealed record ShopTransferSelection(ShopProjectFiles Project, ShopFile[] Files, bool Reviewed, string? DestinationRevision)
{
    public ShopMapBundle MapBundle { get; init; }
    public string? InputKey { get; init; }
    public string? ArchivedFolder { get; init; }

    public static string? RequiredProgramProblem(IEnumerable<ShopFile> selection)
    {
        var files = selection as ShopFile[] ?? selection.ToArray();
        if (!files.Any(f => f.RequiredPrograms.Length > 0)) return null;
        var programs = files.Where(f => f.Kind == ShopFileKind.Program && f.IsReadable && f.Length > 0)
            .ToLookup(f => WorkflowShopDiscovery.Key(f.Name));
        foreach (var map in files)
            foreach (var name in map.RequiredPrograms)
                if (programs[WorkflowShopDiscovery.Key(name)].Count() != 1)
                    return $"Для карты «{map.Name}» выберите УП «{name}». Если файла нет, сохраните его рядом с картой и обновите подбор.";
        return null;
    }
}

// Explicit user operations only. No background scans, source markers or database writes.
internal static class ShopFileSystem
{
    internal static string[] Names(string folder, params string[] extensions) => Directory.EnumerateFiles(folder)
        .Where(p => extensions.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase)).Select(Path.GetFileName).Cast<string>().Order(StringComparer.Ordinal).ToArray();
    internal static bool IsCandidate(string path, string[] extensions) => extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) &&
        !(Path.GetExtension(path).Equals(".doc", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(path).StartsWith("~$", StringComparison.Ordinal));
    internal static IEnumerable<string> SourceFiles(string folder)
    {
        var generated = ManagerMapMarkers(folder);
        var files = Directory.EnumerateFiles(folder);
        return generated is null ? files : files.Where(p => !generated.Contains(Path.GetFileName(p)));
    }
    internal static HashSet<string>? ManagerMapMarkers(string folder)
    {
        var markers = Path.Combine(folder, WorkflowManagerMapBundle.MarkerFolder);
        if (!Directory.Exists(markers)) return null;
        RequireOrdinaryPath(markers);
        return Directory.EnumerateFiles(markers).Select(Path.GetFileName).Cast<string>().ToHashSet(PathComparer);
    }
    internal static IEnumerable<string> CandidateFiles(string folder, string[] extensions) =>
        SourceFiles(folder).Where(p => IsCandidate(p, extensions));
    internal static string[] CandidateNames(string folder, string[] extensions, bool hans = false)
    {
        var candidates = CandidateFiles(folder, extensions).ToArray();
        if (hans) candidates = WorkflowHansShopMaps.WithoutPairedGnf(candidates);
        return candidates.Select(Path.GetFileName).Cast<string>().Order(StringComparer.Ordinal).ToArray();
    }
    internal static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    internal static bool Under(string path, string root) => PathComparer.Equals(Path.GetFullPath(path), Path.GetFullPath(root)) ||
        Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static void RequireOrdinaryPath(string path)
    {
        for (var part = Path.GetFullPath(path); !string.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
        {
            // GetAttributes also sees dangling links; Exists alone would hide them.
            try
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    throw new WorkflowValidationException($"Ссылки и перенаправленные папки пока не поддерживаются: {part}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal static async Task<(long Length, string Hash)> FingerprintAsync(string path, CancellationToken token, List<FileStream>? held = null)
    {
        RequireOrdinaryPath(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, held is null ? 65536 : 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        held?.Add(stream);
        try
        {
            var length = stream.Length;
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
            if (stream.Length != length) throw new WorkflowValidationException($"Файл изменился во время чтения: {Path.GetFileName(path)}. Повторите подбор.");
            return (length, hash);
        }
        finally { if (held is null) await stream.DisposeAsync(); }
    }

    internal static async Task<ShopTree> TreeAsync(string root, CancellationToken token, string? ignoreName = null,
        Action<string>? onFile = null, Func<string, bool>? includeEntry = null, List<FileStream>? held = null)
    {
        var files = new List<ShopTreeFile>(); var directories = new List<string>();
        foreach (var (path, relative, directory) in TreeEntries(root, token, ignoreName, includeEntry))
        {
            if (directory) { directories.Add(relative); continue; }
            onFile?.Invoke(relative);
            try { var f = await FingerprintAsync(path, token, held); files.Add(new(relative, f.Length, f.Hash)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new WorkflowValidationException($"Файл «{relative}» в папке «{Path.GetFileName(root)}» недоступен. Закройте его или проверьте доступ."); }
        }
        if (files.Select(f => f.RelativePath).Concat(directories).Distinct(PathComparer).Count() != files.Count + directories.Count)
            throw new WorkflowValidationException("В папке совпадают имена без учёта регистра. Проверьте комплект перед переносом на Windows.");
        return new(files.ToArray(), directories.ToArray());
    }

    internal static IEnumerable<(string Path, string Relative, bool Directory)> TreeEntries(string root, CancellationToken token,
        string? ignoreName, Func<string, bool>? includeEntry = null)
    {
        RequireOrdinaryPath(root);
        if (!Directory.Exists(root)) throw new WorkflowValidationException($"Папка недоступна: {root}");
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder).Order(StringComparer.Ordinal))
            {
                if (includeEntry is not null && !includeEntry(Path.GetFileName(path))) continue;
                token.ThrowIfCancellationRequested(); RequireOrdinaryPath(path);
                var relative = Path.GetRelativePath(root, path);
                if (relative == ignoreName) continue;
                var directory = (File.GetAttributes(path) & FileAttributes.Directory) != 0;
                if (directory) pending.Push(path);
                yield return (path, relative, directory);
            }
        }
    }

    internal static bool SameTree(ShopTree a, ShopTree b) =>
        a.Files.OrderBy(f => f.RelativePath, StringComparer.Ordinal).SequenceEqual(b.Files.OrderBy(f => f.RelativePath, StringComparer.Ordinal)) &&
        a.Directories.Order(StringComparer.Ordinal).SequenceEqual(b.Directories.Order(StringComparer.Ordinal));
}
