using System;
using System.Linq;
using Contoso.VendorRisk.Plugins.Models;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json;

namespace Contoso.VendorRisk.Plugins.Services
{
    /// <summary>The settings of one API, read from its active record in API Config (contoso_apiconfig).</summary>
    internal sealed class ApiConfig<T> where T : class, IApiConfig, new()
    {
        private ApiConfig(T settings, string source, string warning)
        {
            Settings = settings;
            Source = source;
            Warning = warning;
        }

        public T Settings { get; }
        public string Source { get; }
        public string Warning { get; }

        /// <summary>Uses the defaults when there are no settings. Settings that can't be used stop the call.</summary>
        /// <param name="configType">Value of contoso_configtype.</param>
        /// <param name="typeName">Label of that value, as administrators see it.</param>
        public static ApiConfig<T> Load(IOrganizationService service, ITracingService tracingService, int configType, string typeName)
        {
            var query = new QueryExpression("contoso_apiconfig")
            {
                ColumnSet = new ColumnSet("contoso_configjson"),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("contoso_configtype", ConditionOperator.Equal, configType),
                        new ConditionExpression("contoso_isactive", ConditionOperator.Equal, true),
                        new ConditionExpression("statecode", ConditionOperator.Equal, 0)
                    }
                },
                // The second row only shows that there is more than one
                TopCount = 2
            };

            var records = service.RetrieveMultiple(query).Entities;
            if (records.Count > 1)
                throw new InvalidPluginExecutionException(
                    $"There is more than one active {typeName} record in API Config. Ask your administrator to leave only one active.",
                    new InvalidOperationException($"More than one active {typeName} record"));

            var json = records.FirstOrDefault()?.GetAttributeValue<string>("contoso_configjson");
            var settings = string.IsNullOrWhiteSpace(json) ? null : Parse(json, typeName, tracingService);

            string source = ConfigurationSource.Database;
            string warning = null;
            if (settings == null)
            {
                settings = new T();
                source = records.Count == 0 ? ConfigurationSource.DefaultsDueToMissing : ConfigurationSource.DefaultsDueToEmpty;
                warning = records.Count == 0
                    ? $"No active {typeName} record found in API Config. Using default values."
                    : $"The active {typeName} record in API Config is empty. Using default values.";
            }

            settings.MergeWithDefaults();

            var problem = settings.FindProblem();
            if (problem != null)
                throw new InvalidPluginExecutionException(
                    $"The {typeName} settings cannot be used. {problem} Ask your administrator to correct the active {typeName} record in API Config.",
                    new InvalidOperationException(problem));

            tracingService.Trace("{0} settings: {1}", typeName, warning ?? source);
            return new ApiConfig<T>(settings, source, warning);
        }

        private static T Parse(string json, string typeName, ITracingService tracingService)
        {
            // A misspelled name would otherwise leave its setting on the default without a word
            var strict = new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error };

            try
            {
                return JsonConvert.DeserializeObject<T>(json, strict);
            }
            catch (JsonException ex)
            {
                tracingService.Trace("{0} settings are not readable: {1}", typeName, ex.ToString());

                var path = (ex as JsonSerializationException)?.Path ?? (ex as JsonReaderException)?.Path;
                var place = string.IsNullOrEmpty(path) ? string.Empty : $" at \"{path}\"";
                throw new InvalidPluginExecutionException(
                    $"The {typeName} settings could not be read{place}. Ask your administrator to correct the active {typeName} record in API Config.", ex);
            }
        }
    }
}
