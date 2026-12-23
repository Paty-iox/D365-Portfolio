using System;
using System.Globalization;
using System.Runtime.Serialization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;
using Microsoft.Xrm.Sdk.Query;

namespace ApexClaims.Plugins
{
    /// <summary>
    /// Records the historical weather for a claim's incident coordinates and date.
    /// Register on new_claim, Post-Operation, Asynchronous: Create, and Update filtered on
    /// new_incidentlatitude, new_incidentlongitude and new_incidentdate.
    /// The Update step needs a pre-image named PreImage with these three columns and new_weatherconditions.
    /// </summary>
    public class ClaimWeather : IPlugin
    {
        private const string EnvVarWeatherUrl = "new_weatherapiurl";
        private const string EnvVarWeatherKey = "new_weatherapikey";

        private const string IncidentLatitudeField = "new_incidentlatitude";
        private const string IncidentLongitudeField = "new_incidentlongitude";
        private const string IncidentDateField = "new_incidentdate";
        private const string WeatherConditionsField = "new_weatherconditions";
        private const string ClaimEntityName = "new_claim";

        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var serviceFactory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = serviceFactory.CreateOrganizationService(context.UserId);
            var trace = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var logger = (ILogger)serviceProvider.GetService(typeof(ILogger));

            try
            {
                trace.Trace("ClaimWeather started");

                if (!ValidateContext(context, trace))
                    return;

                Entity target = (Entity)context.InputParameters["Target"];

                if (context.MessageName.Equals("Update", StringComparison.OrdinalIgnoreCase) &&
                    !target.Contains(IncidentLatitudeField) &&
                    !target.Contains(IncidentLongitudeField) &&
                    !target.Contains(IncidentDateField))
                {
                    trace.Trace("ClaimWeather: No relevant fields changed, skipping");
                    return;
                }

                // The claim may have changed since this job was queued, so work from its current values
                Entity claim = ReadClaim(service, target.Id);

                Entity previous = FindPreviousPlaceAndDay(context, claim, trace);

                WeatherApiResponse weather;
                try
                {
                    weather = GetWeather(claim, service, trace, logger);
                }
                catch (Exception lookupError) when (previous != null)
                {
                    trace.Trace("ClaimWeather: Clearing the previous weather, the lookup failed: {0}", lookupError.Message);
                    try
                    {
                        SetConditions(service, claim, null, trace, previous);
                    }
                    catch (Exception ex)
                    {
                        // The lookup's own error has to reach Dataverse, because it decides whether the job runs again
                        trace.Trace("ClaimWeather: The weather could not be cleared: {0}", ex);
                        logger?.LogError(ex, "ClaimWeather could not clear the previous weather");
                    }
                    throw;
                }

                if (weather == null)
                    return;

                if (weather.Success && !string.IsNullOrEmpty(weather.Conditions))
                    SetConditions(service, claim, weather.Conditions, trace);
                else if (previous != null)
                    SetConditions(service, claim, null, trace, previous);
            }
            catch (InvalidPluginExecutionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                trace.Trace("ClaimWeather: Error - {0}", ex);
                logger?.LogError(ex, "ClaimWeather failed");
                throw new InvalidPluginExecutionException(
                    "The claim's weather conditions could not be updated. Change the incident date or location to try again, and contact your administrator if the problem continues.", ex);
            }
        }

        /// <summary>Returns null when the weather service is not configured, and an empty answer when the claim has no usable place or date.</summary>
        private static WeatherApiResponse GetWeather(Entity claim, IOrganizationService service, ITracingService trace, ILogger logger)
        {
            decimal? latitude = claim.GetAttributeValue<decimal?>(IncidentLatitudeField);
            decimal? longitude = claim.GetAttributeValue<decimal?>(IncidentLongitudeField);
            DateTime? incidentDate = claim.GetAttributeValue<DateTime?>(IncidentDateField);

            if (!latitude.HasValue || !longitude.HasValue)
            {
                trace.Trace("ClaimWeather: Missing coordinates, skipping weather lookup");
                return new WeatherApiResponse();
            }

            if (latitude.Value < -90m || latitude.Value > 90m ||
                longitude.Value < -180m || longitude.Value > 180m)
            {
                trace.Trace("ClaimWeather: Invalid coordinate range");
                return new WeatherApiResponse();
            }

            if (!incidentDate.HasValue)
            {
                trace.Trace("ClaimWeather: Missing incident date");
                return new WeatherApiResponse();
            }

            // Dataverse gives the date and time in UTC, so this is the UTC day of the incident (see Known limits in the README)
            if (incidentDate.Value.Date > DateTime.UtcNow.Date)
            {
                trace.Trace("ClaimWeather: Incident date is in the future, skipping weather lookup");
                return new WeatherApiResponse();
            }

            string apiUrl = EnvironmentVariables.Get(service, EnvVarWeatherUrl);
            string apiKey = EnvironmentVariables.Get(service, EnvVarWeatherKey);

            if (string.IsNullOrWhiteSpace(apiUrl) || string.IsNullOrWhiteSpace(apiKey))
            {
                trace.Trace("ClaimWeather: Skipped - Environment variables {0} and {1} must be configured", EnvVarWeatherUrl, EnvVarWeatherKey);
                return null;
            }

            var result = new FunctionClient("weather service", trace, logger)
                .Post<WeatherApiRequest, WeatherApiResponse>(apiUrl, apiKey, new WeatherApiRequest
                {
                    Latitude = latitude.Value,
                    Longitude = longitude.Value,
                    Date = incidentDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                });

            if (!result.Success)
                trace.Trace("ClaimWeather: No weather conditions returned - {0}", result.Error);

            return result;
        }

        private static Entity ReadClaim(IOrganizationService service, Guid claimId)
        {
            return service.Retrieve(ClaimEntityName, claimId, new ColumnSet(
                IncidentLatitudeField,
                IncidentLongitudeField,
                IncidentDateField,
                WeatherConditionsField));
        }

        /// <summary>
        /// Returns the claim as it was before this save, when the save replaced its place or day.
        /// Returns null when the stored weather may be right. That includes weather a claim had before its first
        /// complete place and date, which no lookup can have written.
        /// </summary>
        private static Entity FindPreviousPlaceAndDay(IPluginExecutionContext context, Entity claim, ITracingService trace)
        {
            Entity before = PreImage.Get(context, trace);

            bool isReplaced = before != null
                && before.GetAttributeValue<decimal?>(IncidentLatitudeField).HasValue
                && before.GetAttributeValue<decimal?>(IncidentLongitudeField).HasValue
                && before.GetAttributeValue<DateTime?>(IncidentDateField).HasValue
                && !HaveSamePlaceAndDay(before, claim);

            return isReplaced ? before : null;
        }

        /// <summary>Leaves out the time, because the weather is looked up for a whole day.</summary>
        private static bool HaveSamePlaceAndDay(Entity one, Entity other)
        {
            return one.GetAttributeValue<decimal?>(IncidentLatitudeField) == other.GetAttributeValue<decimal?>(IncidentLatitudeField)
                && one.GetAttributeValue<decimal?>(IncidentLongitudeField) == other.GetAttributeValue<decimal?>(IncidentLongitudeField)
                && one.GetAttributeValue<DateTime?>(IncidentDateField)?.Date == other.GetAttributeValue<DateTime?>(IncidentDateField)?.Date;
        }

        /// <param name="previous">Set to clear only the weather of this earlier version of the claim. Other weather was entered with the save or later.</param>
        private static void SetConditions(IOrganizationService service, Entity usedClaim, string conditions, ITracingService trace, Entity previous = null)
        {
            Entity claim = ReadClaim(service, usedClaim.Id);

            // Jobs can finish in any order, so an older one must not overwrite the result of a newer one
            if (!HaveSamePlaceAndDay(claim, usedClaim))
            {
                trace.Trace("ClaimWeather: Place or date changed in the meantime, leaving the claim to the next job");
                return;
            }

            string storedConditions = claim.GetAttributeValue<string>(WeatherConditionsField);

            if (previous != null && storedConditions != previous.GetAttributeValue<string>(WeatherConditionsField))
            {
                trace.Trace("ClaimWeather: The weather is not that of the previous place and date, keeping it");
                return;
            }

            if (storedConditions == conditions)
            {
                trace.Trace("ClaimWeather: Weather conditions unchanged, skipping update");
                return;
            }

            var updateEntity = new Entity(ClaimEntityName, claim.Id);
            updateEntity[WeatherConditionsField] = conditions;
            service.Update(updateEntity);
            trace.Trace("ClaimWeather: Weather conditions updated");
        }

        private bool ValidateContext(IPluginExecutionContext context, ITracingService trace)
        {
            if (!context.PrimaryEntityName.Equals(ClaimEntityName, StringComparison.OrdinalIgnoreCase))
            {
                trace.Trace("ClaimWeather: Wrong entity - {0}", context.PrimaryEntityName);
                return false;
            }

            string message = context.MessageName;
            if (!message.Equals("Create", StringComparison.OrdinalIgnoreCase) &&
                !message.Equals("Update", StringComparison.OrdinalIgnoreCase))
            {
                trace.Trace("ClaimWeather: Wrong message - {0}", message);
                return false;
            }

            if (!context.InputParameters.Contains("Target") || !(context.InputParameters["Target"] is Entity))
            {
                trace.Trace("ClaimWeather: No target entity");
                return false;
            }

            return true;
        }
    }

    #region Weather Data Contracts

    [DataContract]
    internal class WeatherApiRequest
    {
        [DataMember(Name = "latitude")]
        public decimal Latitude { get; set; }

        [DataMember(Name = "longitude")]
        public decimal Longitude { get; set; }

        [DataMember(Name = "date")]
        public string Date { get; set; }
    }

    [DataContract]
    internal class WeatherApiResponse
    {
        /// <summary>False means there is no weather for that place and date. The function reports its own failures with an HTTP error.</summary>
        [DataMember(Name = "success", IsRequired = true)]
        public bool Success { get; set; }

        [DataMember(Name = "conditions")]
        public string Conditions { get; set; }

        [DataMember(Name = "error")]
        public string Error { get; set; }
    }

    #endregion
}
