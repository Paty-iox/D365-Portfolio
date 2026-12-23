using System.Net;
using System.Text.RegularExpressions;
using ContosoErpODataApi.Models;
using Xunit;

namespace ContosoErpODataApi.Tests;

/// <summary>
/// The rules of $filter. They are the same for both tables, so each test here runs for the vendors and for the registry.
/// "id", "status", "count" and "date" stand for columns that have a different name in each table.
/// </summary>
public abstract class FilterTests
{
    private protected FakeHost Host { get; } = new();
    protected abstract string Table { get; }
    protected abstract Dictionary<string, string> ColumnNames { get; }
    protected abstract void AddRow(int id, string number, string? status = null, int? count = null, DateTimeOffset? date = null);

    protected FilterTests()
    {
        AddRow(1, "V1", "Active", 0, Day("2024-06-15"));
        AddRow(2, "V2", "Active", 5, Day("2025-01-31"));
        AddRow(3, "V3", "Expired", 2, Day("2025-12-31"));
        AddRow(4, "V4", "Hold", 1, Day("2026-03-01"));
        AddRow(5, "V5");
    }

    [Theory]
    [InlineData("status eq 'Hold' or status eq 'Active' and count gt 4", "V2 V4")]
    [InlineData("count gt 4 and status eq 'Active' or status eq 'Hold'", "V2 V4")]
    [InlineData("count eq 2 or status eq 'Hold' or status eq 'Active' and count gt 4", "V2 V3 V4")]
    public async Task And_BindsBeforeOr(string filter, string expected)
    {
        Assert.Equal(expected, await Find(filter));
    }

    [Theory]
    [InlineData("(status eq 'Hold' or status eq 'Active') and count gt 4", "V2")]
    [InlineData("count gt 4 and (status eq 'Hold' or status eq 'Active')", "V2")]
    [InlineData("((status eq 'Hold') or ((status eq 'Active') and (count gt 4)))", "V2 V4")]
    public async Task Brackets_ComeFirst(string filter, string expected)
    {
        Assert.Equal(expected, await Find(filter));
    }

    [Theory]
    [InlineData("count eq 2", "V3")]
    [InlineData("count gt 2", "V2")]
    [InlineData("count ge 2", "V2 V3")]
    [InlineData("count lt 2", "V1 V4")]
    [InlineData("count le 2", "V1 V3 V4")]
    [InlineData("count gt 1.5", "V2 V3")]
    [InlineData("status eq 'active'", "V1 V2")]
    [InlineData("Vendor_Number EQ 'v1' AND count LT 1", "V1")]
    [InlineData("date ge 2025-01-31T00:00:00Z and date lt 2026-03-01T00:00:00Z", "V2 V3")]
    [InlineData("date eq 2025-01-31", "V2")]
    [InlineData("date eq 2025-01-31T02:00:00+02:00", "V2")]
    public async Task Comparison_FindsTheMatchingRows(string filter, string expected)
    {
        Assert.Equal(expected, await Find(filter));
    }

    // V5 has no status, count or date. OData counts that as different from every value, and as neither greater nor less.
    [Theory]
    [InlineData("status eq null", "V5")]
    [InlineData("status ne null", "V1 V2 V3 V4")]
    [InlineData("status ne 'Active'", "V3 V4 V5")]
    [InlineData("status in ('Active',null)", "V1 V2 V5")]
    [InlineData("not (status in ('Active',null))", "V3 V4")]
    [InlineData("not (status eq 'Active')", "V3 V4 V5")]
    [InlineData("not (status ne 'Active')", "V1 V2")]
    [InlineData("not (count gt 1)", "V1 V4 V5")]
    [InlineData("not (count ge 2)", "V1 V4 V5")]
    [InlineData("not (count lt 2)", "V2 V3 V5")]
    [InlineData("not (count le 2)", "V2 V5")]
    [InlineData("not (status eq 'Active' or count eq 1)", "V3 V5")]
    [InlineData("not (status eq 'Active' and count gt 4)", "V1 V3 V4 V5")]
    [InlineData("contains(status,'i')", "V1 V2 V3")]
    [InlineData("not contains(status,'i')", "V4")]
    public async Task EmptyColumnAndNot_FollowOData(string filter, string expected)
    {
        Assert.Equal(expected, await Find(filter));
    }

    [Theory]
    [InlineData("vendor_number in ('V2')", "V2")]
    [InlineData("vendor_number in ('V1','V3','V9')", "V1 V3")]
    [InlineData("count in (0,5)", "V1 V2")]
    [InlineData("vendor_number in ()", "")]
    [InlineData("not vendor_number in ('V1','V3')", "V2 V4 V5")]
    [InlineData("status eq 'Active' and vendor_number in ('V1','V3')", "V1")]
    public async Task InCondition_FindsTheListedRows(string filter, string expected)
    {
        Assert.Equal(expected, await Find(filter));
    }

    // The bulk compliance check asks for up to 100 vendors in one In condition. Microsoft's Dataverse SDK and OData client
    // turn it into "in". A list of comparisons means the same, with or without brackets.
    [Theory]
    [InlineData("vendor_number in (", "'{0}'", ",", ")")]
    [InlineData("", "vendor_number eq '{0}'", " or ", "")]
    [InlineData("(", "vendor_number eq '{0}'", " or ", ")")]
    [InlineData("((", "vendor_number eq '{0}'", " or ", "))")]
    [InlineData("(", "(vendor_number eq '{0}')", " or ", ")")]
    public async Task InConditionOfTheBulkCheck_FindsAHundredVendors(string start, string item, string separator, string end)
    {
        var numbers = Enumerable.Range(1, 100).Select(number => $"V{number:000000}").ToList();
        for (var id = 6; id <= 205; id++) AddRow(id, $"V{id - 5:000000}");

        var filter = start + string.Join(separator, numbers.Select(number => string.Format(item, number))) + end;
        var rows = await Host.GetRows($"{Table}?$filter={Uri.EscapeDataString(filter)}&$top=1000");

        Assert.Equal(numbers, rows.Select(row => row.GetProperty("vendor_number").GetString()));
    }

    [Theory]
    [InlineData("vendor_number eq 'O''Brien'", "O'Brien")]
    [InlineData("vendor_number in ('O''Brien','a,b','x')", "O'Brien a,b")]
    [InlineData("contains(vendor_number,'O''B')", "O'Brien")]
    [InlineData("vendor_number gt 'b' and vendor_number le 'O''Brien'", @"O'Brien b\c")]
    [InlineData("contains(vendor_number,'BRI')", "O'Brien")]
    [InlineData("startswith(vendor_number,'B')", @"b\c")]
    [InlineData("endswith(vendor_number,'B')", "a,b a_b")]
    [InlineData("not startswith(vendor_number,'10')", @"O'Brien a,b a_b [b] b\c")]
    [InlineData("contains(vendor_number,'0%')", "100%")]
    [InlineData("contains(vendor_number,'a_b')", "a_b")]
    [InlineData("contains(vendor_number,'[b]')", "[b]")]
    [InlineData(@"contains(vendor_number,'\')", @"b\c")]
    public async Task Text_IsTakenLiterally(string filter, string expected)
    {
        Host.Vendors.Clear();
        Host.Registry.Clear();
        string[] numbers = ["O'Brien", "100%", "1000", "a,b", "a_b", "[b]", @"b\c"];
        for (var i = 0; i < numbers.Length; i++) AddRow(i + 1, numbers[i]);

        Assert.Equal(expected, await Find(filter));
    }

    [Theory]
    [InlineData("id eq 00000003-0000-0000-0000-000000000000", "V3")]
    [InlineData("id ne 00000003-0000-0000-0000-000000000000", "V1 V2 V4 V5")]
    [InlineData("id in (00000003-0000-0000-0000-000000000000,00000001-0000-0000-0000-000000000000)", "V1 V3")]
    // These ids cannot come from this service
    [InlineData("id eq 11111111-2222-3333-4444-555555555555", "")]
    [InlineData("id ne 11111111-2222-3333-4444-555555555555", "V1 V2 V3 V4 V5")]
    [InlineData("id in (00000003-0000-0000-0000-000000000000,00000001-0000-0000-0000-000000000001)", "V3")]
    public async Task Id_FindsItsRowOrNothing(string filter, string expected)
    {
        Assert.Equal(expected, await Find(filter));
    }

    [Theory]
    // Incomplete
    [InlineData("status eq 'Active' and")]
    [InlineData("status eq 'Active' or ")]
    [InlineData("and status eq 'Active'")]
    [InlineData("status eq 'Active' and and count eq 5")]
    [InlineData("status eq 'Active' count eq 5")]
    [InlineData("(status eq 'Active'")]
    [InlineData("status eq 'Active')")]
    [InlineData("status eq 'Active")]
    [InlineData("status eq")]
    [InlineData("not")]
    [InlineData("")]
    [InlineData(" ")]
    // Unknown column or wrong type
    [InlineData("salary gt 5")]
    [InlineData("status eq Active")]
    [InlineData("count eq 'five'")]
    [InlineData("count gt null")]
    [InlineData("contains(count,'5')")]
    [InlineData("id eq 'V1'")]
    [InlineData("id gt 00000001-0000-0000-0000-000000000000")]
    [InlineData("status eq {x}")]
    [InlineData("1M lt 1e30")]
    [InlineData("cast(1)")]
    // Valid OData, but more than the service supports
    [InlineData("status eq vendor_number")]
    [InlineData("'Active' eq status")]
    [InlineData("count add 1 eq 2")]
    [InlineData("tolower(status) eq 'active'")]
    [InlineData("contains('Active',status)")]
    [InlineData("contains(status,vendor_number)")]
    [InlineData("count lt INF")]
    [InlineData("true")]
    public async Task OtherFilter_IsRefusedWithAMessage(string filter)
    {
        var (status, body) = await Host.Get(Url(filter));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.NotEmpty(body);
    }

    [Fact]
    public async Task EveryColumn_CanBeFiltered()
    {
        var columns = (await Host.GetRows(Table))[0].EnumerateObject().Select(column => column.Name).Where(name => !name.StartsWith('@'));

        foreach (var column in columns)
        {
            Assert.Equal("V1 V2 V3 V4 V5", await Find($"{column} eq null or {column} ne null"));
        }
    }

    protected static DateTimeOffset Day(string date) => DateTimeOffset.Parse(date + "T00:00:00Z");

    /// <summary>The vendor numbers that the filter finds, in the order of the ids.</summary>
    protected async Task<string> Find(string filter) =>
        string.Join(" ", (await Host.GetRows(Url(filter))).Select(row => row.GetProperty("vendor_number").GetString()));

    private string Url(string filter) =>
        $"{Table}?$filter={Uri.EscapeDataString(Regex.Replace(filter, @"\b(id|status|count|date)\b", name => ColumnNames[name.Value]))}";
}

public sealed class VendorFilterTests : FilterTests
{
    protected override string Table => "VendorMaster";

    protected override Dictionary<string, string> ColumnNames { get; } =
        new() { ["id"] = "vendor_id", ["status"] = "vendor_status", ["count"] = "open_po_count", ["date"] = "vendor_since" };

    protected override void AddRow(int id, string number, string? status, int? count, DateTimeOffset? date) =>
        Host.Vendors.Add(new VendorMaster { vendor_id = id, vendor_number = number, vendor_status = status, open_po_count = count, vendor_since = date });

    [Theory]
    [InlineData("credit_limit gt 1000", "V2")]
    [InlineData("credit_limit gt 1000.49", "V2")]
    [InlineData("credit_limit eq 1000.50M", "V2")]
    [InlineData("credit_limit le 1000.50 and credit_limit ge 999.99", "V1 V2")]
    public async Task Amount_IsComparedExactly(string filter, string expected)
    {
        Host.Vendors[0].credit_limit = 999.99m;
        Host.Vendors[1].credit_limit = 1000.50m;

        Assert.Equal(expected, await Find(filter));
    }
}

public sealed class RegistryFilterTests : FilterTests
{
    protected override string Table => "ComplianceRegistry";

    protected override Dictionary<string, string> ColumnNames { get; } =
        new() { ["id"] = "registry_id", ["status"] = "sam_status", ["count"] = "osha_violation_count", ["date"] = "sam_expiry" };

    protected override void AddRow(int id, string number, string? status, int? count, DateTimeOffset? date) =>
        Host.Registry.Add(new ComplianceRegistry { registry_id = id, vendor_number = number, sam_status = status, osha_violation_count = count, sam_expiry = date });

    [Theory]
    [InlineData("debarred eq true", "V2")]
    [InlineData("debarred eq false", "V1")]
    [InlineData("debarred ne true", "V1 V3 V4 V5")]
    [InlineData("debarred eq true or osha_last_inspection lt 2024-01-01T00:00:00Z", "V2 V3")]
    public async Task DebarmentAndInspection_AreCompared(string filter, string expected)
    {
        Host.Registry[0].debarred = false;
        Host.Registry[1].debarred = true;
        Host.Registry[2].osha_last_inspection = Day("2023-11-10");

        Assert.Equal(expected, await Find(filter));
    }
}
