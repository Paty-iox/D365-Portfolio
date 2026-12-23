using System.Text.RegularExpressions;
using ContosoErpODataApi.Functions;
using ContosoErpODataApi.Services;
using Microsoft.Data.SqlClient;
using Microsoft.OData.Edm;

namespace ContosoErpODataApi.Filters;

/// <summary>Writes the condition as a WHERE clause for ERP_VendorMaster, which has the columns of $metadata. Every value becomes a parameter.</summary>
internal sealed class SqlFilterTranslator : FilterTranslator<string>
{
    private readonly List<SqlParameter> _parameters = [];

    private SqlFilterTranslator(IEdmModel model) : base(model, "VendorMaster") { }

    public static ParsedFilter Parse(string filter, IEdmModel model)
    {
        var translator = new SqlFilterTranslator(model);
        return new ParsedFilter { WhereClause = translator.Translate(filter), Parameters = translator._parameters };
    }

    // SQL binds AND before OR as well, so brackets around the sides of AND are enough
    protected override string And(string left, string right) => $"({left}) AND ({right})";

    protected override string Or(string left, string right) => $"{left} OR {right}";

    protected override string IsNull(string column) => $"{column} IS NULL";

    protected override string In(string column, IReadOnlyList<object> values, bool not)
    {
        // The table has the ids as numbers. No row has an id in another form.
        var stored = values.Select(value => value is Guid id ? ODataFunctions.GuidToInt(id) : value).OfType<object>().ToList();
        if (stored.Count == 0)
        {
            return not ? $"{column} IS NOT NULL" : "1 = 0";
        }
        return $"{column} {(not ? "NOT IN" : "IN")} ({string.Join(", ", stored.Select(Parameter))})";
    }

    protected override string Compare(string column, bool greater, bool orEqual, object value) =>
        $"{column} {(greater ? ">" : "<")}{(orEqual ? "=" : "")} {Parameter(value)}";

    protected override string Match(string column, string function, string text, bool not)
    {
        var literal = Regex.Replace(text, @"[\\%_[]", @"\$0");
        var pattern = function switch
        {
            "startswith" => $"{literal}%",
            "endswith" => $"%{literal}",
            _ => $"%{literal}%"
        };
        return $@"{column} {(not ? "NOT LIKE" : "LIKE")} {Parameter(pattern)} ESCAPE '\'";
    }

    private string Parameter(object value)
    {
        var parameter = new SqlParameter($"@p{_parameters.Count}", value);
        _parameters.Add(parameter);
        return parameter.ParameterName;
    }
}
