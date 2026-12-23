using System;
using System.Globalization;
using System.Threading;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using Xunit;

namespace ApexClaims.Plugins.Tests
{
    public class ClaimWeatherCallTests
    {
        private const string Latitude = "new_incidentlatitude";
        private const string Longitude = "new_incidentlongitude";
        private const string IncidentDate = "new_incidentdate";
        private const string Weather = "new_weatherconditions";
        private const string Rain = "Heavy Rain, High: 70 degF (21 degC)";
        private const string RainFound = "{\"success\":true,\"conditions\":\"" + Rain + "\"}";
        private const string NoneFound = "{\"success\":false}";
        private const string Hail = "Hail, seen by the customer";

        private readonly ClaimHarness _claim = new ClaimHarness();

        public ClaimWeatherCallTests()
        {
            _claim.Stored[Latitude] = -33.8688m;
            _claim.Stored[Longitude] = 151.2093m;
            _claim.Stored[IncidentDate] = new DateTime(2026, 3, 9, 22, 30, 0, DateTimeKind.Utc);
            _claim.Stored[Weather] = "Clear Sky";
            _claim.CurrentValues["new_weatherapikey"] = "test-key";

            // The date was just replaced, so the stored weather still belongs to the old one
            _claim.Before = new Entity("new_claim", _claim.Stored.Id)
            {
                [Latitude] = -33.8688m,
                [Longitude] = 151.2093m,
                [IncidentDate] = new DateTime(2026, 3, 1, 22, 30, 0, DateTimeKind.Utc),
                [Weather] = "Clear Sky"
            };
        }

        [Fact]
        public void Weather_IsWrittenOnItsOwnAsTheCallingUser()
        {
            using (var function = LocalFunction.Answering(200, "{\"success\":true,\"conditions\":\"" + Rain + "\",\"details\":{\"weatherCode\":65}}"))
            {
                Run(function);

                string request = Assert.Single(function.Requests);
                Assert.Contains("x-functions-key: test-key", request, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("\"date\":\"2026-03-09\"", request);
                Assert.Contains("\"latitude\":-33.8688", request);
                Assert.Contains("\"longitude\":151.2093", request);
            }

            Entity update = Assert.Single(_claim.Updates);
            Assert.Equal(_claim.Stored.Id, update.Id);
            Assert.Equal(Rain, Assert.Single(update.Attributes).Value);
            Assert.Equal(_claim.UserId, _claim.ServiceUserId);
        }

        [Fact]
        public void IncidentLaterToday_IsLookedUp()
        {
            _claim.Stored[IncidentDate] = DateTime.UtcNow.Date.AddDays(1).AddSeconds(-1);

            using (var function = LocalFunction.Answering(200, "{\"success\":true,\"conditions\":\"" + Rain + "\"}"))
                Run(function);

            Assert.Equal(Rain, Assert.Single(_claim.Updates)[Weather]);
        }

        [Fact]
        public void SameWeather_IsNotWrittenAgain()
        {
            using (var function = LocalFunction.Answering(200, "{\"success\":true,\"conditions\":\"Clear Sky\"}"))
                Run(function);

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(Latitude, null, "Missing coordinates")]
        [InlineData(Longitude, null, "Missing coordinates")]
        [InlineData(Latitude, 90.1, "Invalid coordinate")]
        [InlineData(Latitude, -90.1, "Invalid coordinate")]
        [InlineData(Longitude, 180.1, "Invalid coordinate")]
        [InlineData(Longitude, -180.1, "Invalid coordinate")]
        [InlineData(IncidentDate, null, "Missing incident date")]
        [InlineData(IncidentDate, 9.0, "in the future")]
        public void ClaimWithoutAUsablePlaceOrDate_LosesTheOldWeatherWithoutACall(string column, double? value, string expectedTrace)
        {
            _claim.Stored[column] = value == null ? null
                : column == IncidentDate ? DateTime.UtcNow.AddDays(value.Value)
                : (object)(decimal)value.Value;

            using (var function = LocalFunction.Answering(200, "{\"success\":true,\"conditions\":\"" + Rain + "\"}"))
            {
                Run(function);
                Assert.Empty(function.Requests);
            }

            AssertWeatherCleared();
            Assert.Contains(expectedTrace, _claim.TraceText);
        }

        [Theory]
        [InlineData("{\"success\":false,\"error\":\"No weather data available for this date\"}")]
        [InlineData("{\"success\":true,\"conditions\":\"\"}")]
        public void NoWeatherForTheDay_ClearsTheOldWeather(string body)
        {
            using (var function = LocalFunction.Answering(200, body))
                Run(function);

            AssertWeatherCleared();
        }

        [Fact]
        public void NewClaimWithoutWeather_GetsThatOfItsDay()
        {
            _claim.Stored.Attributes.Remove(Weather);

            using (var function = LocalFunction.Answering(200, RainFound))
            {
                _claim.CurrentValues["new_weatherapiurl"] = function.Url;
                _claim.Run(new ClaimWeather(), "Create", Latitude, Longitude, IncidentDate);
            }

            Assert.Equal(Rain, Assert.Single(_claim.Updates)[Weather]);
        }

        [Theory]
        [InlineData(200, RainFound)]
        [InlineData(200, NoneFound)]
        [InlineData(401, "")]
        [InlineData(503, "")]
        public void NewClaim_KeepsTheWeatherItCameWith(int status, string body)
        {
            using (var function = LocalFunction.Answering(status, body))
            {
                _claim.CurrentValues["new_weatherapiurl"] = function.Url;
                Record.Exception(() => _claim.Run(new ClaimWeather(), "Create", Latitude, Longitude, IncidentDate, Weather));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(RainFound)]
        [InlineData(NoneFound)]
        public void WeatherSavedTogetherWithTheDate_IsKept(string body)
        {
            _claim.Stored[Weather] = Hail;

            using (var function = LocalFunction.Answering(200, body))
            {
                _claim.CurrentValues["new_weatherapiurl"] = function.Url;
                _claim.Run(new ClaimWeather(), "Update", IncidentDate, Weather);
            }

            Assert.Empty(_claim.Updates);
        }

        /// <summary>An import sends every column of the row, changed or not.</summary>
        [Fact]
        public void UnchangedWeatherInTheSave_IsClearedWithTheOldDate()
        {
            using (var function = LocalFunction.Answering(200, "{\"success\":false}"))
            {
                _claim.CurrentValues["new_weatherapiurl"] = function.Url;
                _claim.Run(new ClaimWeather(), "Update", IncidentDate, Weather);
            }

            AssertWeatherCleared();
        }

        [Theory]
        [InlineData(200, Latitude)]
        [InlineData(200, Longitude)]
        [InlineData(503, Latitude)]
        [InlineData(503, Longitude)]
        public void NewPlace_ClearsTheWeatherOfTheOldOne(int status, string column)
        {
            _claim.Before[IncidentDate] = _claim.Stored[IncidentDate];
            _claim.Before[column] = 12.5m;

            RunWithoutAResult(status, savedColumn: column);

            AssertWeatherCleared();
        }

        [Theory]
        [InlineData(200)]
        [InlineData(401)]
        [InlineData(503)]
        public void SamePlaceAndDateSavedAgain_KeepTheWeather(int status)
        {
            _claim.Before[IncidentDate] = _claim.Stored[IncidentDate];

            RunWithoutAResult(status);

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(200)]
        [InlineData(401)]
        [InlineData(503)]
        public void OtherTimeOnTheSameDay_KeepsTheWeather(int status)
        {
            _claim.Before[IncidentDate] = new DateTime(2026, 3, 9, 0, 30, 0, DateTimeKind.Utc);

            RunWithoutAResult(status);

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(200)]
        [InlineData(503)]
        public void FirstJobAfterDateChangedBack_ClearsNothing(int status)
        {
            _claim.Before[IncidentDate] = _claim.Stored[IncidentDate];
            var target = new Entity("new_claim", _claim.Stored.Id) { [IncidentDate] = new DateTime(2026, 3, 1, 22, 30, 0, DateTimeKind.Utc) };

            using (var function = LocalFunction.Answering(status, "{\"success\":false}"))
            {
                _claim.CurrentValues["new_weatherapiurl"] = function.Url;
                Record.Exception(() => _claim.Run(new ClaimWeather(), "Update", target));

                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(200, RainFound)]
        [InlineData(200, NoneFound)]
        [InlineData(503, "")]
        public void WeatherEnteredDuringTheCall_IsKept(int status, string body)
        {
            using (var function = LocalFunction.Answering(status, body))
            {
                function.WhileCalled = () => _claim.Stored[Weather] = Hail;
                Record.Exception(() => Run(function));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
            Assert.Contains("came with the save or later", _claim.TraceText);
        }

        /// <summary>A failed lookup clears the old weather, and Dataverse may run the job again much later.</summary>
        [Fact]
        public void WeatherTypedBeforeTheRetry_IsKept()
        {
            RunWithoutAResult(503);
            AssertWeatherCleared();
            _claim.Updates.Clear();
            _claim.Stored[Weather] = Hail;

            using (var function = LocalFunction.Answering(200, RainFound))
                Run(function);

            Assert.Empty(_claim.Updates);
        }

        [Fact]
        public void Retry_FillsTheWeatherTheFailedLookupCleared()
        {
            RunWithoutAResult(503);
            AssertWeatherCleared();
            _claim.Updates.Clear();

            using (var function = LocalFunction.Answering(200, RainFound))
                Run(function);

            Assert.Equal(Rain, Assert.Single(_claim.Updates)[Weather]);
        }

        /// <summary>The geocoder adds the first coordinates to a new claim in an update of its own.</summary>
        [Theory]
        [InlineData(200, Latitude)]
        [InlineData(200, Longitude)]
        [InlineData(200, IncidentDate)]
        [InlineData(503, Latitude)]
        public void FirstCompletePlaceAndDate_KeepTheWeatherWhenNoneIsFound(int status, string missingColumn)
        {
            _claim.Before.Attributes.Remove(missingColumn);

            RunWithoutAResult(status);

            Assert.Empty(_claim.Updates);
        }

        /// <summary>That weather can be left from an earlier date or place, when the job that should clear it has failed.</summary>
        [Theory]
        [InlineData(Latitude)]
        [InlineData(Longitude)]
        [InlineData(IncidentDate)]
        public void FirstCompletePlaceAndDate_ReplaceTheWeatherWhenSomeIsFound(string missingColumn)
        {
            _claim.Before.Attributes.Remove(missingColumn);

            using (var function = LocalFunction.Answering(200, RainFound))
                Run(function);

            Assert.Equal(Rain, Assert.Single(_claim.Updates)[Weather]);
        }

        [Theory]
        [InlineData(Latitude)]
        [InlineData(Longitude)]
        [InlineData(IncidentDate)]
        public void FirstCompletePlaceAndDate_FillTheEmptyWeather(string missingColumn)
        {
            _claim.Before.Attributes.Remove(missingColumn);
            _claim.Stored.Attributes.Remove(Weather);

            using (var function = LocalFunction.Answering(200, RainFound))
                Run(function);

            Assert.Equal(Rain, Assert.Single(_claim.Updates)[Weather]);
        }

        [Theory]
        [InlineData(200)]
        [InlineData(401)]
        [InlineData(503)]
        public void StepWithoutAPreImage_ClearsNothing(int status)
        {
            _claim.Before = null;

            RunWithoutAResult(status);

            Assert.Empty(_claim.Updates);
            Assert.Contains("no image named PreImage", _claim.TraceText);
        }

        [Fact]
        public void StepWithoutAPreImage_StillWritesTheWeather()
        {
            _claim.Before = null;

            using (var function = LocalFunction.Answering(200, RainFound))
                Run(function);

            Assert.Equal(Rain, Assert.Single(_claim.Updates)[Weather]);
        }

        [Theory]
        [InlineData(200, RainFound)]
        [InlineData(200, NoneFound)]
        [InlineData(503, "")]
        public void DateChangedDuringTheCall_IsLeftToTheNextJob(int status, string body)
        {
            using (var function = LocalFunction.Answering(status, body))
            {
                function.WhileCalled = () => _claim.Stored[IncidentDate] = new DateTime(2026, 3, 12, 22, 30, 0, DateTimeKind.Utc);
                Record.Exception(() => Run(function));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
            Assert.Contains("leaving the claim to the next job", _claim.TraceText);
        }

        /// <summary>The job of that save may run after the value was entered again, and would then take the old weather for right.</summary>
        [Theory]
        [InlineData(Latitude, 200, RainFound)]
        [InlineData(Longitude, 200, RainFound)]
        [InlineData(IncidentDate, 200, RainFound)]
        [InlineData(Latitude, 200, NoneFound)]
        [InlineData(Longitude, 200, NoneFound)]
        [InlineData(IncidentDate, 200, NoneFound)]
        [InlineData(IncidentDate, 503, "")]
        public void ValueEmptiedDuringTheCall_LosesTheOldWeather(string column, int status, string body)
        {
            using (var function = LocalFunction.Answering(status, body))
            {
                function.WhileCalled = () => _claim.Stored[column] = null;
                Record.Exception(() => Run(function));
                Assert.Single(function.Requests);
            }

            AssertWeatherCleared();
        }

        /// <summary>The job of the second save has an incomplete place and date in its pre-image, so it cannot tell that the weather is old.</summary>
        [Theory]
        [InlineData(Latitude)]
        [InlineData(Longitude)]
        [InlineData(IncidentDate)]
        public void ValueEnteredRightAfterItWasCleared_IsLookedUpInASecondRun(string column)
        {
            AssertAsksForASecondRun(column);

            using (var function = LocalFunction.Answering(200, RainFound))
                Run(function, column);

            Assert.Equal(Rain, Assert.Single(_claim.Updates)[Weather]);
        }

        [Fact]
        public void DateWithoutWeatherEnteredRightAfterItWasCleared_LosesTheOldWeather()
        {
            AssertAsksForASecondRun(IncidentDate);

            RunWithoutAResult(200);

            AssertWeatherCleared();
        }

        /// <summary>The other job has looked it up as well, and nobody would fill it again.</summary>
        [Fact]
        public void DateWithTheSameWeatherEnteredRightAfterItWasCleared_KeepsTheWeather()
        {
            AssertAsksForASecondRun(IncidentDate);

            using (var function = LocalFunction.Answering(200, "{\"success\":true,\"conditions\":\"Clear Sky\"}"))
                Run(function);

            Assert.Empty(_claim.Updates);
        }

        [Fact]
        public void OldDateEnteredAgainRightAfterItWasCleared_KeepsItsWeather()
        {
            _claim.Stored[IncidentDate] = null;
            _claim.BeforeWrite = () => _claim.Stored[IncidentDate] = _claim.Before[IncidentDate];

            _claim.Run(new ClaimWeather(), "Update", IncidentDate);

            Assert.Empty(_claim.Updates);
            Assert.Contains("may be right for this place and date", _claim.TraceText);
        }

        [Theory]
        [InlineData(Hail)]
        [InlineData(null)]
        public void DateAndWeatherChangedRightAfterTheDateWasCleared_NeedNoSecondRun(string weather)
        {
            object date = _claim.Stored[IncidentDate];
            _claim.Stored[IncidentDate] = null;
            _claim.BeforeWrite = () =>
            {
                _claim.Stored[IncidentDate] = date;
                _claim.Stored[Weather] = weather;
            };

            _claim.Run(new ClaimWeather(), "Update", IncidentDate);

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(200, RainFound)]
        [InlineData(200, NoneFound)]
        [InlineData(503, "")]
        public void WeatherTypedRightBeforeTheWrite_IsKept(int status, string body)
        {
            _claim.BeforeWrite = () => _claim.Stored[Weather] = Hail;

            using (var function = LocalFunction.Answering(status, body))
            {
                Record.Exception(() => Run(function));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
            Assert.Contains("came with the save or later", _claim.TraceText);
        }

        /// <summary>The geocoder can write the coordinates of a new location while this job still has the weather of the old one.</summary>
        [Theory]
        [InlineData(Latitude)]
        [InlineData(Longitude)]
        public void PlaceChangedRightBeforeTheWrite_IsLeftToTheNextJob(string column)
        {
            _claim.BeforeWrite = () => _claim.Stored[column] = 12.5m;

            using (var function = LocalFunction.Answering(200, RainFound))
                Run(function);

            Assert.Empty(_claim.Updates);
            Assert.Contains("leaving the claim to the next job", _claim.TraceText);
        }

        [Fact]
        public void OtherColumnSavedRightBeforeTheWrite_DoesNotStopTheUpdate()
        {
            _claim.BeforeWrite = () => _claim.Stored["new_description"] = "Hit from behind";

            using (var function = LocalFunction.Answering(200, RainFound))
            {
                Run(function);
                Assert.Single(function.Requests);
            }

            Assert.Equal(Rain, Assert.Single(_claim.Updates)[Weather]);
        }

        [Theory]
        [InlineData(200, RainFound)]
        [InlineData(200, NoneFound)]
        [InlineData(401, "")]
        public void ClaimThatIsSavedBeforeEveryWrite_AsksForARetryAfterFiveAttempts(int status, string body)
        {
            int saves = 0;
            _claim.BeforeWrite = () => _claim.Stored["new_description"] = $"Save {++saves}";

            using (var function = LocalFunction.Answering(status, body))
            {
                var error = Assert.Throws<InvalidPluginExecutionException>(() => Run(function));
                Assert.Equal(OperationStatus.Retry, error.Status);
                Assert.StartsWith("The claim was saved while this job was running", error.Message);
            }

            Assert.Equal(5, saves);
            Assert.Empty(_claim.Updates);
        }

        [Fact]
        public void TimeChangedDuringTheCall_DoesNotStopTheUpdate()
        {
            using (var function = LocalFunction.Answering(200, "{\"success\":true,\"conditions\":\"" + Rain + "\"}"))
            {
                function.WhileCalled = () => _claim.Stored[IncidentDate] = new DateTime(2026, 3, 9, 0, 30, 0, DateTimeKind.Utc);
                Run(function);
            }

            Assert.Equal(Rain, Assert.Single(_claim.Updates)[Weather]);
        }

        [Theory]
        [InlineData(null, "test-key")]
        [InlineData("http://127.0.0.1:9/", null)]
        public void MissingConfiguration_LeavesTheClaimAlone(string url, string key)
        {
            _claim.CurrentValues["new_weatherapiurl"] = url;
            _claim.CurrentValues["new_weatherapikey"] = key;

            _claim.Run(new ClaimWeather(), "Update", IncidentDate);

            Assert.Empty(_claim.Updates);
            Assert.Contains("must be configured", _claim.TraceText);
        }

        [Fact]
        public void FailedSettingsQuery_FailsTheJobAndClearsTheOldWeather()
        {
            _claim.Service
                .Setup(s => s.RetrieveMultiple(It.IsAny<QueryBase>()))
                .Throws(new InvalidOperationException("SQL detail"));

            var error = Assert.Throws<InvalidPluginExecutionException>(() => _claim.Run(new ClaimWeather(), "Update", IncidentDate));

            Assert.StartsWith("The claim's weather conditions could not be updated.", error.Message);
            Assert.DoesNotContain("SQL detail", error.Message);
            AssertWeatherCleared();
        }

        [Fact]
        public void Date_IsSentInTheSameFormatForEveryCulture()
        {
            CultureInfo original = Thread.CurrentThread.CurrentCulture;
            Thread.CurrentThread.CurrentCulture = new CultureInfo("th-TH");
            try
            {
                using (var function = LocalFunction.Answering(200, "{\"success\":true,\"conditions\":\"Clear Sky\"}"))
                {
                    Run(function);
                    Assert.Contains("\"date\":\"2026-03-09\"", Assert.Single(function.Requests));
                }
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = original;
            }
        }

        [Fact]
        public void TemporaryFailure_AsksForARetryAfterOneAttempt()
        {
            using (var function = LocalFunction.Answering(503, "{\"success\":false,\"error\":\"Weather service unavailable\"}"))
            {
                var error = Assert.Throws<InvalidPluginExecutionException>(() => Run(function));

                Assert.Equal(OperationStatus.Retry, error.Status);
                Assert.StartsWith("The weather service is not responding or reported an error.", error.Message);
                Assert.Single(function.Requests);
            }

            AssertWeatherCleared();
            _claim.VerifyFailureLogged();
        }

        [Fact]
        public void RefusedRequest_FailsTheJobWithoutARetry()
        {
            using (var function = LocalFunction.Answering(401, ""))
            {
                var error = Assert.Throws<InvalidPluginExecutionException>(() => Run(function));

                Assert.Equal(OperationStatus.Failed, error.Status);
                Assert.Equal("The weather service refused the request. Check that its Azure Function is running, and its URL and key in the environment variables.", error.Message);
            }

            AssertWeatherCleared();
        }

        [Theory]
        [InlineData("<html>Sign in</html>")]
        [InlineData("{}")]
        public void UnexpectedAnswer_FailsTheJobAndClearsTheOldWeather(string body)
        {
            using (var function = LocalFunction.Answering(200, body))
            {
                var error = Assert.Throws<InvalidPluginExecutionException>(() => Run(function));

                Assert.Equal(OperationStatus.Failed, error.Status);
                Assert.StartsWith("The claim's weather conditions could not be updated.", error.Message);
            }

            AssertWeatherCleared();
            _claim.VerifyFailureLogged();
        }

        [Fact]
        public void FailedUpdate_FailsTheJobWithAPlainMessage()
        {
            _claim.Service
                .Setup(s => s.Execute(It.IsAny<UpdateRequest>()))
                .Throws(new InvalidOperationException("SQL detail"));

            using (var function = LocalFunction.Answering(200, "{\"success\":true,\"conditions\":\"" + Rain + "\"}"))
            {
                var error = Assert.Throws<InvalidPluginExecutionException>(() => Run(function));
                Assert.DoesNotContain("SQL detail", error.Message);
            }

            Assert.Contains("SQL detail", _claim.TraceText);
            _claim.VerifyFailureLogged();
        }

        [Fact]
        public void FailedClear_DoesNotReplaceTheRequestForARetry()
        {
            _claim.Service
                .Setup(s => s.Execute(It.IsAny<UpdateRequest>()))
                .Throws(new InvalidOperationException("SQL detail"));

            using (var function = LocalFunction.Answering(503, ""))
            {
                var error = Assert.Throws<InvalidPluginExecutionException>(() => Run(function));

                Assert.Equal(OperationStatus.Retry, error.Status);
                Assert.StartsWith("The weather service is not responding", error.Message);
            }

            Assert.Contains("SQL detail", _claim.TraceText);
            _claim.Logger.Verify(l => l.LogError(It.IsAny<InvalidOperationException>(), It.IsAny<string>(), It.IsAny<object[]>()), Times.Once);
        }

        /// <summary>Runs the job of a save that empties the column, while the next save fills it again.</summary>
        private void AssertAsksForASecondRun(string column)
        {
            object value = _claim.Stored[column];
            _claim.Stored[column] = null;
            _claim.BeforeWrite = () => _claim.Stored[column] = value;

            var error = Assert.Throws<InvalidPluginExecutionException>(() => _claim.Run(new ClaimWeather(), "Update", column));

            Assert.Equal(OperationStatus.Retry, error.Status);
            Assert.StartsWith("The claim was saved while this job was running", error.Message);
            Assert.Empty(_claim.Updates);
            _claim.BeforeWrite = null;
        }

        private void Run(LocalFunction function, string savedColumn = IncidentDate)
        {
            _claim.CurrentValues["new_weatherapiurl"] = function.Url;
            _claim.Run(new ClaimWeather(), "Update", savedColumn);
        }

        /// <summary>Status 200 means that there is no weather for the day, any other status that the lookup fails.</summary>
        private void RunWithoutAResult(int status, string savedColumn = IncidentDate)
        {
            using (var function = LocalFunction.Answering(status, "{\"success\":false}"))
            {
                Exception error = Record.Exception(() => Run(function, savedColumn));

                Assert.Equal(status != 200, error is InvalidPluginExecutionException);
                Assert.Single(function.Requests);
            }
        }

        private void AssertWeatherCleared()
        {
            Entity update = Assert.Single(_claim.Updates);
            Assert.Equal(_claim.Stored.Id, update.Id);
            Assert.True(update.Contains(Weather) && update[Weather] == null);
            Assert.Single(update.Attributes);
        }
    }
}
