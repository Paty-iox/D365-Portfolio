using System.Net;
using System.Text.Json;
using ContosoErpODataApi.Functions;
using ContosoErpODataApi.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace ContosoErpODataApi.Tests;

/// <summary>Passes requests to the functions like the Azure Functions host does. The tables hold what the test puts in them.</summary>
internal sealed class FakeHost
{
    public List<VendorMaster> Vendors { get; } = [];
    public List<ComplianceRegistry> Registry { get; } = [];

    /// <summary>Sends a GET request. The path starts after /api/odata/.</summary>
    public async Task<(HttpStatusCode Status, string Body)> Get(string path)
    {
        var functions = new ODataFunctions(NullLogger<ODataFunctions>.Instance, new FakeErpDatabase(Vendors), new FakeComplianceRegistry(Registry));
        var request = Request(path);

        var response = await (path.Split('?')[0].TrimEnd(')').Split('(') switch
        {
            ["$metadata"] => functions.GetMetadata(request),
            ["VendorMaster"] => functions.GetVendors(request),
            ["VendorMaster", var id] => functions.GetVendorById(request, id),
            ["ComplianceRegistry"] => functions.GetComplianceRecords(request),
            ["ComplianceRegistry", var id] => functions.GetComplianceById(request, id),
            _ => throw new ArgumentException("No function for " + path)
        });

        response.Body.Position = 0;
        return (response.StatusCode, await new StreamReader(response.Body).ReadToEndAsync());
    }

    /// <summary>Sends a GET request that must succeed, and returns the rows in the answer.</summary>
    public async Task<List<JsonElement>> GetRows(string path)
    {
        var (status, body) = await Get(path);
        Assert.True(status == HttpStatusCode.OK, $"{(int)status} for {path}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("value").EnumerateArray().ToList();
    }

    private static HttpRequestData Request(string path)
    {
        var context = Mock.Of<FunctionContext>();

        var response = new Mock<HttpResponseData>(context);
        response.SetupProperty(r => r.StatusCode);
        response.SetupProperty(r => r.Headers, new HttpHeadersCollection());
        response.SetupProperty(r => r.Body, new MemoryStream());

        var request = new Mock<HttpRequestData>(context);
        request.Setup(r => r.Url).Returns(new Uri("https://erp.example/api/odata/" + path));
        request.Setup(r => r.CreateResponse()).Returns(response.Object);
        return request.Object;
    }
}
