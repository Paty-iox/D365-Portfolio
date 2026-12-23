using System;
using Microsoft.Xrm.Sdk;

namespace ApexClaims.Plugins
{
    internal static class PreImage
    {
        private const string ImageName = "PreImage";

        /// <summary>Returns the claim as it was before the save, empty for a new claim. Returns null when an Update step has no pre-image.</summary>
        public static Entity Get(IPluginExecutionContext context, ITracingService trace)
        {
            if (context.MessageName.Equals("Create", StringComparison.OrdinalIgnoreCase))
                return new Entity(context.PrimaryEntityName);

            if (context.PreEntityImages.TryGetValue(ImageName, out Entity claim))
                return claim;

            trace.Trace("This step has no image named {0}, so old and new values cannot be told apart", ImageName);
            return null;
        }

        /// <summary>Returns true for a value that came with the save or later and differs from the one before. Without a pre-image no value is known to be new.</summary>
        public static bool IsNewValue(Entity claim, Entity before, string column)
        {
            object stored = claim.GetAttributeValue<object>(column);

            return stored != null && before != null && !stored.Equals(before.GetAttributeValue<object>(column));
        }
    }
}
