using System;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;
using Microsoft.Xrm.Sdk.Query;

namespace ApexClaims.Plugins
{
    /// <summary>
    /// Checks calls from the claims portal: a new claim can only have the status Submitted, and a stored
    /// signature or file cannot be replaced or removed later. Calls from staff, flows and imports always pass.
    /// Register Synchronous, without a pre-image: Create of new_claim in Pre-Validation, and in Pre-Operation
    /// Update of new_claim filtered on new_digitalsignature and Update of new_claimdocument filtered on new_file.
    /// </summary>
    public class ClaimPortalRules : IPlugin
    {
        private const string ClaimEntityName = "new_claim";
        private const string DocumentEntityName = "new_claimdocument";
        private const string StatusField = "statuscode";
        private const string SignatureField = "new_digitalsignature";
        private const string FileField = "new_file";
        private const string CreatedOnField = "createdon";

        private const int SubmittedStatus = 100000003;

        /// <summary>For this long after its record was created, an upload can be sent again, for example when the first one got no clear answer.</summary>
        private static readonly TimeSpan RepeatPeriod = TimeSpan.FromMinutes(30);

        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext2)serviceProvider.GetService(typeof(IPluginExecutionContext2));

            // Comes first, so that nothing below can stop a save by staff, a flow or an import
            if (!IsFromPortal(context))
                return;

            var serviceFactory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = serviceFactory.CreateOrganizationService(context.UserId);
            var trace = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var logger = (ILogger)serviceProvider.GetService(typeof(ILogger));

            try
            {
                trace.Trace("ClaimPortalRules started");

                var target = (Entity)context.InputParameters["Target"];

                switch ((context.MessageName, context.PrimaryEntityName))
                {
                    case ("Create", ClaimEntityName):
                        CheckStatus(target);
                        break;
                    case ("Update", ClaimEntityName):
                        CheckUpload(service, target, SignatureField, "signature");
                        break;
                    case ("Update", DocumentEntityName):
                        CheckUpload(service, target, FileField, "file");
                        break;
                    default:
                        trace.Trace("Nothing to check for {0} of {1}", context.MessageName, context.PrimaryEntityName);
                        break;
                }
            }
            catch (InvalidPluginExecutionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                trace.Trace("Error: {0}", ex);
                logger?.LogError(ex, "ClaimPortalRules failed");
                throw new InvalidPluginExecutionException(
                    "The claim could not be checked, so nothing was saved. Try again, and contact your claims adjuster if the problem continues.", ex);
            }
        }

        /// <summary>
        /// Dataverse can carry out an upload with an update of its own, so the calls around this one count too.
        /// It names them from Pre-Operation on, not in Pre-Validation.
        /// </summary>
        private static bool IsFromPortal(IPluginExecutionContext context)
        {
            for (; context != null; context = context.ParentContext)
            {
                if (context is IPluginExecutionContext2 call && call.IsPortalsClientCall)
                    return true;
            }

            return false;
        }

        private static void CheckStatus(Entity claim)
        {
            // Dataverse makes a claim without a status a Draft
            var status = claim.GetAttributeValue<OptionSetValue>(StatusField);

            if (status != null && status.Value != SubmittedStatus)
                throw new InvalidPluginExecutionException(
                    "A new claim can only have the status Submitted. Use that status, or leave it out to save a draft.");
        }

        private static void CheckUpload(IOrganizationService service, Entity target, string column, string description)
        {
            if (!target.Contains(column))
                return;

            Entity stored = service.Retrieve(target.LogicalName, target.Id, new ColumnSet(column, CreatedOnField));

            bool isStored = stored.GetAttributeValue<object>(column) != null;
            bool isNew = DateTime.UtcNow - stored.GetAttributeValue<DateTime>(CreatedOnField) < RepeatPeriod;

            if (isStored && !isNew)
                throw new InvalidPluginExecutionException(
                    $"The {description} is already stored and can no longer be replaced or removed. Contact your claims adjuster if it has to change.");
        }
    }
}
