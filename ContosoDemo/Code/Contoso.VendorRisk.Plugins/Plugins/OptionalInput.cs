using Microsoft.Xrm.Sdk;

namespace Contoso.VendorRisk.Plugins.Plugins
{
    internal static class OptionalInput
    {
        /// <summary>
        /// Reads an optional true/false parameter. A missing value is false, anything else that isn't true or false is refused.
        /// </summary>
        public static bool GetBoolean(IPluginExecutionContext context, string name)
        {
            if (!context.InputParameters.TryGetValue(name, out var value) || value == null)
                return false;

            if (value is bool boolValue)
                return boolValue;

            if (value is string stringValue && bool.TryParse(stringValue, out var parsedValue))
                return parsedValue;

            throw new InvalidPluginExecutionException($"{name} must be true or false.");
        }
    }
}
