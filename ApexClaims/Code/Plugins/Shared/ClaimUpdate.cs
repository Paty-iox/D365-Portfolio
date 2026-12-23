using System;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;

namespace ApexClaims.Plugins
{
    internal static class ClaimUpdate
    {
        private const int MaxAttempts = 5;
        private const int ConcurrencyVersionMismatch = unchecked((int)0x80060882);
        private const int IsvAborted = unchecked((int)0x80040265);

        /// <summary>
        /// Reads the claim and writes the changes it needs, but only if nobody saves the claim in between. If somebody does,
        /// the claim is read and checked again, so a job never overwrites a save it has not seen.
        /// Only for asynchronous steps, because a synchronous one must not go on after a refused request.
        /// </summary>
        /// <param name="getChanges">Gets the claim as it is now. Returns the columns to write, or null to leave the claim alone.</param>
        public static void Write(IOrganizationService service, Func<Entity> readClaim, Func<Entity, Entity> getChanges, ITracingService trace)
        {
            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                Entity claim = readClaim();
                Entity changes = getChanges(claim);
                if (changes == null)
                    return;

                changes.RowVersion = claim.RowVersion;
                try
                {
                    service.Execute(new UpdateRequest { Target = changes, ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches });
                    trace.Trace("Claim updated");
                    return;
                }
                catch (FaultException<OrganizationServiceFault> ex) when (ex.Detail.ErrorCode == ConcurrencyVersionMismatch)
                {
                    trace.Trace("The claim was saved in the meantime, checking it again");
                }
            }

            throw RunAgain();
        }

        /// <summary>The error that makes Dataverse run the job again from the start.</summary>
        public static InvalidPluginExecutionException RunAgain()
        {
            return new InvalidPluginExecutionException(OperationStatus.Retry, IsvAborted,
                "The claim was saved while this job was running, so the job has to run again. If it still fails, change the incident location or date to try again.");
        }
    }
}
