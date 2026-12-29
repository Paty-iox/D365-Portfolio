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
        private const int Passed = 100000000;
        private const int FailedValidation = 100000001;
        private const int NeedsReview = 100000002;

        private const int InsuranceCertificate = 100000000;
        private const int TaxForm = 100000001;
        private const int BusinessLicense = 100000009;

        private const int Expired = 2;
        private const int Revoked = 330650003;
        private const int Superseded = 330650004;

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

        [Theory]
        [InlineData(200, 10)]
        [InlineData(null, 10)]
        [InlineData(-5, 10)]
        [InlineData(200, 9)] // A new version of the same file
        public void CorrectedCertificate_TakesThePlaceOfTheFailedOne(int? daysUntilExpiryOfTheFailedOne, int fileOfTheCorrectedOne)
        {
            var failed = Certificate(FailedValidation, file: 9, daysOld: 2, daysUntilExpiryOfTheFailedOne);
            _dataverse.SetRows("contoso_compliancerecord", failed);
            Run();
            Assert.Equal(25.25m, _dataverse.Outputs["RiskScore"]);

            // Corrected a second later
            _dataverse.SetRows("contoso_compliancerecord", failed, Certificate(Passed, fileOfTheCorrectedOne, daysOld: 2 - 1 / 86400.0));
            Run();
            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
            Assert.StartsWith("1 of 1 documents current", Factor("Completeness").Details);
        }

        [Theory]
        [InlineData(10, 9, Passed, 1)] // An older file
        [InlineData(9, 10, Passed, 3)] // Checked before the failure
        [InlineData(9, 10, Passed, 2)] // Checked at the same moment
        [InlineData(9, 9, Passed, 2)]
        [InlineData(9, 10, NeedsReview, 1)]
        [InlineData(9, 10, null, 1)]
        [InlineData(9, null, Passed, 1)]
        [InlineData(null, 10, Passed, 1)]
        [InlineData(null, null, Passed, 1)]
        public void FailedCertificate_CountsUntilTheSameFileOrALaterOneIsCheckedAfterIt(int? file, int? otherFile, int? otherResult, double otherDaysOld)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file, daysOld: 2), Certificate(otherResult, otherFile, otherDaysOld));

            Run();

            Assert.Equal(15.25m, _dataverse.Outputs["RiskScore"]);
            Assert.Equal("1 document(s) that failed validation", Factor("Failed Validation").Details);
        }

        [Theory]
        [InlineData(3, Passed, null)]
        [InlineData(3, Passed, Superseded)]
        [InlineData(3, FailedValidation, null)]
        [InlineData(3, FailedValidation, Superseded)]
        [InlineData(3, NeedsReview, null)]
        [InlineData(3, null, null)]
        [InlineData(2, Passed, null)] // First checked at the moment of the failure
        public void FailedCertificate_StillCountsWhenALaterFileFromBeforeTheFailureIsCheckedAgain(double firstDaysOld, int? firstResult, int? firstStatusCode)
        {
            var firstCheck = Certificate(firstResult, file: 8, firstDaysOld);
            firstCheck["createdon"] = AssessmentDate.AddDays(-0.5); // Imported later
            if (firstStatusCode != null)
                Inactive(firstCheck, firstStatusCode.Value);

            // File 7 is the older file, but its new version is the newest certificate
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(Passed, file: 7, daysOld: 4), firstCheck,
                Certificate(FailedValidation, file: 7, daysOld: 2), Certificate(Passed, file: 8, daysOld: 1));

            Run();

            Assert.Equal("1 document(s) that failed validation", Factor("Failed Validation").Details);
        }

        [Theory]
        [InlineData("contoso_validateddate")] // Goes by the time it was created
        [InlineData("contoso_compliancedoctype")]
        public void FirstCheckOfALaterFile_CountsWithoutItsTimeOrType(string emptyColumn)
        {
            var firstCheck = Certificate(Passed, file: 8, daysOld: 3);
            firstCheck["createdon"] = AssessmentDate.AddDays(-3);
            firstCheck[emptyColumn] = null;
            _dataverse.SetRows("contoso_compliancerecord",
                firstCheck, Certificate(FailedValidation, file: 7, daysOld: 2), Certificate(Passed, file: 8, daysOld: 1));

            Run();

            Assert.Equal("1 document(s) that failed validation", Factor("Failed Validation").Details);
        }

        [Theory]
        [InlineData(7)]
        [InlineData(8)]
        [InlineData(40000)]
        public void CorrectedCertificate_IsFoundAmongOtherFiles(int fileOfTheCorrectedOne)
        {
            // File 9 was there before the failure, file 5 is an older one, and the superseded ones replace nothing
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(Passed, file: 9, daysOld: 5),
                Certificate(FailedValidation, file: 7, daysOld: 2),
                Inactive(Certificate(FailedValidation, fileOfTheCorrectedOne, daysOld: 1.5), Superseded),
                Certificate(Passed, fileOfTheCorrectedOne, daysOld: 1),
                Certificate(Passed, file: 5, daysOld: 0.7),
                Inactive(Certificate(Passed, file: 50000, daysOld: 0.5), Superseded));

            Run();

            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData(7, 25.25)]
        [InlineData(8, 15.25)]
        public void ImportedCertificates_CountInTheOrderOfTheirChecks(int file, double expectedScoreBeforeTheCorrection)
        {
            var before = Certificate(Passed, file, daysOld: 3);
            var failed = Certificate(FailedValidation, file: 7, daysOld: 2);
            var after = Certificate(Passed, file, daysOld: 1);

            // An import can create them in the opposite order
            after["createdon"] = AssessmentDate.AddHours(-3);
            failed["createdon"] = AssessmentDate.AddHours(-2);
            before["createdon"] = AssessmentDate.AddHours(-1);

            _dataverse.SetRows("contoso_compliancerecord", before, failed);
            Run();
            Assert.Equal((decimal)expectedScoreBeforeTheCorrection, _dataverse.Outputs["RiskScore"]);

            _dataverse.SetRows("contoso_compliancerecord", failed, after);
            Run();
            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData(3, 2, 25.25)]
        [InlineData(2, 3, 0)]
        public void CertificateWithoutATimeOfTheCheck_GoesByTheTimeItWasCreated(double passedDaysOld, double failedDaysOld, double expectedScore)
        {
            var passed = Certificate(Passed, file: 7, passedDaysOld);
            var failed = Certificate(FailedValidation, file: 7, failedDaysOld);

            failed["contoso_validateddate"] = null;
            failed["createdon"] = AssessmentDate.AddDays(-failedDaysOld);
            _dataverse.SetRows("contoso_compliancerecord", passed, failed);
            Run();
            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["RiskScore"]);

            passed["contoso_validateddate"] = null;
            passed["createdon"] = AssessmentDate.AddDays(-passedDaysOld);
            _dataverse.SetRows("contoso_compliancerecord", passed, failed);
            Run();
            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["RiskScore"]);
        }

        [Fact]
        public void OlderFileThatFailsLater_CountsAsWell()
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 8, daysOld: 2), Certificate(FailedValidation, file: 7, daysOld: 1));

            Run();

            Assert.Equal("2 document(s) that failed validation", Factor("Failed Validation").Details);
        }

        [Theory]
        [InlineData("")]
        [InlineData("certificate 7")]
        [InlineData("99999999999")]
        public void FileNumberThatCannotBeRead_ReplacesNothing(string fileNumber)
        {
            var failed = Certificate(FailedValidation, file: null, daysOld: 2);
            failed["contoso_sharepointitemid"] = fileNumber;
            var other = Certificate(Passed, file: null, daysOld: 1);
            other["contoso_sharepointitemid"] = fileNumber;
            _dataverse.SetRows("contoso_compliancerecord", failed, other);

            Run();

            Assert.Equal(15.25m, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData(8, 60.0, 15.25)]
        [InlineData(7, 60.0, 15.25)] // The renewal is a new version of the same file
        [InlineData(8, 2.0, 15.25)]
        [InlineData(8, 1.0, 0)] // Starts today where the day begins before the one in UTC
        [InlineData(8, 1.5, 0)] // The same day, entered in another time zone
        [InlineData(8, 0.0, 0)]
        [InlineData(8, null, 15.25)]
        public void RenewedCertificate_TakesThePlaceOfTheFailedOneWhenItStarts(int file, double? daysUntilStart, double expectedScore)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 2, daysUntilStart: -300),
                Certificate(Passed, file, daysOld: 1, daysUntilExpiry: 400, daysUntilStart: daysUntilStart));

            Run();

            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData(7, 13.9, 0)]
        [InlineData(8, 13.9, 0)]
        [InlineData(7, 14.0, 25.25)] // At midnight, so on the next day
        [InlineData(8, 14.0, 25.25)]
        [InlineData(7, 240.0, 25.25)]
        [InlineData(8, 240.0, 25.25)]
        public void FailureThatWasCorrectedAfterTheAssessmentDate_StillCounts(int file, double hoursLater, double expectedScore)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 0),
                Certificate(Passed, file, daysOld: -hoursLater / 24));

            Run();

            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData(0, "1 of 1")]
        [InlineData(1, "1 of 1")] // Today for a caller can still be yesterday in UTC
        [InlineData(2, "0 of 1")]
        public void FailureThatHasBeenCorrected_StillCountsOnceTheAssessmentDateHasEndedEverywhere(int daysAgo, string expectedDetails)
        {
            DateTime now;
            do
            {
                now = DateTime.UtcNow;
                var failed = Certificate(FailedValidation, file: 7, daysOld: 0);
                var corrected = Certificate(Passed, file: 7, daysOld: 0);
                failed["contoso_expirationdate"] = corrected["contoso_expirationdate"] = now.Date.AddDays(200);
                failed["contoso_validateddate"] = now.AddDays(-10);
                corrected["contoso_validateddate"] = now.AddDays(1);
                _dataverse.SetRows("contoso_compliancerecord", failed, corrected);
                _dataverse.Inputs["AssessmentDate"] = now.AddDays(-daysAgo);

                Run();
            } while (now.Date != DateTime.UtcNow.Date); // Midnight has passed meanwhile

            Assert.StartsWith(expectedDetails + " documents current", Factor("Completeness").Details);
        }

        [Theory]
        [InlineData(7, Passed)]
        [InlineData(7, FailedValidation)]
        [InlineData(8, Passed)]
        [InlineData(8, FailedValidation)]
        [InlineData(8, NeedsReview)]
        [InlineData(8, null)]
        public void CertificateThatWasCheckedAfterTheAssessmentDate_DoesNotCountNextToAFailureOfThatDay(int file, int? validationResult)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 5),
                Certificate(validationResult, file, daysOld: -10));

            Run();

            Assert.StartsWith("0 of 1 documents current", Factor("Completeness").Details);
        }

        [Fact]
        public void OtherCertificatesOfTheAssessmentDate_CountNextToAFailureOfThatDay()
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(Passed, file: 6, daysOld: 5),
                Certificate(FailedValidation, file: 7, daysOld: 5),
                Certificate(FailedValidation, file: 6, daysOld: -5),
                Certificate(Passed, file: 8, daysOld: -10));

            Run();

            Assert.StartsWith("1 of 2 documents current", Factor("Completeness").Details);
        }

        [Theory]
        [InlineData(7, Passed, "1 of 1")]
        [InlineData(7, FailedValidation, "0 of 1")]
        [InlineData(8, Passed, "2 of 2")]
        [InlineData(8, FailedValidation, "1 of 2")]
        public void CertificateThatWasCheckedAfterTheAssessmentDate_CountsWithoutAFailureOfThatDay(int file, int validationResult, string expectedDetails)
        {
            var taxForm = Certificate(FailedValidation, file: 9, daysOld: 5);
            taxForm["contoso_compliancedoctype"] = Option(TaxForm);
            taxForm["statuscode"] = Option(Superseded);
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(Passed, file: 7, daysOld: 5),
                Certificate(validationResult, file, daysOld: -10),
                taxForm);

            Run();

            Assert.StartsWith(expectedDetails + " documents current", Factor("Completeness").Details);
        }

        [Theory]
        [InlineData(null, null, "0 of 1")]
        [InlineData(7, Expired, "0 of 1")]
        [InlineData(7, Superseded, "1 of 1")]
        public void FailureOfTheAssessmentDate_LeavesOutLaterCertificatesUnlessItWasSuperseded(int? file, int? statusCode, string expectedDetails)
        {
            var failed = Certificate(FailedValidation, file, daysOld: 5);
            if (statusCode != null)
                Inactive(failed, statusCode.Value)["modifiedon"] = AssessmentDate.AddDays(-1);
            _dataverse.SetRows("contoso_compliancerecord", failed, Certificate(Passed, file: 8, daysOld: -10));

            Run();

            Assert.StartsWith(expectedDetails + " documents current", Factor("Completeness").Details);
        }

        [Theory]
        [InlineData(Superseded, 0.0, "0 of 1")]
        [InlineData(Superseded, 13.9, "0 of 1")]
        [InlineData(Superseded, 14.0, "1 of 1")] // At midnight, so on the next day
        [InlineData(Superseded, null, "1 of 1")]
        [InlineData(Expired, 13.9, "0 of 2")]
        [InlineData(Expired, 14.0, "1 of 2")]
        [InlineData(Revoked, 13.9, "0 of 2")]
        [InlineData(Revoked, 14.0, "1 of 2")]
        public void LaterCertificate_CountsWhenOneOfThatDayCanHaveBeenDeactivatedSince(int statusCode, double? modifiedHoursLater, string expectedDetails)
        {
            var deactivated = Inactive(Certificate(Passed, file: null, daysOld: 5), statusCode);
            deactivated["modifiedon"] = modifiedHoursLater == null ? (DateTime?)null : AssessmentDate.AddHours(modifiedHoursLater.Value);
            _dataverse.SetRows("contoso_compliancerecord",
                deactivated,
                Certificate(FailedValidation, file: 7, daysOld: 5),
                Certificate(Passed, file: 7, daysOld: -10));

            Run();

            Assert.StartsWith(expectedDetails + " documents current", Factor("Completeness").Details);
        }

        [Theory]
        [InlineData(Superseded)]
        [InlineData(Expired)]
        [InlineData(Revoked)]
        public void LaterCertificate_DoesNotCountWhenOnlyOtherRecordsWereDeactivatedSince(int statusCode)
        {
            var taxForm = Inactive(Certificate(Passed, file: 6, daysOld: 5), Superseded);
            taxForm["contoso_compliancedoctype"] = Option(TaxForm);
            var laterOne = Inactive(Certificate(Passed, file: 8, daysOld: -14.0 / 24, daysUntilStart: 50), statusCode); // At midnight, so on the next day
            var failed = Certificate(FailedValidation, file: 7, daysOld: 5);
            taxForm["modifiedon"] = laterOne["modifiedon"] = failed["modifiedon"] = AssessmentDate.AddDays(20);
            _dataverse.SetRows("contoso_compliancerecord", taxForm, laterOne, failed, Certificate(Passed, file: 9, daysOld: -10));

            Run();

            Assert.StartsWith("0 of 1 documents current", Factor("Completeness").Details);
        }

        [Theory]
        [InlineData(-10.0, null, "0 of 1")]
        [InlineData(5.0, null, "1 of 1")]
        [InlineData(-10.0, 5.0, "1 of 1")] // Imported after that day
        [InlineData(5.0, -10.0, "0 of 1")]
        public void CorrectionWithoutATimeOfTheCheck_CountsFromTheDayOfItsCreation(double createdDaysOld, double? checkedDaysOld, string expectedDetails)
        {
            var corrected = Certificate(Passed, file: 8, daysOld: checkedDaysOld ?? 0);
            corrected["createdon"] = AssessmentDate.AddDays(-createdDaysOld);
            if (checkedDaysOld == null)
                corrected.Attributes.Remove("contoso_validateddate");
            _dataverse.SetRows("contoso_compliancerecord", Certificate(FailedValidation, file: 7, daysOld: 20), corrected);

            Run();

            Assert.StartsWith(expectedDetails + " documents current", Factor("Completeness").Details);
        }

        [Fact]
        public void OtherDocumentsFromAfterTheAssessmentDate_StillCount()
        {
            var taxForm = Certificate(Passed, file: 9, daysOld: -10);
            taxForm["contoso_compliancedoctype"] = Option(TaxForm);
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 5),
                Certificate(Passed, file: null, daysOld: -10),
                taxForm);

            Run();

            Assert.StartsWith("2 of 3 documents current", Factor("Completeness").Details);
        }

        [Fact]
        public void ExpiredCertificateThatHadFailed_CountsUntilTheRenewalStarts()
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 2, daysUntilExpiry: -5, daysUntilStart: -370),
                Certificate(Passed, file: 8, daysOld: 1, daysUntilExpiry: 400, daysUntilStart: 60));

            Run();

            Assert.Equal("1 expired document(s)", Factor("Expired Documents").Details);
        }

        [Theory]
        [InlineData(7)]
        [InlineData(8)]
        public void LaterPolicy_StillReplacesTheFailedOneAfterItHasExpired(int fileOfTheLaterPolicy)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 400, daysUntilExpiry: -370, daysUntilStart: -735),
                Certificate(Passed, fileOfTheLaterPolicy, daysOld: 300, daysUntilExpiry: -5, daysUntilStart: -370));

            Run();

            Assert.Equal("1 expired document(s)", Factor("Expired Documents").Details);
        }

        [Theory]
        [InlineData(8, 9)]
        [InlineData(8, 8)] // The renewal is a new version of the corrected file
        [InlineData(7, 7)]
        public void EarlyRenewal_DoesNotBringBackACorrectedFailure(int fileOfTheCorrectedOne, int fileOfTheRenewal)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 3),
                Certificate(Passed, fileOfTheCorrectedOne, daysOld: 2),
                Certificate(Passed, fileOfTheRenewal, daysOld: 1, daysUntilStart: 60));

            Run();

            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData(-300.0, 60.0, "2 document(s) that failed validation")]
        [InlineData(60.0, -300.0, "2 document(s) that failed validation")]
        [InlineData(-300.0, -10.0, "1 document(s) that failed validation")]
        public void FailedCertificatesOfTwoPolicies_BothCountUntilTheRenewalStarts(double daysUntilStartOfTheFirst, double daysUntilStartOfTheSecond, string expectedDetails)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 2, daysUntilStart: daysUntilStartOfTheFirst),
                Certificate(FailedValidation, file: 8, daysOld: 1, daysUntilStart: daysUntilStartOfTheSecond));

            Run();

            Assert.Equal(expectedDetails, Factor("Failed Validation").Details);
        }

        [Theory]
        [InlineData(60.0, 60.0, 0)]
        [InlineData(60.4, 60.0, 0)] // The same day, entered in another time zone
        [InlineData(59.0, 60.0, 15.25)] // Replaces it once it has started
        [InlineData(61.0, 60.0, 15.25)]
        [InlineData(-10.0, -11.0, 15.25)]
        [InlineData(60.0, -300.0, 15.25)] // The running policy after a failed renewal
        [InlineData(-10.0, -300.0, 15.25)] // The same after the renewal has started
        [InlineData(-300.0, -10.0, 0)]
        [InlineData(1.0, 2.0, 15.25)]
        [InlineData(0.0, 1.0, 0)]
        [InlineData(null, 60.0, 15.25)]
        [InlineData(null, -10.0, 0)]
        [InlineData(60.0, null, 15.25)]
        [InlineData(2.0, null, 15.25)]
        [InlineData(1.0, null, 15.25)]
        [InlineData(-10.0, null, 15.25)] // Without a date, it can be the one of an earlier policy
        [InlineData(null, null, 0)]
        public void StartDates_DecideWhetherAnotherFileReplacesTheFailedOne(double? daysUntilStartOfTheFailedOne, double? daysUntilStart, double expectedScore)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 2, daysUntilStart: daysUntilStartOfTheFailedOne),
                Certificate(Passed, file: 8, daysOld: 1, daysUntilStart: daysUntilStart));

            Run();

            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData(0, 15.25)]
        [InlineData(29, 15.25)]
        [InlineData(58, 15.25)]
        [InlineData(59, 0)] // From here on, the later policy counts as started
        [InlineData(60, 0)]
        public void FailedRenewal_CountsUntilALaterPolicyHasStarted(int daysLater, double expectedScore)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 2, daysUntilExpiry: 395, daysUntilStart: 30 - daysLater),
                Certificate(Passed, file: 8, daysOld: 1, daysUntilExpiry: 425, daysUntilStart: 60 - daysLater));

            Run();

            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["RiskScore"]);
        }

        [Fact]
        public void LaterFile_ReplacesTheFailedOneOnceTheRightCertificateIsInIt()
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 3),
                Certificate(FailedValidation, file: 8, daysOld: 2, daysUntilExpiry: -100, daysUntilStart: -465), // The one of last year
                Certificate(Passed, file: 8, daysOld: 1));

            Run();

            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
        }

        [Fact]
        public void CorrectedRenewal_StillCountsWhenTheRunningPolicyIsPutIntoItsFile()
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 3, daysUntilStart: 60),
                Certificate(Passed, file: 8, daysOld: 2, daysUntilStart: 60),
                Certificate(Passed, file: 8, daysOld: 1, daysUntilStart: -300));

            Run();

            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
            Assert.StartsWith("2 of 2 documents current", Factor("Completeness").Details);
        }

        [Fact]
        public void FailedRenewal_CountsUntilTheRightCertificateIsInItsFile()
        {
            var failed = Certificate(FailedValidation, file: 7, daysOld: 3, daysUntilStart: 60);
            var runningPolicy = Certificate(Passed, file: 7, daysOld: 2, daysUntilStart: -300);
            _dataverse.SetRows("contoso_compliancerecord", failed, runningPolicy);
            Run();
            Assert.Equal(15.25m, _dataverse.Outputs["RiskScore"]);

            _dataverse.SetRows("contoso_compliancerecord", failed, runningPolicy, Certificate(Passed, file: 7, daysOld: 1, daysUntilStart: 60));
            Run();
            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
            Assert.StartsWith("2 of 2 documents current", Factor("Completeness").Details);
        }

        [Theory]
        [InlineData(FailedValidation, 60.0, 60.0, "1 of 1")]
        [InlineData(FailedValidation, 60.4, 60.0, "1 of 1")] // The same day, entered in another time zone
        [InlineData(FailedValidation, 59.0, 60.0, "1 of 2")] // Replaces it once it has started
        [InlineData(FailedValidation, 61.0, 60.0, "1 of 2")]
        [InlineData(FailedValidation, -10.0, -11.0, "1 of 2")]
        [InlineData(FailedValidation, 60.0, -300.0, "1 of 2")] // The running policy in the file of a failed renewal
        [InlineData(FailedValidation, 60.0, null, "1 of 2")]
        [InlineData(FailedValidation, 1.0, null, "1 of 2")]
        [InlineData(FailedValidation, -10.0, null, "1 of 2")]
        [InlineData(FailedValidation, -10.0, -300.0, "1 of 2")] // The same after the renewal has started
        [InlineData(FailedValidation, 1.0, 2.0, "1 of 2")]
        [InlineData(FailedValidation, 0.0, 1.0, "1 of 1")]
        [InlineData(FailedValidation, null, 60.0, "1 of 2")]
        [InlineData(FailedValidation, null, -10.0, "1 of 1")]
        [InlineData(FailedValidation, null, null, "1 of 1")]
        [InlineData(Passed, 60.0, 60.0, "1 of 1")]
        [InlineData(Passed, 59.0, 60.0, "2 of 2")]
        [InlineData(Passed, 61.0, 60.0, "2 of 2")]
        [InlineData(Passed, 60.0, -300.0, "2 of 2")]
        [InlineData(Passed, -10.0, -300.0, "2 of 2")]
        [InlineData(Passed, 1.0, 2.0, "2 of 2")]
        [InlineData(Passed, 0.0, 1.0, "1 of 1")]
        public void StartDates_DecideWhetherANewVersionReplacesTheOneBefore(int resultOfTheOneBefore, double? daysUntilStartOfTheOneBefore, double? daysUntilStart, string expectedDetails)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(resultOfTheOneBefore, file: 7, daysOld: 2, daysUntilStart: daysUntilStartOfTheOneBefore),
                Certificate(Passed, file: 7, daysOld: 1, daysUntilStart: daysUntilStart));

            Run();

            Assert.StartsWith(expectedDetails + " documents current", Factor("Completeness").Details);
        }

        [Theory]
        [InlineData(TaxForm, TaxForm, 8)]
        [InlineData(TaxForm, TaxForm, 7)]
        [InlineData(BusinessLicense, BusinessLicense, 8)]
        [InlineData(BusinessLicense, InsuranceCertificate, 8)]
        [InlineData(InsuranceCertificate, BusinessLicense, 8)]
        [InlineData(InsuranceCertificate, BusinessLicense, 7)]
        [InlineData(null, null, 8)]
        public void OnlyInsuranceCertificates_ReplaceEachOther(int? typeOfTheFailedOne, int? typeOfTheOtherOne, int fileOfTheOtherOne)
        {
            var failed = Certificate(FailedValidation, file: 7, daysOld: 2);
            failed["contoso_compliancedoctype"] = Option(typeOfTheFailedOne);
            var other = Certificate(Passed, fileOfTheOtherOne, daysOld: 1);
            other["contoso_compliancedoctype"] = Option(typeOfTheOtherOne);
            _dataverse.SetRows("contoso_compliancerecord", failed, other);

            Run();

            Assert.Equal(15.25m, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData(200, 0, "1 of 1 documents current")]
        [InlineData(10, 1.75, "1 of 1 documents current")]
        [InlineData(-5, 25.25, "0 of 1 documents current")]
        public void PassedCertificateThatIsCheckedAgain_CountsOnce(int daysUntilExpiry, double expectedScore, string expectedDetails)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(Passed, file: 7, daysOld: 3, daysUntilExpiry), Certificate(Passed, file: 7, daysOld: 2, daysUntilExpiry),
                Certificate(Passed, file: 7, daysOld: 1, daysUntilExpiry));

            Run();

            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["RiskScore"]);
            Assert.StartsWith(expectedDetails, Factor("Completeness").Details);
        }

        [Theory]
        [InlineData(7, 25.25)]
        [InlineData(8, 15.25)] // The certificate that passed is still on file
        public void CertificateThatFails_TakesThePlaceOfThePassedOneInTheSameFile(int fileOfTheFailedOne, double expectedScore)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(Passed, file: 7, daysOld: 2), Certificate(FailedValidation, fileOfTheFailedOne, daysOld: 1));

            Run();

            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData(Passed, -5, -3.0, 0)]
        [InlineData(Passed, -5, 60.0, 15.25)]
        [InlineData(FailedValidation, 100, 60.0, 15.25)]
        [InlineData(FailedValidation, 100, 0.0, 25.25)]
        public void RenewedCertificateInTheSameFile_TakesThePlaceOfThePassedOneWhenItStarts(int validationResult, int daysUntilExpiry, double daysUntilStart, double expectedScore)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(Passed, file: 7, daysOld: 300, daysUntilExpiry, daysUntilStart: -330),
                Certificate(validationResult, file: 7, daysOld: 1, daysUntilExpiry: 400, daysUntilStart: daysUntilStart));

            Run();

            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData(Revoked)]
        [InlineData(Expired)]
        public void PassedCertificateThatWasDeactivated_CountsAsExpiredWhenItsFileIsCheckedAgain(int statusCode)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Inactive(Certificate(Passed, file: 7, daysOld: 2), statusCode), Certificate(Passed, file: 7, daysOld: 1));

            Run();

            Assert.Equal("1 expired document(s)", Factor("Expired Documents").Details);
        }

        [Theory]
        [InlineData(Revoked, 25.25)]
        [InlineData(Superseded, 0)]
        public void DeactivatedCheck_TakesThePlaceOfTheOneBeforeUnlessItIsSuperseded(int statusCode, double expectedScore)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(Passed, file: 7, daysOld: 2), Inactive(Certificate(Passed, file: 7, daysOld: 1), statusCode));

            Run();

            Assert.Equal((decimal)expectedScore, _dataverse.Outputs["RiskScore"]);
        }

        [Fact]
        public void CertificateThatFailedSeveralTimes_CountsOnce()
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 4), Certificate(FailedValidation, file: 7, daysOld: 3),
                Certificate(FailedValidation, file: 8, daysOld: 2), Certificate(FailedValidation, file: 8, daysOld: 1));

            Run();

            Assert.Equal(85m, _dataverse.Outputs["ComplianceScore"]);
            Assert.Equal("1 document(s) that failed validation", Factor("Failed Validation").Details);
        }

        [Theory]
        [InlineData(Passed, Expired)]
        [InlineData(Passed, Revoked)]
        [InlineData(FailedValidation, Revoked)]
        public void NewerCertificate_KeepsThePlaceOfTheFailedOneWhenItIsNoLongerActive(int validationResult, int statusCode)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 2), Inactive(Certificate(validationResult, file: 8, daysOld: 1), statusCode));

            Run();

            Assert.Equal(25.25m, _dataverse.Outputs["RiskScore"]);
            Assert.Equal("1 expired document(s)", Factor("Expired Documents").Details);
            Assert.DoesNotContain("Failed Validation", FactorNames());
        }

        [Fact]
        public void NewerCertificate_KeepsThePlaceOfTheFailedOneAfterItsExpiryDate()
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 2), Certificate(Passed, file: 8, daysOld: 1, daysUntilExpiry: -1));

            Run();

            Assert.Equal(25.25m, _dataverse.Outputs["RiskScore"]);
            Assert.DoesNotContain("Failed Validation", FactorNames());
        }

        [Theory]
        [InlineData(Passed)]
        [InlineData(FailedValidation)]
        public void SupersededCertificate_ReplacesNothing(int validationResult)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(FailedValidation, file: 7, daysOld: 2), Inactive(Certificate(validationResult, file: 8, daysOld: 1), Superseded));

            Run();

            Assert.Equal(25.25m, _dataverse.Outputs["RiskScore"]);
            Assert.Equal("1 document(s) that failed validation", Factor("Failed Validation").Details);
        }

        [Fact]
        public void RevokedCertificateThatHadFailed_IsReplacedAsWell()
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Inactive(Certificate(FailedValidation, file: 7, daysOld: 2), Revoked), Certificate(Passed, file: 8, daysOld: 1));

            Run();

            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData(Passed)]
        [InlineData(NeedsReview)]
        [InlineData(null)]
        public void ExpiredCertificateThatDidNotFail_CountsEvenWhenARenewedOneIsOnFile(int? validationResult)
        {
            _dataverse.SetRows("contoso_compliancerecord",
                Certificate(validationResult, file: 7, daysOld: 400, daysUntilExpiry: -5), Certificate(Passed, file: 8, daysOld: 1));

            Run();

            Assert.Equal(15.25m, _dataverse.Outputs["RiskScore"]);
        }

        [Theory]
        [InlineData(1, 2)]
        [InlineData(2, 1)]
        public void CorrectedCertificate_OnAnotherPage_StillTakesThePlaceOfTheFailedOne(byte idOfTheFailedOne, byte idOfTheCorrectedOne)
        {
            var failed = Certificate(FailedValidation, file: 7, daysOld: 2);
            failed.Id = new Guid(idOfTheFailedOne, 0, 0, new byte[8]);
            var corrected = Certificate(Passed, file: 8, daysOld: 1);
            corrected.Id = new Guid(idOfTheCorrectedOne, 0, 0, new byte[8]);
            _dataverse.PageSize = 1;
            _dataverse.SetRows("contoso_compliancerecord", failed, corrected);

            Run();

            Assert.Equal(0m, _dataverse.Outputs["RiskScore"]);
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
                "High: Investigate reason for vendor hold status in ERP and resolve before resuming orders",
                "High: Request a corrected document (see validation notes). Once in force, set all records it replaces to Superseded if one still counts",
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

        /// <summary>An insurance certificate as the document flow stores it. A later file has a higher number.</summary>
        private Entity Certificate(int? validationResult, int? file, double daysOld, int? daysUntilExpiry = 200, double? daysUntilStart = -100)
        {
            var certificate = Document(daysUntilExpiry, validationResult);
            certificate["contoso_compliancedoctype"] = Option(InsuranceCertificate);
            certificate["contoso_issuedate"] = daysUntilStart == null ? (DateTime?)null : AssessmentDate.Date.AddDays(daysUntilStart.Value);
            certificate["contoso_sharepointitemid"] = file?.ToString();
            certificate["contoso_validateddate"] = AssessmentDate.AddDays(-daysOld);
            return certificate;
        }

        private static Entity Inactive(Entity document, int statusCode)
        {
            document["statecode"] = Option(1);
            document["statuscode"] = Option(statusCode);
            return document;
        }

        private static OptionSetValue Option(int? value) => value == null ? null : new OptionSetValue(value.Value);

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
