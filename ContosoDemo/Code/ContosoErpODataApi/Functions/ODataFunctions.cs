using System.Net;
using System.Text.Json;
using System.Xml;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using Microsoft.OData;
using Microsoft.OData.Edm;
using Microsoft.OData.Edm.Csdl;
using ContosoErpODataApi.Filters;
using ContosoErpODataApi.Models;
using ContosoErpODataApi.Services;

namespace ContosoErpODataApi.Functions;

/// <summary>
/// OData v4 for Dataverse virtual tables. Vendor IDs are ints in ERP but exposed as GUIDs
/// (see IntToGuid/GuidToInt). Example: 1 => 00000001-0000-0000-0000-000000000000.
/// </summary>
public class ODataFunctions
{
    private readonly ILogger<ODataFunctions> _logger;
    private readonly ISqlDataService _dataService;
    private readonly IComplianceDataService _complianceService;

    // Filters are checked against $metadata, so they always know the same columns
    private static readonly IEdmModel Model = CsdlReader.Parse(XmlReader.Create(new StringReader(GenerateMetadataXml())));

    private const int MaxTop = 1000;
    private const int DefaultTop = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
    };

    // TODO: $select support for column projection
    // TODO: $orderby support for custom sorting

    public ODataFunctions(ILogger<ODataFunctions> logger, ISqlDataService dataService, IComplianceDataService complianceService)
    {
        _logger = logger;
        _dataService = dataService;
        _complianceService = complianceService;
    }

    // GET /api/odata/$metadata
    [Function("GetMetadata")]
    public async Task<HttpResponseData> GetMetadata(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "odata/$metadata")] HttpRequestData req)
    {
        _logger.LogInformation("OData $metadata requested");

        var response = req.CreateResponse(HttpStatusCode.OK);
        response.Headers.Add("Content-Type", "application/xml");

        var metadataXml = GenerateMetadataXml();
        await response.WriteStringAsync(metadataXml);

        return response;
    }

    // GET /api/odata/VendorMaster
    [Function("GetVendors")]
    public async Task<HttpResponseData> GetVendors(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "odata/VendorMaster")] HttpRequestData req)
    {
        _logger.LogInformation("OData VendorMaster collection requested");

        try
        {
            var query = System.Web.HttpUtility.ParseQueryString(req.Url.Query);

            int top;
            if (!string.IsNullOrEmpty(query["$top"]))
            {
                if (!int.TryParse(query["$top"], out var topValue) || topValue < 0)
                {
                    return await CreateBadRequestResponse(req, "Invalid $top value. Must be a non-negative integer.");
                }
                top = Math.Min(topValue, MaxTop); // Cap at max
            }
            else
            {
                top = DefaultTop; // Apply default to prevent full table scans
            }

            int? skip = null;
            if (!string.IsNullOrEmpty(query["$skip"]))
            {
                if (!int.TryParse(query["$skip"], out var skipValue) || skipValue < 0)
                {
                    return await CreateBadRequestResponse(req, "Invalid $skip value. Must be a non-negative integer.");
                }
                skip = skipValue;
            }

            var includeCount = string.Equals(query["$count"], "true", StringComparison.OrdinalIgnoreCase);

            var filter = query["$filter"] is { } text ? SqlFilterTranslator.Parse(text, Model) : null;

            var vendors = await _dataService.GetVendorsAsync(filter, top, skip);

            int? count = null;
            if (includeCount)
            {
                count = await _dataService.GetCountAsync(filter);
            }

            // Convert vendors to response format with GUID vendor_id
            var vendorValues = vendors.Select(v => {
                var vendorGuid = IntToGuid(v.vendor_id);
                var entity = new Dictionary<string, object?>
                {
                    ["@odata.type"] = "#ContosoErp.VendorMaster",
                    ["@odata.id"] = $"VendorMaster({vendorGuid})",
                    ["vendor_id"] = vendorGuid,
                    ["vendor_number"] = v.vendor_number,
                    ["company_name"] = v.company_name,
                    ["payment_terms"] = v.payment_terms,
                    ["credit_limit"] = v.credit_limit,
                    ["ytd_purchases"] = v.ytd_purchases,
                    ["open_po_count"] = v.open_po_count,
                    ["open_po_value"] = v.open_po_value,
                    ["last_payment_date"] = v.last_payment_date,
                    ["last_payment_amount"] = v.last_payment_amount,
                    ["average_days_to_pay"] = v.average_days_to_pay,
                    ["vendor_since"] = v.vendor_since,
                    ["vendor_status"] = v.vendor_status,
                    ["currency_code"] = v.currency_code,
                    ["tax_id"] = v.tax_id,
                    ["duns_number"] = v.duns_number,
                    ["primary_contact"] = v.primary_contact,
                    ["contact_email"] = v.contact_email,
                    ["contact_phone"] = v.contact_phone
                };
                return entity;
            }).ToList();

            var result = new Dictionary<string, object>
            {
                ["@odata.context"] = $"{GetBaseUrl(req)}/$metadata#VendorMaster",
                ["value"] = vendorValues
            };

            if (count.HasValue)
            {
                result["@odata.count"] = count.Value;
            }

            var response = req.CreateResponse(HttpStatusCode.OK);
            response.Headers.Add("Content-Type", "application/json; odata.metadata=minimal");

            await response.WriteStringAsync(JsonSerializer.Serialize(result, JsonOptions));

            return response;
        }
        catch (ODataException ex)
        {
            return await CreateBadRequestResponse(req, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in GetVendors");
            var errorResponse = req.CreateResponse(HttpStatusCode.InternalServerError);
            await errorResponse.WriteStringAsync("An error occurred processing your request.");
            return errorResponse;
        }
    }

    private async Task<HttpResponseData> CreateBadRequestResponse(HttpRequestData req, string message)
    {
        var response = req.CreateResponse(HttpStatusCode.BadRequest);
        response.Headers.Add("Content-Type", "text/plain; charset=utf-8");
        await response.WriteStringAsync(message);
        return response;
    }

    // GET /api/odata/VendorMaster({id})
    [Function("GetVendorById")]
    public async Task<HttpResponseData> GetVendorById(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "odata/VendorMaster({id})")] HttpRequestData req,
        string id)
    {
        _logger.LogInformation("OData VendorMaster({Id}) requested", id);

        if (!Guid.TryParse(id, out var vendorGuid) || GuidToInt(vendorGuid) is not int vendorId)
        {
            _logger.LogWarning("Invalid vendor ID format: {Id}", id);
            return await CreateBadRequestResponse(req, "Invalid vendor ID format");
        }
        _logger.LogInformation("Converted GUID {Guid} to vendor_id {VendorId}", vendorGuid, vendorId);

        var vendor = await _dataService.GetVendorByIdAsync(vendorId);

        if (vendor == null)
        {
            var notFound = req.CreateResponse(HttpStatusCode.NotFound);
            return notFound;
        }

        var response = req.CreateResponse(HttpStatusCode.OK);
        response.Headers.Add("Content-Type", "application/json; odata.metadata=minimal");

        var result = new Dictionary<string, object?>
        {
            ["@odata.context"] = $"{GetBaseUrl(req)}/$metadata#VendorMaster/$entity",
            ["@odata.type"] = "#ContosoErp.VendorMaster",
            ["@odata.id"] = $"VendorMaster({vendorGuid})",
            ["vendor_id"] = vendorGuid,
            ["vendor_number"] = vendor.vendor_number,
            ["company_name"] = vendor.company_name,
            ["payment_terms"] = vendor.payment_terms,
            ["credit_limit"] = vendor.credit_limit,
            ["ytd_purchases"] = vendor.ytd_purchases,
            ["open_po_count"] = vendor.open_po_count,
            ["open_po_value"] = vendor.open_po_value,
            ["last_payment_date"] = vendor.last_payment_date,
            ["last_payment_amount"] = vendor.last_payment_amount,
            ["average_days_to_pay"] = vendor.average_days_to_pay,
            ["vendor_since"] = vendor.vendor_since,
            ["vendor_status"] = vendor.vendor_status,
            ["currency_code"] = vendor.currency_code,
            ["tax_id"] = vendor.tax_id,
            ["duns_number"] = vendor.duns_number,
            ["primary_contact"] = vendor.primary_contact,
            ["contact_email"] = vendor.contact_email,
            ["contact_phone"] = vendor.contact_phone
        };

        await response.WriteStringAsync(JsonSerializer.Serialize(result, JsonOptions));

        return response;
    }

    // GET /api/odata/ComplianceRegistry
    [Function("GetComplianceRecords")]
    public async Task<HttpResponseData> GetComplianceRecords(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "odata/ComplianceRegistry")] HttpRequestData req)
    {
        _logger.LogInformation("OData ComplianceRegistry collection requested");

        try
        {
            var query = System.Web.HttpUtility.ParseQueryString(req.Url.Query);

            int top = DefaultTop;
            if (!string.IsNullOrEmpty(query["$top"]))
            {
                if (!int.TryParse(query["$top"], out var topValue) || topValue < 0)
                {
                    return await CreateBadRequestResponse(req, "Invalid $top value. Must be a non-negative integer.");
                }
                top = Math.Min(topValue, MaxTop);
            }

            int? skip = null;
            if (!string.IsNullOrEmpty(query["$skip"]))
            {
                if (!int.TryParse(query["$skip"], out var skipValue) || skipValue < 0)
                {
                    return await CreateBadRequestResponse(req, "Invalid $skip value. Must be a non-negative integer.");
                }
                skip = skipValue;
            }

            var includeCount = string.Equals(query["$count"], "true", StringComparison.OrdinalIgnoreCase);

            var filter = query["$filter"] is { } text ? new RegistryFilterTranslator(Model).Translate(text) : null;

            var records = await _complianceService.GetComplianceRecordsAsync(filter, top, skip);

            int? count = null;
            if (includeCount)
            {
                count = await _complianceService.GetCountAsync(filter);
            }

            var values = records.Select(c => {
                var registryGuid = IntToGuid(c.registry_id);
                return new Dictionary<string, object?>
                {
                    ["@odata.type"] = "#ContosoErp.ComplianceRegistry",
                    ["@odata.id"] = $"ComplianceRegistry({registryGuid})",
                    ["registry_id"] = registryGuid,
                    ["vendor_number"] = c.vendor_number,
                    ["sam_status"] = c.sam_status,
                    ["sam_expiry"] = c.sam_expiry,
                    ["osha_violation_count"] = c.osha_violation_count,
                    ["osha_last_inspection"] = c.osha_last_inspection,
                    ["debarred"] = c.debarred
                };
            }).ToList();

            var result = new Dictionary<string, object>
            {
                ["@odata.context"] = $"{GetBaseUrl(req)}/$metadata#ComplianceRegistry",
                ["value"] = values
            };

            if (count.HasValue)
            {
                result["@odata.count"] = count.Value;
            }

            var response = req.CreateResponse(HttpStatusCode.OK);
            response.Headers.Add("Content-Type", "application/json; odata.metadata=minimal");

            await response.WriteStringAsync(JsonSerializer.Serialize(result, JsonOptions));

            return response;
        }
        catch (ODataException ex)
        {
            return await CreateBadRequestResponse(req, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in GetComplianceRecords");
            var errorResponse = req.CreateResponse(HttpStatusCode.InternalServerError);
            await errorResponse.WriteStringAsync("An error occurred processing your request.");
            return errorResponse;
        }
    }

    // GET /api/odata/ComplianceRegistry({id})
    [Function("GetComplianceById")]
    public async Task<HttpResponseData> GetComplianceById(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "odata/ComplianceRegistry({id})")] HttpRequestData req,
        string id)
    {
        _logger.LogInformation("OData ComplianceRegistry({Id}) requested", id);

        if (!Guid.TryParse(id, out var registryGuid) || GuidToInt(registryGuid) is not int registryId)
        {
            return await CreateBadRequestResponse(req, "Invalid registry ID format");
        }
        var record = await _complianceService.GetComplianceByIdAsync(registryId);

        if (record == null)
        {
            return req.CreateResponse(HttpStatusCode.NotFound);
        }

        var response = req.CreateResponse(HttpStatusCode.OK);
        response.Headers.Add("Content-Type", "application/json; odata.metadata=minimal");

        var result = new Dictionary<string, object?>
        {
            ["@odata.context"] = $"{GetBaseUrl(req)}/$metadata#ComplianceRegistry/$entity",
            ["@odata.type"] = "#ContosoErp.ComplianceRegistry",
            ["@odata.id"] = $"ComplianceRegistry({registryGuid})",
            ["registry_id"] = registryGuid,
            ["vendor_number"] = record.vendor_number,
            ["sam_status"] = record.sam_status,
            ["sam_expiry"] = record.sam_expiry,
            ["osha_violation_count"] = record.osha_violation_count,
            ["osha_last_inspection"] = record.osha_last_inspection,
            ["debarred"] = record.debarred
        };

        await response.WriteStringAsync(JsonSerializer.Serialize(result, JsonOptions));

        return response;
    }

    private static string GenerateMetadataXml()
    {
        return @"<?xml version=""1.0"" encoding=""utf-8""?>
<edmx:Edmx Version=""4.0"" xmlns:edmx=""http://docs.oasis-open.org/odata/ns/edmx"">
  <edmx:DataServices>
    <Schema Namespace=""ContosoErp"" xmlns=""http://docs.oasis-open.org/odata/ns/edm"">
      <EntityType Name=""VendorMaster"">
        <Key>
          <PropertyRef Name=""vendor_id""/>
        </Key>
        <Property Name=""vendor_id"" Type=""Edm.Guid"" Nullable=""false""/>
        <Property Name=""vendor_number"" Type=""Edm.String"" MaxLength=""20"" Nullable=""false""/>
        <Property Name=""company_name"" Type=""Edm.String"" MaxLength=""200"" Nullable=""false""/>
        <Property Name=""payment_terms"" Type=""Edm.String"" MaxLength=""20"" Nullable=""false""/>
        <Property Name=""credit_limit"" Type=""Edm.Decimal"" Precision=""18"" Scale=""2"" Nullable=""true""/>
        <Property Name=""ytd_purchases"" Type=""Edm.Decimal"" Precision=""18"" Scale=""2"" Nullable=""true""/>
        <Property Name=""open_po_count"" Type=""Edm.Int32"" Nullable=""true""/>
        <Property Name=""open_po_value"" Type=""Edm.Decimal"" Precision=""18"" Scale=""2"" Nullable=""true""/>
        <Property Name=""last_payment_date"" Type=""Edm.DateTimeOffset"" Nullable=""true""/>
        <Property Name=""last_payment_amount"" Type=""Edm.Decimal"" Precision=""18"" Scale=""2"" Nullable=""true""/>
        <Property Name=""average_days_to_pay"" Type=""Edm.Int32"" Nullable=""true""/>
        <Property Name=""vendor_since"" Type=""Edm.DateTimeOffset"" Nullable=""true""/>
        <Property Name=""vendor_status"" Type=""Edm.String"" MaxLength=""20"" Nullable=""true""/>
        <Property Name=""currency_code"" Type=""Edm.String"" MaxLength=""3"" Nullable=""true""/>
        <Property Name=""tax_id"" Type=""Edm.String"" MaxLength=""20"" Nullable=""true""/>
        <Property Name=""duns_number"" Type=""Edm.String"" MaxLength=""15"" Nullable=""true""/>
        <Property Name=""primary_contact"" Type=""Edm.String"" MaxLength=""100"" Nullable=""true""/>
        <Property Name=""contact_email"" Type=""Edm.String"" MaxLength=""100"" Nullable=""true""/>
        <Property Name=""contact_phone"" Type=""Edm.String"" MaxLength=""20"" Nullable=""true""/>
      </EntityType>
      <EntityType Name=""ComplianceRegistry"">
        <Key>
          <PropertyRef Name=""registry_id""/>
        </Key>
        <Property Name=""registry_id"" Type=""Edm.Guid"" Nullable=""false""/>
        <Property Name=""vendor_number"" Type=""Edm.String"" MaxLength=""20"" Nullable=""false""/>
        <Property Name=""sam_status"" Type=""Edm.String"" MaxLength=""20"" Nullable=""true""/>
        <Property Name=""sam_expiry"" Type=""Edm.DateTimeOffset"" Nullable=""true""/>
        <Property Name=""osha_violation_count"" Type=""Edm.Int32"" Nullable=""true""/>
        <Property Name=""osha_last_inspection"" Type=""Edm.DateTimeOffset"" Nullable=""true""/>
        <Property Name=""debarred"" Type=""Edm.Boolean"" Nullable=""true""/>
      </EntityType>
      <EntityContainer Name=""Container"">
        <EntitySet Name=""VendorMaster"" EntityType=""ContosoErp.VendorMaster""/>
        <EntitySet Name=""ComplianceRegistry"" EntityType=""ContosoErp.ComplianceRegistry""/>
      </EntityContainer>
    </Schema>
  </edmx:DataServices>
</edmx:Edmx>";
    }

    private static string GetBaseUrl(HttpRequestData req)
    {
        var uri = req.Url;
        return $"{uri.Scheme}://{uri.Host}{(uri.Port != 80 && uri.Port != 443 ? $":{uri.Port}" : "")}/api/odata";
    }

    // Convert integer ID to deterministic GUID
    public static Guid IntToGuid(int id)
    {
        var bytes = new byte[16];
        BitConverter.GetBytes(id).CopyTo(bytes, 0);
        return new Guid(bytes);
    }

    // Convert GUID back to integer ID (reverse of IntToGuid). A GUID that IntToGuid cannot make gives null.
    public static int? GuidToInt(Guid guid)
    {
        var id = BitConverter.ToInt32(guid.ToByteArray(), 0);
        return IntToGuid(id) == guid ? id : null;
    }
}
