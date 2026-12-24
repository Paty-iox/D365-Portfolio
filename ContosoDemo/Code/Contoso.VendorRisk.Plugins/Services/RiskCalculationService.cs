using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using Contoso.VendorRisk.Plugins.Models;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;
using Microsoft.Xrm.Sdk.Query;

namespace Contoso.VendorRisk.Plugins.Services
{
    public class RiskCalculationService
    {
        private readonly IOrganizationService _service;
        private readonly ITracingService _tracingService;
        private readonly ILogger _logger;
        private readonly RiskScoringConfig _config;
        private readonly string _configSource;
        private readonly string _configWarning;

        private const int RISK_SCORING_CONFIG_TYPE = 100000000;

        public RiskCalculationService(IOrganizationService service, ITracingService tracingService, ILogger logger)
        {
            _service = service;
            _tracingService = tracingService;
            _logger = logger;

            var config = ApiConfig<RiskScoringConfig>.Load(service, tracingService, RISK_SCORING_CONFIG_TYPE, "Risk Scoring");
            _config = config.Settings;
            _configSource = config.Source;
            _configWarning = config.Warning;
        }

        public string ConfigSource => _configSource;
        public string ConfigWarning => _configWarning;

        public RiskCalculationResult CalculateRisk(RiskCalculationInput input)
        {
            _tracingService.Trace("Starting risk calculation for Vendor: {0}", input.VendorId);
            _tracingService.Trace("Using weights - Compliance: {0}, Payment: {1}, Tenure: {2}, Doc: {3}",
                _config.Weights.Compliance, _config.Weights.Payment, _config.Weights.Tenure, _config.Weights.Documentation);

            var result = new RiskCalculationResult();

            var vendorData = GetVendorData(input.VendorId);
            if (vendorData == null)
            {
                throw new InvalidPluginExecutionException($"Vendor with ID {input.VendorId} not found.");
            }

            _tracingService.Trace("Vendor found: {0} ({1})", vendorData.VendorName, vendorData.VendorNumber ?? "NO VENDOR NUMBER");

            var complianceData = ComplianceDocuments.CountByVendor(
                _service, new[] { input.VendorId }, input.AssessmentDate.Date, _config.DocumentExpiryWarningDays ?? 30)[input.VendorId];
            _tracingService.Trace("Compliance: {0} total, {1} current, {2} expired, {3} failed validation, {4} missing expiry date",
                complianceData.TotalDocuments, complianceData.CurrentDocuments, complianceData.ExpiredDocuments,
                complianceData.FailedValidationDocuments, complianceData.MissingExpirationDocuments);

            ERPVendorData erpData = null;
            ComplianceRegistryData registryData = null;
            decimal missingVendorNumberPenalty = 0m;

            if (string.IsNullOrEmpty(vendorData.VendorNumber))
            {
                _tracingService.Trace("Vendor has no VendorNumber - skipping ERP and Registry lookups");
                missingVendorNumberPenalty = _config.Deductions.MissingVendorNumber ?? 0;
                result.RiskFactors.Add(new RiskFactor
                {
                    Category = "Data Quality",
                    Factor = "Missing Vendor Number",
                    Impact = "Negative",
                    ScoreImpact = -missingVendorNumberPenalty,
                    Details = "Vendor record is missing VendorNumber - unable to retrieve ERP and compliance registry data"
                });
            }
            else
            {
                erpData = GetERPVendorData(vendorData.VendorNumber);
                registryData = GetComplianceRegistryData(vendorData.VendorNumber);

                if (registryData == null)
                {
                    result.RiskFactors.Add(new RiskFactor
                    {
                        Category = "Compliance",
                        Factor = "No Registry Data",
                        Impact = "Negative",
                        ScoreImpact = 0,
                        Details = "No compliance registry record - debarment, SAM.gov status and OSHA violations are unknown"
                    });
                }
            }

            _tracingService.Trace("ERP Data: Avg Days to Pay = {0}", erpData?.AvgDaysToPay ?? 0);
            _tracingService.Trace("Registry: SAM Status = {0}, Debarred = {1}",
                registryData?.SAMStatus ?? "N/A", registryData?.Debarred?.ToString() ?? "N/A");

            var complianceScore = CalculateComplianceScore(complianceData, registryData, result.RiskFactors);
            var paymentScore = CalculatePaymentScore(erpData, result.RiskFactors);
            var tenureScore = CalculateTenureScore(vendorData, result.RiskFactors, input.AssessmentDate);
            var documentationScore = CalculateDocumentationScore(complianceData, result.RiskFactors);

            // Store component scores in result
            result.ComplianceScore = Math.Round(complianceScore, 2);
            result.PaymentScore = Math.Round(paymentScore, 2);
            result.TenureScore = Math.Round(tenureScore, 2);
            result.DocumentationScore = Math.Round(documentationScore, 2);

            _tracingService.Trace("Scores - Compliance: {0}, Payment: {1}, Tenure: {2}, Documentation: {3}",
                complianceScore, paymentScore, tenureScore, documentationScore);

            var weightedScore =
                (complianceScore * (_config.Weights.Compliance ?? 0)) +
                (paymentScore * (_config.Weights.Payment ?? 0)) +
                (tenureScore * (_config.Weights.Tenure ?? 0)) +
                (documentationScore * (_config.Weights.Documentation ?? 0));

            // Apply missing vendor number penalty to health score
            var healthScore = Math.Max(Math.Round(weightedScore - missingVendorNumberPenalty, 2), 0);

            // Invert: convert health score (higher=safer) to risk score (higher=riskier)
            var riskScore = Math.Max(Math.Min(Math.Round(100m - healthScore, 2), 100m), 0m);

            // CRITICAL: Debarred vendors must have RiskScore forced to 100 (maximum risk)
            // This ensures downstream systems using numeric scores treat debarred vendors as highest risk
            if (registryData?.Debarred == true)
            {
                _tracingService.Trace("Vendor is DEBARRED - forcing RiskScore to 100 (was {0})", riskScore);
                result.RiskScore = 100;
            }
            else
            {
                result.RiskScore = riskScore;
            }

            result.RiskCategory = DetermineRiskCategory(result.RiskScore, registryData);
            result.NextReviewDate = CalculateNextReviewDate(result.RiskCategory, input.AssessmentDate);

            // Get previous assessment for comparison
            var previousAssessment = input.IncludeHistoricalTrend ? GetPreviousAssessment(input.VendorId, input.AssessmentDate) : null;
            if (previousAssessment != null)
            {
                result.PreviousRiskScore = previousAssessment.RiskScore;
                result.PreviousRiskCategory = previousAssessment.RiskCategory;
                result.ScoreChange = result.RiskScore - previousAssessment.RiskScore;
                _tracingService.Trace("Previous assessment found - Score: {0}, Category: {1}, Change: {2}",
                    previousAssessment.RiskScore, previousAssessment.RiskCategory, result.ScoreChange);
            }
            else if (input.IncludeHistoricalTrend)
            {
                _tracingService.Trace("No previous assessment found for vendor");
            }

            // Generate recommendations based on risk factors
            result.Recommendations = GenerateRecommendations(result.RiskFactors, complianceData, registryData, erpData);
            _tracingService.Trace("Generated {0} recommendations", result.Recommendations.Count);

            // Include configuration observability info
            result.ConfigSource = _configSource;
            result.ConfigWarning = _configWarning;

            _tracingService.Trace("Final Score: {0}, Category: {1}", result.RiskScore, result.RiskCategory);

            return result;
        }

        private VendorData GetVendorData(Guid vendorId)
        {
            try
            {
                var entity = _service.Retrieve("contoso_vendor", vendorId, new ColumnSet(
                    "contoso_vendornumber",
                    "contoso_vendorname",
                    "contoso_yearsinbusiness",
                    "contoso_onboardingdate",
                    "contoso_riskcategory"
                ));

                return new VendorData
                {
                    VendorId = vendorId,
                    VendorNumber = entity.GetAttributeValue<string>("contoso_vendornumber"),
                    VendorName = entity.GetAttributeValue<string>("contoso_vendorname"),
                    YearsInBusiness = entity.GetAttributeValue<int?>("contoso_yearsinbusiness"),
                    OnboardingDate = entity.GetAttributeValue<DateTime?>("contoso_onboardingdate"),
                    RiskCategoryValue = entity.GetAttributeValue<OptionSetValue>("contoso_riskcategory")?.Value
                };
            }
            catch (FaultException<OrganizationServiceFault> ex) when (ex.Detail?.ErrorCode == -2147220969)
            {
                _tracingService.Trace("Vendor not found: {0}", vendorId);
                return null;
            }
        }

        private ERPVendorData GetERPVendorData(string vendorNumber)
        {
            if (string.IsNullOrEmpty(vendorNumber)) return null;

            try
            {
                var query = new QueryExpression("contoso_erpvendormaster")
                {
                    ColumnSet = new ColumnSet(
                        "contoso_name",
                        "contoso_paymentterms",
                        "contoso_creditlimit",
                        "contoso_ytdpurchases",
                        "contoso_openpocount",
                        "contoso_openpovalue",
                        "contoso_avgdaystopay",
                        "contoso_lastpaymentdate",
                        "contoso_erpstatus"
                    ),
                    Criteria = new FilterExpression
                    {
                        Conditions =
                        {
                            new ConditionExpression("contoso_name", ConditionOperator.Equal, vendorNumber)
                        }
                    },
                    TopCount = 1
                };

                var results = _service.RetrieveMultiple(query);
                if (results.Entities.Count == 0)
                {
                    _tracingService.Trace("No ERP data found for vendor: {0}", vendorNumber);
                    return null;
                }

                var entity = results.Entities[0];
                return new ERPVendorData
                {
                    VendorNumber = entity.GetAttributeValue<string>("contoso_name"),
                    PaymentTerms = entity.GetAttributeValue<string>("contoso_paymentterms"),
                    CreditLimit = entity.GetAttributeValue<decimal?>("contoso_creditlimit"),
                    YtdPurchases = entity.GetAttributeValue<decimal?>("contoso_ytdpurchases"),
                    OpenPOCount = entity.GetAttributeValue<int?>("contoso_openpocount"),
                    OpenPOValue = entity.GetAttributeValue<decimal?>("contoso_openpovalue"),
                    AvgDaysToPay = entity.GetAttributeValue<int?>("contoso_avgdaystopay"),
                    LastPaymentDate = entity.GetAttributeValue<DateTime?>("contoso_lastpaymentdate"),
                    ERPStatus = entity.GetAttributeValue<string>("contoso_erpstatus")
                };
            }
            catch (Exception ex)
            {
                throw LookupFailed(ex, $"The ERP record for vendor {vendorNumber} could not be read, so no risk score was calculated.");
            }
        }

        private ComplianceRegistryData GetComplianceRegistryData(string vendorNumber)
        {
            if (string.IsNullOrEmpty(vendorNumber)) return null;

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
                            new ConditionExpression("contoso_name", ConditionOperator.Equal, vendorNumber)
                        }
                    }
                };

                var results = _service.RetrieveMultiple(query);
                if (results.Entities.Count == 0)
                {
                    _tracingService.Trace("No compliance registry data found for vendor: {0}", vendorNumber);
                    return null;
                }

                // A vendor with two records is debarred when one of them says so
                var entity = results.Entities.FirstOrDefault(row => row.GetAttributeValue<bool?>("contoso_debarred") == true)
                    ?? results.Entities[0];
                return new ComplianceRegistryData
                {
                    VendorNumber = entity.GetAttributeValue<string>("contoso_name"),
                    SAMStatus = entity.GetAttributeValue<string>("contoso_samstatus"),
                    SAMExpiry = entity.GetAttributeValue<DateTime?>("contoso_samexpiry"),
                    OSHAViolationCount = entity.GetAttributeValue<int?>("contoso_oshaviolationcount"),
                    OSHALastInspection = entity.GetAttributeValue<DateTime?>("contoso_oshalastinspection"),
                    Debarred = entity.GetAttributeValue<bool?>("contoso_debarred")
                };
            }
            catch (Exception ex)
            {
                throw LookupFailed(ex, $"The compliance registry could not be read for vendor {vendorNumber}, so debarment and SAM status could not be checked and no risk score was calculated.");
            }
        }

        /// <summary>Status 503 makes a calling flow try again, which gives a paused database the time to start.</summary>
        private InvalidPluginExecutionException LookupFailed(Exception error, string message)
        {
            _tracingService.Trace("{0} {1}", message, error.ToString());
            _logger?.LogError(error, "CalculateVendorRiskScore stopped: {0}", message);
            return new InvalidPluginExecutionException(
                message + " Wait a minute and try again, and contact your administrator if the problem continues.",
                PluginHttpStatusCode.ServiceUnavailable);
        }

        private decimal CalculateComplianceScore(ComplianceData compliance, ComplianceRegistryData registry, List<RiskFactor> factors)
        {
            decimal score = 100m;
            var warningDays = _config.DocumentExpiryWarningDays ?? 30;

            // Expired documents and those that failed validation share one maximum
            var deductionLeft = _config.Deductions.ExpiredDocumentMax ?? 0;

            if (compliance.ExpiredDocuments > 0)
            {
                var deduction = Math.Min(compliance.ExpiredDocuments * (_config.Deductions.ExpiredDocumentPer ?? 0), deductionLeft);
                deductionLeft -= deduction;
                score -= deduction;
                factors.Add(new RiskFactor
                {
                    Category = "Compliance",
                    Factor = "Expired Documents",
                    Impact = "Negative",
                    ScoreImpact = -deduction,
                    Details = $"{compliance.ExpiredDocuments} expired document(s)"
                });
            }

            if (compliance.FailedValidationDocuments > 0)
            {
                var deduction = Math.Min(compliance.FailedValidationDocuments * (_config.Deductions.ExpiredDocumentPer ?? 0), deductionLeft);
                score -= deduction;
                factors.Add(new RiskFactor
                {
                    Category = "Compliance",
                    Factor = "Failed Validation",
                    Impact = "Negative",
                    ScoreImpact = -deduction,
                    Details = $"{compliance.FailedValidationDocuments} document(s) that failed validation"
                });
            }

            // Documents with missing expiration dates represent unknown compliance status - treat as warning
            if (compliance.MissingExpirationDocuments > 0)
            {
                // Apply half the per-document expired penalty for missing expiration dates
                var perDocPenalty = (_config.Deductions.ExpiredDocumentPer ?? 0) / 2;
                var deduction = Math.Min(compliance.MissingExpirationDocuments * perDocPenalty, (_config.Deductions.ExpiredDocumentMax ?? 0) / 2);
                score -= deduction;
                factors.Add(new RiskFactor
                {
                    Category = "Compliance",
                    Factor = "Missing Expiration Dates",
                    Impact = "Negative",
                    ScoreImpact = -deduction,
                    Details = $"{compliance.MissingExpirationDocuments} document(s) missing expiration date - compliance status unknown"
                });
            }

            if (compliance.ExpiringSoonDocuments > 0)
            {
                var deduction = Math.Min(compliance.ExpiringSoonDocuments * (_config.Deductions.ExpiringSoonPer ?? 0), _config.Deductions.ExpiringSoonMax ?? 0);
                score -= deduction;
                factors.Add(new RiskFactor
                {
                    Category = "Compliance",
                    Factor = "Documents Expiring Soon",
                    Impact = "Negative",
                    ScoreImpact = -deduction,
                    Details = $"{compliance.ExpiringSoonDocuments} document(s) expiring within {warningDays} days"
                });
            }

            if (registry != null)
            {
                if (registry.Debarred == true)
                {
                    score = 0;
                    factors.Add(new RiskFactor
                    {
                        Category = "Compliance",
                        Factor = "Debarred",
                        Impact = "Negative",
                        ScoreImpact = -(_config.Deductions.Debarred ?? 0),
                        Details = "Vendor is debarred - critical risk"
                    });
                }
                else if (!string.Equals(registry.SAMStatus, "Active", StringComparison.OrdinalIgnoreCase))
                {
                    var deduction = string.Equals(registry.SAMStatus, "Expired", StringComparison.OrdinalIgnoreCase)
                        ? (_config.Deductions.SamExpired ?? 0)
                        : (_config.Deductions.SamInactive ?? 0);
                    score -= deduction;
                    factors.Add(new RiskFactor
                    {
                        Category = "Compliance",
                        Factor = "SAM Status",
                        Impact = "Negative",
                        ScoreImpact = -deduction,
                        Details = $"SAM.gov status is {(string.IsNullOrWhiteSpace(registry.SAMStatus) ? "not recorded" : registry.SAMStatus)}"
                    });
                }

                if (registry.Debarred == null || registry.OSHAViolationCount == null)
                {
                    var unknown = registry.Debarred != null ? "OSHA violations are"
                        : registry.OSHAViolationCount != null ? "Debarment is"
                        : "Debarment and OSHA violations are";
                    factors.Add(new RiskFactor
                    {
                        Category = "Compliance",
                        Factor = "Incomplete Registry Data",
                        Impact = "Negative",
                        ScoreImpact = 0,
                        Details = $"{unknown} not recorded in the compliance registry"
                    });
                }

                if (registry.OSHAViolationCount.HasValue && registry.OSHAViolationCount > 0)
                {
                    var deduction = Math.Min(registry.OSHAViolationCount.Value * (_config.Deductions.OshaViolationPer ?? 0), _config.Deductions.OshaViolationMax ?? 0);
                    score -= deduction;
                    factors.Add(new RiskFactor
                    {
                        Category = "Compliance",
                        Factor = "OSHA Violations",
                        Impact = "Negative",
                        ScoreImpact = -deduction,
                        Details = $"{registry.OSHAViolationCount} OSHA violation(s) on record"
                    });
                }
            }

            return Math.Max(score, 0);
        }

        private decimal CalculatePaymentScore(ERPVendorData erp, List<RiskFactor> factors)
        {
            decimal score = 100m;

            if (erp == null)
            {
                // No ERP data reduces score from 100 to 70 (30-point penalty)
                var penalty = 30m;
                factors.Add(new RiskFactor
                {
                    Category = "Payment",
                    Factor = "No ERP Data",
                    Impact = "Negative",
                    ScoreImpact = -penalty,
                    Details = "No ERP payment history available - cannot verify payment behavior"
                });
                return 100m - penalty;
            }

            if (erp.AvgDaysToPay.HasValue)
            {
                var avgDays = erp.AvgDaysToPay.Value;
                if (avgDays <= 30)
                {
                    factors.Add(new RiskFactor
                    {
                        Category = "Payment",
                        Factor = "Payment Timeliness",
                        Impact = "Positive",
                        ScoreImpact = 0,
                        Details = $"Excellent - Average {avgDays} days to pay"
                    });
                }
                else if (avgDays <= 45)
                {
                    var deduction = _config.Deductions.PaymentSlow45 ?? 0;
                    score -= deduction;
                    factors.Add(new RiskFactor
                    {
                        Category = "Payment",
                        Factor = "Payment Timeliness",
                        Impact = "Negative",
                        ScoreImpact = -deduction,
                        Details = $"Slightly slow - Average {avgDays} days to pay"
                    });
                }
                else if (avgDays <= 60)
                {
                    var deduction = _config.Deductions.PaymentSlow60 ?? 0;
                    score -= deduction;
                    factors.Add(new RiskFactor
                    {
                        Category = "Payment",
                        Factor = "Payment Timeliness",
                        Impact = "Negative",
                        ScoreImpact = -deduction,
                        Details = $"Slow payer - Average {avgDays} days to pay"
                    });
                }
                else
                {
                    var deduction = _config.Deductions.PaymentSlow60Plus ?? 0;
                    score -= deduction;
                    factors.Add(new RiskFactor
                    {
                        Category = "Payment",
                        Factor = "Payment Timeliness",
                        Impact = "Negative",
                        ScoreImpact = -deduction,
                        Details = $"Very slow payer - Average {avgDays} days to pay"
                    });
                }
            }
            else
            {
                // ERP record exists but no payment history data - cannot verify payment behavior
                // Apply a moderate penalty (15 points) since we can't confirm good payment behavior
                var penalty = 15m;
                score -= penalty;
                factors.Add(new RiskFactor
                {
                    Category = "Payment",
                    Factor = "Missing Payment History",
                    Impact = "Negative",
                    ScoreImpact = -penalty,
                    Details = "ERP record exists but payment history (AvgDaysToPay) is missing - cannot verify payment behavior"
                });
            }

            if (string.Equals(erp.ERPStatus, "Hold", StringComparison.OrdinalIgnoreCase))
            {
                var deduction = _config.Deductions.ErpOnHold ?? 0;
                score -= deduction;
                factors.Add(new RiskFactor
                {
                    Category = "Payment",
                    Factor = "ERP Status",
                    Impact = "Negative",
                    ScoreImpact = -deduction,
                    Details = "Vendor is on hold in ERP system"
                });
            }

            return Math.Max(score, 0);
        }

        private decimal CalculateTenureScore(VendorData vendor, List<RiskFactor> factors, DateTime assessmentDate)
        {
            // Use YearsInBusiness if available, otherwise calculate from OnboardingDate
            int years;

            if (vendor.YearsInBusiness.HasValue)
            {
                years = Math.Max(vendor.YearsInBusiness.Value, 0);
            }
            else if (vendor.OnboardingDate.HasValue)
            {
                years = GetFullYears(vendor.OnboardingDate.Value.Date, assessmentDate.Date);
                _tracingService.Trace("YearsInBusiness not set - derived {0} years from OnboardingDate", years);
            }
            else
            {
                var unknownScore = _config.TenureScores.New?.Score ?? 40m;
                factors.Add(new RiskFactor
                {
                    Category = "Tenure",
                    Factor = "Missing Tenure Data",
                    Impact = "Negative",
                    ScoreImpact = unknownScore - 50m,
                    Details = "Years in business and onboarding date are both empty - scored like a new business"
                });
                return unknownScore;
            }

            var establishedYears = _config.TenureScores.Established?.Years ?? 10;
            var establishedScore = _config.TenureScores.Established?.Score ?? 100m;
            var matureYears = _config.TenureScores.Mature?.Years ?? 5;
            var matureScore = _config.TenureScores.Mature?.Score ?? 85m;
            var growingYears = _config.TenureScores.Growing?.Years ?? 2;
            var growingScore = _config.TenureScores.Growing?.Score ?? 65m;
            var newScore = _config.TenureScores.New?.Score ?? 40m;

            if (years >= establishedYears)
            {
                factors.Add(new RiskFactor
                {
                    Category = "Tenure",
                    Factor = "Years in Business",
                    Impact = "Positive",
                    ScoreImpact = establishedScore - 50m,
                    Details = $"Established business - {years} years"
                });
                return establishedScore;
            }
            else if (years >= matureYears)
            {
                factors.Add(new RiskFactor
                {
                    Category = "Tenure",
                    Factor = "Years in Business",
                    Impact = "Positive",
                    ScoreImpact = matureScore - 50m,
                    Details = $"Mature business - {years} years"
                });
                return matureScore;
            }
            else if (years >= growingYears)
            {
                factors.Add(new RiskFactor
                {
                    Category = "Tenure",
                    Factor = "Years in Business",
                    Impact = "Neutral",
                    ScoreImpact = growingScore - 50m,
                    Details = $"Growing business - {years} years"
                });
                return growingScore;
            }
            else
            {
                factors.Add(new RiskFactor
                {
                    Category = "Tenure",
                    Factor = "Years in Business",
                    Impact = "Negative",
                    ScoreImpact = newScore - 50m,
                    Details = $"New business - {years} years (higher risk)"
                });
                return newScore;
            }
        }

        private static int GetFullYears(DateTime start, DateTime end)
        {
            var years = end.Year - start.Year;
            if (start > end.AddYears(-years))
                years--;

            return Math.Max(years, 0);
        }

        private decimal CalculateDocumentationScore(ComplianceData compliance, List<RiskFactor> factors)
        {
            if (compliance.TotalDocuments == 0)
            {
                var deduction = _config.Deductions.NoDocuments ?? 0;
                factors.Add(new RiskFactor
                {
                    Category = "Documentation",
                    Factor = "No Documents",
                    Impact = "Negative",
                    ScoreImpact = -deduction,
                    Details = "No compliance documents on file"
                });
                return 100m - deduction;
            }

            var completenessRatio = (decimal)compliance.CurrentDocuments / Math.Max(compliance.TotalDocuments, 1);
            var score = completenessRatio * 100m;

            var impact = score >= 80 ? "Positive" : score >= 50 ? "Neutral" : "Negative";
            factors.Add(new RiskFactor
            {
                Category = "Documentation",
                Factor = "Completeness",
                Impact = impact,
                ScoreImpact = Math.Round(score - 70m, 2),
                Details = $"{compliance.CurrentDocuments} of {compliance.TotalDocuments} documents current ({completenessRatio:P0})"
            });

            return score;
        }

        private string DetermineRiskCategory(decimal score, ComplianceRegistryData registry)
        {
            if (registry?.Debarred == true)
                return "Critical";

            if (score >= (_config.Thresholds.Critical ?? 80m)) return "Critical";
            if (score >= (_config.Thresholds.High ?? 60m)) return "High";
            if (score >= (_config.Thresholds.Medium ?? 40m)) return "Medium";
            return "Low";
        }

        private DateTime CalculateNextReviewDate(string riskCategory, DateTime assessmentDate)
        {
            switch (riskCategory)
            {
                case "Critical":
                    return assessmentDate.AddDays(_config.ReviewDays.Critical ?? 7);
                case "High":
                    return assessmentDate.AddDays(_config.ReviewDays.High ?? 30);
                case "Medium":
                    return assessmentDate.AddDays(_config.ReviewDays.Medium ?? 90);
                case "Low":
                default:
                    return assessmentDate.AddDays(_config.ReviewDays.Low ?? 180);
            }
        }

        private PreviousAssessmentData GetPreviousAssessment(Guid vendorId, DateTime currentAssessmentDate)
        {
            // Query for the most recent assessment BEFORE the current assessment date
            var query = new QueryExpression("contoso_riskassessment")
            {
                ColumnSet = new ColumnSet(
                    "contoso_riskassessmentid",
                    "contoso_riskscore",
                    "contoso_riskcategory",
                    "contoso_assessmentdate"
                ),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("contoso_vendorid", ConditionOperator.Equal, vendorId),
                        new ConditionExpression("contoso_assessmentdate", ConditionOperator.LessThan, currentAssessmentDate),
                        new ConditionExpression("contoso_riskscore", ConditionOperator.NotNull),
                        new ConditionExpression("statecode", ConditionOperator.Equal, 0) // Active records only
                    }
                },
                Orders =
                {
                    new OrderExpression("contoso_assessmentdate", OrderType.Descending),
                    new OrderExpression("createdon", OrderType.Descending)
                },
                TopCount = 1
            };

            var results = _service.RetrieveMultiple(query);
            if (results.Entities.Count == 0)
            {
                _tracingService.Trace("No previous assessment found for vendor {0} before {1}", vendorId, currentAssessmentDate);
                return null;
            }

            var entity = results.Entities[0];
            var riskCategoryOptionSet = entity.GetAttributeValue<OptionSetValue>("contoso_riskcategory");
            var riskCategoryText = MapRiskCategoryOptionToString(riskCategoryOptionSet?.Value);

            return new PreviousAssessmentData
            {
                AssessmentId = entity.Id,
                RiskScore = entity.GetAttributeValue<decimal>("contoso_riskscore"),
                RiskCategory = riskCategoryText,
                AssessmentDate = entity.GetAttributeValue<DateTime?>("contoso_assessmentdate") ?? DateTime.MinValue
            };
        }

        private string MapRiskCategoryOptionToString(int? optionValue)
        {
            if (!optionValue.HasValue) return "Unknown";

            // Values of contoso_riskcategory
            switch (optionValue.Value)
            {
                case 100000000: return "Low";
                case 100000001: return "Medium";
                case 100000002: return "High";
                case 100000003: return "Critical";
                default: return "Unknown";
            }
        }

        private List<Recommendation> GenerateRecommendations(
            List<RiskFactor> riskFactors,
            ComplianceData complianceData,
            ComplianceRegistryData registryData,
            ERPVendorData erpData)
        {
            var recommendations = new List<Recommendation>();

            // If vendor is debarred, only return the critical debarment recommendation
            // All other recommendations are irrelevant since business must cease immediately
            if (registryData?.Debarred == true)
            {
                recommendations.Add(new Recommendation
                {
                    Priority = "Critical",
                    Category = "Compliance",
                    Action = "Immediately suspend all business activities with this vendor and initiate offboarding",
                    Reason = "Vendor is debarred - continued engagement poses significant legal and compliance risk"
                });
                return recommendations;
            }

            foreach (var factor in riskFactors)
            {
                if (factor.Impact != "Negative") continue;

                switch (factor.Factor)
                {
                    case "Expired Documents":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "High",
                            Category = "Compliance",
                            Action = "Request updated compliance documents immediately",
                            Reason = factor.Details
                        });
                        break;

                    case "Failed Validation":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "High",
                            Category = "Compliance",
                            Action = "Check the validation notes, request a corrected document, and set the failed record to Superseded once the corrected one is on file",
                            Reason = factor.Details
                        });
                        break;

                    case "Documents Expiring Soon":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "Medium",
                            Category = "Compliance",
                            Action = "Proactively request document renewals before expiration",
                            Reason = factor.Details
                        });
                        break;

                    case "Debarred":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "Critical",
                            Category = "Compliance",
                            Action = "Immediately suspend all business activities with this vendor and initiate offboarding",
                            Reason = "Vendor is debarred - continued engagement poses significant legal and compliance risk"
                        });
                        break;

                    case "SAM Status":
                        if (registryData?.SAMStatus?.Equals("Expired", StringComparison.OrdinalIgnoreCase) == true)
                        {
                            recommendations.Add(new Recommendation
                            {
                                Priority = "High",
                                Category = "Compliance",
                                Action = "Request vendor to renew SAM.gov registration immediately",
                                Reason = "SAM.gov registration has expired - required for federal contracts"
                            });
                        }
                        else
                        {
                            recommendations.Add(new Recommendation
                            {
                                Priority = "High",
                                Category = "Compliance",
                                Action = "Verify SAM.gov registration status and request activation",
                                Reason = factor.Details
                            });
                        }
                        break;

                    case "No Registry Data":
                    case "Incomplete Registry Data":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "High",
                            Category = "Compliance",
                            Action = "Check the vendor by hand and complete its registry record",
                            Reason = factor.Details
                        });
                        break;

                    case "OSHA Violations":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "Medium",
                            Category = "Safety",
                            Action = "Request vendor's corrective action plan for OSHA violations and proof of remediation",
                            Reason = factor.Details
                        });
                        break;

                    case "No ERP Data":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "Low",
                            Category = "Data Quality",
                            Action = "Ensure vendor is properly set up in ERP system with accurate payment history",
                            Reason = "Missing ERP data prevents accurate payment behavior assessment"
                        });
                        break;

                    case "Missing Payment History":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "Medium",
                            Category = "Data Quality",
                            Action = "Update ERP record with payment history data (AvgDaysToPay) for accurate risk assessment",
                            Reason = "ERP record exists but lacks payment behavior data needed for proper scoring"
                        });
                        break;

                    case "Payment Timeliness":
                        if (erpData?.AvgDaysToPay > 60)
                        {
                            recommendations.Add(new Recommendation
                            {
                                Priority = "High",
                                Category = "Financial",
                                Action = "Review payment terms with vendor and consider requiring prepayment or shorter terms",
                                Reason = factor.Details
                            });
                        }
                        else
                        {
                            recommendations.Add(new Recommendation
                            {
                                Priority = "Medium",
                                Category = "Financial",
                                Action = "Monitor payment patterns and consider adjusting payment terms if issues persist",
                                Reason = factor.Details
                            });
                        }
                        break;

                    case "ERP Status":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "High",
                            Category = "Financial",
                            Action = "Investigate reason for vendor hold status in ERP and resolve before resuming orders",
                            Reason = "Vendor is currently on hold in ERP system"
                        });
                        break;

                    case "No Documents":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "High",
                            Category = "Compliance",
                            Action = "Request all required compliance documents (insurance certificates, W-9, etc.)",
                            Reason = "No compliance documents on file - vendor cannot be properly validated"
                        });
                        break;

                    case "Completeness":
                        if (complianceData != null && complianceData.ExpiredDocuments + complianceData.FailedValidationDocuments > 0)
                        {
                            var ratio = (decimal)complianceData.CurrentDocuments / complianceData.TotalDocuments;
                            if (ratio < 0.5m)
                            {
                                recommendations.Add(new Recommendation
                                {
                                    Priority = "High",
                                    Category = "Compliance",
                                    Action = complianceData.FailedValidationDocuments > 0
                                        ? "Urgently request renewed or corrected compliance documents"
                                        : "Urgently request renewal of expired compliance documents",
                                    Reason = $"Less than 50% of documents are current ({complianceData.CurrentDocuments}/{complianceData.TotalDocuments})"
                                });
                            }
                        }
                        break;

                    case "Missing Vendor Number":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "Medium",
                            Category = "Data Quality",
                            Action = "Add vendor number to enable ERP and compliance registry integration",
                            Reason = "Missing vendor number prevents retrieval of external compliance and payment data"
                        });
                        break;

                    case "Missing Expiration Dates":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "Medium",
                            Category = "Compliance",
                            Action = "Update compliance documents to include expiration dates for proper tracking",
                            Reason = factor.Details
                        });
                        break;

                    case "Years in Business":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "Low",
                            Category = "Risk Mitigation",
                            Action = "Consider additional due diligence for newer vendors including reference checks and smaller initial orders",
                            Reason = factor.Details
                        });
                        break;

                    case "Missing Tenure Data":
                        recommendations.Add(new Recommendation
                        {
                            Priority = "Medium",
                            Category = "Data Quality",
                            Action = "Enter the years in business or the onboarding date on the vendor record",
                            Reason = factor.Details
                        });
                        break;
                }
            }

            // Sort by priority (Critical > High > Medium > Low)
            recommendations.Sort((a, b) =>
            {
                var priorityOrder = new Dictionary<string, int>
                {
                    { "Critical", 0 },
                    { "High", 1 },
                    { "Medium", 2 },
                    { "Low", 3 }
                };
                var aOrder = priorityOrder.ContainsKey(a.Priority) ? priorityOrder[a.Priority] : 4;
                var bOrder = priorityOrder.ContainsKey(b.Priority) ? priorityOrder[b.Priority] : 4;
                return aOrder.CompareTo(bOrder);
            });

            return recommendations;
        }
    }
}
