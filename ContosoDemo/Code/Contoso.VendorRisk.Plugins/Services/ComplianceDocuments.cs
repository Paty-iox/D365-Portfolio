using System;
using System.Collections.Generic;
using System.Linq;
using Contoso.VendorRisk.Plugins.Models;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace Contoso.VendorRisk.Plugins.Services
{
    internal static class ComplianceDocuments
    {
        private const int Active = 0;
        private const int Superseded = 330650004;
        private const int InsuranceCertificate = 100000000;
        private const int Passed = 100000000;
        private const int FailedValidation = 100000001;

        /// <summary>Counts the compliance documents of each vendor by how they stand on the given day.</summary>
        public static Dictionary<Guid, ComplianceData> CountByVendor(IOrganizationService service, ICollection<Guid> vendorIds, DateTime today, int warningDays)
        {
            var result = vendorIds.ToDictionary(id => id, id => new ComplianceData());
            var warningDate = today.AddDays(warningDays);

            var query = new QueryExpression("contoso_compliancerecord")
            {
                ColumnSet = new ColumnSet(
                    "contoso_vendor", "contoso_compliancedoctype", "contoso_issuedate", "contoso_expirationdate", "contoso_sharepointitemid",
                    "contoso_validationresult", "contoso_validateddate", "createdon", "modifiedon", "statecode", "statuscode"),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("contoso_vendor", ConditionOperator.In, vendorIds.Cast<object>().ToArray())
                    }
                },
                // Without a fixed order the same record can come back on two pages
                Orders = { new OrderExpression("contoso_compliancerecordid", OrderType.Ascending) },
                PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 }
            };

            var records = new List<Entity>();
            EntityCollection page;
            do
            {
                page = service.RetrieveMultiple(query);
                records.AddRange(page.Entities);

                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            } while (page.MoreRecords);

            var documentsByVendor = records.ToLookup(record => record.GetAttributeValue<EntityReference>("contoso_vendor")?.Id);
            foreach (var vendorId in vendorIds)
            {
                foreach (var document in WithoutReplacedOnes(WithoutLaterOnes(documentsByVendor[vendorId], today), today))
                    Count(document, result[vendorId], today, warningDate);
            }

            return result;
        }

        /// <summary>When a certificate had failed by a day in the past, leaves out the ones from files that were checked after that day. So a failure that was only corrected later still counts.</summary>
        private static IEnumerable<Entity> WithoutLaterOnes(IEnumerable<Entity> documentsOfVendor, DateTime today)
        {
            // Yesterday in UTC can still be today for a caller
            if (today >= DateTime.UtcNow.Date.AddDays(-1))
                return documentsOfVendor;

            var tomorrow = today.AddDays(1);
            var certificates = documentsOfVendor.Where(document => Option(document, "contoso_compliancedoctype") == InsuranceCertificate).ToList();
            var ofThatDay = certificates.Where(document => CheckedOn(document) < tomorrow).ToList();

            // One that was changed after that day can have been deactivated since, and a later one can have taken its place. Without that one, the vendor would look worse than on that day
            var allStandAsOnThatDay = ofThatDay.All(document => IsActive(document) || document.GetAttributeValue<DateTime?>("modifiedon") < tomorrow);
            if (!allStandAsOnThatDay || !ofThatDay.Any(document => IsCertificate(document, FailedValidation)))
                return documentsOfVendor;

            return documentsOfVendor.Except(certificates.Where(document => FileNumber(document) != null && CheckedOn(document) >= tomorrow));
        }

        /// <summary>Leaves out the documents whose place another one has taken. They say nothing about the vendor any more.</summary>
        private static IEnumerable<Entity> WithoutReplacedOnes(IEnumerable<Entity> documentsOfVendor, DateTime today)
        {
            // Where the day begins before the one in UTC, a policy that starts today has the date of tomorrow
            var tomorrow = today.AddDays(1);

            var records = documentsOfVendor
                .Select(document => new
                {
                    Document = document,
                    HasFailed = IsCertificate(document, FailedValidation),
                    File = FileNumber(document),
                    CheckedOn = CheckedOn(document),
                    Start = StartDate(document)
                })
                .Where(record => record.File != null)
                .ToList();

            var firstCheckOfFile = records
                .GroupBy(record => record.File.Value)
                .ToDictionary(file => file.Key, file => file.Min(record => record.CheckedOn));

            var checks = records
                .Where(record => record.HasFailed || IsCertificate(record.Document, Passed))
                .ToList();

            // Every change to a file has it checked again, so a newer check of a file replaces the older ones. A passed certificate that was deactivated by hand still counts as expired.
            // Another file only replaces a failed certificate, and only when it was uploaded later and was first checked after the failure.
            // In both cases, a policy with the same start takes the place at once, one that starts later as soon as it has started, and one that starts earlier never.
            var replaced = checks
                .Where(older => (older.HasFailed || IsActive(older.Document)) && checks.Any(newer =>
                    newer.CheckedOn > older.CheckedOn
                    && (newer.Start == older.Start || (newer.Start > older.Start && newer.Start <= tomorrow))
                    && (newer.File == older.File
                        || (older.HasFailed
                            && newer.File > older.File
                            && firstCheckOfFile[newer.File.Value] > older.CheckedOn))))
                .Select(older => older.Document);

            return documentsOfVendor.Where(document => Option(document, "statuscode") != Superseded).Except(replaced);
        }

        /// <summary>The time of the check. An import can create the records in another order than that of the checks.</summary>
        private static DateTime CheckedOn(Entity document) =>
            document.GetAttributeValue<DateTime?>("contoso_validateddate") ?? document.GetAttributeValue<DateTime>("createdon");

        /// <summary>The day on which the policy starts. The document flow stores it as the issue date. A policy without one counts as the earliest.</summary>
        private static DateTime StartDate(Entity document) => (document.GetAttributeValue<DateTime?>("contoso_issuedate") ?? DateTime.MinValue).Date;

        /// <summary>Tells whether this is an insurance certificate with the given validation result, and not a superseded one.</summary>
        private static bool IsCertificate(Entity document, int validationResult) =>
            Option(document, "contoso_compliancedoctype") == InsuranceCertificate
            && Option(document, "contoso_validationresult") == validationResult
            && Option(document, "statuscode") != Superseded;

        /// <summary>SharePoint numbers the files of a library in the order of their upload. A changed file keeps its number.</summary>
        private static int? FileNumber(Entity document) =>
            int.TryParse(document.GetAttributeValue<string>("contoso_sharepointitemid"), out var number) ? number : (int?)null;

        private static bool IsActive(Entity document) => (Option(document, "statecode") ?? Active) == Active;

        private static int? Option(Entity record, string column) => record.GetAttributeValue<OptionSetValue>(column)?.Value;

        private static void Count(Entity record, ComplianceData data, DateTime today, DateTime warningDate)
        {
            data.TotalDocuments++;

            // The stored time depends on the time zone of the person who entered the date
            var expirationDate = record.GetAttributeValue<DateTime?>("contoso_expirationdate")?.Date;

            if (!IsActive(record) || expirationDate < today)
            {
                data.ExpiredDocuments++;
            }
            else if (Option(record, "contoso_validationresult") == FailedValidation)
            {
                data.FailedValidationDocuments++;
            }
            else if (expirationDate == null)
            {
                data.MissingExpirationDocuments++;
            }
            else
            {
                data.CurrentDocuments++;
                if (expirationDate <= warningDate)
                    data.ExpiringSoonDocuments++;
            }
        }
    }
}
