using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using Contoso.VendorRisk.Plugins.Models;
using Contoso.VendorRisk.Plugins.Plugins;
using Microsoft.Xrm.Sdk;
using Newtonsoft.Json;
using Xunit;

namespace Contoso.VendorRisk.Plugins.Tests
{
    public class CalculateVendorRiskScorePluginTests
    {
        private const int FailedValidation = 100000001;

        private static readonly DateTime AssessmentDate = new DateTime(2026, 6, 30, 10, 0, 0, DateTimeKind.Utc);

        private readonly Guid _vendorId = Guid.NewGuid();
        private readonly FakeDataverse _dataverse = new FakeDataverse();

        public CalculateVendorRiskScorePluginTests()
        {
            _dataverse.Inputs["VendorId"] = _vendorId;
            _dataverse.Inputs["AssessmentDate"] = AssessmentDate;

            _dataverse.SetRows("contoso_vendor", Vendor(12));
            _dataverse.SetRows("contoso_compliancerecord", Document(20000), Document(20001));

            // The rows of another vendor come first, so a query without its filter would use them
            _dataverse.SetRows("contoso_erpvendormaster", Erp(90, "Hold", "V-2002"), Erp(25, "Active"));
            _dataverse.SetRows("contoso_complianceregistry", Registry("Expired", 9, true, "V-2002"), Registry("Active"));
        }

        [Fact]
        public void HealthyVendor_ScoresLowRisk()
        {
            Run();

            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
            Assert.Equal("Low", _dataverse.Outputs["RiskCategory"]);
            Assert.Equal(AssessmentDate.AddDays(180), _dataverse.Outputs["NextReviewDate"]);
            Assert.Equal(_dataverse.CallerId, _dataverse.ServiceUserId);
        }

        [Fact]
        public void MixedVendor_AppliesEachDeductionAndWeight()
        {
            _dataverse.SetRows("contoso_vendor", Vendor(3));
            _dataverse.SetRows("contoso_compliancerecord", Document(200), Document(10), Document(-5));
            _dataverse.SetRows("contoso_erpvendormaster", Erp(50, "Hold"));
            _dataverse.SetRows("contoso_complianceregistry", Registry("Expired", violations: 2));

            Run();

            // Compliance 100-15-5-30-10, payment 100-25-30, tenure 65, documents 2 of 3
            Assert.Equal(40m, _dataverse.Outputs["ComplianceScore"]);
            Assert.Equal(45m, _dataverse.Outputs["PaymentScore"]);
            Assert.Equal(65m, _dataverse.Outputs["TenureScore"]);
            Assert.Equal(66.67m, _dataverse.Outputs["DocumentationScore"]);
            Assert.Equal(48.42m, _dataverse.Outputs["RiskScore"]);
            Assert.Equal("Medium", _dataverse.Outputs["RiskCategory"]);
            Assert.Equal(AssessmentDate.AddDays(90), _dataverse.Outputs["NextReviewDate"]);
            Assert.Equal(-3.33m, Factor("Completeness").ScoreImpact);
        }

        [Theory]
        [InlineData("60.01", "Low", 180)]
        [InlineData("60", "Medium", 90)]
        [InlineData("40.01", "Medium", 90)]
        [InlineData("40", "High", 30)]
        [InlineData("20.01", "High", 30)]
        [InlineData("20", "Critical", 7)]
        public void Category_ChangesExactlyAtItsThreshold(string tenureScore, string expectedCategory, int expectedReviewDays)
        {
            // Only tenure counts, so the risk is 100 minus this score
            _dataverse.SetRows("contoso_apiconfig", Config(
                "{\"Weights\":{\"Compliance\":0,\"Payment\":0,\"Tenure\":1,\"Documentation\":0},\"TenureScores\":{\"Established\":{\"Score\":" + tenureScore + "}}}"));

            Run();

            Assert.Equal(expectedCategory, _dataverse.Outputs["RiskCategory"]);
            Assert.Equal(AssessmentDate.AddDays(expectedReviewDays), _dataverse.Outputs["NextReviewDate"]);
        }

        [Theory]
        [InlineData(30, 100, null)]
        [InlineData(31, 90, "Medium")]
        [InlineData(45, 90, "Medium")]
        [InlineData(46, 75, "Medium")]
        [InlineData(60, 75, "Medium")]
        [InlineData(61, 60, "High")]
        [InlineData(null, 85, "Medium")]
        public void DaysToPay_LowerThePaymentScoreInSteps(int? averageDaysToPay, int expectedScore, string expectedPriority)
        {
            _dataverse.SetRows("contoso_erpvendormaster", Erp(averageDaysToPay, "Active"));

            Run();

            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["PaymentScore"]);
            Assert.Equal(expectedPriority, Recommendations().SingleOrDefault()?.Priority);
        }

        [Theory]
        [InlineData(-1, 1, 85)]
        [InlineData(-1, 4, 55)]
        [InlineData(10, 1, 95)]
        [InlineData(10, 6, 75)]
        [InlineData(30, 1, 95)]
        [InlineData(31, 1, 100)]
        [InlineData(null, 1, 92.5)]
        [InlineData(null, 4, 77.5)]
        public void DocumentDeductions_StopAtTheirMaximum(int? daysUntilExpiry, int count, double expectedScore)
        {
            _dataverse.SetRows("contoso_compliancerecord", Enumerable.Range(0, count).Select(_ => Document(daysUntilExpiry)).ToArray());

            Run();

            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["ComplianceScore"]);
        }

        [Theory]
        [InlineData(200)]
        [InlineData(10)]
        [InlineData(null)]
        [InlineData(-5)]
        public void DocumentThatFailedValidation_ScoresLikeAnExpiredOne(int? daysUntilExpiry)
        {
            _dataverse.SetRows("contoso_compliancerecord", Document(20000), Document(daysUntilExpiry, FailedValidation));

            Run();

            // Compliance 100-15, documents 1 of 2
            Assert.Equal(85m, _dataverse.Outputs["ComplianceScore"]);
            Assert.Equal(50m, _dataverse.Outputs["DocumentationScore"]);
            Assert.Equal(15.25m, _dataverse.Outputs["RiskScore"]);
        }

        [Fact]
        public void FailedValidationDeduction_StopsAtItsMaximum()
        {
            _dataverse.SetRows("contoso_compliancerecord", Enumerable.Range(0, 4).Select(_ => Document(200, FailedValidation)).ToArray());

            Run();

            Assert.Equal(55m, _dataverse.Outputs["ComplianceScore"]);
            Assert.Equal(-45m, Factor("Failed Validation").ScoreImpact);
            Assert.Equal("4 document(s) that failed validation", Factor("Failed Validation").Details);
        }

        [Theory]
        [InlineData(1, 1, -15, -15, 70)]
        [InlineData(2, 3, -30, -15, 55)]
        [InlineData(3, 3, -45, 0, 55)]
        public void ExpiredAndFailedDocuments_ShareOneMaximum(int expired, int failed, int expiredImpact, int failedImpact, int expectedScore)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Enumerable.Range(0, expired).Select(_ => Document(-1))
                    .Concat(Enumerable.Range(0, failed).Select(_ => Document(200, FailedValidation)))
                    .ToArray());

            Run();

            Assert.Equal((decimal)expiredImpact, Factor("Expired Documents").ScoreImpact);
            Assert.Equal((decimal)failedImpact, Factor("Failed Validation").ScoreImpact);
            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["ComplianceScore"]);
        }

        [Fact]
        public void OnlyDocumentThatFailedValidation_IsAHigherRiskThanNone()
        {
            _dataverse.SetRows("contoso_compliancerecord");
            Run();
            Assert.Equal(10m, _dataverse.Outputs["RiskScore"]);

            _dataverse.SetRows("contoso_compliancerecord", Document(200, FailedValidation));
            Run();
            Assert.Equal(25.25m, _dataverse.Outputs["RiskScore"]);
        }

        [Fact]
        public void ConfiguredWarningDays_DecideWhatExpiresSoon()
        {
            _dataverse.SetRows("contoso_apiconfig", Config("{\"DocumentExpiryWarningDays\":60}"));
            _dataverse.SetRows("contoso_compliancerecord", Document(60), Document(61));

            Run();

            Assert.Equal("1 document(s) expiring within 60 days", Factor("Documents Expiring Soon").Details);
        }

        [Theory]
        [InlineData(1, 95)]
        [InlineData(6, 75)]
        public void OshaDeduction_StopsAtItsMaximum(int violations, int expectedScore)
        {
            _dataverse.SetRows("contoso_complianceregistry", Registry("Active", violations));

            Run();

            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["ComplianceScore"]);
        }

        [Fact]
        public void VendorWithNoDocuments_LosesHalfTheDocumentationScore()
        {
            _dataverse.SetRows("contoso_compliancerecord");

            Run();

            Assert.Equal(50m, _dataverse.Outputs["DocumentationScore"]);
            Assert.Equal("No compliance documents on file", Factor("No Documents").Details);
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData(-1, true)]
        public void Renewal_IsOnlyAskedForWhenSomethingHasExpired(int? daysUntilExpiry, bool expected)
        {
            _dataverse.SetRows("contoso_compliancerecord", Document(daysUntilExpiry));

            Run();

            Assert.Equal(expected, Recommendations().Any(r => r.Action == "Urgently request renewal of expired compliance documents"));
        }

        [Fact]
        public void FewCurrentDocuments_AskForCorrectedOnesWhenSomeFailedValidation()
        {
            _dataverse.SetRows("contoso_compliancerecord", Document(200, FailedValidation));

            Run();

            Assert.Contains("High: Urgently request renewed or corrected compliance documents", RecommendedActions());
        }

        [Fact]
        public void DebarredVendor_IsAlwaysCritical()
        {
            _dataverse.SetRows("contoso_complianceregistry", Registry("Active", debarred: true));

            Run();

            Assert.Equal(100m, _dataverse.Outputs["RiskScore"]);
            Assert.Equal("Critical", _dataverse.Outputs["RiskCategory"]);
            Assert.Equal(0m, _dataverse.Outputs["ComplianceScore"]);
            Assert.Equal("Critical", Assert.Single(Recommendations()).Priority);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(null, true)]
        public void VendorWithTwoRegistryRecords_IsDebarredWhenOneSaysSo(bool? first, bool? second)
        {
            _dataverse.SetRows("contoso_complianceregistry", Registry("Active", debarred: first), Registry("Active", debarred: second));

            Run();

            Assert.Equal(100m, _dataverse.Outputs["RiskScore"]);
        }

        [Fact]
        public void EachProblem_HasItsRecommendation()
        {
            _dataverse.SetRows("contoso_vendor", Vendor(1));
            _dataverse.SetRows("contoso_compliancerecord", Document(-1), Document(10), Document(null), Document(200, FailedValidation));
            _dataverse.SetRows("contoso_erpvendormaster", Erp(50, "Hold"));
            _dataverse.SetRows("contoso_complianceregistry", Registry("Expired", violations: 2));

            Run();

            Assert.Equal(new[]
            {
                "High: Check the validation notes, request a corrected document, and set the failed record to Superseded once the corrected one is on file",
                "High: Investigate reason for vendor hold status in ERP and resolve before resuming orders",
                "High: Request updated compliance documents immediately",
                "High: Request vendor to renew SAM.gov registration immediately",
                "High: Urgently request renewed or corrected compliance documents",
                "Low: Consider additional due diligence for newer vendors including reference checks and smaller initial orders",
                "Medium: Monitor payment patterns and consider adjusting payment terms if issues persist",
                "Medium: Proactively request document renewals before expiration",
                "Medium: Request vendor's corrective action plan for OSHA violations and proof of remediation",
                "Medium: Update compliance documents to include expiration dates for proper tracking"
            }, RecommendedActions().OrderBy(text => text, StringComparer.Ordinal));
        }

        [Fact]
        public void MissingRecords_HaveTheirRecommendations_MostUrgentFirst()
        {
            var vendor = Vendor(12);
            vendor["contoso_vendornumber"] = null;
            _dataverse.SetRows("contoso_vendor", vendor);
            _dataverse.SetRows("contoso_compliancerecord");

            Run();

            Assert.Equal(new[]
            {
                "High: Request all required compliance documents (insurance certificates, W-9, etc.)",
                "Medium: Add vendor number to enable ERP and compliance registry integration",
                "Low: Ensure vendor is properly set up in ERP system with accurate payment history"
            }, RecommendedActions());
        }

        [Fact]
        public void VendorWithNoErpRecord_LosesPaymentPoints()
        {
            _dataverse.SetRows("contoso_erpvendormaster");

            Run();

            Assert.Equal(70m, _dataverse.Outputs["PaymentScore"]);
            Assert.Contains("No ERP Data", FactorNames());
        }

        [Fact]
        public void VendorWithNoRegistryRecord_IsFlaggedWithoutMovingTheScore()
        {
            _dataverse.SetRows("contoso_complianceregistry");

            Run();

            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
            Assert.Contains("debarment, SAM.gov status and OSHA violations are unknown", Factor("No Registry Data").Details);
            Assert.Equal("High", Assert.Single(Recommendations()).Priority);
        }

        [Theory]
        [InlineData("contoso_debarred", null, "Debarment is not recorded in the compliance registry")]
        [InlineData("contoso_oshaviolationcount", null, "OSHA violations are not recorded in the compliance registry")]
        [InlineData("contoso_debarred", "contoso_oshaviolationcount", "Debarment and OSHA violations are not recorded in the compliance registry")]
        public void EmptyRegistryValues_AreFlaggedWithoutMovingTheScore(string column, string secondColumn, string expectedDetails)
        {
            var registry = Registry("Active");
            registry[column] = null;
            if (secondColumn != null)
                registry[secondColumn] = null;
            _dataverse.SetRows("contoso_complianceregistry", registry);

            Run();

            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
            Assert.Equal(expectedDetails, Factor("Incomplete Registry Data").Details);
            Assert.Equal(expectedDetails, Assert.Single(Recommendations()).Reason);
        }

        [Fact]
        public void EmptySamStatus_IsNamedAsNotRecorded()
        {
            _dataverse.SetRows("contoso_complianceregistry", Registry(null));

            Run();

            Assert.Equal(80m, _dataverse.Outputs["ComplianceScore"]);
            Assert.Equal("SAM.gov status is not recorded", Factor("SAM Status").Details);
        }

        [Theory]
        [InlineData(330650004, 100, 100)] // Superseded
        [InlineData(330650003, 85, 50)] // Revoked
        public void InactiveDocument_CountsUnlessAnotherOneTookItsPlace(int statusCode, int expectedCompliance, int expectedDocumentation)
        {
            var inactive = Document(200);
            inactive["statecode"] = new OptionSetValue(1);
            inactive["statuscode"] = new OptionSetValue(statusCode);
            _dataverse.SetRows("contoso_compliancerecord", Document(200), inactive);

            Run();

            Assert.Equal((decimal)expectedCompliance, _dataverse.Outputs["ComplianceScore"]);
            Assert.Equal((decimal)expectedDocumentation, _dataverse.Outputs["DocumentationScore"]);
        }

        [Fact]
        public void Documents_OnSeveralPages_AreEachCountedOnce()
        {
            _dataverse.PageSize = 2;
            _dataverse.SetRows("contoso_compliancerecord", Document(200), Document(200), Document(200), Document(-5), Document(200));

            Run();

            Assert.Equal(80m, _dataverse.Outputs["DocumentationScore"]);
        }

        [Fact]
        public void VendorWithNoNumber_SkipsExternalLookups()
        {
            var vendor = Vendor(12);
            vendor["contoso_vendornumber"] = null;
            _dataverse.SetRows("contoso_vendor", vendor);

            Run();

            Assert.False(_dataverse.WasQueried("contoso_erpvendormaster"));
            Assert.False(_dataverse.WasQueried("contoso_complianceregistry"));
            Assert.Equal(22.5m, _dataverse.Outputs["RiskScore"]);
            Assert.Contains("Missing Vendor Number", FactorNames());
        }

        [Fact]
        public void VendorWithNoDates_ScoresLikeANewOneAndIsFlagged()
        {
            var vendor = Vendor(12);
            vendor.Attributes.Remove("contoso_yearsinbusiness");
            _dataverse.SetRows("contoso_vendor", vendor);

            Run();

            Assert.Equal(40m, _dataverse.Outputs["TenureScore"]);
            Assert.DoesNotContain("Years in Business", FactorNames());
            Assert.Equal(-10m, Factor("Missing Tenure Data").ScoreImpact);
            Assert.Equal("Enter the years in business or the onboarding date on the vendor record", Assert.Single(Recommendations()).Action);
        }

        [Theory]
        [InlineData("2024-07-01", "New business - 1 years (higher risk)")]
        [InlineData("2024-06-30", "Growing business - 2 years")]
        [InlineData("2016-07-01", "Mature business - 9 years")]
        [InlineData("2016-06-30", "Established business - 10 years")]
        [InlineData("2027-01-01", "New business - 0 years (higher risk)")]
        public void OnboardingDate_CountsFullYearsWhenYearsInBusinessIsEmpty(string onboardingDate, string expectedDetails)
        {
            var vendor = Vendor(12);
            vendor["contoso_yearsinbusiness"] = null;
            vendor["contoso_onboardingdate"] = DateTime.Parse(onboardingDate);
            _dataverse.SetRows("contoso_vendor", vendor);

            Run();

            Assert.Equal(expectedDetails, Factor("Years in Business").Details);
        }

        [Fact]
        public void NegativeYearsInBusiness_CountAsNone()
        {
            _dataverse.SetRows("contoso_vendor", Vendor(-3));

            Run();

            Assert.Equal("New business - 0 years (higher risk)", Factor("Years in Business").Details);
        }

        [Fact]
        public void MissingConfig_UsesDocumentedDefaults()
        {
            Run();

            Assert.Equal(ConfigurationSource.DefaultsDueToMissing, _dataverse.Outputs["ConfigSource"]);
            Assert.NotEqual(string.Empty, _dataverse.Outputs["ConfigWarning"]);
        }

        [Fact]
        public void PartialConfig_KeepsDefaultsForTheRest()
        {
            _dataverse.SetRows("contoso_apiconfig", Config("{\"Deductions\":{\"SamInactive\":0},\"ReviewDays\":{\"Low\":365}}"));
            _dataverse.SetRows("contoso_complianceregistry", Registry("Inactive"));

            Run();

            Assert.Equal(ConfigurationSource.Database, _dataverse.Outputs["ConfigSource"]);
            Assert.Equal(100m, _dataverse.Outputs["ComplianceScore"]);
            Assert.Equal(AssessmentDate.AddDays(365), _dataverse.Outputs["NextReviewDate"]);
        }

        [Fact]
        public void VendorNotFound_SaysSo()
        {
            _dataverse.SetRows("contoso_vendor");

            var error = Assert.Throws<InvalidPluginExecutionException>(() => Run());

            Assert.Contains("not found", error.Message);
        }

        [Fact]
        public void VendorThatMayNotBeRead_IsNotReportedAsMissing()
        {
            _dataverse.Fail("contoso_vendor", new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = -2147220960 }, "Missing prvRead"));

            Assert.DoesNotContain("not found", RunExpectingRefusal());
        }

        [Fact]
        public void VendorId_IsRequired()
        {
            _dataverse.Inputs.Remove("VendorId");

            Assert.Contains("VendorId", RunExpectingRefusal());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("not-a-guid")]
        [InlineData("00000000-0000-0000-0000-000000000000")]
        [InlineData(42)]
        public void VendorId_MustBeARealGuid(object vendorId)
        {
            _dataverse.Inputs["VendorId"] = vendorId;

            Assert.Contains("VendorId", RunExpectingRefusal());
        }

        [Theory]
        [InlineData("1999-12-31")]
        [InlineData("2101-01-01")]
        [InlineData("31/12/2026")]
        [InlineData("next week")]
        [InlineData(42)]
        public void AssessmentDate_IsRefusedWhenItIsNotUsable(object assessmentDate)
        {
            _dataverse.Inputs["AssessmentDate"] = assessmentDate;

            Assert.Contains("AssessmentDate", RunExpectingRefusal());
            _dataverse.VerifyErrorsLogged(0);
        }

        [Fact]
        public void AssessmentDate_BeforeTheYear2000_IsRefused()
        {
            _dataverse.Inputs["AssessmentDate"] = new DateTime(1999, 12, 31, 0, 0, 0, DateTimeKind.Utc);

            Assert.Contains("AssessmentDate", RunExpectingRefusal());
        }

        [Fact]
        public void AssessmentDate_DefaultsToNow_WhenLeftOut()
        {
            _dataverse.Inputs.Remove("AssessmentDate");
            AssertUsesToday();

            _dataverse.Inputs["AssessmentDate"] = null;
            AssertUsesToday();

            _dataverse.Inputs["AssessmentDate"] = DateTime.MinValue;
            AssertUsesToday();

            _dataverse.Inputs["AssessmentDate"] = DateTime.MinValue.AddHours(10);
            AssertUsesToday();
        }

        [Fact]
        public void AssessmentDate_AsText_IsReadAsUtc()
        {
            _dataverse.Inputs["AssessmentDate"] = "2026-06-30T20:00:00+10:00";

            Run();

            Assert.Equal(AssessmentDate.AddDays(180), _dataverse.Outputs["NextReviewDate"]);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(false)]
        public void PreviousAssessment_IsReadOnlyWhenAskedFor(object includeHistoricalTrend)
        {
            _dataverse.Inputs["IncludeHistoricalTrend"] = includeHistoricalTrend;
            _dataverse.SetRows("contoso_riskassessment", PreviousAssessment(35m, 100000001));

            Run();

            Assert.False(_dataverse.WasQueried("contoso_riskassessment"));
            Assert.Equal(0m, _dataverse.Outputs["PreviousRiskScore"]);
            Assert.Equal(string.Empty, _dataverse.Outputs["PreviousRiskCategory"]);
            Assert.Equal(0m, _dataverse.Outputs["ScoreChange"]);
        }

        [Theory]
        [InlineData(true)]
        [InlineData("True")]
        public void PreviousAssessment_IsComparedWhenAskedFor(object includeHistoricalTrend)
        {
            _dataverse.Inputs["IncludeHistoricalTrend"] = includeHistoricalTrend;
            _dataverse.SetRows("contoso_riskassessment", PreviousAssessment(35m, 100000001));

            Run();

            Assert.Equal(35m, _dataverse.Outputs["PreviousRiskScore"]);
            Assert.Equal("Medium", _dataverse.Outputs["PreviousRiskCategory"]);
            Assert.Equal(-35m, _dataverse.Outputs["ScoreChange"]);
        }

        [Theory]
        [InlineData(100000000, "Low")]
        [InlineData(100000002, "High")]
        [InlineData(100000003, "Critical")]
        [InlineData(null, "Unknown")]
        public void PreviousCategory_IsReturnedByName(int? category, string expectedName)
        {
            var previous = PreviousAssessment(35m, 100000001);
            previous["contoso_riskcategory"] = category == null ? null : new OptionSetValue(category.Value);
            _dataverse.Inputs["IncludeHistoricalTrend"] = true;
            _dataverse.SetRows("contoso_riskassessment", previous);

            Run();

            Assert.Equal(expectedName, _dataverse.Outputs["PreviousRiskCategory"]);
        }

        [Fact]
        public void PreviousAssessment_IsTheLastOneThatHasAScore()
        {
            var withoutScore = PreviousAssessment(0m, 100000002, daysBefore: 1);
            withoutScore["contoso_riskscore"] = null;
            var correction = PreviousAssessment(35m, 100000001);
            correction["createdon"] = AssessmentDate;
            var future = PreviousAssessment(90m, 100000003, daysBefore: -1);
            var inactive = PreviousAssessment(80m, 100000003, daysBefore: 2);
            inactive["statecode"] = new OptionSetValue(1);
            var otherVendor = PreviousAssessment(80m, 100000003, daysBefore: 3);
            otherVendor["contoso_vendorid"] = new EntityReference("contoso_vendor", Guid.NewGuid());

            _dataverse.Inputs["IncludeHistoricalTrend"] = true;
            _dataverse.SetRows("contoso_riskassessment",
                PreviousAssessment(10m, 100000000, daysBefore: 200), PreviousAssessment(72m, 100000002), correction, withoutScore, future, inactive, otherVendor);

            Run();

            Assert.Equal(35m, _dataverse.Outputs["PreviousRiskScore"]);
            Assert.Equal("Medium", _dataverse.Outputs["PreviousRiskCategory"]);
        }

        [Fact]
        public void IncludeHistoricalTrend_MustBeTrueOrFalse()
        {
            _dataverse.Inputs["IncludeHistoricalTrend"] = "yes";

            Assert.Contains("IncludeHistoricalTrend", RunExpectingRefusal());
        }

        [Theory]
        [InlineData("contoso_vendor")]
        [InlineData("contoso_apiconfig")]
        [InlineData("contoso_compliancerecord")]
        [InlineData("contoso_erpvendormaster")]
        [InlineData("contoso_complianceregistry")]
        [InlineData("contoso_riskassessment")]
        public void FailedLookup_StopsTheCallAndKeepsTheDetailInTheTrace(string table)
        {
            _dataverse.Inputs["IncludeHistoricalTrend"] = true;
            _dataverse.Fail(table, new InvalidOperationException("SQL timeout on server db01"));

            var message = RunExpectingRefusal();

            Assert.DoesNotContain("db01", message);
            Assert.Contains("db01", _dataverse.TraceText);
            Assert.False(_dataverse.Outputs.Contains("RiskScore"));
            _dataverse.VerifyErrorsLogged(1);
        }

        [Theory]
        [InlineData("contoso_erpvendormaster", PluginHttpStatusCode.ServiceUnavailable)]
        [InlineData("contoso_complianceregistry", PluginHttpStatusCode.ServiceUnavailable)]
        [InlineData("contoso_vendor", PluginHttpStatusCode.NotSet)]
        public void FailedVirtualTable_AsksTheCallerToTryAgain(string table, PluginHttpStatusCode expectedStatus)
        {
            _dataverse.Fail(table, new InvalidOperationException());

            Assert.Equal(expectedStatus, Assert.Throws<InvalidPluginExecutionException>(() => Run()).HttpStatus);
        }

        [Theory]
        [InlineData("contoso_compliancerecord", "The risk score could not be calculated.")]
        [InlineData("contoso_erpvendormaster", "The ERP record for vendor V-1001 could not be read")]
        public void Failure_IsReportedWithoutAnyLogger(string table, string expectedText)
        {
            _dataverse.RemoveLogger();
            _dataverse.Fail(table, new InvalidOperationException("SQL timeout on server db01"));

            Assert.StartsWith(expectedText, RunExpectingRefusal());
        }

        [Theory]
        [InlineData("{ not json", "API Config")]
        [InlineData("{\"Weigths\":{\"Compliance\":0.5}}", "\"Weigths\"")]
        [InlineData("{\"Weights\":{\"Compliance\":\"heavy\"}}", "\"Weights.Compliance\"")]
        [InlineData("{\"Weights\":{\"Compliance\":0.5}}", "Weights must add up to 1, not 1.15")]
        [InlineData("{\"Weights\":{\"Compliance\":-1,\"Payment\":2,\"Tenure\":0,\"Documentation\":0}}", "Weights must be between 0 and 1")]
        [InlineData("{\"Thresholds\":{\"Low\":80,\"Medium\":60,\"High\":40}}", "Thresholds must go up")]
        [InlineData("{\"Thresholds\":{\"Critical\":101}}", "Thresholds must go up")]
        [InlineData("{\"Thresholds\":{\"Low\":40}}", "Thresholds must go up")]
        [InlineData("{\"Thresholds\":{\"Low\":-5}}", "Thresholds must go up")]
        [InlineData("{\"Deductions\":{\"NoDocuments\":150}}", "Deductions must be between 0 and 100")]
        [InlineData("{\"Deductions\":{\"MissingVendorNumber\":-1}}", "Deductions must be between 0 and 100")]
        [InlineData("{\"TenureScores\":{\"Established\":{\"Score\":200}}}", "Score in TenureScores must be between 0 and 100")]
        [InlineData("{\"TenureScores\":{\"Growing\":{\"Years\":7}}}", "Years in TenureScores must go down")]
        [InlineData("{\"TenureScores\":{\"New\":{\"Years\":3}}}", "Years in TenureScores must go down")]
        [InlineData("{\"TenureScores\":{\"New\":{\"Years\":-1}}}", "Years in TenureScores must go down")]
        [InlineData("{\"ReviewDays\":{\"Low\":-30}}", "ReviewDays must be between 1 and 3650")]
        [InlineData("{\"ReviewDays\":{\"Low\":2147483647}}", "ReviewDays must be between 1 and 3650")]
        [InlineData("{\"DocumentExpiryWarningDays\":-1}", "DocumentExpiryWarningDays must be between 0 and 3650")]
        public void UnusableConfig_IsReportedInsteadOfUsingDefaults(string json, string expectedText)
        {
            _dataverse.SetRows("contoso_apiconfig", Config(json));

            Assert.Contains(expectedText, RunExpectingRefusal());
            Assert.False(_dataverse.Outputs.Contains("RiskScore"));
            _dataverse.VerifyErrorsLogged(1);
        }

        [Fact]
        public void TwoActiveConfigs_AreRefused()
        {
            _dataverse.SetRows("contoso_apiconfig", Config("{}"), Config("{}"));

            Assert.Contains("more than one active Risk Scoring record", RunExpectingRefusal());
            _dataverse.VerifyErrorsLogged(1);
        }

        [Fact]
        public void WeightsThatRoundToMoreThanOne_NeverGiveANegativeScore()
        {
            _dataverse.SetRows("contoso_apiconfig", Config("{\"Weights\":{\"Compliance\":0.36}}"));

            Run();

            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData("")]
        [InlineData("null")]
        public void EmptyConfig_UsesDocumentedDefaults(string json)
        {
            _dataverse.SetRows("contoso_apiconfig", Config(json));

            Run();

            Assert.Equal(ConfigurationSource.DefaultsDueToEmpty, _dataverse.Outputs["ConfigSource"]);
            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
        }

        private void Run() => _dataverse.Run(new CalculateVendorRiskScorePlugin());

        private string RunExpectingRefusal() => Assert.Throws<InvalidPluginExecutionException>(() => Run()).Message;

        private void AssertUsesToday()
        {
            var before = DateTime.UtcNow;
            Run();
            Assert.InRange((DateTime)_dataverse.Outputs["NextReviewDate"], before.AddDays(180), DateTime.UtcNow.AddDays(180));
        }

        private List<RiskFactor> Factors() => JsonConvert.DeserializeObject<List<RiskFactor>>((string)_dataverse.Outputs["RiskFactors"]);

        private RiskFactor Factor(string name) => Factors().Single(f => f.Factor == name);

        private IEnumerable<string> FactorNames() => Factors().Select(f => f.Factor);

        private List<Recommendation> Recommendations() => JsonConvert.DeserializeObject<List<Recommendation>>((string)_dataverse.Outputs["Recommendations"]);

        private IEnumerable<string> RecommendedActions() => Recommendations().Select(r => r.Priority + ": " + r.Action);

        private Entity Vendor(int yearsInBusiness) => new Entity("contoso_vendor", _vendorId)
        {
            ["contoso_vendornumber"] = "V-1001",
            ["contoso_vendorname"] = "Northwind Traders",
            ["contoso_yearsinbusiness"] = yearsInBusiness
        };

        private Entity Document(int? daysUntilExpiry, int? validationResult = null) => new Entity("contoso_compliancerecord", Guid.NewGuid())
        {
            ["contoso_vendor"] = new EntityReference("contoso_vendor", _vendorId),
            ["contoso_expirationdate"] = daysUntilExpiry == null ? (DateTime?)null : AssessmentDate.Date.AddDays(daysUntilExpiry.Value),
            ["contoso_validationresult"] = validationResult == null ? null : new OptionSetValue(validationResult.Value),
            ["statecode"] = new OptionSetValue(0)
        };

        private static Entity Erp(int? averageDaysToPay, string status, string number = "V-1001") => new Entity("contoso_erpvendormaster", Guid.NewGuid())
        {
            ["contoso_name"] = number,
            ["contoso_avgdaystopay"] = averageDaysToPay,
            ["contoso_erpstatus"] = status
        };

        private static Entity Registry(string samStatus, int violations = 0, bool? debarred = false, string number = "V-1001") => new Entity("contoso_complianceregistry", Guid.NewGuid())
        {
            ["contoso_name"] = number,
            ["contoso_samstatus"] = samStatus,
            ["contoso_oshaviolationcount"] = violations,
            ["contoso_debarred"] = debarred
        };

        private Entity PreviousAssessment(decimal score, int category, int daysBefore = 90) => new Entity("contoso_riskassessment", Guid.NewGuid())
        {
            ["contoso_vendorid"] = new EntityReference("contoso_vendor", _vendorId),
            ["contoso_riskscore"] = score,
            ["contoso_riskcategory"] = new OptionSetValue(category),
            ["contoso_assessmentdate"] = AssessmentDate.AddDays(-daysBefore),
            ["createdon"] = AssessmentDate.AddDays(-daysBefore),
            ["statecode"] = new OptionSetValue(0)
        };

        private static Entity Config(string json) => new Entity("contoso_apiconfig", Guid.NewGuid())
        {
            ["contoso_configtype"] = new OptionSetValue(100000000),
            ["contoso_isactive"] = true,
            ["contoso_configjson"] = json,
            ["statecode"] = new OptionSetValue(0)
        };
    }
}
