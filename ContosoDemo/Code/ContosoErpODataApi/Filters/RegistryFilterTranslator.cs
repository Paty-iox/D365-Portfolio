using ContosoErpODataApi.Functions;
using ContosoErpODataApi.Models;
using Microsoft.OData.Edm;
using Condition = System.Func<ContosoErpODataApi.Models.ComplianceRegistry, bool>;

namespace ContosoErpODataApi.Filters;

/// <summary>Builds the condition as a function that checks one row of the compliance registry. Like the ERP database, it ignores capitals.</summary>
internal sealed class RegistryFilterTranslator(IEdmModel model) : FilterTranslator<Condition>(model, "ComplianceRegistry")
{
    protected override Condition And(Condition left, Condition right) => row => left(row) && right(row);

    protected override Condition Or(Condition left, Condition right) => row => left(row) || right(row);

    protected override Condition IsNull(string column) => row => Read(row, column) is null;

    protected override Condition In(string column, IReadOnlyList<object> values, bool not) =>
        row => Read(row, column) is { } found && values.Any(value => Difference(found, value) == 0) != not;

    protected override Condition Compare(string column, bool greater, bool orEqual, object value) =>
        row => Read(row, column) is { } found && Difference(found, value) switch
        {
            0 => orEqual,
            var difference => difference > 0 == greater
        };

    protected override Condition Match(string column, string function, string text, bool not) =>
        row => Read(row, column) is string found && function switch
        {
            "startswith" => found.StartsWith(text, StringComparison.OrdinalIgnoreCase),
            "endswith" => found.EndsWith(text, StringComparison.OrdinalIgnoreCase),
            _ => found.Contains(text, StringComparison.OrdinalIgnoreCase)
        } != not;

    private static object? Read(ComplianceRegistry row, string column) => column switch
    {
        "registry_id" => ODataFunctions.IntToGuid(row.registry_id),
        "vendor_number" => row.vendor_number,
        "sam_status" => row.sam_status,
        "sam_expiry" => row.sam_expiry,
        "osha_violation_count" => row.osha_violation_count,
        "osha_last_inspection" => row.osha_last_inspection,
        "debarred" => row.debarred,
        _ => throw new ArgumentException($"Unknown column {column}", nameof(column))
    };

    private static int Difference(object found, object value) => found switch
    {
        string text => string.Compare(text, (string)value, StringComparison.OrdinalIgnoreCase),
        int number => Convert.ToDouble(number).CompareTo(Convert.ToDouble(value)),
        _ => ((IComparable)found).CompareTo(value)
    };
}
