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
        private const int FailedValidation = 100000001;

        /// <summary>Counts the compliance documents of each vendor by how they stand on the given day.</summary>
        public static Dictionary<Guid, ComplianceData> CountByVendor(IOrganizationService service, ICollection<Guid> vendorIds, DateTime today, int warningDays)
        {
            var result = vendorIds.ToDictionary(id => id, id => new ComplianceData());
            var warningDate = today.AddDays(warningDays);

            var query = new QueryExpression("contoso_compliancerecord")
            {
                ColumnSet = new ColumnSet("contoso_vendor", "contoso_expirationdate", "contoso_validationresult", "statecode", "statuscode"),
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

            EntityCollection page;
            do
            {
                page = service.RetrieveMultiple(query);

                foreach (var record in page.Entities)
                {
                    var vendor = record.GetAttributeValue<EntityReference>("contoso_vendor");
                    if (vendor != null && result.TryGetValue(vendor.Id, out var data))
                        Count(record, data, today, warningDate);
                }

                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            } while (page.MoreRecords);

            return result;
        }

        private static void Count(Entity record, ComplianceData data, DateTime today, DateTime warningDate)
        {
            // Another document took its place, so it says nothing about the vendor any more
            if (record.GetAttributeValue<OptionSetValue>("statuscode")?.Value == Superseded)
                return;

            data.TotalDocuments++;

            // The stored time depends on the time zone of the person who entered the date
            var expirationDate = record.GetAttributeValue<DateTime?>("contoso_expirationdate")?.Date;
            var isActive = (record.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? Active) == Active;

            if (!isActive || expirationDate < today)
            {
                data.ExpiredDocuments++;
            }
            else if (record.GetAttributeValue<OptionSetValue>("contoso_validationresult")?.Value == FailedValidation)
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
