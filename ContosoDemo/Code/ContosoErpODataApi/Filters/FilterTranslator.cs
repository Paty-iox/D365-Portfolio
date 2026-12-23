using Microsoft.OData;
using Microsoft.OData.Edm;
using Microsoft.OData.UriParser;

namespace ContosoErpODataApi.Filters;

/// <summary>
/// Turns $filter into a condition for one table. The OData library reads the text and checks columns and types against $metadata,
/// this class decides what the service supports. A filter that either of them refuses ends in an ODataException.
/// </summary>
internal abstract class FilterTranslator<TCondition>(IEdmModel model, string table)
{
    private const string Supported = "Supported are and, or, not, brackets, eq, ne, gt, ge, lt, le, in, contains, startswith and endswith, " +
        "with a column on the left and a value on the right. Ids and null only work with eq, ne and in.";

    protected abstract TCondition And(TCondition left, TCondition right);
    protected abstract TCondition Or(TCondition left, TCondition right);
    protected abstract TCondition IsNull(string column);

    // These three never match a row without a value in the column
    protected abstract TCondition In(string column, IReadOnlyList<object> values, bool not);
    protected abstract TCondition Compare(string column, bool greater, bool orEqual, object value);
    protected abstract TCondition Match(string column, string function, string text, bool not);

    public TCondition Translate(string filter) => Translate(ParseFilter(filter).Expression, not: false);

    private FilterClause ParseFilter(string filter)
    {
        var entitySet = model.FindDeclaredEntitySet(table);
        var parser = new ODataQueryOptionParser(model, entitySet.EntityType, entitySet, new Dictionary<string, string> { ["$filter"] = filter })
        {
            Resolver = new ODataUriResolver { EnableCaseInsensitive = true }
        };
        try
        {
            return parser.ParseFilter() ?? throw new ODataException("The filter is empty.");
        }
        catch (Exception ex) when (ex is not ODataException)
        {
            // The library throws other exceptions too, for example for "cast(1)" or a number that is too large
            throw new ODataException($"The filter cannot be read. {ex.Message}");
        }
    }

    /// <summary>
    /// Takes "not" down to each comparison. To OData, comparing an empty column is false, so "not" makes it true.
    /// SQL would leave the row out both times.
    /// </summary>
    private TCondition Translate(QueryNode node, bool not)
    {
        switch (node)
        {
            case ConvertNode convert:
                return Translate(convert.Source, not);

            case UnaryOperatorNode { OperatorKind: UnaryOperatorKind.Not } negation:
                return Translate(negation.Operand, !not);

            case BinaryOperatorNode { OperatorKind: BinaryOperatorKind.And or BinaryOperatorKind.Or } pair:
                // "not (a and b)" is "not a or not b"
                var left = Translate(pair.Left, not);
                var right = Translate(pair.Right, not);
                return pair.OperatorKind == BinaryOperatorKind.And != not ? And(left, right) : Or(left, right);

            case BinaryOperatorNode { OperatorKind: BinaryOperatorKind.Equal } equal:
                return OneOf(equal.Left, [equal.Right], not);

            case BinaryOperatorNode { OperatorKind: BinaryOperatorKind.NotEqual } different:
                return OneOf(different.Left, [different.Right], !not);

            case InNode { Right: CollectionConstantNode list } listed:
                return OneOf(listed.Left, list.Items, not);

            case BinaryOperatorNode comparison:
                return GreaterOrLess(comparison, not);

            case SingleValueFunctionCallNode { Name: "contains" or "startswith" or "endswith" } function:
                // For an empty column these give neither true nor false, so "not" does not add the row
                var arguments = function.Parameters.ToList();
                return Match(Column(arguments[0]), function.Name, Value(arguments[1]) as string ?? throw NotSupported(), not);

            default:
                throw NotSupported();
        }
    }

    private TCondition OneOf(QueryNode left, IEnumerable<QueryNode> items, bool not)
    {
        var column = Column(left);
        var values = items.Select(Value).ToList();
        var condition = In(column, values.OfType<object>().ToList(), not);
        return values.Contains(null) == not ? condition : Or(condition, IsNull(column));
    }

    private TCondition GreaterOrLess(BinaryOperatorNode node, bool not)
    {
        var (greater, orEqual) = node.OperatorKind switch
        {
            BinaryOperatorKind.GreaterThan => (true, false),
            BinaryOperatorKind.GreaterThanOrEqual => (true, true),
            BinaryOperatorKind.LessThan => (false, false),
            BinaryOperatorKind.LessThanOrEqual => (false, true),
            _ => throw NotSupported()
        };
        var column = Column(node.Left);
        var value = Value(node.Right);
        if (value is null or Guid) throw NotSupported();

        // The opposite of "greater" is "less or equal"
        return not
            ? Or(Compare(column, !greater, !orEqual, value), IsNull(column))
            : Compare(column, greater, orEqual, value);
    }

    private static string Column(QueryNode node) => node switch
    {
        ConvertNode convert => Column(convert.Source),
        SingleValuePropertyAccessNode access => access.Property.Name,
        _ => throw NotSupported()
    };

    private static object? Value(QueryNode node) => node switch
    {
        ConvertNode convert => Value(convert.Source),
        ConstantNode { Value: null or string or bool or int or long or decimal or Guid or DateTimeOffset } constant => constant.Value,
        ConstantNode { Value: float or double } number when double.IsFinite(Convert.ToDouble(number.Value)) => number.Value,
        ConstantNode { Value: DateOnly day } => new DateTimeOffset(day, TimeOnly.MinValue, TimeSpan.Zero),
        _ => throw NotSupported()
    };

    private static ODataException NotSupported() => new(Supported);
}
