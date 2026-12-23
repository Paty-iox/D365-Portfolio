using System;
using System.Linq;
using System.Text;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using Xunit;

namespace ApexClaims.Plugins.Tests
{
    public class ClaimPortalRulesTests
    {
        private const string Claim = "new_claim";
        private const string Document = "new_claimdocument";
        private const string Status = "statuscode";
        private const string Signature = "new_digitalsignature";
        private const string File = "new_file";

        private readonly Mock<IOrganizationService> _service = new Mock<IOrganizationService>(MockBehavior.Strict);
        private readonly Mock<ILogger> _logger = new Mock<ILogger>();
        private readonly StringBuilder _trace = new StringBuilder();
        private readonly Guid _userId = Guid.NewGuid();
        private readonly Guid _recordId = Guid.NewGuid();

        [Theory]
        [InlineData(1)]         // Draft
        [InlineData(2)]         // Denied
        [InlineData(100000001)] // Under Review
        [InlineData(100000002)] // Fraud Review
        [InlineData(100000004)] // Approved
        [InlineData(100000005)] // Closed
        public void NewClaim_IsRefusedWithAnotherStatus(int status)
        {
            var error = Assert.Throws<InvalidPluginExecutionException>(() => Run("Create", NewClaim(new OptionSetValue(status))));

            Assert.Equal("A new claim can only have the status Submitted. Use that status, or leave it out to save a draft.", error.Message);
        }

        [Fact]
        public void NewClaim_CanBeSubmitted()
        {
            Run("Create", NewClaim(new OptionSetValue(100000003)));
        }

        [Fact]
        public void NewClaim_CanComeWithoutAStatus()
        {
            Run("Create", new Entity(Claim));
            Run("Create", NewClaim(null));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(100000004)]
        public void NewClaimFromElsewhere_CanHaveAnyStatus(int status)
        {
            Run("Create", NewClaim(new OptionSetValue(status)), isPortalCall: false);
        }

        [Theory]
        [InlineData(Claim, Signature, "signature")]
        [InlineData(Document, File, "file")]
        public void StoredUpload_CannotBeReplacedLater(string table, string column, string name)
        {
            Store(table, column, minutesAgo: 31);

            AssertRefused(name, () => Run("Update", Upload(table, column)));
        }

        [Theory]
        [InlineData(Claim, Signature, "signature")]
        [InlineData(Document, File, "file")]
        public void StoredUpload_CannotBeRemovedLater(string table, string column, string name)
        {
            Store(table, column, minutesAgo: 31);

            AssertRefused(name, () => Run("Update", new Entity(table, _recordId) { [column] = null }));
        }

        [Theory]
        [InlineData(Claim, Signature)]
        [InlineData(Document, File)]
        public void UploadSentAgain_IsAcceptedInTheFirstMinutes(string table, string column)
        {
            Store(table, column, minutesAgo: 29);

            Run("Update", Upload(table, column));
        }

        [Theory]
        [InlineData(Claim, Signature)]
        [InlineData(Document, File)]
        public void FirstUpload_IsAcceptedLater(string table, string column)
        {
            Store(table, null, minutesAgo: 31);

            Run("Update", Upload(table, column));
        }

        // The service refuses calls that a test has not set up, so these saves are accepted without a read
        [Theory]
        [InlineData(Claim)]
        [InlineData(Document)]
        public void SaveWithoutAnUpload_IsNotChecked(string table)
        {
            Run("Update", new Entity(table, _recordId) { ["new_description"] = "Hail damage" });
        }

        [Theory]
        [InlineData(Claim, Signature)]
        [InlineData(Document, File)]
        public void UploadFromElsewhere_IsNotChecked(string table, string column)
        {
            Run("Update", Upload(table, column), isPortalCall: false);
            Run("Update", Upload(table, column), isPortalCall: false, outerCall: Call(isPortalCall: false));
        }

        [Theory]
        [InlineData(Claim, Signature, "signature")]
        [InlineData(Document, File, "file")]
        public void UploadInsideAPortalCall_IsChecked(string table, string column, string name)
        {
            Store(table, column, minutesAgo: 31);

            AssertRefused(name, () => Run("Update", Upload(table, column), isPortalCall: false, outerCall: Call(isPortalCall: true)));
        }

        [Fact]
        public void OtherSteps_AreNotChecked()
        {
            Run("Create", new Entity(Document) { [Status] = new OptionSetValue(2) });

            Assert.Contains("Nothing to check for Create of new_claimdocument", _trace.ToString());
        }

        [Fact]
        public void FailedRead_RefusesTheUploadWithAPlainMessage()
        {
            _service
                .Setup(s => s.Retrieve(Claim, _recordId, It.IsAny<ColumnSet>()))
                .Throws(new InvalidOperationException("SQL detail"));

            var error = Assert.Throws<InvalidPluginExecutionException>(() => Run("Update", Upload(Claim, Signature)));

            Assert.Equal("The claim could not be checked, so nothing was saved. Try again, and contact your claims adjuster if the problem continues.", error.Message);
            Assert.Contains("SQL detail", _trace.ToString());
            _logger.Verify(l => l.LogError(It.IsNotNull<Exception>(), It.IsAny<string>(), It.IsAny<object[]>()), Times.Once);
        }

        private static Entity NewClaim(OptionSetValue status) => new Entity(Claim) { [Status] = status };

        private Entity Upload(string table, string column) => new Entity(table, _recordId) { [column] = new object() };

        /// <summary>Stores a record with a value in the given column. Dataverse returns only the columns that are asked for.</summary>
        private void Store(string table, string filledColumn, int minutesAgo)
        {
            var stored = new Entity(table, _recordId) { ["createdon"] = DateTime.UtcNow.AddMinutes(-minutesAgo) };
            if (filledColumn != null)
                stored[filledColumn] = new object();

            _service
                .Setup(s => s.Retrieve(table, _recordId, It.IsAny<ColumnSet>()))
                .Returns((string name, Guid id, ColumnSet columns) =>
                {
                    var result = new Entity(name, id);
                    foreach (string column in columns.Columns.Where(stored.Contains))
                        result[column] = stored[column];
                    return result;
                });
        }

        private static void AssertRefused(string name, Action save)
        {
            var error = Assert.Throws<InvalidPluginExecutionException>(save);

            Assert.Equal($"The {name} is already stored and can no longer be replaced or removed. Contact your claims adjuster if it has to change.", error.Message);
        }

        private static IPluginExecutionContext Call(bool isPortalCall)
        {
            return Mock.Of<IPluginExecutionContext2>(c => c.IsPortalsClientCall == isPortalCall);
        }

        /// <param name="outerCall">The call that made Dataverse carry out this save.</param>
        private void Run(string message, Entity target, bool isPortalCall = true, IPluginExecutionContext outerCall = null)
        {
            var context = new Mock<IPluginExecutionContext2>();
            context.Setup(c => c.MessageName).Returns(message);
            context.Setup(c => c.PrimaryEntityName).Returns(target.LogicalName);
            context.Setup(c => c.InputParameters).Returns(new ParameterCollection { { "Target", target } });
            context.Setup(c => c.UserId).Returns(_userId);
            context.Setup(c => c.IsPortalsClientCall).Returns(isPortalCall);
            context.Setup(c => c.ParentContext).Returns(outerCall);

            // Only the calling user gets a service
            var factory = new Mock<IOrganizationServiceFactory>();
            factory.Setup(f => f.CreateOrganizationService(_userId)).Returns(_service.Object);

            var trace = new Mock<ITracingService>();
            trace
                .Setup(t => t.Trace(It.IsAny<string>(), It.IsAny<object[]>()))
                .Callback((string format, object[] args) => _trace.AppendLine(string.Format(format, args)));

            var provider = new Mock<IServiceProvider>();
            provider.Setup(p => p.GetService(typeof(IPluginExecutionContext2))).Returns(context.Object);
            provider.Setup(p => p.GetService(typeof(IOrganizationServiceFactory))).Returns(factory.Object);
            provider.Setup(p => p.GetService(typeof(ITracingService))).Returns(trace.Object);
            provider.Setup(p => p.GetService(typeof(ILogger))).Returns(_logger.Object);

            new ClaimPortalRules().Execute(provider.Object);
        }
    }
}
