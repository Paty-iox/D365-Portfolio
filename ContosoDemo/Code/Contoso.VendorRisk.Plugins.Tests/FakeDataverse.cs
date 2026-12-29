using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;
using Microsoft.Xrm.Sdk.Query;
using Moq;

namespace Contoso.VendorRisk.Plugins.Tests
{
    /// <summary>
    /// Runs a plugin against in-memory tables. Queries get the rows and columns they ask for, a table with no rows set is empty.
    /// Like Dataverse, it refuses a column that the table does not have.
    /// </summary>
    internal sealed class FakeDataverse
    {
        private const int ObjectDoesNotExist = -2147220969;
        private const int AttributeDoesNotExist = -2147217149;

        // The columns in the solution, without most system columns
        private static readonly Dictionary<string, string[]> Columns = new Dictionary<string, string>
        {
            ["contoso_apiconfig"] = "createdon statecode statuscode contoso_apiconfigid contoso_apiconfigname contoso_configjson contoso_configtype " +
                "contoso_description contoso_isactive",
            ["contoso_vendor"] = "createdon statecode statuscode contoso_vendorid contoso_annualrevenue contoso_city contoso_contactemail contoso_contactphone " +
                "contoso_country contoso_employeecount contoso_notes contoso_onboardingdate contoso_postalcode contoso_primarycategory contoso_primarycontact " +
                "contoso_riskcategory contoso_stateprovince contoso_streetaddress contoso_taxidein contoso_vendorname contoso_vendornumber contoso_website " +
                "contoso_yearsinbusiness",
            ["contoso_compliancerecord"] = "createdon modifiedon statecode statuscode contoso_compliancerecordid contoso_carrierissuer contoso_certificatenumber " +
                "contoso_compliancedoctype contoso_documenturl contoso_expirationdate contoso_extracteddata contoso_glcoveragelimit contoso_issuedate " +
                "contoso_processeddate contoso_processedstatus contoso_recordnumber contoso_sharepointitemid contoso_validatedby contoso_validateddate " +
                "contoso_validationnotes contoso_validationresult contoso_vendor contoso_wccoveragelimit",
            ["contoso_riskassessment"] = "createdon statecode statuscode contoso_riskassessmentid contoso_assessmentdate contoso_assessmentnotes " +
                "contoso_assessmentnumber contoso_assessmenttype contoso_compliancescore contoso_documentationscore contoso_nextreviewdate contoso_paymentscore " +
                "contoso_performedby contoso_previousriskcategory contoso_previousriskscore contoso_recommendations contoso_riskcategory contoso_riskfactors " +
                "contoso_riskscore contoso_scorechange contoso_tenurescore contoso_triggeredbyrule contoso_vendorid",
            ["contoso_erpvendormaster"] = "contoso_erpvendormasterid contoso_avgdaystopay contoso_companyname contoso_contactemail contoso_contactphone " +
                "contoso_creditlimit contoso_currencycode contoso_dunsnumber contoso_erpstatus contoso_lastpaymentamount contoso_lastpaymentdate contoso_name " +
                "contoso_openpocount contoso_openpovalue contoso_paymentterms contoso_primarycontact contoso_taxid contoso_vendorsince contoso_ytdpurchases",
            ["contoso_complianceregistry"] = "contoso_complianceregistryid contoso_debarred contoso_name contoso_oshalastinspection contoso_oshaviolationcount " +
                "contoso_samexpiry contoso_samstatus"
        }.ToDictionary(table => table.Key, table => table.Value.Split(' '));

        private static readonly string[] VirtualTables = { "contoso_erpvendormaster", "contoso_complianceregistry" };

        private readonly Mock<IServiceProvider> _provider = new Mock<IServiceProvider>();
        private readonly Dictionary<string, List<Entity>> _rows = new Dictionary<string, List<Entity>>();
        private readonly Dictionary<string, (Exception Error, int Page)> _failures = new Dictionary<string, (Exception, int)>();

        public ParameterCollection Inputs { get; } = new ParameterCollection();
        public ParameterCollection Outputs { get; } = new ParameterCollection();
        public List<string> TraceLines { get; } = new List<string>();
        public List<QueryExpression> Queries { get; } = new List<QueryExpression>();
        public Mock<ILogger> Logger { get; } = new Mock<ILogger>();
        public Guid CallerId { get; } = Guid.NewGuid();
        public Guid? ServiceUserId { get; private set; }

        /// <summary>Rows in one page of a query.</summary>
        public int PageSize { get; set; } = 5000;

        public string TraceText => string.Join("\n", TraceLines);

        public FakeDataverse()
        {
            var service = new Mock<IOrganizationService>();
            service.Setup(s => s.Retrieve(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<ColumnSet>()))
                .Returns<string, Guid, ColumnSet>(Retrieve);
            service.Setup(s => s.RetrieveMultiple(It.IsAny<QueryBase>()))
                .Returns<QueryBase>(query => RetrieveMultiple((QueryExpression)query));

            var factory = new Mock<IOrganizationServiceFactory>();
            factory.Setup(f => f.CreateOrganizationService(It.IsAny<Guid?>()))
                .Callback<Guid?>(userId => ServiceUserId = userId)
                .Returns(service.Object);

            var context = new Mock<IPluginExecutionContext>();
            context.Setup(c => c.UserId).Returns(CallerId);
            context.Setup(c => c.InputParameters).Returns(Inputs);
            context.Setup(c => c.OutputParameters).Returns(Outputs);

            var tracing = new Mock<ITracingService>();
            tracing.Setup(t => t.Trace(It.IsAny<string>(), It.IsAny<object[]>()))
                .Callback<string, object[]>((format, args) => TraceLines.Add(args.Length == 0 ? format : string.Format(format, args)));

            _provider.Setup(p => p.GetService(typeof(IPluginExecutionContext))).Returns(context.Object);
            _provider.Setup(p => p.GetService(typeof(IOrganizationServiceFactory))).Returns(factory.Object);
            _provider.Setup(p => p.GetService(typeof(ITracingService))).Returns(tracing.Object);
            _provider.Setup(p => p.GetService(typeof(ILogger))).Returns(Logger.Object);
        }

        public void SetRows(string table, params Entity[] rows)
        {
            CheckColumns(table, rows.SelectMany(row => row.Attributes.Keys));
            _rows[table] = rows.ToList();
        }

        /// <summary>Makes every read of the table fail from the given page on.</summary>
        public void Fail(string table, Exception error, int page = 1) => _failures[table] = (error, page);

        public void RemoveLogger() => _provider.Setup(p => p.GetService(typeof(ILogger))).Returns(null);

        public void Run(IPlugin plugin) => plugin.Execute(_provider.Object);

        public bool WasQueried(string table) => Queries.Any(q => q.EntityName == table);

        public void VerifyErrorsLogged(int count)
        {
            Logger.Verify(l => l.LogError(It.IsNotNull<Exception>(), It.IsAny<string>(), It.IsAny<object[]>()), Times.Exactly(count));
            Logger.Verify(l => l.LogError(It.Is<Exception>(e => e == null), It.IsAny<string>(), It.IsAny<object[]>()), Times.Never);
        }

        private Entity Retrieve(string table, Guid id, ColumnSet columns)
        {
            ThrowIfFailing(table, 1);
            CheckColumns(table, columns.Columns);
            var row = RowsOf(table).FirstOrDefault(e => e.Id == id);
            if (row == null)
                throw new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = ObjectDoesNotExist }, "Record does not exist");
            return Select(row, columns);
        }

        private EntityCollection RetrieveMultiple(QueryExpression query)
        {
            int page = Math.Max(query.PageInfo.PageNumber, 1);
            Queries.Add(query);
            ThrowIfFailing(query.EntityName, page);
            CheckColumns(query.EntityName, query.ColumnSet.Columns
                .Concat(query.Criteria.Conditions.Select(condition => condition.AttributeName))
                .Concat(query.Orders.Select(order => order.AttributeName)));
            if (page > 1 && query.PageInfo.PagingCookie != "cookie " + (page - 1))
                throw new InvalidOperationException($"Page {page} was asked for without the cookie of the page before");

            var rows = RowsOf(query.EntityName).Where(row => query.Criteria.Conditions.All(condition => Matches(row, condition))).ToList();

            // Without an order there is no promise that pages continue where the last one ended
            if (query.Orders.Count == 0 && page % 2 == 0)
                rows.Reverse();

            foreach (var order in query.Orders.Reverse())
                rows = order.OrderType == OrderType.Ascending
                    ? rows.OrderBy(row => ValueOf(row, order.AttributeName)).ToList()
                    : rows.OrderByDescending(row => ValueOf(row, order.AttributeName)).ToList();

            // The source of the virtual tables returns 100 rows unless it is asked for more, and does not say that there are others
            int? top = VirtualTables.Contains(query.EntityName) ? Math.Min(query.TopCount ?? 100, 1000) : query.TopCount;
            if (top.HasValue)
                rows = rows.Take(top.Value).ToList();

            return new EntityCollection(rows.Skip((page - 1) * PageSize).Take(PageSize).Select(row => Select(row, query.ColumnSet)).ToList())
            {
                MoreRecords = page * PageSize < rows.Count,
                PagingCookie = "cookie " + page
            };
        }

        private static bool Matches(Entity row, ConditionExpression condition)
        {
            object value = ValueOf(row, condition.AttributeName);
            switch (condition.Operator)
            {
                case ConditionOperator.Equal:
                case ConditionOperator.In:
                    return condition.Values.Any(expected => Equals(expected, value));
                case ConditionOperator.LessThan:
                    return value != null && ((IComparable)value).CompareTo(condition.Values.Single()) < 0;
                case ConditionOperator.NotNull:
                    return value != null;
                default:
                    throw new NotSupportedException(condition.Operator.ToString());
            }
        }

        private static object ValueOf(Entity row, string column)
        {
            if (column == row.LogicalName + "id")
                return row.Id;

            object value = row.Contains(column) ? row[column] : null;
            return value is OptionSetValue option ? option.Value
                : value is EntityReference reference ? reference.Id
                : value;
        }

        private static Entity Select(Entity row, ColumnSet columns)
        {
            var selected = new Entity(row.LogicalName, row.Id);
            foreach (string column in columns.Columns.Where(row.Contains))
                selected[column] = row[column];
            return selected;
        }

        private static void CheckColumns(string table, IEnumerable<string> names)
        {
            var unknown = names.FirstOrDefault(name => !Columns[table].Contains(name));
            if (unknown != null)
                throw new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = AttributeDoesNotExist }, $"{table} has no column {unknown}");
        }

        private void ThrowIfFailing(string table, int page)
        {
            if (_failures.TryGetValue(table, out var failure) && page >= failure.Page)
                throw failure.Error;
        }

        private List<Entity> RowsOf(string table) => _rows.TryGetValue(table, out var rows) ? rows : new List<Entity>();
    }
}
