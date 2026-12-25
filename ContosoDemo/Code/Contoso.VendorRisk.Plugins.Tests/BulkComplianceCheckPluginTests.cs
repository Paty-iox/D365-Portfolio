using System;
using System.Collections.Generic;
using System.Linq;
using Contoso.VendorRisk.Plugins.Models;
using Contoso.VendorRisk.Plugins.Plugins;
using Microsoft.Xrm.Sdk;
using Newtonsoft.Json;
using Xunit;

namespace Contoso.VendorRisk.Plugins.Tests
{
    public class BulkComplianceCheckPluginTests
    {
        private const int Passed = 100000000;
        private const int FailedValidation = 100000001;

        private readonly Guid _vendorA = Guid.NewGuid();
        private readonly Guid _vendorB = Guid.NewGuid();
        private readonly FakeDataverse _dataverse = new FakeDataverse();

        public BulkComplianceCheckPluginTests()
        {
            _dataverse.Inputs["VendorIds"] = JsonConvert.SerializeObject(new[] { _vendorA, _vendorB });

            _dataverse.SetRows("contoso_vendor", Vendor(_vendorA, "V-1001"), Vendor(_vendorB, "V-1002"));
            _dataverse.SetRows("contoso_compliancerecord", Document(_vendorA, 200), Document(_vendorB, 200));
            _dataverse.SetRows("contoso_erpvendormaster", Erp("V-1001", "Active"), Erp("V-1002", "Active"));
            _dataverse.SetRows("contoso_complianceregistry", Registry("V-1001"), Registry("V-1002"));
        }

        [Fact]
        public void HealthyVendors_PassEveryCheck()
        {
            var results = Run();

            Assert.Equal(2, _dataverse.Outputs["TotalVendors"]);
            Assert.Equal(2, _dataverse.Outputs["PassedCount"]);
            Assert.Equal(0, _dataverse.Outputs["FailedCount"]);
            Assert.IsType<int>(_dataverse.Outputs["ExecutionTimeMs"]);
            Assert.Equal(new[] { "V-1001 Vendor V-1001", "V-1002 Vendor V-1002" }, results.Select(r => r.VendorNumber + " " + r.VendorName));
            Assert.All(results, r => Assert.Equal(CheckType.All, r.Checks.Select(c => c.CheckType)));
            Assert.All(results.SelectMany(r => r.Checks), c => Assert.Equal(CheckStatus.Pass, c.Status));
            Assert.Equal(_dataverse.CallerId, _dataverse.ServiceUserId);
        }

        [Fact]
        public void ExpiredDocumentAndDebarment_FailTheVendor()
        {
            _dataverse.SetRows("contoso_compliancerecord", Document(_vendorA, -1), Document(_vendorB, 200));
            _dataverse.SetRows("contoso_complianceregistry", Registry("V-1001"), Registry("V-1002", debarred: true));

            var results = Run();

            Assert.Equal(CheckStatus.Fail, Check(results, _vendorA, CheckType.DocumentExpiry).Status);
            Assert.Equal(CheckStatus.Fail, Check(results, _vendorB, CheckType.Debarment).Status);
            Assert.Equal(2, _dataverse.Outputs["FailedCount"]);
        }

        [Fact]
        public void FailFast_SkipsVendorsAfterTheFirstFailure()
        {
            _dataverse.Inputs["FailFast"] = true;
            _dataverse.SetRows("contoso_compliancerecord", Document(_vendorA, -1), Document(_vendorB, 200));

            Run();

            Assert.Equal(true, _dataverse.Outputs["FailFastTriggered"]);
            Assert.Equal(2, _dataverse.Outputs["TotalVendors"]);
            Assert.Equal(1, _dataverse.Outputs["ProcessedCount"]);
            Assert.Contains(_vendorB.ToString(), (string)_dataverse.Outputs["SkippedVendorIds"]);
        }

        [Fact]
        public void CheckTypes_LimitsTheChecks_IgnoringCase()
        {
            _dataverse.Inputs["CheckTypes"] = "[\"debarment\"]";

            var results = Run();

            Assert.All(results, r => Assert.Equal(CheckType.Debarment, Assert.Single(r.Checks).CheckType));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("[]")]
        public void CheckTypes_LeftOut_RunsEveryCheck(string checkTypes)
        {
            _dataverse.Inputs["CheckTypes"] = checkTypes;

            Assert.All(Run(), r => Assert.Equal(CheckType.All.Count, r.Checks.Count));
        }

        [Fact]
        public void DocumentCheck_OnItsOwn_ReadsOnlyTheDocuments()
        {
            _dataverse.Inputs["CheckTypes"] = "[\"DocumentExpiry\"]";

            Assert.Equal(CheckStatus.Pass, Check(Run(), _vendorA, CheckType.DocumentExpiry).Status);
            Assert.False(_dataverse.WasQueried("contoso_erpvendormaster"));
            Assert.False(_dataverse.WasQueried("contoso_complianceregistry"));
        }

        [Fact]
        public void ErpCheck_OnItsOwn_ReadsOnlyTheErpRecords()
        {
            _dataverse.Inputs["CheckTypes"] = "[\"ERPStatus\"]";

            Assert.Equal(CheckStatus.Pass, Check(Run(), _vendorA, CheckType.ERPStatus).Status);
            Assert.False(_dataverse.WasQueried("contoso_complianceregistry"));
            Assert.False(_dataverse.WasQueried("contoso_compliancerecord"));
        }

        [Fact]
        public void RowsOfOtherVendors_AreNotAskedFor()
        {
            // With two rows to a page, a query without its filter gets the wrong rows or needs a second page
            _dataverse.PageSize = 2;
            _dataverse.SetRows("contoso_vendor",
                Vendor(Guid.NewGuid(), "V-2001"), Vendor(Guid.NewGuid(), "V-2002"), Vendor(_vendorA, "V-1001"), Vendor(_vendorB, "V-1002"));
            _dataverse.SetRows("contoso_compliancerecord", Document(Guid.NewGuid(), -1), Document(_vendorA, 200), Document(_vendorB, 200));
            _dataverse.SetRows("contoso_erpvendormaster", Erp("V-2001", "Hold"), Erp("V-2002", "Hold"), Erp("V-1001", "Active"), Erp("V-1002", "Active"));
            _dataverse.SetRows("contoso_complianceregistry", Registry("V-2001"), Registry("V-2002"), Registry("V-1001"), Registry("V-1002"));

            Run();

            Assert.Equal(2, _dataverse.Outputs["PassedCount"]);
            Assert.Single(_dataverse.Queries, query => query.EntityName == "contoso_compliancerecord");
        }

        [Theory]
        [InlineData("[\"Debarmnt\"]")]
        [InlineData("[\"Debarment\",\"Debarmnt\"]")]
        [InlineData("[null]")]
        [InlineData("Debarment")]
        [InlineData(42)]
        public void CheckTypes_UnknownOrUnreadable_IsRefused(object checkTypes)
        {
            _dataverse.Inputs["CheckTypes"] = checkTypes;

            var message = RunExpectingRefusal();

            Assert.Contains("CheckTypes", message);
            Assert.Contains(CheckType.Debarment, message);
            Assert.Empty(_dataverse.Queries);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("[]")]
        [InlineData("not json")]
        [InlineData("[\"not-a-guid\"]")]
        [InlineData("[\"00000000-0000-0000-0000-000000000000\"]")]
        [InlineData(42)]
        public void VendorIds_Unusable_IsRefused(object vendorIds)
        {
            _dataverse.Inputs["VendorIds"] = vendorIds;

            Assert.Contains("VendorIds", RunExpectingRefusal());
            Assert.Empty(_dataverse.Queries);
        }

        [Fact]
        public void VendorIds_IsRequired()
        {
            _dataverse.Inputs.Remove("VendorIds");

            Assert.Contains("VendorIds", RunExpectingRefusal());
        }

        [Fact]
        public void VendorIds_ListedTwice_AreCheckedOnce()
        {
            _dataverse.Inputs["VendorIds"] = JsonConvert.SerializeObject(new[] { _vendorB, _vendorA, _vendorB });

            Assert.Equal(new[] { _vendorB, _vendorA }, Run().Select(r => r.VendorId));
            Assert.Equal(2, _dataverse.Outputs["TotalVendors"]);
        }

        [Fact]
        public void UnknownVendor_FailsWithoutStoppingTheOthers()
        {
            _dataverse.SetRows("contoso_vendor", Vendor(_vendorB, "V-1002"));

            var results = Run();

            Assert.Equal(1, _dataverse.Outputs["FailedCount"]);
            Assert.Equal("Vendor not found", results.Single(r => r.VendorId == _vendorA).ErrorMessage);
            Assert.Equal(CheckStatus.Pass, results.Single(r => r.VendorId == _vendorB).OverallStatus);
        }

        [Fact]
        public void VendorIds_OverTheConfiguredLimit_IsRefused()
        {
            _dataverse.SetRows("contoso_apiconfig", Config("{\"MaxVendorsPerCall\":2}"));
            Assert.Equal(2, Run().Count);

            _dataverse.SetRows("contoso_apiconfig", Config("{\"MaxVendorsPerCall\":1}"));
            Assert.Contains("maximum", RunExpectingRefusal());
        }

        [Fact]
        public void FailFast_MustBeTrueOrFalse()
        {
            _dataverse.Inputs["FailFast"] = "maybe";

            Assert.Contains("FailFast", RunExpectingRefusal());
        }

        [Theory]
        [InlineData("contoso_apiconfig")]
        [InlineData("contoso_vendor")]
        [InlineData("contoso_compliancerecord")]
        [InlineData("contoso_erpvendormaster")]
        [InlineData("contoso_complianceregistry")]
        public void FailedLookup_StopsTheCallAndKeepsTheDetailInTheTrace(string table)
        {
            _dataverse.Fail(table, new InvalidOperationException("SQL timeout on server db01"));

            var message = RunExpectingRefusal();

            Assert.DoesNotContain("db01", message);
            Assert.Contains("db01", _dataverse.TraceText);
            Assert.False(_dataverse.Outputs.Contains("Results"));
            _dataverse.VerifyErrorsLogged(1);
        }

        [Fact]
        public void RefusedInput_IsNotLoggedAsAFailure()
        {
            _dataverse.Inputs["VendorIds"] = "not json";

            RunExpectingRefusal();

            _dataverse.VerifyErrorsLogged(0);
        }

        [Fact]
        public void Failure_IsReportedWithoutAnyLogger()
        {
            _dataverse.RemoveLogger();
            _dataverse.Fail("contoso_vendor", new InvalidOperationException("SQL timeout on server db01"));

            Assert.StartsWith("The compliance check could not be completed.", RunExpectingRefusal());
        }

        [Fact]
        public void Documents_OnSeveralPages_AreEachCountedOnce()
        {
            _dataverse.PageSize = 2;
            _dataverse.SetRows("contoso_compliancerecord",
                Document(_vendorA, 200), Document(_vendorA, 200), Document(_vendorA, 200), Document(_vendorB, 200), Document(_vendorB, -1));

            var results = Run();

            Assert.Equal(3L, Check(results, _vendorA, CheckType.DocumentExpiry).Details["currentDocuments"]);
            Assert.Equal("1 expired document(s)", Check(results, _vendorB, CheckType.DocumentExpiry).Message);
        }

        [Fact]
        public void Documents_FailingOnALaterPage_StopTheCall()
        {
            _dataverse.PageSize = 1;
            _dataverse.Fail("contoso_compliancerecord", new InvalidOperationException("SQL timeout on server db01"), page: 2);

            Assert.StartsWith("The compliance check could not be completed.", RunExpectingRefusal());
        }

        [Theory]
        [InlineData(330650004, CheckStatus.Pass, 1)] // Superseded
        [InlineData(330650003, CheckStatus.Fail, 2)] // Revoked
        public void InactiveDocument_CountsUnlessAnotherOneTookItsPlace(int statusCode, string expectedStatus, long expectedTotal)
        {
            var inactive = Document(_vendorA, 200);
            inactive["statecode"] = new OptionSetValue(1);
            inactive["statuscode"] = new OptionSetValue(statusCode);
            _dataverse.SetRows("contoso_compliancerecord", Document(_vendorA, 200), inactive, Document(_vendorB, 200));

            var check = Check(Run(), _vendorA, CheckType.DocumentExpiry);

            Assert.Equal(expectedStatus, check.Status);
            Assert.Equal(expectedTotal, check.Details["totalDocuments"]);
        }

        [Theory]
        [InlineData(0, "1 document(s) expiring within 30 days")]
        [InlineData(30, "1 document(s) expiring within 30 days")]
        [InlineData(null, "1 document(s) missing expiration date - compliance status unknown")]
        public void DocumentThatNeedsAttention_IsAWarning(int? daysUntilExpiry, string expectedMessage)
        {
            var document = Document(_vendorA, daysUntilExpiry ?? 0);
            if (daysUntilExpiry == null)
                document.Attributes.Remove("contoso_expirationdate");
            _dataverse.SetRows("contoso_compliancerecord", document, Document(_vendorB, 31));

            var results = Run();

            Assert.Equal(expectedMessage, Check(results, _vendorA, CheckType.DocumentExpiry).Message);
            Assert.Equal(CheckStatus.Warning, results.Single(r => r.VendorId == _vendorA).OverallStatus);
            Assert.Equal(CheckStatus.Pass, results.Single(r => r.VendorId == _vendorB).OverallStatus);
        }

        [Theory]
        [InlineData(200, "1 document(s) that failed validation")]
        [InlineData(null, "1 document(s) that failed validation")]
        [InlineData(-1, "1 expired document(s)")]
        public void DocumentThatFailedValidation_FailsTheVendorWhateverItsExpiryDate(int? daysUntilExpiry, string expectedMessage)
        {
            var failed = Document(_vendorA, daysUntilExpiry ?? 0, FailedValidation);
            if (daysUntilExpiry == null)
                failed.Attributes.Remove("contoso_expirationdate");
            _dataverse.SetRows("contoso_compliancerecord", Document(_vendorA, 200), failed, Document(_vendorB, 200));

            var results = Run();

            var check = Check(results, _vendorA, CheckType.DocumentExpiry);
            Assert.Equal(CheckStatus.Fail, check.Status);
            Assert.Equal(expectedMessage, check.Message);
            Assert.Equal(1L, check.Details["currentDocuments"]);
            Assert.Equal(CheckStatus.Pass, results.Single(r => r.VendorId == _vendorB).OverallStatus);
        }

        [Fact]
        public void ExpiredAndFailedDocuments_AreBothNamed()
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Document(_vendorA, -1), Document(_vendorA, 10, FailedValidation), Document(_vendorA, 200, FailedValidation), Document(_vendorB, 200));

            var check = Check(Run(), _vendorA, CheckType.DocumentExpiry);

            Assert.Equal("1 expired document(s), 2 document(s) that failed validation", check.Message);
            Assert.Equal(2L, check.Details["failedValidationDocuments"]);
            Assert.Equal(0L, check.Details["expiringSoonDocuments"]);
        }

        [Theory]
        [InlineData(100000000)] // Passed
        [InlineData(100000002)] // Needs Review
        public void OtherValidationResults_LeaveTheExpiryDateToDecide(int validationResult)
        {
            _dataverse.SetRows("contoso_compliancerecord", Document(_vendorA, 200, validationResult), Document(_vendorB, 200));

            Assert.Equal(CheckStatus.Pass, Check(Run(), _vendorA, CheckType.DocumentExpiry).Status);
        }

        [Fact]
        public void FailedDocument_NoLongerCountsOnceItIsSuperseded()
        {
            var replaced = Document(_vendorA, 200, FailedValidation);
            replaced["statecode"] = new OptionSetValue(1);
            replaced["statuscode"] = new OptionSetValue(330650004);
            _dataverse.SetRows("contoso_compliancerecord", replaced, Document(_vendorA, 200), Document(_vendorB, 200));

            Assert.Equal(CheckStatus.Pass, Check(Run(), _vendorA, CheckType.DocumentExpiry).Status);
        }

        [Fact]
        public void CorrectedCertificate_TakesThePlaceOfTheFailedOne()
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(_vendorA, Passed, file: 8, daysOld: 3), // The file had the wrong vendor number at first
                Certificate(_vendorB, FailedValidation, file: 7, daysOld: 3),
                Certificate(_vendorB, Passed, file: 8, daysOld: 2),
                Certificate(_vendorB, Passed, file: 8, daysOld: 1));

            var check = Check(Run(), _vendorB, CheckType.DocumentExpiry);

            Assert.Equal("All documents current", check.Message);
            Assert.Equal(1L, check.Details["totalDocuments"]);
            Assert.Equal(2, _dataverse.Outputs["PassedCount"]);
        }

        [Fact]
        public void CertificateOfAnotherVendor_ReplacesNothing()
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(_vendorA, FailedValidation, file: 7, daysOld: 2),
                Certificate(_vendorB, Passed, file: 8, daysOld: 1));

            var results = Run();

            Assert.Equal("1 document(s) that failed validation", Check(results, _vendorA, CheckType.DocumentExpiry).Message);
            Assert.Equal("All documents current", Check(results, _vendorB, CheckType.DocumentExpiry).Message);
        }

        [Fact]
        public void VendorWithoutDocuments_IsAWarning()
        {
            _dataverse.SetRows("contoso_compliancerecord", Document(_vendorB, 200));

            var check = Check(Run(), _vendorA, CheckType.DocumentExpiry);

            Assert.Equal(CheckStatus.Warning, check.Status);
            Assert.Equal("No compliance documents on file", check.Message);
        }

        [Fact]
        public void ConfiguredWarningDays_DecideWhatExpiresSoon()
        {
            _dataverse.SetRows("contoso_apiconfig", Config("{\"DocumentExpiryWarningDays\":60}"));
            _dataverse.SetRows("contoso_compliancerecord", Document(_vendorA, 60), Document(_vendorA, 61), Document(_vendorB, 200));

            Assert.Equal("1 document(s) expiring within 60 days", Check(Run(), _vendorA, CheckType.DocumentExpiry).Message);
        }

        [Fact]
        public void ExpiryDate_CountsForTheWholeDay()
        {
            var document = Document(_vendorA, 30);
            document["contoso_expirationdate"] = DateTime.UtcNow.Date.AddDays(30).AddHours(8);
            _dataverse.SetRows("contoso_compliancerecord", document, Document(_vendorB, 200));

            Assert.Equal("1 document(s) expiring within 30 days", Check(Run(), _vendorA, CheckType.DocumentExpiry).Message);
        }

        [Fact]
        public void VendorWithoutANumber_IsToldWhyNothingWasLookedUp()
        {
            _dataverse.SetRows("contoso_vendor", Vendor(_vendorA, null), Vendor(_vendorB, "V-1002"));

            var results = Run();

            foreach (var checkType in new[] { CheckType.SAMStatus, CheckType.Debarment, CheckType.OSHAViolations, CheckType.ERPStatus })
            {
                Assert.Equal(CheckStatus.Warning, Check(results, _vendorA, checkType).Status);
                Assert.Contains("no vendor number", Check(results, _vendorA, checkType).Message);
            }
        }

        [Theory]
        [InlineData("contoso_debarred", CheckType.Debarment, "Debarment status not recorded")]
        [InlineData("contoso_oshaviolationcount", CheckType.OSHAViolations, "OSHA violations not recorded")]
        [InlineData("contoso_samstatus", CheckType.SAMStatus, "SAM status not recorded")]
        public void EmptyRegistryValue_IsAWarningNotAPass(string column, string checkType, string expectedMessage)
        {
            var registry = Registry("V-1001");
            registry[column] = null;
            _dataverse.SetRows("contoso_complianceregistry", registry, Registry("V-1002"));

            var check = Check(Run(), _vendorA, checkType);

            Assert.Equal(CheckStatus.Warning, check.Status);
            Assert.Equal(expectedMessage, check.Message);
        }

        [Fact]
        public void MissingErpRecord_IsReportedAsMissingData()
        {
            _dataverse.SetRows("contoso_erpvendormaster");

            Assert.Equal("No ERP data available", Check(Run(), _vendorA, CheckType.ERPStatus).Message);
        }

        [Theory]
        [InlineData(CheckType.SAMStatus)]
        [InlineData(CheckType.Debarment)]
        [InlineData(CheckType.OSHAViolations)]
        public void RegistryCheck_OnItsOwn_StillReadsTheRegistry(string checkType)
        {
            _dataverse.Inputs["CheckTypes"] = JsonConvert.SerializeObject(new[] { checkType });

            Assert.Equal(CheckStatus.Pass, Check(Run(), _vendorA, checkType).Status);
            Assert.False(_dataverse.WasQueried("contoso_erpvendormaster"));
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(null, true)]
        public void VendorWithTwoRegistryRecords_IsDebarredWhenOneSaysSo(bool? first, bool? second)
        {
            _dataverse.SetRows("contoso_complianceregistry", Registry("V-1001", debarred: first), Registry("V-1001", debarred: second), Registry("V-1002"));

            Assert.Equal(CheckStatus.Fail, Check(Run(), _vendorA, CheckType.Debarment).Status);
        }

        [Fact]
        public void HundredVendorsWithTwoRecordsEach_AreAllChecked()
        {
            var vendors = Enumerable.Range(1, 100).Select(number => Vendor(Guid.NewGuid(), $"V-{number}")).ToArray();
            _dataverse.Inputs["VendorIds"] = JsonConvert.SerializeObject(vendors.Select(vendor => vendor.Id));
            _dataverse.Inputs["CheckTypes"] = "[\"Debarment\",\"ERPStatus\"]";
            _dataverse.SetRows("contoso_vendor", vendors);
            _dataverse.SetRows("contoso_erpvendormaster", Enumerable.Range(1, 200).Select(row => Erp($"V-{(row + 1) / 2}", "Active")).ToArray());
            _dataverse.SetRows("contoso_complianceregistry",
                Enumerable.Range(1, 200).Select(row => Registry($"V-{(row + 1) / 2}", debarred: row == 200)).ToArray());

            var results = Run();

            Assert.Equal(99, _dataverse.Outputs["PassedCount"]);
            Assert.Equal(CheckStatus.Fail, Check(results, vendors.Last().Id, CheckType.Debarment).Status);
        }

        [Theory]
        [InlineData("ACTIVE", "{}", CheckStatus.Pass)]
        [InlineData("Expired", "{}", CheckStatus.Fail)]
        [InlineData("Inactive", "{}", CheckStatus.Fail)]
        [InlineData("Pending", "{}", CheckStatus.Fail)]
        [InlineData("Pending", "{\"AllowedSAMStatuses\":[\" Pending \"]}", CheckStatus.Pass)]
        public void SamStatus_PassesOnlyWhenItIsAllowed(string samStatus, string config, string expectedStatus)
        {
            _dataverse.SetRows("contoso_apiconfig", Config(config));
            _dataverse.SetRows("contoso_complianceregistry", Registry("V-1001", samStatus: samStatus), Registry("V-1002"));

            Assert.Equal(expectedStatus, Check(Run(), _vendorA, CheckType.SAMStatus).Status);
        }

        [Theory]
        [InlineData("Hold", CheckStatus.Fail, "Vendor on hold in ERP")]
        [InlineData("Inactive", CheckStatus.Fail, "Vendor inactive in ERP")]
        [InlineData("Merged", CheckStatus.Warning, "Unknown ERP status: Merged")]
        [InlineData(null, CheckStatus.Warning, "ERP status not recorded")]
        public void ErpStatus_PassesOnlyWhenItIsActive(string erpStatus, string expectedStatus, string expectedMessage)
        {
            _dataverse.SetRows("contoso_erpvendormaster", Erp("V-1001", erpStatus), Erp("V-1002", "Active"));

            var check = Check(Run(), _vendorA, CheckType.ERPStatus);

            Assert.Equal(expectedStatus, check.Status);
            Assert.Equal(expectedMessage, check.Message);
        }

        [Theory]
        [InlineData("{}", 1, CheckStatus.Pass)]
        [InlineData("{}", 2, CheckStatus.Warning)]
        [InlineData("{}", 4, CheckStatus.Fail)]
        [InlineData("{\"OSHAWarningThreshold\":0}", 1, CheckStatus.Warning)]
        [InlineData("{\"MaxOSHAViolations\":0}", 1, CheckStatus.Fail)]
        public void OshaLimits_UseTheConfiguredValueOrTheDocumentedDefault(string config, int violations, string expectedStatus)
        {
            _dataverse.SetRows("contoso_apiconfig", Config(config));
            _dataverse.SetRows("contoso_complianceregistry", Registry("V-1001", violations), Registry("V-1002"));

            Assert.Equal(expectedStatus, Check(Run(), _vendorA, CheckType.OSHAViolations).Status);
        }

        [Theory]
        [InlineData("{ not json", "API Config")]
        [InlineData("{\"MaxVendorPerCall\":50}", "\"MaxVendorPerCall\"")]
        [InlineData("{\"MaxVendorsPerCall\":\"many\"}", "\"MaxVendorsPerCall\"")]
        [InlineData("{\"MaxVendorsPerCall\":0}", "MaxVendorsPerCall must be between 1 and 100")]
        [InlineData("{\"MaxVendorsPerCall\":101}", "MaxVendorsPerCall must be between 1 and 100")]
        [InlineData("{\"DocumentExpiryWarningDays\":-1}", "DocumentExpiryWarningDays must be between")]
        [InlineData("{\"DocumentExpiryWarningDays\":2147483647}", "DocumentExpiryWarningDays must be between")]
        [InlineData("{\"MaxOSHAViolations\":-1}", "MaxOSHAViolations")]
        [InlineData("{\"OSHAWarningThreshold\":-1}", "OSHAWarningThreshold")]
        [InlineData("{\"EnabledCheckTypes\":[\"Debarrment\"]}", "EnabledCheckTypes can only contain DocumentExpiry")]
        [InlineData("{\"AllowedSAMStatuses\":[null]}", "AllowedSAMStatuses cannot contain an empty value")]
        [InlineData("{\"AllowedSAMStatuses\":[\"Active\",\" \"]}", "AllowedSAMStatuses cannot contain an empty value")]
        public void UnusableConfig_IsReportedInsteadOfUsingDefaults(string config, string expectedText)
        {
            _dataverse.SetRows("contoso_apiconfig", Config(config));

            Assert.Contains(expectedText, RunExpectingRefusal());
            Assert.False(_dataverse.WasQueried("contoso_vendor"));
            _dataverse.VerifyErrorsLogged(1);
        }

        [Fact]
        public void TwoActiveConfigs_AreRefused()
        {
            _dataverse.SetRows("contoso_apiconfig", Config("{}"), Config("{}"));

            Assert.Contains("more than one active Bulk Compliance Check record", RunExpectingRefusal());
            _dataverse.VerifyErrorsLogged(1);
        }

        [Fact]
        public void ConfigsOfOtherTypesOrTurnedOff_AreIgnored()
        {
            var riskScoring = Config("{\"Weights\":{}}");
            riskScoring["contoso_configtype"] = new OptionSetValue(100000000);
            var turnedOff = Config("{\"MaxVendorsPerCall\":1}");
            turnedOff["contoso_isactive"] = false;
            var deactivated = Config("{\"MaxVendorsPerCall\":1}");
            deactivated["statecode"] = new OptionSetValue(1);
            _dataverse.SetRows("contoso_apiconfig", riskScoring, turnedOff, deactivated);

            Run();

            Assert.Equal(ConfigurationSource.DefaultsDueToMissing, _dataverse.Outputs["ConfigSource"]);
        }

        [Fact]
        public void EnabledCheckNames_AreReadIgnoringCaseAndSpaces()
        {
            _dataverse.SetRows("contoso_apiconfig", Config("{\"EnabledCheckTypes\":[\" debarment \",\"DEBARMENT\"]}"));
            _dataverse.SetRows("contoso_complianceregistry", Registry("V-1001", debarred: true), Registry("V-1002"));

            var results = Run();

            Assert.Equal(CheckStatus.Fail, Assert.Single(results.Single(r => r.VendorId == _vendorA).Checks).Status);
        }

        [Fact]
        public void CheckThatIsTurnedOff_IsReportedWhenAskedFor()
        {
            _dataverse.SetRows("contoso_apiconfig", Config("{\"EnabledCheckTypes\":[\"DocumentExpiry\"]}"));

            Assert.All(Run(), r => Assert.Equal(CheckStatus.Pass, r.OverallStatus));

            _dataverse.Inputs["CheckTypes"] = "[\"DocumentExpiry\",\"Debarment\"]";
            var results = Run();

            var check = Check(results, _vendorA, CheckType.Debarment);
            Assert.Equal(CheckStatus.Skipped, check.Status);
            Assert.Equal("This check is turned off in the configuration", check.Message);
            Assert.All(results, r => Assert.Equal(CheckStatus.Warning, r.OverallStatus));
            Assert.False(_dataverse.WasQueried("contoso_complianceregistry"));
        }

        private List<VendorComplianceResult> Run()
        {
            _dataverse.Run(new BulkComplianceCheckPlugin());
            return JsonConvert.DeserializeObject<List<VendorComplianceResult>>((string)_dataverse.Outputs["Results"]);
        }

        private string RunExpectingRefusal() => Assert.Throws<InvalidPluginExecutionException>(() => Run()).Message;

        private static ComplianceCheck Check(IEnumerable<VendorComplianceResult> results, Guid vendorId, string checkType) =>
            results.Single(r => r.VendorId == vendorId).Checks.Single(c => c.CheckType == checkType);

        private static Entity Vendor(Guid id, string number) => new Entity("contoso_vendor", id)
        {
            ["contoso_vendornumber"] = number,
            ["contoso_vendorname"] = "Vendor " + number
        };

        private static Entity Document(Guid vendorId, int daysUntilExpiry, int? validationResult = null) => new Entity("contoso_compliancerecord", Guid.NewGuid())
        {
            ["contoso_vendor"] = new EntityReference("contoso_vendor", vendorId),
            ["contoso_expirationdate"] = DateTime.UtcNow.Date.AddDays(daysUntilExpiry),
            ["contoso_validationresult"] = validationResult == null ? null : new OptionSetValue(validationResult.Value),
            ["statecode"] = new OptionSetValue(0)
        };

        /// <summary>An insurance certificate as the document flow stores it. A later file has a higher number.</summary>
        private static Entity Certificate(Guid vendorId, int validationResult, int file, int daysOld)
        {
            var certificate = Document(vendorId, 200, validationResult);
            certificate["contoso_compliancedoctype"] = new OptionSetValue(100000000);
            certificate["contoso_sharepointitemid"] = file.ToString();
            certificate["contoso_validateddate"] = DateTime.UtcNow.AddDays(-daysOld);
            return certificate;
        }

        private static Entity Erp(string number, string status) => new Entity("contoso_erpvendormaster", Guid.NewGuid())
        {
            ["contoso_name"] = number,
            ["contoso_erpstatus"] = status
        };

        private static Entity Registry(string number, int violations = 0, bool? debarred = false, string samStatus = "Active") => new Entity("contoso_complianceregistry", Guid.NewGuid())
        {
            ["contoso_name"] = number,
            ["contoso_samstatus"] = samStatus,
            ["contoso_oshaviolationcount"] = violations,
            ["contoso_debarred"] = debarred
        };

        private static Entity Config(string json) => new Entity("contoso_apiconfig", Guid.NewGuid())
        {
            ["contoso_configtype"] = new OptionSetValue(100000001),
            ["contoso_isactive"] = true,
            ["contoso_configjson"] = json,
            ["statecode"] = new OptionSetValue(0)
        };
    }
}
