using System;
using System.Globalization;
using Contoso.VendorRisk.Plugins.Models;
using Contoso.VendorRisk.Plugins.Services;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;
using Newtonsoft.Json;

namespace Contoso.VendorRisk.Plugins.Plugins
{
    public class CalculateVendorRiskScorePlugin : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var tracingService = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var logger = (ILogger)serviceProvider.GetService(typeof(ILogger));
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var serviceFactory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = serviceFactory.CreateOrganizationService(context.UserId);

            tracingService.Trace("CalculateVendorRiskScorePlugin started");

            try
            {
                var input = new RiskCalculationInput
                {
                    VendorId = GetVendorId(context),
                    AssessmentDate = GetAssessmentDate(context),
                    IncludeHistoricalTrend = OptionalInput.GetBoolean(context, "IncludeHistoricalTrend")
                };

                tracingService.Trace("Input - VendorId: {0}, Date: {1}, IncludeHistory: {2}",
                    input.VendorId, input.AssessmentDate, input.IncludeHistoricalTrend);

                var calculator = new RiskCalculationService(service, tracingService, logger);
                var result = calculator.CalculateRisk(input);

                // Core risk assessment outputs
                context.OutputParameters["RiskScore"] = result.RiskScore;
                context.OutputParameters["RiskCategory"] = result.RiskCategory;
                context.OutputParameters["RiskFactors"] = JsonConvert.SerializeObject(result.RiskFactors);
                context.OutputParameters["NextReviewDate"] = result.NextReviewDate;

                // Component scores
                context.OutputParameters["ComplianceScore"] = result.ComplianceScore;
                context.OutputParameters["PaymentScore"] = result.PaymentScore;
                context.OutputParameters["TenureScore"] = result.TenureScore;
                context.OutputParameters["DocumentationScore"] = result.DocumentationScore;

                // Previous assessment comparison (use default values if no previous assessment exists)
                context.OutputParameters["PreviousRiskScore"] = result.PreviousRiskScore ?? 0m;
                context.OutputParameters["PreviousRiskCategory"] = result.PreviousRiskCategory ?? string.Empty;
                context.OutputParameters["ScoreChange"] = result.ScoreChange ?? 0m;

                // Recommendations
                context.OutputParameters["Recommendations"] = JsonConvert.SerializeObject(result.Recommendations);

                // Configuration observability
                context.OutputParameters["ConfigSource"] = result.ConfigSource ?? string.Empty;
                context.OutputParameters["ConfigWarning"] = result.ConfigWarning ?? string.Empty;

                tracingService.Trace("CalculateVendorRiskScorePlugin completed successfully - Score: {0}, Category: {1}, Recommendations: {2}, ConfigSource: {3}",
                    result.RiskScore, result.RiskCategory, result.Recommendations.Count, result.ConfigSource);
            }
            catch (InvalidPluginExecutionException ex)
            {
                // Without an inner exception it is a refused input, or a failure that is logged already
                if (ex.InnerException != null)
                    logger?.LogError(ex.InnerException, "CalculateVendorRiskScore stopped: {0}", ex.Message);
                throw;
            }
            catch (Exception ex)
            {
                tracingService.Trace("Error: {0}", ex.ToString());
                logger?.LogError(ex, "CalculateVendorRiskScore failed");
                throw new InvalidPluginExecutionException("The risk score could not be calculated. Try again, and contact your administrator if the problem continues.", ex);
            }
        }

        private Guid GetVendorId(IPluginExecutionContext context)
        {
            if (!context.InputParameters.Contains("VendorId"))
                throw new InvalidPluginExecutionException("VendorId is required.");

            var value = context.InputParameters["VendorId"];
            if (value == null)
                throw new InvalidPluginExecutionException("VendorId cannot be null.");

            Guid vendorId;
            if (value is Guid guidValue)
                vendorId = guidValue;
            else if (!(value is string stringValue) || !Guid.TryParse(stringValue, out vendorId))
                throw new InvalidPluginExecutionException($"VendorId '{value}' is not a valid GUID.");

            if (vendorId == Guid.Empty)
                throw new InvalidPluginExecutionException("VendorId cannot be an empty GUID.");

            return vendorId;
        }

        private DateTime GetAssessmentDate(IPluginExecutionContext context)
        {
            if (!context.InputParameters.Contains("AssessmentDate"))
                return DateTime.UtcNow;

            var value = context.InputParameters["AssessmentDate"];
            if (value == null)
                return DateTime.UtcNow;

            DateTime assessmentDate;
            if (value is DateTime dateValue)
                assessmentDate = dateValue;
            else if (!(value is string stringValue) || !DateTime.TryParse(stringValue, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out assessmentDate))
                throw new InvalidPluginExecutionException($"AssessmentDate '{value}' is not a valid date. Use a format such as 2026-03-31.");

            // A date the caller leaves out can arrive as the minimum value, moved by a time zone or not
            if (assessmentDate.Year == 1)
                return DateTime.UtcNow;

            if (assessmentDate.Year < 2000 || assessmentDate.Year > 2100)
                throw new InvalidPluginExecutionException("AssessmentDate must be between the years 2000 and 2100.");

            return assessmentDate;
        }
    }
}
