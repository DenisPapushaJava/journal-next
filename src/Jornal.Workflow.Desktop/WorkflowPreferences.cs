using System.Text.Json;
using Jornal.Core.Results;
using Jornal.Workflow.Core;

namespace Jornal.Workflow.Desktop;

public sealed record WorkflowProfileDraft(Guid EmployeeId, string Name, uint ColorArgb = 0xFF628DB2);
public sealed record WorkflowPreferences(bool DarkTheme = false)
{
    public bool AutomaticJournalRefresh { get; init; } = true;
    public Guid? EmployeeId { get; init; }
    public WorkflowEntrySuggestions? EntrySuggestions { get; init; }
    public string? CommentTemplates { get; init; }
    public WorkflowResultPricing? ResultPricing { get; init; }
    public ResultTextStyle? ResultFormatting { get; init; }
    public string? ShopRoot { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ShopPublicationId { get; init; }
    public bool CombineHansMaps { get; init; } = true;
    public bool HansMapsAsPdf { get; init; }
    public bool ManagerMapsAsPdf { get; init; }
    public bool ZipLetterAttachments { get; init; }
    public uint ShopHandoffColorArgb { get; init; } = 0xFF80FFFF;
    public string? DatabasePath { get; init; }
    public Guid? DatabaseId { get; init; }
    public WorkflowOfficeStorageSettings? OfficeStorage { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorkflowOfficeSetupDraft? OfficeSetup { get; init; }
    public bool UseOfficeStorage { get; init; }
    public string? OfficeCopiesRoot { get; init; }
    public string? CalculationExchangeRoot { get; init; }
    public Dictionary<string, Guid?>? DatabaseEmployees { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public WorkflowOfficeStorageSettings? ActiveOfficeStorage => UseOfficeStorage ? OfficeStorage : null;
    [System.Text.Json.Serialization.JsonIgnore] public string SourceKey => (ActiveOfficeStorage?.DatabaseId ?? DatabaseId)?.ToString("N") ?? "local";
    public void Validate()
    {
        if (ShopHandoffColorArgb >> 24 != 255) throw new InvalidDataException("Цвет отметки передачи в цех должен быть непрозрачным.");
        if (EmployeeId == Guid.Empty) throw new InvalidDataException("Проверьте локальный выбор технолога.");
        if (DatabaseId == Guid.Empty || DatabasePath is not null &&
            (!Path.IsPathFullyQualified(DatabasePath) || !Path.GetExtension(DatabasePath).Equals(".mdb", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Проверьте локальное подключение MDB.");
        if (DatabaseEmployees is { } people && (people.Count > 64 || people.Any(p => p.Value == Guid.Empty ||
            p.Key != "local" && !Guid.TryParseExact(p.Key, "N", out _))))
            throw new InvalidDataException("Проверьте локальные профили баз.");
        if (UseOfficeStorage && OfficeStorage is null || OfficeStorage is { } remote &&
            (remote.DatabaseId == Guid.Empty || remote.CredentialId == Guid.Empty || !Uri.TryCreate(remote.Address, UriKind.Absolute, out _)))
            throw new InvalidDataException("Проверьте настройки удалённого хранилища.");
        if (OfficeCopiesRoot is { } copiesRoot && (!Path.IsPathFullyQualified(copiesRoot) || copiesRoot.Any(char.IsControl)))
            throw new InvalidDataException("Проверьте папку для локальных копий проектов.");
        if (CalculationExchangeRoot is { } exchangeRoot && (!Path.IsPathFullyQualified(exchangeRoot) || exchangeRoot.Any(char.IsControl)))
            throw new InvalidDataException("Проверьте папку обмена расчётами.");
        try { EntrySuggestions?.Normalize(); }
        catch (ArgumentException ex) { throw new InvalidDataException("Проверьте локальные списки ввода: " + ex.Message, ex); }
    }
}
public sealed class WorkflowPreferencesStore(string path)
{
    public const int MaximumBytes = 128 * 1024;
    public string DirectoryPath => Path.GetDirectoryName(Path.GetFullPath(path))!;
    public string ProfileCachePath => Path.Combine(DirectoryPath, Path.GetFileNameWithoutExtension(path) + ".profile-cache.json");
    public WorkflowPreferences Load()
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaximumBytes) throw new InvalidDataException("Настройки нового Journal слишком велики.");
            var value = JsonSerializer.Deserialize<WorkflowPreferences>(stream) ?? new(); value.Validate();
            return value with { EntrySuggestions = value.EntrySuggestions?.Normalize(), ResultPricing = value.ResultPricing?.Normalize(), ResultFormatting = value.ResultFormatting?.Normalize() };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(); }
    }
    public void Save(WorkflowPreferences preferences)
    { Update(_ => preferences); }

    public WorkflowPreferences Update(Func<WorkflowPreferences, WorkflowPreferences> change)
    {
        Directory.CreateDirectory(DirectoryPath);
        using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = Load(); var next = change(current); next.Validate();
        if (ReferenceEquals(current, next)) return current;
        next = next with { EntrySuggestions = next.EntrySuggestions?.Normalize(), ResultPricing = next.ResultPricing?.Normalize(), ResultFormatting = next.ResultFormatting?.Normalize() }; SaveCore(next); return next;
    }

    private void SaveCore(WorkflowPreferences preferences)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, preferences);
                if (stream.Length > MaximumBytes) throw new InvalidDataException("Настройки нового Journal слишком велики. Прежний файл сохранён.");
                stream.Flush(true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

public sealed record WorkflowRestartResult(Guid OrderId, long Version, string Text, bool Expanded, bool Stale)
{
    public bool WasGenerated { get; init; }
}
public sealed record WorkflowRestartDraft(int Schema, Guid? OrderId, string ResultText)
{
    public WorkflowRestartResult[]? Results { get; init; }
    public Guid? DatabaseId { get; init; }
}
public sealed class WorkflowRestartStore(string path)
{
    public void Save(WorkflowRestartDraft draft)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, draft);
                if (stream.Length > 2 * 1024 * 1024) throw new IOException("Результат слишком велик для сохранения перед обновлением.");
                stream.Flush(true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public WorkflowRestartDraft? Take(Guid? databaseId = null, bool remove = true, WorkflowRestartDraft? expected = null)
    {
        try
        {
            using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            WorkflowRestartDraft draft;
            using (var stream = File.OpenRead(path))
            {
                if (stream.Length > 2 * 1024 * 1024) throw new InvalidDataException("Слишком большой черновик обновления.");
                draft = JsonSerializer.Deserialize<WorkflowRestartDraft>(stream) ?? throw new InvalidDataException("Черновик обновления пуст.");
                if (draft.Schema != 1 || draft.ResultText is null) throw new InvalidDataException("Неизвестный черновик обновления.");
                if (draft.Results is { } results && (results.Length > 500 || results.Any(r => r is null || r.OrderId == Guid.Empty ||
                    r.Version < 0 || r.Text is null) || results.Select(r => r.OrderId).Distinct().Count() != results.Length))
                    throw new InvalidDataException("Повреждены результаты карточек перед обновлением.");
            }
            if (draft.DatabaseId != databaseId) return null;
            if (expected is not null && JsonSerializer.Serialize(expected) != JsonSerializer.Serialize(draft)) return null;
            if (remove) File.Delete(path);
            return draft;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }
}
