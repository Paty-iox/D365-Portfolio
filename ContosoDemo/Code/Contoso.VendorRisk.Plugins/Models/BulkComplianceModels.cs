using System;
using System.Collections.Generic;
using System.Linq;

namespace Contoso.VendorRisk.Plugins.Models
{
    public class BulkComplianceInput
    {
        public List<Guid> VendorIds { get; set; }
        public List<string> CheckTypes { get; set; }
        public bool FailFast { get; set; }

        public BulkComplianceInput()
        {
            VendorIds = new List<Guid>();
            CheckTypes = new List<string>();
            FailFast = false;
        }
    }

    public class BulkComplianceResult
    {
        public int TotalVendors { get; set; }
        public int RequestedCount { get; set; }
        public int ProcessedCount { get; set; }
        public int PassedCount { get; set; }
        public int FailedCount { get; set; }
        public bool FailFastTriggered { get; set; }
        public List<Guid> SkippedVendorIds { get; set; }
        public List<VendorComplianceResult> Results { get; set; }
        public long ExecutionTimeMs { get; set; }

        // Configuration observability
        public string ConfigSource { get; set; }
        public string ConfigWarning { get; set; }

        public BulkComplianceResult()
        {
            Results = new List<VendorComplianceResult>();
            SkippedVendorIds = new List<Guid>();
        }
    }

    public class VendorComplianceResult
    {
        public Guid VendorId { get; set; }
        public string VendorNumber { get; set; }
        public string VendorName { get; set; }
        public string OverallStatus { get; set; }
        public List<ComplianceCheck> Checks { get; set; }
        public int FailedChecks { get; set; }
        public int WarningChecks { get; set; }
        public string ErrorMessage { get; set; }

        public VendorComplianceResult()
        {
            Checks = new List<ComplianceCheck>();
        }
    }

    public class ComplianceCheck
    {
        public string CheckType { get; set; }
        public string Status { get; set; }
        public string Message { get; set; }
        public Dictionary<string, object> Details { get; set; }

        public ComplianceCheck()
        {
            Details = new Dictionary<string, object>();
        }
    }

    public static class CheckStatus
    {
        public const string Pass = "Pass";
        public const string Fail = "Fail";
        public const string Warning = "Warning";
        public const string Skipped = "Skipped";
    }

    public static class CheckType
    {
        public const string DocumentExpiry = "DocumentExpiry";
        public const string SAMStatus = "SAMStatus";
        public const string Debarment = "Debarment";
        public const string OSHAViolations = "OSHAViolations";
        public const string ERPStatus = "ERPStatus";

        public static readonly List<string> All = new List<string>
        {
            DocumentExpiry,
            SAMStatus,
            Debarment,
            OSHAViolations,
            ERPStatus
        };

        /// <summary>Returns the check with this name, ignoring case and outer spaces, or null when there is none.</summary>
        public static string Find(string name)
        {
            return All.FirstOrDefault(check => string.Equals(check, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }

    public class BulkComplianceConfig : IApiConfig
    {
        // The registry and ERP queries read one page, and their data source returns 100 rows unless it is asked for more
        private const int MostVendorsPerCall = 100;
        private const int MaxWarningDays = 3650;

        public int MaxVendorsPerCall { get; set; }
        public int DocumentExpiryWarningDays { get; set; }
        public int MaxOSHAViolations { get; set; }
        public int OSHAWarningThreshold { get; set; }
        public List<string> AllowedSAMStatuses { get; set; }
        public List<string> EnabledCheckTypes { get; set; }

        public BulkComplianceConfig()
        {
            // A setting the JSON leaves out keeps these values, so an explicit 0 can be told apart
            MaxVendorsPerCall = MostVendorsPerCall;
            DocumentExpiryWarningDays = 30;
            MaxOSHAViolations = 3;
            OSHAWarningThreshold = 1;
        }

        public void MergeWithDefaults()
        {
            if (AllowedSAMStatuses == null || AllowedSAMStatuses.Count == 0)
                AllowedSAMStatuses = new List<string> { "Active" };

            AllowedSAMStatuses = AllowedSAMStatuses.Select(status => status?.Trim()).ToList();

            if (EnabledCheckTypes == null || EnabledCheckTypes.Count == 0)
                EnabledCheckTypes = new List<string>(CheckType.All);

            // FindProblem reports a name that isn't a check
            EnabledCheckTypes = EnabledCheckTypes.Select(name => CheckType.Find(name) ?? name).Distinct().ToList();
        }

        public string FindProblem()
        {
            if (MaxVendorsPerCall < 1 || MaxVendorsPerCall > MostVendorsPerCall)
                return $"MaxVendorsPerCall must be between 1 and {MostVendorsPerCall}.";

            if (DocumentExpiryWarningDays < 0 || DocumentExpiryWarningDays > MaxWarningDays)
                return $"DocumentExpiryWarningDays must be between 0 and {MaxWarningDays}.";

            if (MaxOSHAViolations < 0 || OSHAWarningThreshold < 0)
                return "MaxOSHAViolations and OSHAWarningThreshold cannot be negative.";

            if (AllowedSAMStatuses.Any(string.IsNullOrEmpty))
                return "AllowedSAMStatuses cannot contain an empty value.";

            if (EnabledCheckTypes.Any(name => !CheckType.All.Contains(name)))
                return $"EnabledCheckTypes can only contain {string.Join(", ", CheckType.All)}.";

            return null;
        }
    }
}
