using Microsoft.Xrm.Sdk;

namespace ApexClaims.Plugins
{
    internal static class PreImage
    {
        private const string ImageName = "PreImage";

        /// <summary>Returns the claim as it was before the save, or null when the step has no pre-image. Create never has one.</summary>
        public static Entity Get(IPluginExecutionContext context, ITracingService trace)
        {
            if (context.PreEntityImages.TryGetValue(ImageName, out Entity claim))
                return claim;

            trace.Trace("This step has no image named {0}, so no stored value counts as old", ImageName);
            return null;
        }
    }
}
