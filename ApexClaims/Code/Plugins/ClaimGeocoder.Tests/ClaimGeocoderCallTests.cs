using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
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
            foreach (Entity claim in new[] { _claim.Stored, _claim.Before })
            {
                claim[Latitude] = -37.8136000000m;
                claim[Longitude] = 144.9631000000m;
            }

            using (var function = LocalFunction.Answering(200, Match))
                Run(function);

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(Latitude, -37.8136)]
        [InlineData(Longitude, 144.9631)]
        public void OneDifferentCoordinate_IsEnoughToWriteBoth(string column, double value)
        {
            _claim.Stored[column] = _claim.Before[column] = (decimal)value;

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

        [Fact]
        public void ClearedLocation_KeepsCoordinatesThatCameWithTheSave()
        {
            _claim.Stored[Location] = null;
            TypeCoordinates();

            _claim.Run(new ClaimGeocoder(), "Update", Location, Latitude, Longitude);

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("  ")]
        public void EmptyLocationSavedAgain_KeepsTheCoordinates(string location)
        {
            _claim.Stored[Location] = null;
            _claim.Before[Location] = location;

            _claim.Run(new ClaimGeocoder(), "Update", Location);

            Assert.Empty(_claim.Updates);
        }

        [Fact]
        public void NewClaimWithAnEmptyLocation_KeepsItsCoordinates()
        {
            _claim.Stored[Location] = null;

            _claim.Run(new ClaimGeocoder(), "Create", Location, Latitude, Longitude);

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(200, Match)]
        [InlineData(200, NoMatch)]
        [InlineData(401, "")]
        [InlineData(503, "")]
        public void NewClaim_KeepsTheCoordinatesItCameWith(int status, string body)
        {
            using (var function = LocalFunction.Answering(status, body))
            {
                _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
                Record.Exception(() => _claim.Run(new ClaimGeocoder(), "Create", Location, Latitude, Longitude));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
        }

        [Fact]
        public void NewClaimWithoutCoordinates_GetsThoseOfItsLocation()
        {
            _claim.Stored.Attributes.Remove(Latitude);
            _claim.Stored.Attributes.Remove(Longitude);

            using (var function = LocalFunction.Answering(200, Match))
            {
                _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
                _claim.Run(new ClaimGeocoder(), "Create", Location);
            }

            AssertMatchWritten();
        }

        [Theory]
        [InlineData(Latitude, Longitude)]
        [InlineData(Longitude, Latitude)]
        public void NewClaimWithOneCoordinate_GetsBothOnlyFromAMatch(string column, string missingColumn)
        {
            _claim.Stored.Attributes.Remove(missingColumn);

            using (var function = LocalFunction.Answering(200, NoMatch))
            {
                _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
                _claim.Run(new ClaimGeocoder(), "Create", Location, column);
            }
            Assert.Empty(_claim.Updates);

            using (var function = LocalFunction.Answering(200, Match))
            {
                _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
                _claim.Run(new ClaimGeocoder(), "Create", Location, column);
            }
            AssertMatchWritten();
        }

        [Theory]
        [InlineData(200, Match)]
        [InlineData(200, NoMatch)]
        [InlineData(503, "")]
        public void CoordinatesSavedTogetherWithTheLocation_AreKept(int status, string body)
        {
            TypeCoordinates();

            using (var function = LocalFunction.Answering(status, body))
            {
                _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
                Record.Exception(() => _claim.Run(new ClaimGeocoder(), "Update", Location, Latitude, Longitude));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
            Assert.Contains("came with the save or later", _claim.TraceText);
        }

        /// <summary>The other value can belong to the new one or to the old location, but a match is right in any case.</summary>
        [Theory]
        [InlineData(Latitude, 0)]
        [InlineData(Latitude, 1)]
        [InlineData(Latitude, 2)]
        [InlineData(Longitude, 0)]
        [InlineData(Longitude, 1)]
        [InlineData(Longitude, 2)]
        public void OneNewCoordinate_IsReplacedByAMatch(string column, int sentCoordinates)
        {
            using (var function = LocalFunction.Answering(200, Match))
                RunWithOneNewCoordinate(function, column, sentCoordinates);

            AssertMatchWritten();
        }

        [Theory]
        [InlineData(Latitude, 0, 200)]
        [InlineData(Latitude, 1, 200)]
        [InlineData(Latitude, 2, 200)]
        [InlineData(Longitude, 0, 200)]
        [InlineData(Longitude, 1, 200)]
        [InlineData(Longitude, 2, 200)]
        [InlineData(Latitude, 1, 503)]
        [InlineData(Longitude, 1, 503)]
        public void OneNewCoordinate_KeepsBothWithoutAMatch(string column, int sentCoordinates, int status)
        {
            using (var function = LocalFunction.Answering(status, NoMatch))
                Record.Exception(() => RunWithOneNewCoordinate(function, column, sentCoordinates));

            Assert.Empty(_claim.Updates);
            Assert.Contains("came with the save or later", _claim.TraceText);
        }

        [Theory]
        [InlineData(Latitude)]
        [InlineData(Longitude)]
        public void ClearedLocation_KeepsBothWhenOneCoordinateIsNew(string column)
        {
            _claim.Stored[Location] = null;
            _claim.Stored[column] = 12.5m;

            _claim.Run(new ClaimGeocoder(), "Update", Location, Latitude, Longitude);

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(Latitude, Longitude)]
        [InlineData(Longitude, Latitude)]
        public void SaveThatEmptiesOneCoordinate_GetsBothFromAMatch(string column, string emptiedColumn)
        {
            _claim.Stored[column] = 12.5m;
            _claim.Stored[emptiedColumn] = null;

            using (var function = LocalFunction.Answering(200, Match))
            {
                _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
                _claim.Run(new ClaimGeocoder(), "Update", Location, Latitude, Longitude);
            }

            AssertMatchWritten();
        }

        [Theory]
        [InlineData(Latitude, Longitude)]
        [InlineData(Longitude, Latitude)]
        public void SaveThatEmptiesOneCoordinate_LosesTheOldOtherOneWithoutAMatch(string column, string emptiedColumn)
        {
            _claim.Stored[emptiedColumn] = null;

            using (var function = LocalFunction.Answering(200, NoMatch))
            {
                _claim.CurrentValues["new_geocodeapiurl"] = function.Url;
                _claim.Run(new ClaimGeocoder(), "Update", Location, emptiedColumn);
            }

            KeyValuePair<string, object> change = Assert.Single(Assert.Single(_claim.Updates).Attributes);
            Assert.Equal(column, change.Key);
            Assert.Null(change.Value);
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
        [InlineData(200, Match)]
        [InlineData(200, NoMatch)]
        [InlineData(503, "")]
        public void CoordinatesWrittenDuringTheCall_AreKept(int status, string body)
        {
            using (var function = LocalFunction.Answering(status, body))
            {
                function.WhileCalled = TypeCoordinates;
                Record.Exception(() => Run(function));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
            Assert.Contains("came with the save or later", _claim.TraceText);
        }

        /// <summary>A failed lookup clears the old coordinates, and Dataverse may run the job again much later.</summary>
        [Fact]
        public void CoordinatesTypedBeforeTheRetry_AreKept()
        {
            RunWithoutAResult(503);
            AssertCoordinatesCleared();
            _claim.Updates.Clear();
            TypeCoordinates();

            using (var function = LocalFunction.Answering(200, Match))
                Run(function);

            Assert.Empty(_claim.Updates);
        }

        [Fact]
        public void Retry_FillsTheCoordinatesTheFailedLookupCleared()
        {
            RunWithoutAResult(503);
            AssertCoordinatesCleared();
            _claim.Updates.Clear();

            using (var function = LocalFunction.Answering(200, Match))
                Run(function);

            AssertMatchWritten();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("  ")]
        public void CoordinatesEnteredBeforeTheFirstLocation_AreKeptUntilThereIsAMatch(string oldLocation)
        {
            _claim.Before[Location] = oldLocation;

            RunWithoutAResult(200);
            Assert.Empty(_claim.Updates);

            using (var function = LocalFunction.Answering(200, Match))
                Run(function);

            AssertMatchWritten();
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
        public void StepWithoutAPreImage_StillWritesAMatch()
        {
            _claim.Before = null;

            using (var function = LocalFunction.Answering(200, Match))
                Run(function);

            AssertMatchWritten();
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
            Assert.Contains("leaving the claim to the next job", _claim.TraceText);
        }

        /// <summary>The job of that save may run after the location was entered again, and would then take the old coordinates for right.</summary>
        [Theory]
        [InlineData(200, Match, null)]
        [InlineData(200, Match, "  ")]
        [InlineData(200, NoMatch, null)]
        [InlineData(200, NoMatch, "  ")]
        [InlineData(503, "", null)]
        public void LocationEmptiedDuringTheCall_LosesTheOldCoordinates(int status, string body, string emptyLocation)
        {
            using (var function = LocalFunction.Answering(status, body))
            {
                function.WhileCalled = () => _claim.Stored[Location] = emptyLocation;
                Record.Exception(() => Run(function));
                Assert.Single(function.Requests);
            }

            AssertCoordinatesCleared();
        }

        [Theory]
        [InlineData(200, Match)]
        [InlineData(200, NoMatch)]
        [InlineData(503, "")]
        public void LocationReplacedByCoordinatesDuringTheCall_KeepsThem(int status, string body)
        {
            using (var function = LocalFunction.Answering(status, body))
            {
                function.WhileCalled = () =>
                {
                    _claim.Stored[Location] = null;
                    TypeCoordinates();
                };
                Record.Exception(() => Run(function));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
        }

        /// <summary>The job of the second save has an empty location in its pre-image, so it cannot tell that the coordinates are old.</summary>
        [Fact]
        public void LocationEnteredRightAfterItWasCleared_IsLookedUpInASecondRun()
        {
            AssertAsksForASecondRun();

            using (var function = LocalFunction.Answering(200, Match))
                Run(function);

            AssertMatchWritten();
        }

        [Fact]
        public void LocationWithoutAMatchEnteredRightAfterItWasCleared_LosesTheOldCoordinates()
        {
            AssertAsksForASecondRun();

            RunWithoutAResult(200);

            AssertCoordinatesCleared();
        }

        /// <summary>The other job has looked them up as well, and nobody would fill them again.</summary>
        [Fact]
        public void SamePlaceEnteredRightAfterTheLocationWasCleared_KeepsItsCoordinates()
        {
            AssertAsksForASecondRun();

            using (var function = LocalFunction.Answering(200, "{\"success\":true,\"latitude\":-33.8688,\"longitude\":151.2093}"))
                Run(function);

            Assert.Empty(_claim.Updates);
        }

        [Fact]
        public void OldLocationEnteredAgainRightAfterItWasCleared_KeepsItsCoordinates()
        {
            _claim.Stored[Location] = null;
            _claim.BeforeWrite = () => _claim.Stored[Location] = _claim.Before[Location];

            _claim.Run(new ClaimGeocoder(), "Update", Location);

            Assert.Empty(_claim.Updates);
            Assert.Contains("may be right for this location", _claim.TraceText);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void LocationAndCoordinatesChangedRightAfterTheLocationWasCleared_NeedNoSecondRun(bool areTyped)
        {
            _claim.Stored[Location] = null;
            _claim.BeforeWrite = () =>
            {
                _claim.Stored[Location] = "2 George Street, Sydney";
                if (areTyped)
                    TypeCoordinates();
                else
                    _claim.Stored[Latitude] = _claim.Stored[Longitude] = null;
            };

            _claim.Run(new ClaimGeocoder(), "Update", Location);

            Assert.Empty(_claim.Updates);
        }

        [Theory]
        [InlineData(200, Match)]
        [InlineData(200, NoMatch)]
        [InlineData(503, "")]
        public void CoordinatesTypedRightBeforeTheWrite_AreKept(int status, string body)
        {
            _claim.BeforeWrite = TypeCoordinates;

            using (var function = LocalFunction.Answering(status, body))
            {
                Record.Exception(() => Run(function));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
            Assert.Contains("came with the save or later", _claim.TraceText);
        }

        [Theory]
        [InlineData(200, Match)]
        [InlineData(200, NoMatch)]
        [InlineData(503, "")]
        public void LocationChangedRightBeforeTheWrite_IsLeftToTheNextJob(int status, string body)
        {
            _claim.BeforeWrite = () => _claim.Stored[Location] = "2 George Street, Sydney";

            using (var function = LocalFunction.Answering(status, body))
            {
                Record.Exception(() => Run(function));
                Assert.Single(function.Requests);
            }

            Assert.Empty(_claim.Updates);
            Assert.Contains("leaving the claim to the next job", _claim.TraceText);
        }

        [Fact]
        public void OtherColumnSavedRightBeforeTheWrite_DoesNotStopTheUpdate()
        {
            _claim.BeforeWrite = () => _claim.Stored["new_description"] = "Hit from behind";

            using (var function = LocalFunction.Answering(200, Match))
            {
                Run(function);
                Assert.Single(function.Requests);
            }

            AssertMatchWritten();
        }

        [Theory]
        [InlineData(200, Match)]
        [InlineData(200, NoMatch)]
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

        /// <summary>The second code is the one for a table on which row versions are switched off.</summary>
        [Theory]
        [InlineData(-2147220970)]
        [InlineData(-2147088243)]
        public void FailedUpdate_FailsTheJobWithAPlainMessageAfterOneAttempt(int errorCode)
        {
            _claim.Service
                .Setup(s => s.Execute(It.IsAny<UpdateRequest>()))
                .Throws(ClaimHarness.Fault(errorCode));

            using (var function = LocalFunction.Answering(200, Match))
                AssertPlainFailure(Assert.Throws<InvalidPluginExecutionException>(() => Run(function)));

            Assert.Contains("SQL detail", _claim.TraceText);
            _claim.Service.Verify(s => s.Execute(It.IsAny<UpdateRequest>()), Times.Once);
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

        /// <param name="sentCoordinates">With 0, the new coordinate was saved after the location. With 2, the save also sent the old one again.</param>
        private void RunWithOneNewCoordinate(LocalFunction function, string column, int sentCoordinates)
        {
            _claim.Stored[column] = 12.5m;
            _claim.CurrentValues["new_geocodeapiurl"] = function.Url;

            string otherColumn = column == Latitude ? Longitude : Latitude;
            string[] sentColumns = new[] { Location, column, otherColumn }.Take(1 + sentCoordinates).ToArray();
            _claim.Run(new ClaimGeocoder(), "Update", sentColumns);
        }

        /// <summary>Runs the job of a save that empties the location, while the next save enters another one.</summary>
        private void AssertAsksForASecondRun()
        {
            _claim.Stored[Location] = null;
            _claim.BeforeWrite = () => _claim.Stored[Location] = "2 George Street, Sydney";

            var error = Assert.Throws<InvalidPluginExecutionException>(() => _claim.Run(new ClaimGeocoder(), "Update", Location));

            Assert.Equal(OperationStatus.Retry, error.Status);
            Assert.StartsWith("The claim was saved while this job was running", error.Message);
            Assert.Empty(_claim.Updates);
            _claim.BeforeWrite = null;
        }

        private void TypeCoordinates()
        {
            _claim.Stored[Latitude] = -37.8150m;
            _claim.Stored[Longitude] = 144.9700m;
        }

        /// <summary>Status 200 means that the address has no match, any other status that the lookup fails.</summary>
        private void RunWithoutAResult(int status)
        {
            using (var function = LocalFunction.Answering(status, NoMatch))
            {
                Exception error = Record.Exception(() => Run(function));

                Assert.Equal(status != 200, error is InvalidPluginExecutionException);
                Assert.Single(function.Requests);
            }
        }

        private void AssertMatchWritten()
        {
            Entity update = Assert.Single(_claim.Updates);
            Assert.Equal(-37.8136m, update[Latitude]);
            Assert.Equal(144.9631m, update[Longitude]);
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
