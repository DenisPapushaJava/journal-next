using Jornal.Workflow.Core;

namespace Jornal.Workflow.Infrastructure;

public sealed record WorkflowMdbQueryPlan(string SelectIds, string Count, (WorkflowMdbColumn Column, object? Value)[] Parameters,
    (WorkflowMdbColumn Column, object? Value)[] CountParameters);

public static class WorkflowMdbQueries
{
    public static WorkflowMdbQueryPlan Build(WorkflowReadQuery query, bool trash = false, int schemaVersion = WorkflowMdbSchema.Version)
    {
        if (query.Limit is < 1 or > 200 || query.Search.Length > 512) throw new WorkflowValidationException("Проверьте размер страницы или длину поиска.");
        var terms = new WorkflowSearchQuery(query.Search); var words = query.Search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); if (words.Length > 8) throw new WorkflowValidationException("Для поиска в MDB используйте до 8 слов.");
        var where = new List<string> { trash ? "o.[deleted_at] IS NOT NULL" : "o.[deleted_at] IS NULL" };
        var values = new List<(WorkflowMdbColumn, object?)>();
        void Param(WorkflowMdbType type, object? value) => values.Add((new("p", null, type, false), value));
        if (query.From is { } from) { where.Add("o.[created_at]>=?"); Param(WorkflowMdbType.Utc, from.UtcDateTime); }
        if (query.Until is { } until) { where.Add("o.[created_at]<?"); Param(WorkflowMdbType.Utc, until.UtcDateTime); }
        var filter = query.Filter ?? WorkflowOrderFilter.All;
        if (!Enum.IsDefined(filter.Work)) throw new WorkflowValidationException("Неизвестный фильтр состояния заявки.");
        if (!trash)
        {
            if (filter.TechnologistId is { } owner)
            { where.Add("o.[technologist_id]=?"); Param(WorkflowMdbType.Guid, owner); }
            if (filter.Work != WorkflowWorkFilter.All)
                where.Add((filter.Work == WorkflowWorkFilter.NotSent ? "NOT " : "") +
                    "EXISTS (SELECT * FROM [order_shop_handoffs] h WHERE h.[id]=o.[id])");
            if (filter.WithBending) where.Add(HasOperation("has_bending", schemaVersion));
            if (filter.WithChamfer) where.Add(HasOperation("has_chamfer", schemaVersion));
        }
        if (terms.OrderReference is { } exact)
        { where.Add("o.[reference_number]=?"); Param(WorkflowMdbType.Text, exact); }
        else
        {
            foreach (var term in words)
            {
                var parts = new List<string>();
                var upperTerm = term.ToUpperInvariant();
                string Contains(string field, string? value = null)
                {
                    Param(WorkflowMdbType.Memo, value ?? upperTerm);
                    return $"InStr(1,UCase({field}),?,0)>0";
                }
                string ContainsThickness(string field)
                {
                    // Str uses a period in Jet. Ensure a leading zero for submillimeter thicknesses.
                    var number = $"LTrim(Str({field}))";
                    var thickness = $"(IIf(Left({number},1)='.', '0' & {number}, {number}) & ' мм')";
                    return Contains(thickness, upperTerm.Replace(',', '.'));
                }
                foreach (var field in new[] { "o.[reference_number]", "o.[blcb]" }) parts.Add(Contains(field));
                parts.Add(Contains("('Заявка ' & o.[reference_number])"));
                var time = "Mid(o.[reference_number],12,2) & ':' & Mid(o.[reference_number],14,2) & ':' & Mid(o.[reference_number],16)";
                foreach (var separator in new[] { " ", "-" })
                    parts.Add(Contains("(Left(o.[reference_number],10) & '" + separator + "' & " + time + ")"));
                parts.Add(Contains("(Mid(o.[reference_number],9,2) & '.' & Mid(o.[reference_number],6,2) & '.' & Left(o.[reference_number],4))"));
                parts.Add("(o.[blcb] IS NOT NULL AND " + Contains("('БЛЦБ ' & o.[blcb])") + ")");
                parts.Add("EXISTS (SELECT * FROM [customers] c WHERE c.[id]=o.[customer_id] AND " + Contains("c.[display_name]") + ")");
                foreach (var field in new[] { "manager_id", "technologist_id", "created_by" })
                    parts.Add($"EXISTS (SELECT * FROM [employees] e WHERE e.[id]=o.[{field}] AND " + Contains("e.[display_name]") + ")");
                parts.Add("EXISTS (SELECT * FROM [cutting_projects] p WHERE p.[order_id]=o.[id] AND p.[deleted_at] IS NULL AND (" +
                    Contains("p.[project_name]") + " OR " + ContainsThickness("p.[thickness_mm]") + " OR EXISTS (SELECT * FROM [machines] m WHERE m.[id]=p.[machine_id] AND " + Contains("m.[display_name]") + ")))");
                var specFields = new[] { "document_number", "material", "material_group", "blank_size", "machine_name" }.Select(f => Contains($"s.[{f}]")).ToList();
                Param(WorkflowMdbType.Memo, term);
                specFields.Add("InStr(1,s.[comment],?,1)>0");
                specFields.Add(ContainsThickness("s.[thickness_mm]"));
                specFields.Add(Contains("Format(s.[document_date],'dd.mm.yyyy')"));
                specFields.Add("EXISTS (SELECT * FROM [accepted_reports] r WHERE r.[specification_id]=s.[id] AND " + Contains("r.[file_name]") + ")");
                specFields.Add("EXISTS (SELECT * FROM [machines] m WHERE m.[id]=s.[machine_id] AND " + Contains("m.[display_name]") + ")");
                parts.Add("EXISTS (SELECT * FROM [specifications] s WHERE s.[order_id]=o.[id] AND EXISTS (SELECT * FROM [cutting_projects] sp WHERE sp.[id]=s.[id] AND sp.[deleted_at] IS NULL) AND (" + string.Join(" OR ", specFields) + "))");
                where.Add("(" + string.Join(" OR ", parts) + ")");
            }
        }
        var baseWhere = string.Join(" AND ", where); var countValues = values.ToArray();
        if (query.BeforeUpdated is { } before && query.BeforeNumber is { } numberCursor)
        {
            where.Add("(o.[updated_at]<? OR (o.[updated_at]=? AND o.[order_number]<?))");
            Param(WorkflowMdbType.Utc, before.UtcDateTime); Param(WorkflowMdbType.Utc, before.UtcDateTime); Param(WorkflowMdbType.Int64, (decimal)numberCursor);
        }
        return new($"SELECT TOP {query.Limit + 1} o.[id] FROM [orders] o WHERE " + string.Join(" AND ", where) + " ORDER BY o.[updated_at] DESC,o.[order_number] DESC",
            "SELECT COUNT(*) FROM [orders] o WHERE " + baseWhere, values.ToArray(), countValues);
    }

    // Same active-specification rule as WorkflowOrder.ActiveSpecifications. EXISTS avoids duplicate orders.
    private static string HasOperation(string column, int schemaVersion)
    {
        const string legacy = "EXISTS (SELECT * FROM [order_item_selections] sel WHERE sel.[order_id]=o.[id] AND sel.[project_id]=fs.[id] AND " +
            "EXISTS (SELECT * FROM [order_items] fi WHERE fi.[id]=sel.[id] AND fi.[is_included]<>0))";
        var included = schemaVersion >= WorkflowMdbSchema.ProjectInclusionVersion
            ? $"(fp.[project_inclusion]={(int)ProjectInclusion.Included} OR ((fp.[project_inclusion] IS NULL OR fp.[project_inclusion]=0) AND {legacy}))"
            : legacy;
        return $"EXISTS (SELECT * FROM [specifications] fs WHERE fs.[order_id]=o.[id] AND fs.[{column}]<>0 AND (" +
            "NOT EXISTS (SELECT * FROM [cutting_projects] fp WHERE fp.[id]=fs.[id]) OR " +
            $"EXISTS (SELECT * FROM [cutting_projects] fp WHERE fp.[id]=fs.[id] AND fp.[deleted_at] IS NULL AND {included})))";
    }
}
