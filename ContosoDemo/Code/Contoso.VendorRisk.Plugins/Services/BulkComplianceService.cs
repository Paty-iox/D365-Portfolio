using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Contoso.VendorRisk.Plugins.Models;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;
using Microsoft.Xrm.Sdk.Query;

namespace Contoso.VendorRisk.Plugins.Services
{
    public class BulkComplianceService
    {
        private readonly IOrganizationService _service;
        private readonly ITracingService _tracingService;
        private readonly ILogger _logger;
        private readonly BulkComplianceConfig _config;
        private readonly string _configSource;
        private readonly string _configWarning;

        private const int BULK_COMPLIANCE_CONFIG_TYPE = 100000001;

        // The data source of the virtual tables returns 100 rows unless it is asked for more, at most 1000. A vendor can have two records
        private const int VIRTUAL_TABLE_ROWS = 1000;

        public BulkComplianceService(IOrganizationService service, ITracingService tracingService, ILogger logger)
        {
            _service = service;
            _tracingService = tracingService;
            _logger = logger;

            var config = ApiConfig<BulkComplianceConfig>.Load(service, tracingService, BULK_COMPLIANCE_CONFIG_TYPE, "Bulk Compliance Check");
            _config = config.Settings;
            _configSource = config.Source;
            _configWarning = config.Warning;
        }

        public string ConfigSource => _configSource;
        public string ConfigWarning => _configWarning;

        public BulkComplianceResult ExecuteBulkCheck(BulkComplianceInput input)
        {
            var stopwatch = Stopwatch.StartNew();
            var result = new BulkComplianceResult();

            // Track requested count upfront (before any processing)
            result.RequestedCount = input.VendorIds.Count;

            _tracingService.Trace("Starting BulkComplianceCheck for {0} vendors", input.VendorIds.Count);

            // Validate vendor count
            if (input.VendorIds.Count > _config.MaxVendorsPerCall)
            {
                throw new InvalidPluginExecutionException(
                    $"Vendor count ({input.VendorIds.Count}) exceeds maximum allowed ({_config.MaxVendorsPerCall}).");
            }

            // No check types means every check that is turned on
            var checkTypes = input.CheckTypes.Count > 0 ? input.CheckTypes : _config.EnabledCheckTypes;
            _tracingService.Trace("Requested checks: {0}. Turned on: {1}", string.Join(", ", checkTypes), string.Join(", ", _config.EnabledCheckTypes));

            var allVendorData = GetAllVendorData(input.VendorIds);
            _tracingService.Trace("Vendor data loaded after {0}ms", stopwatch.ElapsedMilliseconds);

            // Get all vendor numbers for external lookups
            var vendorNumbers = allVendorData.Values
                .Where(v => !string.IsNullOrEmpty(v.VendorNumber))
                .Select(v => v.VendorNumber)
                .ToList();

            // Each source is read only for a check that uses it
            bool WillRun(string checkType) => checkTypes.Contains(checkType) && _config.EnabledCheckTypes.Contains(checkType);

            var allComplianceData = new Dictionary<Guid, ComplianceData>();
            if (WillRun(CheckType.DocumentExpiry))
            {
                allComplianceData = ComplianceDocuments.CountByVendor(
                    _service, input.VendorIds, DateTime.UtcNow.Date, _config.DocumentExpiryWarningDays);
                _tracingService.Trace("Compliance data loaded after {0}ms", stopwatch.ElapsedMilliseconds);
            }

            var allErpData = new Dictionary<string, ERPVendorData>();
            if (WillRun(CheckType.ERPStatus))
            {
                allErpData = GetAllERPData(vendorNumbers);
                _tracingService.Trace("ERP data loaded after {0}ms ({1} records)", stopwatch.ElapsedMilliseconds, allErpData.Count);
            }

            var allRegistryData = new Dictionary<string, ComplianceRegistryData>();
            if (WillRun(CheckType.SAMStatus) || WillRun(CheckType.Debarment) || WillRun(CheckType.OSHAViolations))
            {
                allRegistryData = GetAllRegistryData(vendorNumbers);
                _tracingService.Trace("Registry data loaded after {0}ms ({1} records)", stopwatch.ElapsedMilliseconds, allRegistryData.Count);
            }

            // Process each vendor using pre-loaded data
            var failFastTriggered = false;
            var processedIndex = 0;

            foreach (var vendorId in input.VendorIds)
            {
                // If FailFast already triggered, track skipped vendors
                if (failFastTriggered)
                {
                    result.SkippedVendorIds.Add(vendorId);
                    continue;
                }

                _tracingService.Trace("Processing vendor: {0}", vendorId);
                processedIndex++;

                var vendorResult = ProcessVendorWithCachedData(
                    vendorId,
                    checkTypes,
                    allVendorData,
                    allComplianceData,
                    allErpData,
                    allRegistryData);

                result.Results.Add(vendorResult);

                // Update counts
                if (vendorResult.OverallStatus == CheckStatus.Pass)
                    result.PassedCount++;
                else if (vendorResult.OverallStatus == CheckStatus.Fail)
                    result.FailedCount++;

                // FailFast logic - set flag but continue loop to track skipped vendors
                if (input.FailFast && vendorResult.OverallStatus == CheckStatus.Fail)
                {
                    _tracingService.Trace("FailFast triggered at vendor {0} - remaining vendors will be skipped", vendorId);
                    failFastTriggered = true;
                    result.FailFastTriggered = true;
                }
            }

            result.ProcessedCount = result.Results.Count;
            result.TotalVendors = result.RequestedCount;
            stopwatch.Stop();
            result.ExecutionTimeMs = stopwatch.ElapsedMilliseconds;

            // Include configuration observability info
            result.ConfigSource = _configSource;
            result.ConfigWarning = _configWarning;

            _tracingService.Trace("BulkComplianceCheck completed - Requested: {0}, Processed: {1}, Skipped: {2}, Passed: {3}, Failed: {4}, FailFast: {5}, Time: {6}ms",
                result.RequestedCount, result.ProcessedCount, result.SkippedVendorIds.Count,
                result.PassedCount, result.FailedCount, result.FailFastTriggered, result.ExecutionTimeMs);

            return result;
        }

        private VendorComplianceResult ProcessVendorWithCachedData(
            Guid vendorId,
            List<string> checkTypes,
            Dictionary<Guid, VendorData> vendorDataCache,
            Dictionary<Guid, ComplianceData> complianceDataCache,
            Dictionary<string, ERPVendorData> erpDataCache,
            Dictionary<string, ComplianceRegistryData> registryDataCache)
        {
            var result = new VendorComplianceResult
            {
                VendorId = vendorId
            };

            try
            {
                // Get vendor data from cache
                if (!vendorDataCache.TryGetValue(vendorId, out var vendorData))
                {
                    result.OverallStatus = CheckStatus.Fail;
                    result.ErrorMessage = "Vendor not found";
                    result.FailedChecks = checkTypes.Count;
                    return result;
                }

                result.VendorNumber = vendorData.VendorNumber;
                result.VendorName = vendorData.VendorName;

                // Get compliance data from cache
                complianceDataCache.TryGetValue(vendorId, out var complianceData);
                if (complianceData == null)
                    complianceData = new ComplianceData();

                // Get external data from cache
                ERPVendorData erpData = null;
                ComplianceRegistryData registryData = null;

                if (!string.IsNullOrEmpty(vendorData.VendorNumber))
                {
                    erpDataCache.TryGetValue(vendorData.VendorNumber, out erpData);
                    registryDataCache.TryGetValue(vendorData.VendorNumber, out registryData);
                }

                // Run each check
                foreach (var checkType in checkTypes)
                {
                    var check = _config.EnabledCheckTypes.Contains(checkType)
                        ? RunCheck(checkType, vendorData, complianceData, erpData, registryData)
                        : new ComplianceCheck
                        {
                            CheckType = checkType,
                            Status = CheckStatus.Skipped,
                            Message = "This check is turned off in the configuration"
                        };
                    result.Checks.Add(check);

                    if (check.Status == CheckStatus.Fail)
                        result.FailedChecks++;
                    else if (check.Status == CheckStatus.Warning)
                        result.WarningChecks++;
                }

                result.OverallStatus = DetermineOverallStatus(result.Checks);
            }
            catch (Exception ex)
            {
                _tracingService.Trace("Error processing vendor {0}: {1}", vendorId, ex.ToString());
                _logger?.LogError(ex, "BulkComplianceCheck could not check vendor {0}", vendorId);
                result.OverallStatus = CheckStatus.Fail;
                result.ErrorMessage = "This vendor could not be checked. Try again, and contact your administrator if the problem continues.";
                result.FailedChecks = checkTypes.Count;
            }

            return result;
        }

        #region Batch Data Retrieval Methods

        private Dictionary<Guid, VendorData> GetAllVendorData(List<Guid> vendorIds)
        {
            var result = new Dictionary<Guid, VendorData>();

            var query = new QueryExpression("contoso_vendor")
            {
                ColumnSet = new ColumnSet("contoso_vendorid", "contoso_vendornumber", "contoso_vendorname"),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("contoso_vendorid", ConditionOperator.In, vendorIds.Cast<object>().ToArray())
                    }
                }
            };

            var entities = _service.RetrieveMultiple(query);

            foreach (var entity in entities.Entities)
            {
                var vendorId = entity.Id;
                result[vendorId] = new VendorData
                {
                    VendorId = vendorId,
                    VendorNumber = entity.GetAttributeValue<string>("contoso_vendornumber"),
                    VendorName = entity.GetAttributeValue<string>("contoso_vendorname")
                };
            }

            return result;
        }

        private Dictionary<string, ERPVendorData> GetAllERPData(List<string> vendorNumbers)
        {
            var result = new Dictionary<string, ERPVendorData>(StringComparer.OrdinalIgnoreCase);

            if (vendorNumbers == null || vendorNumbers.Count == 0)
                return result;

            try
            {
                var query = new QueryExpression("contoso_erpvendormaster")
                {
                    ColumnSet = new ColumnSet("contoso_name", "contoso_erpstatus"),
                    Criteria = new FilterExpression
                    {
                        Conditions =
                        {
                            new ConditionExpression("contoso_name", ConditionOperator.In, vendorNumbers.Cast<object>().ToArray())
                        }
                    },
                    TopCount = VIRTUAL_TABLE_ROWS
                };

                var entities = _service.RetrieveMultiple(query);

                foreach (var entity in entities.Entities)
                {
                    var vendorNumber = entity.GetAttributeValue<string>("contoso_name");
                    if (!string.IsNullOrEmpty(vendorNumber))
                    {
                        result[vendorNumber] = new ERPVendorData
                        {
                            VendorNumber = vendorNumber,
                            ERPStatus = entity.GetAttributeValue<string>("contoso_erpstatus")
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                _tracingService.Trace("Error batch loading ERP data: {0}", ex.ToString());
                throw new InvalidPluginExecutionException(
                    "The ERP records could not be read, so no vendor was checked. " +
                    "Wait a minute and try again, and contact your administrator if the problem continues.", ex);
            }

            return result;
        }

        private Dictionary<string, ComplianceRegistryData> GetAllRegistryData(List<string> vendorNumbers)
        {
            var result = new Dictionary<string, ComplianceRegistryData>(StringComparer.OrdinalIgnoreCase);

            if (vendorNumbers == null || vendorNumbers.Count == 0)
                return result;

            try
            {
                var query = new QueryExpression("contoso_complianceregistry")
                {
                    ColumnSet = new ColumnSet(
                        "contoso_name",
                        "contoso_samstatus",
                        "contoso_samexpiry",
                        "contoso_oshaviolationcount",
                        "contoso_oshalastinspection",
                        "contoso_debarred"
                    ),
                    Criteria = new FilterExpression
                    {
                        Conditions =
                        {
                            new ConditionExpression("contoso_name", ConditionOperator.In, vendorNumbers.Cast<object>().ToArray())
                        }
                    },
                    TopCount = VIRTUAL_TABLE_ROWS
                };

                var entities = _service.RetrieveMultiple(query);

                foreach (var entity in entities.Entities)
                {
                    var vendorNumber = entity.GetAttributeValue<string>("contoso_name");
                    if (!string.IsNullOrEmpty(vendorNumber))
                    {
                        var record = new ComplianceRegistryData
                        {
                            VendorNumber = vendorNumber,
                            SAMStatus = entity.GetAttributeValue<string>("contoso_samstatus"),
                            SAMExpiry = entity.GetAttributeValue<DateTime?>("contoso_samexpiry"),
                            OSHAViolationCount = entity.GetAttributeValue<int?>("contoso_oshaviolationcount"),
                            OSHALastInspection = entity.GetAttributeValue<DateTime?>("contoso_oshalastinspection"),
                            Debarred = entity.GetAttributeValue<bool?>("contoso_debarred")
                        };

                        // A vendor with two records is debarred when one of them says so
                        if (!result.TryGetValue(vendorNumber, out var earlier) || (record.Debarred == true && earlier.Debarred != true))
                            result[vendorNumber] = record;
                    }
                }
            }
            catch (Exception ex)
            {
                _tracingService.Trace("Error batch loading registry data: {0}", ex.ToString());
                throw new InvalidPluginExecutionException(
                    "The compliance registry could not be read, so no vendor was checked. " +
                    "Wait a minute and try again, and contact your administrator if the problem continues.", ex);
            }

            return result;
        }

        #endregion

        #region Check Methods

        private ComplianceCheck RunCheck(string checkType, VendorData vendor, ComplianceData complianceData, ERPVendorData erpData, ComplianceRegistryData registryData)
        {
            switch (checkType)
            {
                case CheckType.DocumentExpiry:
                    return DocumentExpiryCheck(complianceData);
                case CheckType.SAMStatus:
                    return SAMStatusCheck(vendor, registryData);
                case CheckType.Debarment:
                    return DebarmentCheck(vendor, registryData);
                case CheckType.OSHAViolations:
                    return OSHAViolationsCheck(vendor, registryData);
                case CheckType.ERPStatus:
                    return ERPStatusCheck(vendor, erpData);
                default:
                    throw new ArgumentOutOfRangeException(nameof(checkType), checkType, "Unknown check type");
            }
        }

        private static string NoDataMessage(VendorData vendor, string source)
        {
            return string.IsNullOrEmpty(vendor.VendorNumber)
                ? $"{source} data could not be looked up because the vendor has no vendor number"
                : $"No {source} data available";
        }

        private ComplianceCheck DocumentExpiryCheck(ComplianceData data)
        {
            var check = new ComplianceCheck { CheckType = CheckType.DocumentExpiry };

            if (data == null || data.TotalDocuments == 0)
            {
                check.Status = CheckStatus.Warning;
                check.Message = "No compliance documents on file";
                check.Details["totalDocuments"] = 0;
                return check;
            }

            check.Details["totalDocuments"] = data.TotalDocuments;
            check.Details["currentDocuments"] = data.CurrentDocuments;
            check.Details["expiredDocuments"] = data.ExpiredDocuments;
            check.Details["failedValidationDocuments"] = data.FailedValidationDocuments;
            check.Details["expiringSoonDocuments"] = data.ExpiringSoonDocuments;
            check.Details["missingExpirationDocuments"] = data.MissingExpirationDocuments;

            if (data.ExpiredDocuments > 0 || data.FailedValidationDocuments > 0)
            {
                var problems = new List<string>();
                if (data.ExpiredDocuments > 0)
                    problems.Add($"{data.ExpiredDocuments} expired document(s)");
                if (data.FailedValidationDocuments > 0)
                    problems.Add($"{data.FailedValidationDocuments} document(s) that failed validation");

                check.Status = CheckStatus.Fail;
                check.Message = string.Join(", ", problems);
            }
            else if (data.MissingExpirationDocuments > 0)
            {
                // Documents without expiration dates represent unknown compliance status - treat as warning
                check.Status = CheckStatus.Warning;
                check.Message = $"{data.MissingExpirationDocuments} document(s) missing expiration date - compliance status unknown";
            }
            else if (data.ExpiringSoonDocuments > 0)
            {
                check.Status = CheckStatus.Warning;
                check.Message = $"{data.ExpiringSoonDocuments} document(s) expiring within {_config.DocumentExpiryWarningDays} days";
            }
            else
            {
                check.Status = CheckStatus.Pass;
                check.Message = "All documents current";
            }

            return check;
        }

        private ComplianceCheck SAMStatusCheck(VendorData vendor, ComplianceRegistryData data)
        {
            var check = new ComplianceCheck { CheckType = CheckType.SAMStatus };

            if (data == null)
            {
                check.Status = CheckStatus.Warning;
                check.Message = NoDataMessage(vendor, "SAM.gov");
                return check;
            }

            check.Details["samStatus"] = data.SAMStatus ?? "Unknown";
            check.Details["samExpiry"] = data.SAMExpiry?.ToString("yyyy-MM-dd") ?? "N/A";

            if (string.IsNullOrEmpty(data.SAMStatus))
            {
                check.Status = CheckStatus.Warning;
                check.Message = "SAM status not recorded";
                return check;
            }

            var isAllowed = _config.AllowedSAMStatuses
                .Any(s => string.Equals(s, data.SAMStatus, StringComparison.OrdinalIgnoreCase));

            if (isAllowed)
            {
                check.Status = CheckStatus.Pass;
                check.Message = $"SAM status: {data.SAMStatus}";
            }
            else if (string.Equals(data.SAMStatus, "Expired", StringComparison.OrdinalIgnoreCase))
            {
                check.Status = CheckStatus.Fail;
                check.Message = "SAM.gov registration expired";
            }
            else if (string.Equals(data.SAMStatus, "Inactive", StringComparison.OrdinalIgnoreCase))
            {
                check.Status = CheckStatus.Fail;
                check.Message = "SAM.gov registration inactive";
            }
            else
            {
                check.Status = CheckStatus.Fail;
                check.Message = $"SAM status not in allowed list: {data.SAMStatus}";
            }

            return check;
        }

        private ComplianceCheck DebarmentCheck(VendorData vendor, ComplianceRegistryData data)
        {
            var check = new ComplianceCheck { CheckType = CheckType.Debarment };

            if (data == null)
            {
                check.Status = CheckStatus.Warning;
                check.Message = NoDataMessage(vendor, "debarment");
                return check;
            }

            check.Details["debarred"] = data.Debarred;

            if (data.Debarred == null)
            {
                check.Status = CheckStatus.Warning;
                check.Message = "Debarment status not recorded";
            }
            else if (data.Debarred.Value)
            {
                check.Status = CheckStatus.Fail;
                check.Message = "CRITICAL: Vendor is debarred";
            }
            else
            {
                check.Status = CheckStatus.Pass;
                check.Message = "Not debarred";
            }

            return check;
        }

        private ComplianceCheck OSHAViolationsCheck(VendorData vendor, ComplianceRegistryData data)
        {
            var check = new ComplianceCheck { CheckType = CheckType.OSHAViolations };

            if (data == null)
            {
                check.Status = CheckStatus.Warning;
                check.Message = NoDataMessage(vendor, "OSHA");
                return check;
            }

            var violationCount = data.OSHAViolationCount;
            check.Details["violationCount"] = violationCount;
            check.Details["lastInspection"] = data.OSHALastInspection?.ToString("yyyy-MM-dd") ?? "N/A";

            if (violationCount == null)
            {
                check.Status = CheckStatus.Warning;
                check.Message = "OSHA violations not recorded";
            }
            else if (violationCount > _config.MaxOSHAViolations)
            {
                check.Status = CheckStatus.Fail;
                check.Message = $"{violationCount} OSHA violations (exceeds max of {_config.MaxOSHAViolations})";
            }
            else if (violationCount > _config.OSHAWarningThreshold)
            {
                check.Status = CheckStatus.Warning;
                check.Message = $"{violationCount} OSHA violations (above threshold of {_config.OSHAWarningThreshold})";
            }
            else if (violationCount == 0)
            {
                check.Status = CheckStatus.Pass;
                check.Message = "No OSHA violations";
            }
            else
            {
                check.Status = CheckStatus.Pass;
                check.Message = $"{violationCount} OSHA violation(s) within acceptable range";
            }

            return check;
        }

        private ComplianceCheck ERPStatusCheck(VendorData vendor, ERPVendorData data)
        {
            var check = new ComplianceCheck { CheckType = CheckType.ERPStatus };

            if (data == null)
            {
                check.Status = CheckStatus.Warning;
                check.Message = NoDataMessage(vendor, "ERP");
                return check;
            }

            check.Details["erpStatus"] = data.ERPStatus ?? "Unknown";

            if (string.IsNullOrEmpty(data.ERPStatus))
            {
                check.Status = CheckStatus.Warning;
                check.Message = "ERP status not recorded";
                return check;
            }

            if (string.Equals(data.ERPStatus, "Hold", StringComparison.OrdinalIgnoreCase))
            {
                check.Status = CheckStatus.Fail;
                check.Message = "Vendor on hold in ERP";
            }
            else if (string.Equals(data.ERPStatus, "Inactive", StringComparison.OrdinalIgnoreCase))
            {
                check.Status = CheckStatus.Fail;
                check.Message = "Vendor inactive in ERP";
            }
            else if (string.Equals(data.ERPStatus, "Active", StringComparison.OrdinalIgnoreCase))
            {
                check.Status = CheckStatus.Pass;
                check.Message = "Active in ERP";
            }
            else
            {
                check.Status = CheckStatus.Warning;
                check.Message = $"Unknown ERP status: {data.ERPStatus}";
            }

            return check;
        }

        private string DetermineOverallStatus(List<ComplianceCheck> checks)
        {
            if (checks.Any(c => c.Status == CheckStatus.Fail))
                return CheckStatus.Fail;

            // A check that did not run is not a pass
            if (checks.Any(c => c.Status == CheckStatus.Warning || c.Status == CheckStatus.Skipped))
                return CheckStatus.Warning;

            return CheckStatus.Pass;
        }

        #endregion
    }
}
