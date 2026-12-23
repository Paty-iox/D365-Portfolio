using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;
using Microsoft.Xrm.Sdk.Query;
using Moq;

namespace ApexClaims.Plugins.Tests
{
    /// <summary>Runs a claim plug-in against one stored claim and a set of environment variables.</summary>
    internal sealed class ClaimHarness
    {
        private readonly StringBuilder _trace = new StringBuilder();

        public ClaimHarness()
        {
            Stored = new Entity("new_claim", Guid.NewGuid());

            Service
                .Setup(s => s.Retrieve("new_claim", Stored.Id, It.IsAny<ColumnSet>()))
                .Returns((string name, Guid id, ColumnSet columns) => Copy(columns.Columns));
            Service
                .Setup(s => s.RetrieveMultiple(It.IsAny<QueryBase>()))
                .Returns((QueryBase query) => FindVariable((QueryExpression)query));
            Service
                .Setup(s => s.Update(It.IsAny<Entity>()))
                .Callback((Entity entity) => Updates.Add(entity));
        }

        /// <summary>The claim as it is stored when the job runs.</summary>
        public Entity Stored { get; }

        /// <summary>The claim before the save, which an Update step gets as its pre-image. Null for a step without one.</summary>
        public Entity Before { get; set; }

        public Dictionary<string, string> CurrentValues { get; } = new Dictionary<string, string>();

        public Dictionary<string, string> DeactivatedValues { get; } = new Dictionary<string, string>();

        public Dictionary<string, string> DefaultValues { get; } = new Dictionary<string, string>();

        public Mock<IOrganizationService> Service { get; } = new Mock<IOrganizationService>(MockBehavior.Strict);

        public Mock<ILogger> Logger { get; } = new Mock<ILogger>();

        public List<Entity> Updates { get; } = new List<Entity>();

        public Guid UserId { get; } = Guid.NewGuid();

        public Guid? ServiceUserId { get; private set; }

        public string TraceText => _trace.ToString();

        /// <summary>Runs the plug-in for a save that changed the given columns to their stored values.</summary>
        public void Run(IPlugin plugin, string message, params string[] changedColumns)
        {
            Run(plugin, message, Copy(changedColumns));
        }

        public void Run(IPlugin plugin, string message, Entity target)
        {
            var context = new Mock<IPluginExecutionContext>();
            context.Setup(c => c.PrimaryEntityName).Returns("new_claim");
            context.Setup(c => c.MessageName).Returns(message);
            context.Setup(c => c.UserId).Returns(UserId);
            context.Setup(c => c.InputParameters).Returns(new ParameterCollection { { "Target", target } });

            var images = new EntityImageCollection();
            if (message == "Update" && Before != null)
                images.Add("PreImage", Before);
            context.Setup(c => c.PreEntityImages).Returns(images);

            var factory = new Mock<IOrganizationServiceFactory>();
            factory
                .Setup(f => f.CreateOrganizationService(It.IsAny<Guid?>()))
                .Callback((Guid? userId) => ServiceUserId = userId)
                .Returns(Service.Object);

            var trace = new Mock<ITracingService>();
            trace
                .Setup(t => t.Trace(It.IsAny<string>(), It.IsAny<object[]>()))
                .Callback((string format, object[] args) => _trace.AppendLine(args.Length == 0 ? format : string.Format(format, args)));

            var provider = new Mock<IServiceProvider>();
            provider.Setup(p => p.GetService(typeof(IPluginExecutionContext))).Returns(context.Object);
            provider.Setup(p => p.GetService(typeof(IOrganizationServiceFactory))).Returns(factory.Object);
            provider.Setup(p => p.GetService(typeof(ITracingService))).Returns(trace.Object);
            provider.Setup(p => p.GetService(typeof(ILogger))).Returns(Logger.Object);

            plugin.Execute(provider.Object);
        }

        public void VerifyFailureLogged()
        {
            Logger.Verify(l => l.LogError(It.IsNotNull<Exception>(), It.IsAny<string>(), It.IsAny<object[]>()), Times.Once);
        }

        private Entity Copy(IEnumerable<string> columns)
        {
            var copy = new Entity(Stored.LogicalName, Stored.Id);
            foreach (string column in columns.Where(Stored.Contains))
                copy[column] = Stored[column];
            return copy;
        }

        private EntityCollection FindVariable(QueryExpression query)
        {
            string name = (string)query.Criteria.Conditions.Single(c => c.AttributeName == "schemaname").Values.Single();
            LinkEntity value = query.LinkEntities.Single(l => l.LinkToEntityName == "environmentvariablevalue");
            DefaultValues.TryGetValue(name, out string defaultValue);
            CurrentValues.TryGetValue(name, out string currentValue);

            bool isActiveOnly = value.LinkCriteria.Conditions.Any(
                c => c.AttributeName == "statecode" && c.Operator == ConditionOperator.Equal && 0.Equals(c.Values.Single()));
            if (currentValue == null && !isActiveOnly)
                DeactivatedValues.TryGetValue(name, out currentValue);

            var rows = new EntityCollection();
            if (currentValue == null && (defaultValue == null || value.JoinOperator != JoinOperator.LeftOuter))
                return rows;

            var row = new Entity(query.EntityName, Guid.NewGuid());
            if (defaultValue != null)
                row["defaultvalue"] = defaultValue;
            if (currentValue != null)
                row[value.EntityAlias + ".value"] = new AliasedValue(value.LinkToEntityName, "value", currentValue);
            rows.Entities.Add(row);
            return rows;
        }
    }
}
