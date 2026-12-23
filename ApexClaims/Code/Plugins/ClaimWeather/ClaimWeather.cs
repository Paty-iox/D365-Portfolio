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
                Entity before = PreImage.Get(context, trace);

                WeatherApiResponse weather;
                try
                {
                    weather = GetWeather(claim, service, trace, logger);
                }
                catch (Exception lookupError)
                {
                    trace.Trace("ClaimWeather: The lookup failed: {0}", lookupError.Message);
                    try
                    {
                        ClearOldConditions(service, claim, before, trace);
                    }
                    catch (InvalidPluginExecutionException)
                    {
                        // The claim was saved before every attempt, so only another run of the job can clear the weather
                        throw;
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
                    SetConditions(service, claim, weather.Conditions, before, trace);
                else
                    ClearOldConditions(service, claim, before, trace);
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

        private static bool HasPlaceAndDay(Entity claim)
        {
            return claim.GetAttributeValue<decimal?>(IncidentLatitudeField).HasValue
                && claim.GetAttributeValue<decimal?>(IncidentLongitudeField).HasValue
                && claim.GetAttributeValue<DateTime?>(IncidentDateField).HasValue;
        }

        /// <summary>Leaves out the time, because the weather is looked up for a whole day.</summary>
        private static bool HaveSamePlaceAndDay(Entity one, Entity other)
        {
            return one.GetAttributeValue<decimal?>(IncidentLatitudeField) == other.GetAttributeValue<decimal?>(IncidentLatitudeField)
                && one.GetAttributeValue<decimal?>(IncidentLongitudeField) == other.GetAttributeValue<decimal?>(IncidentLongitudeField)
                && one.GetAttributeValue<DateTime?>(IncidentDateField)?.Date == other.GetAttributeValue<DateTime?>(IncidentDateField)?.Date;
        }

        /// <param name="usedClaim">The claim with the place and date that the conditions were looked up for.</param>
        private static void SetConditions(IOrganizationService service, Entity usedClaim, string conditions, Entity before, ITracingService trace)
        {
            ClaimUpdate.Write(service, () => ReadClaim(service, usedClaim.Id), claim =>
            {
                // Jobs can finish in any order, so an older one must not overwrite the result of a newer one
                if (!HaveSamePlaceAndDay(claim, usedClaim))
                {
                    trace.Trace("ClaimWeather: Place or date changed in the meantime, the result is not used");
                    return GetUpdateToClear(claim, usedClaim, before, trace);
                }

                if (claim.GetAttributeValue<string>(WeatherConditionsField) == conditions)
                {
                    trace.Trace("ClaimWeather: Weather conditions unchanged, skipping update");
                    return null;
                }

                if (PreImage.IsNewValue(claim, before, WeatherConditionsField))
                {
                    trace.Trace("ClaimWeather: The weather came with the save or later, keeping it");
                    return null;
                }

                return new Entity(ClaimEntityName, claim.Id) { [WeatherConditionsField] = conditions };
            }, trace);
        }

        /// <param name="usedClaim">The claim with the place and date that this job has worked with.</param>
        private static void ClearOldConditions(IOrganizationService service, Entity usedClaim, Entity before, ITracingService trace)
        {
            ClaimUpdate.Write(service, () => ReadClaim(service, usedClaim.Id), claim => GetUpdateToClear(claim, usedClaim, before, trace), trace);
        }

        /// <summary>Returns null when the claim no longer has the weather from before the save, when it may be right for the claim's place and day, or when the next job looks these up.</summary>
        private static Entity GetUpdateToClear(Entity claim, Entity usedClaim, Entity before, ITracingService trace)
        {
            bool hasOtherPlaceOrDay = HasPlaceAndDay(claim) && !HaveSamePlaceAndDay(claim, usedClaim);

            if (hasOtherPlaceOrDay && HasPlaceAndDay(usedClaim))
            {
                trace.Trace("ClaimWeather: Place or date changed in the meantime, leaving the claim to the next job");
                return null;
            }

            // Weather on a claim without a complete place and date was most likely typed, so it is not cleared
            if (before == null || !HasPlaceAndDay(before) || HaveSamePlaceAndDay(before, claim))
            {
                trace.Trace("ClaimWeather: The weather may be right for this place and date, keeping it");
                return null;
            }

            if (PreImage.IsNewValue(claim, before, WeatherConditionsField))
            {
                trace.Trace("ClaimWeather: The weather came with the save or later, keeping it");
                return null;
            }

            if (claim.GetAttributeValue<string>(WeatherConditionsField) == null)
                return null;

            // The job of a place or date that completes the claim cannot tell that the weather is old. This job can,
            // but only a lookup shows whether it is right for the new place and date, too
            if (hasOtherPlaceOrDay)
            {
                trace.Trace("ClaimWeather: Place and date were completed in the meantime, so the job has to run again and look up the weather");
                throw ClaimUpdate.RunAgain();
            }

            return new Entity(ClaimEntityName, claim.Id) { [WeatherConditionsField] = null };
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
