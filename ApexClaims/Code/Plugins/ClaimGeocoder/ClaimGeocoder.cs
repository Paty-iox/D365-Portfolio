using System;
using System.Runtime.Serialization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;
using Microsoft.Xrm.Sdk.Query;

namespace ApexClaims.Plugins
{
    /// <summary>
    /// Keeps a claim's coordinates in step with its incident location.
    /// Register on new_claim, Post-Operation, Asynchronous: Create, and Update filtered on new_incidentlocation.
    /// The Update step needs a pre-image named PreImage with new_incidentlocation, new_incidentlatitude and new_incidentlongitude.
    /// </summary>
    public class ClaimGeocoder : IPlugin
    {
        private const string EnvVarGeocodeUrl = "new_geocodeapiurl";
        private const string EnvVarGeocodeKey = "new_geocodeapikey";

        private const string IncidentLocationField = "new_incidentlocation";
        private const string IncidentLatitudeField = "new_incidentlatitude";
        private const string IncidentLongitudeField = "new_incidentlongitude";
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
                trace.Trace("ClaimGeocoder started");

                if (!ValidateContext(context, trace))
                    return;

                Entity target = (Entity)context.InputParameters["Target"];

                if (!target.Contains(IncidentLocationField))
                {
                    trace.Trace("Location not changed, skipping");
                    return;
                }

                // The claim may have changed since this job was queued, so work from its current location
                string location = ReadClaim(service, target.Id).GetAttributeValue<string>(IncidentLocationField);

                if (string.IsNullOrWhiteSpace(location))
                {
                    trace.Trace("Location empty, clearing coordinates");
                    SetCoordinates(service, target.Id, location, null, null, trace);
                    return;
                }

                Entity previous = FindPreviousLocation(context, location, trace);

                GeocodeApiResponse result;
                try
                {
                    result = Geocode(location, service, trace, logger);
                }
                catch (Exception lookupError) when (previous != null)
                {
                    trace.Trace("Clearing the previous location's coordinates, the lookup failed: {0}", lookupError.Message);
                    try
                    {
                        SetCoordinates(service, target.Id, location, null, null, trace, previous);
                    }
                    catch (Exception ex)
                    {
                        // The lookup's own error has to reach Dataverse, because it decides whether the job runs again
                        trace.Trace("The coordinates could not be cleared: {0}", ex);
                        logger?.LogError(ex, "ClaimGeocoder could not clear the previous location's coordinates");
                    }
                    throw;
                }

                if (result == null)
                    return;

                if (result.Success)
                {
                    SetCoordinates(service, target.Id, location, result.Latitude, result.Longitude, trace);
                }
                else
                {
                    trace.Trace("Address not found: {0}", result.Error);
                    if (previous != null)
                        SetCoordinates(service, target.Id, location, null, null, trace, previous);
                }
            }
            catch (InvalidPluginExecutionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                trace.Trace("Error: {0}", ex);
                logger?.LogError(ex, "ClaimGeocoder failed");
                throw new InvalidPluginExecutionException(
                    "The claim's coordinates could not be updated. Change the incident location to try again, and contact your administrator if the problem continues.", ex);
            }
        }

        /// <summary>Returns null when the geocoding service is not configured.</summary>
        private static GeocodeApiResponse Geocode(string location, IOrganizationService service, ITracingService trace, ILogger logger)
        {
            string apiUrl = EnvironmentVariables.Get(service, EnvVarGeocodeUrl);
            string apiKey = EnvironmentVariables.Get(service, EnvVarGeocodeKey);

            if (string.IsNullOrWhiteSpace(apiUrl) || string.IsNullOrWhiteSpace(apiKey))
            {
                trace.Trace("Geocoding skipped: Environment variables {0} and {1} must be configured", EnvVarGeocodeUrl, EnvVarGeocodeKey);
                return null;
            }

            var result = new FunctionClient("geocoding service", trace, logger)
                .Post<GeocodeApiRequest, GeocodeApiResponse>(apiUrl, apiKey, new GeocodeApiRequest { Address = location });

            if (result.Success && (result.Latitude == null || result.Longitude == null))
                throw new SerializationException("The geocoding response has no coordinates.");

            return result;
        }

        private bool ValidateContext(IPluginExecutionContext context, ITracingService trace)
        {
            if (!context.PrimaryEntityName.Equals(ClaimEntityName, StringComparison.OrdinalIgnoreCase))
            {
                trace.Trace("Wrong entity: {0}", context.PrimaryEntityName);
                return false;
            }

            string message = context.MessageName;
            if (!message.Equals("Create", StringComparison.OrdinalIgnoreCase) && !message.Equals("Update", StringComparison.OrdinalIgnoreCase))
            {
                trace.Trace("Wrong message: {0}", message);
                return false;
            }

            if (!context.InputParameters.Contains("Target") || !(context.InputParameters["Target"] is Entity))
            {
                trace.Trace("No target entity");
                return false;
            }

            return true;
        }

        private static Entity ReadClaim(IOrganizationService service, Guid claimId)
        {
            return service.Retrieve(ClaimEntityName, claimId, new ColumnSet(
                IncidentLocationField,
                IncidentLatitudeField,
                IncidentLongitudeField));
        }

        /// <summary>
        /// Returns the claim as it was before this save, when the save replaced its location.
        /// Returns null when the stored coordinates may be right for the current location.
        /// </summary>
        private static Entity FindPreviousLocation(IPluginExecutionContext context, string location, ITracingService trace)
        {
            Entity before = PreImage.Get(context, trace);
            string oldLocation = before?.GetAttributeValue<string>(IncidentLocationField);

            bool isReplaced = !string.IsNullOrWhiteSpace(oldLocation) && oldLocation != location;

            return isReplaced ? before : null;
        }

        /// <param name="previous">Set to clear only the coordinates of this earlier version of the claim. Others were entered with the save or later.</param>
        private static void SetCoordinates(IOrganizationService service, Guid claimId, string location, decimal? latitude, decimal? longitude, ITracingService trace, Entity previous = null)
        {
            Entity claim = ReadClaim(service, claimId);

            // Jobs can finish in any order, so an older one must not overwrite the result of a newer one
            if (claim.GetAttributeValue<string>(IncidentLocationField) != location)
            {
                trace.Trace("Location changed in the meantime, leaving the claim to the next job");
                return;
            }

            decimal? storedLatitude = claim.GetAttributeValue<decimal?>(IncidentLatitudeField);
            decimal? storedLongitude = claim.GetAttributeValue<decimal?>(IncidentLongitudeField);

            if (previous != null &&
                (storedLatitude != previous.GetAttributeValue<decimal?>(IncidentLatitudeField) ||
                 storedLongitude != previous.GetAttributeValue<decimal?>(IncidentLongitudeField)))
            {
                trace.Trace("The coordinates are not those of the previous location, keeping them");
                return;
            }

            if (storedLatitude == latitude && storedLongitude == longitude)
            {
                trace.Trace("Coordinates unchanged, skipping update");
                return;
            }

            var updateEntity = new Entity(ClaimEntityName, claimId);
            updateEntity[IncidentLatitudeField] = latitude;
            updateEntity[IncidentLongitudeField] = longitude;
            service.Update(updateEntity);
            trace.Trace("Coordinates updated");
        }
    }

    [DataContract]
    internal class GeocodeApiRequest
    {
        [DataMember(Name = "address")]
        public string Address { get; set; }
    }

    [DataContract]
    internal class GeocodeApiResponse
    {
        /// <summary>False means the address has no match. The function reports its own failures with an HTTP error.</summary>
        [DataMember(Name = "success", IsRequired = true)]
        public bool Success { get; set; }

        [DataMember(Name = "latitude")]
        public decimal? Latitude { get; set; }

        [DataMember(Name = "longitude")]
        public decimal? Longitude { get; set; }

        [DataMember(Name = "formattedAddress")]
        public string FormattedAddress { get; set; }

        [DataMember(Name = "confidence")]
        public string Confidence { get; set; }

        [DataMember(Name = "error")]
        public string Error { get; set; }
    }
}
