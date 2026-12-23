using System;
using System.Linq;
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

        private static readonly string[] Coordinates = { IncidentLatitudeField, IncidentLongitudeField };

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
                Entity before = PreImage.Get(context, trace);

                if (string.IsNullOrWhiteSpace(location))
                {
                    trace.Trace("Location empty, skipping the lookup");
                    ClearOldCoordinates(service, target.Id, location, before, trace);
                    return;
                }

                GeocodeApiResponse result;
                try
                {
                    result = Geocode(location, service, trace, logger);
                }
                catch (Exception lookupError)
                {
                    trace.Trace("The lookup failed: {0}", lookupError.Message);
                    try
                    {
                        ClearOldCoordinates(service, target.Id, location, before, trace);
                    }
                    catch (InvalidPluginExecutionException)
                    {
                        // The claim was saved before every attempt, so only another run of the job can clear the coordinates
                        throw;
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
                    SetCoordinates(service, target.Id, location, result, before, trace);
                }
                else
                {
                    trace.Trace("Address not found: {0}", result.Error);
                    ClearOldCoordinates(service, target.Id, location, before, trace);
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

        /// <summary>Returns false when the coordinates from before the save may be right for the current location.</summary>
        private static bool IsLocationReplaced(Entity before, Entity claim)
        {
            string location = claim.GetAttributeValue<string>(IncidentLocationField);

            // Without a pre-image only an empty location is known to be a new one
            if (before == null)
                return string.IsNullOrWhiteSpace(location);

            string oldLocation = before.GetAttributeValue<string>(IncidentLocationField);
            return !string.IsNullOrWhiteSpace(oldLocation) && oldLocation != location;
        }

        private static void SetCoordinates(IOrganizationService service, Guid claimId, string location, GeocodeApiResponse match, Entity before, ITracingService trace)
        {
            ClaimUpdate.Write(service, () => ReadClaim(service, claimId), claim =>
            {
                // Jobs can finish in any order, so an older one must not overwrite the result of a newer one
                if (claim.GetAttributeValue<string>(IncidentLocationField) != location)
                {
                    trace.Trace("Location changed in the meantime, the match is not used");
                    return GetUpdateToClear(claim, location, before, trace);
                }

                if (claim.GetAttributeValue<decimal?>(IncidentLatitudeField) == match.Latitude &&
                    claim.GetAttributeValue<decimal?>(IncidentLongitudeField) == match.Longitude)
                {
                    trace.Trace("Coordinates unchanged, skipping update");
                    return null;
                }

                // If only one is new, the other may belong to the old location, but the match is right for the current one
                if (Coordinates.All(column => PreImage.IsNewValue(claim, before, column)))
                {
                    trace.Trace("The coordinates came with the save or later, keeping them");
                    return null;
                }

                return new Entity(ClaimEntityName, claim.Id)
                {
                    [IncidentLatitudeField] = match.Latitude,
                    [IncidentLongitudeField] = match.Longitude
                };
            }, trace);
        }

        /// <param name="location">The location that this job has worked with.</param>
        private static void ClearOldCoordinates(IOrganizationService service, Guid claimId, string location, Entity before, ITracingService trace)
        {
            ClaimUpdate.Write(service, () => ReadClaim(service, claimId), claim => GetUpdateToClear(claim, location, before, trace), trace);
        }

        /// <summary>Returns null when the claim no longer has the coordinates from before the save, when they may be right for its location, or when the next job looks that location up.</summary>
        private static Entity GetUpdateToClear(Entity claim, string location, Entity before, ITracingService trace)
        {
            string currentLocation = claim.GetAttributeValue<string>(IncidentLocationField);
            bool hasOtherLocation = !string.IsNullOrWhiteSpace(currentLocation) && currentLocation != location;

            if (hasOtherLocation && !string.IsNullOrWhiteSpace(location))
            {
                trace.Trace("Location changed in the meantime, leaving the claim to the next job");
                return null;
            }

            if (!IsLocationReplaced(before, claim))
            {
                trace.Trace("The coordinates may be right for this location, keeping them");
                return null;
            }

            if (Coordinates.Any(column => PreImage.IsNewValue(claim, before, column)))
            {
                trace.Trace("Coordinates came with the save or later, keeping them");
                return null;
            }

            var changes = new Entity(ClaimEntityName, claim.Id);
            foreach (string column in Coordinates.Where(column => claim.GetAttributeValue<decimal?>(column) != null))
                changes[column] = null;

            if (changes.Attributes.Count == 0)
                return null;

            // The job of a location that was entered after an empty one cannot tell that the coordinates are old. This job can,
            // but only a lookup shows whether they are right for the new location, too
            if (hasOtherLocation)
            {
                trace.Trace("A location was entered in the meantime, so the job has to run again and look it up");
                throw ClaimUpdate.RunAgain();
            }

            return changes;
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
