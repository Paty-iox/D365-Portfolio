using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using ContosoErpODataApi.Functions;
using ContosoErpODataApi.Models;
using Microsoft.Azure.Functions.Worker;
using Xunit;

namespace ContosoErpODataApi.Tests;

/// <summary>What Dataverse relies on besides the filters: the key, the names, the ids and the number of rows.</summary>
public class ServiceTests
{
    private readonly FakeHost _host = new();

    [Fact]
    public void EveryFunction_NeedsAKey()
    {
        var triggers = typeof(ODataFunctions).Assembly.GetTypes().SelectMany(type => type.GetMethods())
            .SelectMany(method => method.GetParameters()).SelectMany(parameter => parameter.GetCustomAttributes<HttpTriggerAttribute>()).ToList();

        Assert.NotEmpty(triggers);
        Assert.All(triggers, trigger => Assert.Equal(AuthorizationLevel.Function, trigger.AuthLevel));
    }

    [Theory]
    [InlineData("VendorMaster", 100)]
    [InlineData("VendorMaster?$top=1000", 1000)]
    [InlineData("VendorMaster?$top=1001", 1000)]
    [InlineData("VendorMaster?$top=0", 0)]
    [InlineData("ComplianceRegistry", 100)]
    [InlineData("ComplianceRegistry?$top=1000", 1000)]
    [InlineData("ComplianceRegistry?$top=1001", 1000)]
    [InlineData("ComplianceRegistry?$top=0", 0)]
    public async Task Top_IsAHundredByDefaultAndAThousandAtMost(string path, int expected)
    {
        AddRows(1100);

        Assert.Equal(expected, (await _host.GetRows(path)).Count);
    }

    [Theory]
    [InlineData("$top=-1")]
    [InlineData("$top=all")]
    [InlineData("$skip=-1")]
    [InlineData("$skip=all")]
    public async Task OtherTopOrSkip_IsRefused(string option)
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _host.Get("VendorMaster?" + option)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _host.Get("ComplianceRegistry?" + option)).Status);
    }

    [Theory]
    [InlineData("VendorMaster")]
    [InlineData("ComplianceRegistry")]
    public async Task CountAndSkip_GoByTheFilter(string table)
    {
        AddRows(5);

        var (_, body) = await _host.Get(table + "?$filter=vendor_number%20ne%20'V2'&$count=true&$skip=1&$top=2");

        var answer = JsonDocument.Parse(body).RootElement;
        Assert.Equal(4, answer.GetProperty("@odata.count").GetInt32());
        Assert.Equal(["V3", "V4"], answer.GetProperty("value").EnumerateArray().Select(row => row.GetProperty("vendor_number").GetString()));
    }

    [Theory]
    [InlineData("VendorMaster", "vendor_id")]
    [InlineData("ComplianceRegistry", "registry_id")]
    public async Task Id_StartsWithTheNumberOfTheRow(string table, string column)
    {
        AddRows(300);

        var row = (await _host.GetRows(table + "?$top=1000"))[299];
        Assert.Equal("0000012c-0000-0000-0000-000000000000", row.GetProperty(column).GetString());

        var (status, body) = await _host.Get(table + "(0000012c-0000-0000-0000-000000000000)");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("V300", JsonDocument.Parse(body).RootElement.GetProperty("vendor_number").GetString());
    }

    [Theory]
    [InlineData("(00000009-0000-0000-0000-000000000000)", HttpStatusCode.NotFound)]
    [InlineData("(11111111-2222-3333-4444-555555555555)", HttpStatusCode.BadRequest)]
    [InlineData("(V1)", HttpStatusCode.BadRequest)]
    public async Task OtherId_IsNotFoundOrRefused(string id, HttpStatusCode expected)
    {
        AddRows(5);

        Assert.Equal(expected, (await _host.Get("VendorMaster" + id)).Status);
        Assert.Equal(expected, (await _host.Get("ComplianceRegistry" + id)).Status);
    }

    // The columns of the virtual tables in Dataverse are mapped to these names
    [Theory]
    [InlineData("VendorMaster", "vendor_id", "vendor_id Guid, vendor_number String, company_name String, payment_terms String, credit_limit Decimal, " +
        "ytd_purchases Decimal, open_po_count Int32, open_po_value Decimal, last_payment_date DateTimeOffset, last_payment_amount Decimal, " +
        "average_days_to_pay Int32, vendor_since DateTimeOffset, vendor_status String, currency_code String, tax_id String, duns_number String, " +
        "primary_contact String, contact_email String, contact_phone String")]
    [InlineData("ComplianceRegistry", "registry_id", "registry_id Guid, vendor_number String, sam_status String, sam_expiry DateTimeOffset, " +
        "osha_violation_count Int32, osha_last_inspection DateTimeOffset, debarred Boolean")]
    public async Task Metadata_NamesTheColumnsInTheRows(string table, string key, string columns)
    {
        AddRows(1);

        var (_, metadata) = await _host.Get("$metadata");

        XNamespace edm = "http://docs.oasis-open.org/odata/ns/edm";
        var schema = XDocument.Parse(metadata).Descendants(edm + "Schema").Single();
        var type = schema.Elements(edm + "EntityType").Single(element => (string?)element.Attribute("Name") == table);
        var set = schema.Descendants(edm + "EntitySet").Single(element => (string?)element.Attribute("Name") == table);
        Assert.Equal("ContosoErp." + table, $"{(string?)schema.Attribute("Namespace")}.{(string?)type.Attribute("Name")}");
        Assert.Equal("ContosoErp." + table, (string?)set.Attribute("EntityType"));
        Assert.Equal(key, (string?)type.Descendants(edm + "PropertyRef").Single().Attribute("Name"));
        Assert.Equal(columns, string.Join(", ", type.Elements(edm + "Property").Select(column =>
            (string?)column.Attribute("Name") + ((string?)column.Attribute("Type"))?.Replace("Edm.", " "))));

        var answer = JsonDocument.Parse((await _host.Get(table)).Body).RootElement;
        Assert.Equal("https://erp.example/api/odata/$metadata#" + table, answer.GetProperty("@odata.context").GetString());
        Assert.Equal(columns.Split(", ").Select(column => column.Split(' ')[0]),
            answer.GetProperty("value")[0].EnumerateObject().Select(property => property.Name).Where(name => !name.StartsWith('@')));
    }

    private void AddRows(int count)
    {
        for (var id = 1; id <= count; id++)
        {
            _host.Vendors.Add(new VendorMaster { vendor_id = id, vendor_number = "V" + id });
            _host.Registry.Add(new ComplianceRegistry { registry_id = id, vendor_number = "V" + id });
        }
    }
}
