using System;
using System.Globalization;
using System.Threading;
using Microsoft.Xrm.Sdk;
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

        [Theory]
        [InlineData(200)]
        [InlineData(401)]
        [InlineData(503)]
        public void NewClaim_KeepsItsWeatherWhenNoneIsFound(int status)
        {
            using (var function = LocalFunction.Answering(status, "{\"success\":false}"))
            {
                _claim.CurrentValues["new_weatherapiurl"] = function.Url;
                Record.Exception(() => _claim.Run(new ClaimWeather(), "Create", Latitude, Longitude, IncidentDate));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
        }

        [Fact]
        public void WeatherSavedTogetherWithTheDate_IsKeptWhenNoneIsFound()
        {
            _claim.Stored[Weather] = "Hail, seen by the customer";

            using (var function = LocalFunction.Answering(200, "{\"success\":false}"))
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
        [InlineData(200)]
        [InlineData(503)]
        public void WeatherEnteredSinceTheSave_IsKept(int status)
        {
            RunWithoutAResult(status, () => _claim.Stored[Weather] = "Hail, seen by the customer");

            Assert.Empty(_claim.Updates);
            Assert.Contains("not that of the previous place and date", _claim.TraceText);
        }

        /// <summary>The geocoder adds the first coordinates to a new claim in an update of its own.</summary>
        [Theory]
        [InlineData(200, Latitude)]
        [InlineData(200, Longitude)]
        [InlineData(200, IncidentDate)]
        [InlineData(503, Latitude)]
        public void FirstCompletePlaceAndDate_KeepTheWeatherTheClaimCameWith(int status, string missingColumn)
        {
            _claim.Before.Attributes.Remove(missingColumn);

            RunWithoutAResult(status);

            Assert.Empty(_claim.Updates);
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

        [Theory]
        [InlineData(Latitude)]
        [InlineData(Longitude)]
        [InlineData(IncidentDate)]
        public void ClaimChangedDuringTheCall_IsLeftToTheNextJob(string column)
        {
            using (var function = LocalFunction.Answering(200, "{\"success\":true,\"conditions\":\"" + Rain + "\"}"))
            {
                function.WhileCalled = () => _claim.Stored[column] = null;
                Run(function);
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
            Assert.Contains("changed in the meantime", _claim.TraceText);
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
                .Setup(s => s.Update(It.IsAny<Entity>()))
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
                .Setup(s => s.Update(It.IsAny<Entity>()))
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

        private void Run(LocalFunction function, string savedColumn = IncidentDate)
        {
            _claim.CurrentValues["new_weatherapiurl"] = function.Url;
            _claim.Run(new ClaimWeather(), "Update", savedColumn);
        }

        /// <summary>Status 200 means that there is no weather for the day, any other status that the lookup fails.</summary>
        private void RunWithoutAResult(int status, Action whileCalled = null, string savedColumn = IncidentDate)
        {
            using (var function = LocalFunction.Answering(status, "{\"success\":false}"))
            {
                function.WhileCalled = whileCalled;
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
