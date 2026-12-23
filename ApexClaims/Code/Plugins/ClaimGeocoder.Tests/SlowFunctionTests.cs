using System;
using System.Diagnostics;
using Microsoft.Xrm.Sdk;
using Xunit;

namespace ApexClaims.Plugins.Tests
{
    /// <summary>Takes as long as the time limit, so it has its own class to run next to the other tests.</summary>
    public class SlowFunctionTests
    {
        [Fact]
        public void AnswerThatKeepsTrickling_IsGivenUpAtTheTimeLimit()
        {
            var claim = new ClaimHarness();
            claim.Stored["new_incidentlocation"] = "1 Collins Street, Melbourne";
            claim.CurrentValues["new_geocodeapikey"] = "test-key";

            using (var function = LocalFunction.Answering(200, new string(' ', 1000)))
            {
                // The headers arrive within 5 seconds, so the limit is reached in the middle of the body
                function.PausePerByte = TimeSpan.FromMilliseconds(50);
                claim.CurrentValues["new_geocodeapiurl"] = function.Url;

                var elapsed = Stopwatch.StartNew();
                var error = Assert.Throws<InvalidPluginExecutionException>(() => claim.Run(new ClaimGeocoder(), "Update", "new_incidentlocation"));

                Assert.Equal(OperationStatus.Retry, error.Status);
                Assert.InRange(elapsed.Elapsed.TotalSeconds, 14, 25);
            }
        }
    }
}
