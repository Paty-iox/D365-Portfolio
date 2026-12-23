using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace ApexClaims.Plugins
{
    internal static class EnvironmentVariables
    {
        /// <summary>Returns the current value, or the default value when no current value is set.</summary>
        public static string Get(IOrganizationService service, string schemaName)
        {
            var query = new QueryExpression("environmentvariabledefinition")
            {
                ColumnSet = new ColumnSet("defaultvalue"),
                TopCount = 1
            };
            query.Criteria.AddCondition("schemaname", ConditionOperator.Equal, schemaName);

            var current = query.AddLink(
                "environmentvariablevalue",
                "environmentvariabledefinitionid",
                "environmentvariabledefinitionid",
                JoinOperator.LeftOuter);
            current.EntityAlias = "current";
            current.Columns = new ColumnSet("value");
            current.LinkCriteria.AddCondition("statecode", ConditionOperator.Equal, 0);

            var definition = service.RetrieveMultiple(query).Entities.FirstOrDefault();
            var currentValue = definition?.GetAttributeValue<AliasedValue>("current.value")?.Value as string;

            return string.IsNullOrWhiteSpace(currentValue)
                ? definition?.GetAttributeValue<string>("defaultvalue")
                : currentValue;
        }
    }
}
