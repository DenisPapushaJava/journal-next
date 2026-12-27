using System.Text.Json.Serialization;
using Jornal.Workflow.Core;

namespace Jornal.Workflow.Infrastructure;

public enum WorkflowAccessOperation { Create, Inspect, Read, ReadOrders, ReadTrash, Apply, Purge, ReadRevision, RecordShopHandoff, ClearShopHandoff, RecordProjectHandoffs, ReadOfficeOrders, ReadOfficeRevision, ReadOfficeProjects, ReadOfficeTechnologists, PublishCalculationFile }
public sealed record WorkflowOfficeOrder(Guid Id, string Number, string? Customer, long Version, DateTimeOffset UpdatedAt);
public sealed record WorkflowOfficeProject(Guid Id, string Name, string NativePath);
public sealed record WorkflowOfficeReportInput(string FileName, string Sha256, ReportValues Baseline);
public sealed record WorkflowOfficeReportVersion(Guid ProjectId, string Sha256);
public sealed record WorkflowOfficeCalculationPreparation(long OrderVersion, Guid ActorId, WorkflowOfficeReportInput? Report, bool EnsureBending,
    bool BeforeFirstCalculation = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsPlannedBending { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsPlannedChamfer { get; init; }
}
public sealed record WorkflowOfficePreparedCalculation(string? SourcePath, AcceptedReport? Report);
public sealed record WorkflowCalculationFilePublication(Guid OrderId, long OrderVersion, string ProjectRoot,
    string Path, Guid StagedId, string Sha256, string? PreviousHash);
public sealed record WorkflowOfficeProjectPreparation(Guid ProjectId, long OrderVersion, Guid ActorId, Guid MachineId, decimal ThicknessMm, Guid? ItemId,
    bool HasPlannedBending = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasPlannedChamfer { get; init; }
}
public sealed record WorkflowOfficeTechnologist(Guid Id, string Name);
public sealed record WorkflowOfficeTechnologists(Guid DatabaseId, WorkflowOfficeTechnologist[] Technologists);
public sealed record WorkflowOfficeSession(Guid DatabaseId, WorkflowOfficeTechnologist Technologist, bool CanWrite, string? Token = null,
    string? ReadOnlyReason = null);
public sealed record WorkflowShopHandoffClearRequest(Guid OrderId, long ExpectedOrderVersion, Guid ActorId, WorkflowHandoffClearExpected Expected);
public sealed record WorkflowProjectHandoffRequest(Guid OrderId, long ExpectedOrderVersion, Guid[] ProjectIds, Guid ActorId, DateTimeOffset At);
public sealed record WorkflowShopHandoffRequest(Guid OrderId, long ExpectedOrderVersion, Guid ActorId, DateTimeOffset At);
public sealed record WorkflowCatalog(Employee[] Employees, Customer[] Customers, WorkflowMachine[] Machines,
    CuttingRate[] Rates, WorkflowPriceSource? PriceSource, string? ProjectRoot)
{
    public static WorkflowCatalog From(WorkflowWorkspace w) => new(w.Employees, w.Customers, w.Machines, w.Rates, w.PriceSource, w.ProjectRoot);
    public WorkflowWorkspace WithOrders(long version, WorkflowOrder[] orders) => new(WorkflowWorkspace.CurrentSchema, version, Employees, Customers, Rates, orders)
    { Machines = Machines, PriceSource = PriceSource, ProjectRoot = ProjectRoot };
}
public sealed record WorkflowOrderReplacement(Guid Id, long? ExpectedVersion, WorkflowOrder? Value, bool AllowTrashed = false);
public sealed record WorkflowAccessPatch(long? ExpectedVersion, long ExpectedCatalogVersion,
    WorkflowCatalog? Catalog, WorkflowOrderReplacement[] Orders)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkflowOfficeReportVersion[]? OfficeReportVersions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsPlannedBending { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsPlannedChamfer { get; init; }

    internal WorkflowOrder PreservePlannedOperations(WorkflowOrder current, WorkflowOrder replacement)
    {
        var bending = SupportsPlannedBending ? [] : current.Projects.Where(p => p.HasPlannedBending).Select(p => p.Id).ToHashSet();
        var chamfer = SupportsPlannedChamfer ? [] : current.Projects.Where(p => p.HasPlannedChamfer).Select(p => p.Id).ToHashSet();
        if (bending.Count + chamfer.Count == 0) return replacement;
        if (replacement.Specifications.Any(s => bending.Contains(s.Id)))
            throw new WorkflowValidationException(WorkflowProjects.PlannedBendingRequiresUpdatedClient);
        if (replacement.Specifications.Any(s => chamfer.Contains(s.Id)))
            throw new WorkflowValidationException(WorkflowProjects.PlannedChamferRequiresUpdatedClient);
        return replacement with
        {
            Projects = replacement.Projects.Select(p => p with
            {
                HasPlannedBending = p.HasPlannedBending || bending.Contains(p.Id),
                HasPlannedChamfer = p.HasPlannedChamfer || chamfer.Contains(p.Id)
            }).ToArray()
        };
    }
}
public sealed record WorkflowAccessRequest(int Protocol, WorkflowAccessOperation Operation, string Path,
    Guid? DatabaseId = null, WorkflowReadQuery? Query = null, Guid[]? OrderIds = null, WorkflowAccessPatch? Patch = null, long? KnownCatalogVersion = null,
    WorkflowTrashTarget[]? TrashTargets = null, Guid? ActorId = null, WorkflowShopHandoffRequest? ShopHandoff = null, WorkflowShopHandoffClearRequest? ClearShopHandoff = null, WorkflowProjectHandoffRequest? ProjectHandoffs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool OfficeSchema6 = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SupportsProjectInclusion = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkflowCalculationFilePublication? CalculationFile { get; init; }
}
public sealed record WorkflowAccessResponse(int Protocol, Guid DatabaseId = default, long CatalogVersion = 0, long Revision = 0,
    WorkflowCatalog? Catalog = null, WorkflowOrder[]? Orders = null, int TotalCount = 0, int TrashCount = 0, bool HasMore = false,
    string? Error = null, bool Conflict = false, bool OutcomeUnknown = false, Guid[]? PageIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkflowOfficeOrder[]? OfficeOrders = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? OfficeSchemaVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkflowOfficeProject[]? OfficeProjects = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkflowOfficeTechnologist[]? OfficeTechnologists = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? OfficeSchemaIsCurrent = null);

public interface IWorkflowAccessTransport
{
    Task<WorkflowAccessResponse> SendAsync(WorkflowAccessRequest request, CancellationToken token = default);
}
public sealed class WorkflowOutcomeUnknownException(Exception? inner = null) : IOException(
    "Не удалось подтвердить запись в MDB. Обновите журнал и проверьте результат; автоматически повторять запись нельзя.", inner);
