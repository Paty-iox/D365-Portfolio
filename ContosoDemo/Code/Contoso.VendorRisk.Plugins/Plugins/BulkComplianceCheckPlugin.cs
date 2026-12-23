using System;
using System.Collections.Generic;
using System.Linq;
using Contoso.VendorRisk.Plugins.Models;
using Contoso.VendorRisk.Plugins.Services;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;
using Newtonsoft.Json;

namespace Contoso.VendorRisk.Plugins.Plugins
{
    public class BulkComplianceCheckPlugin : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var tracingService = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var logger = (ILogger)serviceProvider.GetService(typeof(ILogger));
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var serviceFactory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = serviceFactory.CreateOrganizationService(context.UserId);

            tracingService.Trace("BulkComplianceCheckPlugin started");

            try
            {
                var input = new BulkComplianceInput
                {
                    VendorIds = ParseVendorIds(context, tracingService),
                    CheckTypes = ParseCheckTypes(context, tracingService),
                    FailFast = OptionalInput.GetBoolean(context, "FailFast")
                };

                tracingService.Trace("Input - VendorCount: {0}, CheckTypes: {1}, FailFast: {2}",
                    input.VendorIds.Count,
                    input.CheckTypes.Count > 0 ? string.Join(", ", input.CheckTypes) : "All",
                    input.FailFast);

                var bulkService = new BulkComplianceService(service, tracingService, logger);
                var result = bulkService.ExecuteBulkCheck(input);

                // Core result counts
                context.OutputParameters["TotalVendors"] = result.TotalVendors;
                context.OutputParameters["PassedCount"] = result.PassedCount;
                context.OutputParameters["FailedCount"] = result.FailedCount;
                context.OutputParameters["Results"] = JsonConvert.SerializeObject(result.Results);
                context.OutputParameters["ExecutionTimeMs"] = (int)result.ExecutionTimeMs;

                // FailFast and processing diagnostics
                context.OutputParameters["RequestedCount"] = result.RequestedCount;
                context.OutputParameters["ProcessedCount"] = result.ProcessedCount;
                context.OutputParameters["FailFastTriggered"] = result.FailFastTriggered;
                context.OutputParameters["SkippedVendorIds"] = JsonConvert.SerializeObject(result.SkippedVendorIds);

                // Configuration observability
                context.OutputParameters["ConfigSource"] = result.ConfigSource ?? string.Empty;
                context.OutputParameters["ConfigWarning"] = result.ConfigWarning ?? string.Empty;

                tracingService.Trace("BulkComplianceCheckPlugin completed - Requested: {0}, Processed: {1}, FailFast: {2}, ConfigSource: {3}",
                    result.RequestedCount, result.ProcessedCount, result.FailFastTriggered, result.ConfigSource);
            }
            catch (InvalidPluginExecutionException ex)
            {
                // Without an inner exception it is a refused input, or a failure that is logged already
                if (ex.InnerException != null)
                    logger?.LogError(ex.InnerException, "BulkComplianceCheck stopped: {0}", ex.Message);
                throw;
            }
            catch (Exception ex)
            {
                tracingService.Trace("Error: {0}", ex.ToString());
                logger?.LogError(ex, "BulkComplianceCheck failed");
                throw new InvalidPluginExecutionException("The compliance check could not be completed. Try again, and contact your administrator if the problem continues.", ex);
            }
        }

        private List<Guid> ParseVendorIds(IPluginExecutionContext context, ITracingService tracingService)
        {
            if (!context.InputParameters.Contains("VendorIds"))
                throw new InvalidPluginExecutionException("VendorIds is required.");

            var value = context.InputParameters["VendorIds"];
            if (value == null || (value is string s && string.IsNullOrWhiteSpace(s)))
                throw new InvalidPluginExecutionException("VendorIds cannot be null or empty.");

            var vendorIdsJson = value as string;
            if (vendorIdsJson == null)
                throw new InvalidPluginExecutionException("VendorIds must be a JSON array of vendor GUIDs, sent as text.");

            try
            {
                var guidStrings = JsonConvert.DeserializeObject<List<string>>(vendorIdsJson);
                if (guidStrings == null || guidStrings.Count == 0)
                    throw new InvalidPluginExecutionException("VendorIds array cannot be empty.");

                var guids = new List<Guid>();
                foreach (var guidString in guidStrings)
                {
                    if (Guid.TryParse(guidString, out var guid) && guid != Guid.Empty)
                    {
                        guids.Add(guid);
                    }
                    else
                    {
                        throw new InvalidPluginExecutionException($"Invalid GUID format in VendorIds: '{guidString}'");
                    }
                }

                tracingService.Trace("Parsed {0} vendor GUIDs", guids.Count);

                // A vendor that is listed twice is checked and counted once
                return guids.Distinct().ToList();
            }
            catch (JsonException ex)
            {
                tracingService.Trace("VendorIds is not readable: {0}", ex.ToString());
                throw new InvalidPluginExecutionException("VendorIds must be a JSON array of vendor GUIDs.");
            }
        }

        private List<string> ParseCheckTypes(IPluginExecutionContext context, ITracingService tracingService)
        {
            if (!context.InputParameters.Contains("CheckTypes"))
                return new List<string>();

            var checkTypesJson = context.InputParameters["CheckTypes"]?.ToString();
            if (string.IsNullOrWhiteSpace(checkTypesJson))
                return new List<string>();

            try
            {
                var checkTypes = JsonConvert.DeserializeObject<List<string>>(checkTypesJson);
                if (checkTypes == null)
                    return new List<string>();

                var unknown = checkTypes.Where(name => CheckType.Find(name) == null).ToList();
                if (unknown.Count > 0)
                {
                    throw new InvalidPluginExecutionException(
                        $"CheckTypes contains unknown values: {string.Join(", ", unknown)}. Use {string.Join(", ", CheckType.All)}.");
                }

                return checkTypes.Select(CheckType.Find).Distinct().ToList();
            }
            catch (JsonException ex)
            {
                tracingService.Trace("CheckTypes is not readable: {0}", ex.ToString());
                throw new InvalidPluginExecutionException($"CheckTypes must be a JSON array of names from this list: {string.Join(", ", CheckType.All)}.");
            }
        }
    }
}
