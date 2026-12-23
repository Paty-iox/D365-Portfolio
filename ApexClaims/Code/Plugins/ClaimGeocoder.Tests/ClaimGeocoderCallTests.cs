using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using Xunit;

namespace ApexClaims.Plugins.Tests
{
    public class ClaimGeocoderCallTests
    {
        private const string Location = "new_incidentlocation";
        private const string Latitude = "new_incidentlatitude";
        private const string Longitude = "new_incidentlongitude";
        private const string Match = "{\"success\":true,\"latitude\":-37.8136,\"longitude\":144.9631,\"formattedAddress\":\"Collins Street\",\"confidence\":\"High\"}";
        private const string NoMatch = "{\"success\":false,\"latitude\":null,\"longitude\":null,\"error\":\"No results found\"}";

        private readonly ClaimHarness _claim = new ClaimHarness();

        public ClaimGeocoderCallTests()
        {
            _claim.Stored[Location] = "1 Collins Street, Melbourne";
            _claim.Stored[Latitude] = -33.8688m;
            _claim.Stored[Longitude] = 151.2093m;
            _claim.CurrentValues["new_geocodeapikey"] = "test-key";

            // The location was just replaced, so the stored coordinates still belong to the old one
            _claim.Before = new Entity("new_claim", _claim.Stored.Id)
            {
                [Location] = "5 Pitt Street, Sydney",
                [Latitude] = -33.8688m,
                [Longitude] = 151.2093m
            };
        }

        [Fact]
        public void Match_WritesBothCoordinatesAsTheCallingUser()
        {
            using (var function = LocalFunction.Answering(200, Match))
            {
                Run(function);

                string request = Assert.Single(function.Requests);
                Assert.StartsWith("POST ", request);
                Assert.Contains("x-functions-key: test-key", request, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("Connection: close", request, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("{\"address\":\"1 Collins Street, Melbourne\"}", request);
            }

            Entity update = Assert.Single(_claim.Updates);
            Assert.Equal(_claim.Stored.Id, update.Id);
            Assert.Equal(-37.8136m, update[Latitude]);
            Assert.Equal(144.9631m, update[Longitude]);
            Assert.Equal(2, update.Attributes.Count);
            Assert.Equal(_claim.UserId, _claim.ServiceUserId);
        }

        [Fact]
        public void SameCoordinates_AreNotWrittenAgain()
        {
            _claim.Stored[Latitude] = -37.8136000000m;
            _claim.Stored[Longitude] = 144.9631000000m;

            using (var function = LocalFunction.Answering(200, Match))
                Run(function);

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(Latitude, -37.8136)]
        [InlineData(Longitude, 144.9631)]
        public void OneDifferentCoordinate_IsEnoughToWriteBoth(string column, double value)
        {
            _claim.Stored[column] = (decimal)value;

            using (var function = LocalFunction.Answering(200, Match))
                Run(function);

            Assert.Equal(2, Assert.Single(_claim.Updates).Attributes.Count);
        }

        [Fact]
        public void NoMatch_ClearsTheCoordinatesOfTheOldAddress()
        {
            using (var function = LocalFunction.Answering(200, NoMatch))
                Run(function);

            AssertCoordinatesCleared();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void ClearedLocation_ClearsTheCoordinatesWithoutACall(string location)
        {
            _claim.Stored[Location] = location;

            using (var function = LocalFunction.Answering(200, Match))
            {
                Run(function);
                Assert.Empty(function.Requests);
            }

            AssertCoordinatesCleared();
        }

        [Theory]
        [InlineData(200)]
        [InlineData(401)]
        [InlineData(503)]
        public void NewClaim_KeepsItsCoordinatesWhenThereIsNoMatch(int status)
        {
            using (var function = LocalFunction.Answering(status, NoMatch))
            {
                _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
                Record.Exception(() => _claim.Run(new ClaimGeocoder(), "Create", Location));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(Latitude)]
        [InlineData(Longitude)]
        public void CoordinatesSavedTogetherWithTheLocation_AreKeptWhenThereIsNoMatch(string column)
        {
            _claim.Stored[column] = 12.5m;

            using (var function = LocalFunction.Answering(200, NoMatch))
            {
                _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
                _claim.Run(new ClaimGeocoder(), "Update", Location, column);
            }

            Assert.Empty(_claim.Updates);
        }

        /// <summary>An import sends every column of the row, changed or not.</summary>
        [Fact]
        public void UnchangedCoordinatesInTheSave_AreClearedWithTheOldLocation()
        {
            using (var function = LocalFunction.Answering(200, NoMatch))
            {
                _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
                _claim.Run(new ClaimGeocoder(), "Update", Location, Latitude, Longitude);
            }

            AssertCoordinatesCleared();
        }

        [Theory]
        [InlineData(200)]
        [InlineData(401)]
        [InlineData(503)]
        public void SameLocationSavedAgain_KeepsItsCoordinates(int status)
        {
            _claim.Before[Location] = _claim.Stored[Location];

            RunWithoutAResult(status);

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(200, Latitude)]
        [InlineData(200, Longitude)]
        [InlineData(503, Latitude)]
        [InlineData(503, Longitude)]
        public void CoordinatesWrittenByAnotherJob_AreKept(int status, string column)
        {
            RunWithoutAResult(status, () => _claim.Stored[column] = 12.5m);

            Assert.Empty(_claim.Updates);
            Assert.Contains("not those of the previous location", _claim.TraceText);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("  ")]
        public void CoordinatesEnteredBeforeTheFirstLocation_AreKept(string oldLocation)
        {
            _claim.Before[Location] = oldLocation;

            RunWithoutAResult(200);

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
        [InlineData(200, Match)]
        [InlineData(200, NoMatch)]
        [InlineData(503, "")]
        public void LocationChangedDuringTheCall_IsLeftToTheNextJob(int status, string body)
        {
            using (var function = LocalFunction.Answering(status, body))
            {
                function.WhileCalled = () => _claim.Stored[Location] = "2 George Street, Sydney";
                Record.Exception(() => Run(function));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
            Assert.Contains("Location changed in the meantime", _claim.TraceText);
        }

        [Fact]
        public void NoMatch_WritesNothingWhenThereAreNoCoordinates()
        {
            foreach (Entity claim in new[] { _claim.Stored, _claim.Before })
            {
                claim.Attributes.Remove(Latitude);
                claim.Attributes.Remove(Longitude);
            }

            using (var function = LocalFunction.Answering(200, NoMatch))
                Run(function);

            Assert.Empty(_claim.Updates);
        }

        [Fact]
        public void LocationChangedAgainBeforeTheJobRan_UsesTheStoredLocation()
        {
            var target = new Entity("new_claim", _claim.Stored.Id) { [Location] = "99 Old Road" };

            using (var function = LocalFunction.Answering(200, Match))
            {
                _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
                _claim.Run(new ClaimGeocoder(), "Update", target);

                Assert.Contains("1 Collins Street, Melbourne", Assert.Single(function.Requests));
            }
        }

        [Theory]
        [InlineData(200, NoMatch)]
        [InlineData(503, "")]
        public void FirstJobAfterLocationChangedBack_ClearsNothing(int status, string body)
        {
            _claim.Before[Location] = _claim.Stored[Location];
            var target = new Entity("new_claim", _claim.Stored.Id) { [Location] = "99 Old Road" };

            using (var function = LocalFunction.Answering(status, body))
            {
                _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
                Record.Exception(() => _claim.Run(new ClaimGeocoder(), "Update", target));

                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData("Create")]
        [InlineData("Update")]
        public void SaveWithoutALocation_ReadsAndWritesNothing(string message)
        {
            _claim.Run(new ClaimGeocoder(), message, Latitude);

            _claim.Service.VerifyNoOtherCalls();
            Assert.Contains("not changed", _claim.TraceText);
        }

        [Theory]
        [InlineData(408)]
        [InlineData(429)]
        [InlineData(500)]
        [InlineData(503)]
        public void TemporaryFailure_AsksForARetryAfterOneAttempt(int status)
        {
            using (var function = LocalFunction.Answering(status, "{\"success\":false,\"error\":\"Geocoding service unavailable\"}"))
            {
                var error = Assert.Throws<InvalidPluginExecutionException>(() => Run(function));

                AssertAsksForARetry(error);
                Assert.Single(function.Requests);
            }

            Assert.Contains("Geocoding service unavailable", _claim.TraceText);
        }

        [Theory]
        [InlineData("")]
        [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 500\r\nConnection: close\r\n\r\n{\"succ")]
        public void DroppedConnection_AsksForARetry(string rawResponse)
        {
            using (var function = new LocalFunction(rawResponse))
                AssertAsksForARetry(Assert.Throws<InvalidPluginExecutionException>(() => Run(function)));
        }

        [Fact]
        public void NothingListening_AsksForARetry()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            _claim.CurrentValues["new_geocodeapiurl"] = $"http://127.0.0.1:{port}/";

            AssertAsksForARetry(Assert.Throws<InvalidPluginExecutionException>(
                () => _claim.Run(new ClaimGeocoder(), "Update", Location)));
        }

        [Theory]
        [InlineData(400)]
        [InlineData(401)]
        [InlineData(404)]
        public void RefusedRequest_FailsTheJobWithoutARetry(int status)
        {
            using (var function = LocalFunction.Answering(status, "{\"success\":false,\"error\":\"Address is required\"}"))
            {
                var error = Assert.Throws<InvalidPluginExecutionException>(() => Run(function));

                Assert.Equal(OperationStatus.Failed, error.Status);
                Assert.Equal("The geocoding service refused the request. Check that its Azure Function is running, and its URL and key in the environment variables.", error.Message);
            }

            AssertCoordinatesCleared();
            Assert.Contains(status.ToString(), _claim.TraceText);
            Assert.Contains("Address is required", _claim.TraceText);
            _claim.VerifyFailureLogged();
        }

        [Theory]
        [InlineData("<html>Sign in</html>")]
        [InlineData("")]
        [InlineData("null")]
        [InlineData("{}")]
        [InlineData("{\"success\":true}")]
        [InlineData("{\"success\":true,\"latitude\":-37.8136}")]
        public void UnexpectedAnswer_FailsTheJobAndClearsTheOldCoordinates(string body)
        {
            using (var function = LocalFunction.Answering(200, body))
                AssertPlainFailure(Assert.Throws<InvalidPluginExecutionException>(() => Run(function)));

            AssertCoordinatesCleared();
        }

        [Fact]
        public void EnvironmentVariables_FallBackToTheirDefaultValues()
        {
            _claim.CurrentValues.Clear();
            _claim.DefaultValues["new_geocodeapikey"] = "default-key";

            using (var function = LocalFunction.Answering(200, Match))
            {
                _claim.DefaultValues["new_geocodeapiurl"] = function.Url;
                _claim.Run(new ClaimGeocoder(), "Update", Location);

                Assert.Contains("x-functions-key: default-key", Assert.Single(function.Requests), StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public void EnvironmentVariables_CurrentValueWinsOverTheDefault()
        {
            _claim.DefaultValues["new_geocodeapikey"] = "default-key";

            using (var function = LocalFunction.Answering(200, Match))
            {
                _claim.DefaultValues["new_geocodeapiurl"] = "http://default.invalid/";
                Run(function);

                Assert.Contains("x-functions-key: test-key", Assert.Single(function.Requests), StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public void EnvironmentVariables_DeactivatedValueIsNotUsed()
        {
            _claim.DeactivatedValues["new_geocodeapiurl"] = "http://deactivated.invalid/";

            using (var function = LocalFunction.Answering(200, Match))
            {
                _claim.DefaultValues["new_geocodeapiurl"] = function.Url;
                _claim.Run(new ClaimGeocoder(), "Update", Location);

                Assert.Single(function.Requests);
            }
        }

        [Theory]
        [InlineData("not a url")]
        [InlineData("/api/geocode")]
        [InlineData("file:///api/geocode")]
        [InlineData("http://geocode.invalid/api/geocode?code=secret-code")]
        public void AddressWithoutHttps_FailsTheJobAndClearsTheOldCoordinates(string url)
        {
            _claim.CurrentValues["new_geocodeapiurl"] = url;

            var error = Assert.Throws<InvalidPluginExecutionException>(() => _claim.Run(new ClaimGeocoder(), "Update", Location));

            Assert.Equal(OperationStatus.Failed, error.Status);
            Assert.Equal("The URL of the geocoding service must start with https://. Correct it in the environment variables.", error.Message);
            Assert.DoesNotContain("secret-code", _claim.TraceText);
            AssertCoordinatesCleared();
        }

        [Theory]
        [InlineData(null, "test-key")]
        [InlineData("http://127.0.0.1:9/", null)]
        public void MissingConfiguration_LeavesTheClaimAlone(string url, string key)
        {
            _claim.CurrentValues["new_geocodeapiurl"] = url;
            _claim.CurrentValues["new_geocodeapikey"] = key;

            _claim.Run(new ClaimGeocoder(), "Update", Location);

            Assert.Empty(_claim.Updates);
            Assert.Contains("must be configured", _claim.TraceText);
        }

        [Fact]
        public void FailedRead_FailsTheJobWithAPlainMessage()
        {
            _claim.Service
                .Setup(s => s.Retrieve("new_claim", _claim.Stored.Id, It.IsAny<ColumnSet>()))
                .Throws(new InvalidOperationException("SQL detail"));

            AssertPlainFailure(Assert.Throws<InvalidPluginExecutionException>(
                () => _claim.Run(new ClaimGeocoder(), "Update", Location)));
            Assert.Contains("SQL detail", _claim.TraceText);
        }

        [Fact]
        public void FailedSettingsQuery_IsNotReportedAsMissingConfiguration()
        {
            _claim.Service
                .Setup(s => s.RetrieveMultiple(It.IsAny<QueryBase>()))
                .Throws(new InvalidOperationException("SQL detail"));

            AssertPlainFailure(Assert.Throws<InvalidPluginExecutionException>(
                () => _claim.Run(new ClaimGeocoder(), "Update", Location)));
            Assert.DoesNotContain("must be configured", _claim.TraceText);
            AssertCoordinatesCleared();
        }

        [Fact]
        public void FailedUpdate_FailsTheJobWithAPlainMessage()
        {
            _claim.Service
                .Setup(s => s.Update(It.IsAny<Entity>()))
                .Throws(new InvalidOperationException("SQL detail"));

            using (var function = LocalFunction.Answering(200, Match))
                AssertPlainFailure(Assert.Throws<InvalidPluginExecutionException>(() => Run(function)));

            Assert.Contains("SQL detail", _claim.TraceText);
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
                Assert.StartsWith("The geocoding service is not responding", error.Message);
            }

            Assert.Contains("SQL detail", _claim.TraceText);
            _claim.Logger.Verify(l => l.LogError(It.IsAny<InvalidOperationException>(), It.IsAny<string>(), It.IsAny<object[]>()), Times.Once);
        }

        private void Run(LocalFunction function)
        {
            _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
            _claim.Run(new ClaimGeocoder(), "Update", Location);
        }

        /// <summary>Status 200 means that the address has no match, any other status that the lookup fails.</summary>
        private void RunWithoutAResult(int status, Action whileCalled = null)
        {
            using (var function = LocalFunction.Answering(status, NoMatch))
            {
                function.WhileCalled = whileCalled;
                Exception error = Record.Exception(() => Run(function));

                Assert.Equal(status != 200, error is InvalidPluginExecutionException);
                Assert.Single(function.Requests);
            }
        }

        private void AssertAsksForARetry(InvalidPluginExecutionException error)
        {
            Assert.Equal(OperationStatus.Retry, error.Status);
            Assert.StartsWith("The geocoding service is not responding or reported an error.", error.Message);
            AssertCoordinatesCleared();
            _claim.VerifyFailureLogged();
        }

        private void AssertCoordinatesCleared()
        {
            Entity update = Assert.Single(_claim.Updates);
            Assert.Equal(_claim.Stored.Id, update.Id);
            Assert.True(update.Contains(Latitude) && update[Latitude] == null);
            Assert.True(update.Contains(Longitude) && update[Longitude] == null);
        }

        private void AssertPlainFailure(InvalidPluginExecutionException error)
        {
            Assert.Equal(OperationStatus.Failed, error.Status);
            Assert.StartsWith("The claim's coordinates could not be updated.", error.Message);
            Assert.DoesNotContain("SQL detail", error.Message);
            _claim.VerifyFailureLogged();
        }
    }
}
