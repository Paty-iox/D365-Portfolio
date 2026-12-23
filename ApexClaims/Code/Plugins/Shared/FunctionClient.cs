using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;

namespace ApexClaims.Plugins
{
    /// <summary>
    /// Posts JSON to an Azure Function. Makes one attempt: a temporary failure is thrown with
    /// OperationStatus.Retry, so the asynchronous service runs the step again.
    /// </summary>
    internal sealed class FunctionClient
    {
        private const int TimeoutSeconds = 15;
        private const int MaxTracedCharacters = 500;
        private const int IsvAborted = unchecked((int)0x80040265);

        private readonly string _serviceName;
        private readonly ITracingService _trace;
        private readonly ILogger _logger;

        public FunctionClient(string serviceName, ITracingService trace, ILogger logger)
        {
            _serviceName = serviceName;
            _trace = trace;
            _logger = logger;
        }

        public TResponse Post<TRequest, TResponse>(string url, string key, TRequest body)
            where TResponse : class
        {
            using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(TimeoutSeconds) })
            using (var request = new HttpRequestMessage(HttpMethod.Post, ReadAddress(url)))
            {
                request.Headers.ConnectionClose = true;
                request.Headers.Add("x-functions-key", key);
                request.Content = new ByteArrayContent(ToJson(body));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

                _trace.Trace("Calling the {0}", _serviceName);
                return Send<TResponse>(client, request);
            }
        }

        private TResponse Send<TResponse>(HttpClient client, HttpRequestMessage request)
            where TResponse : class
        {
            try
            {
                using (var response = client.SendAsync(request).GetAwaiter().GetResult())
                {
                    int status = (int)response.StatusCode;
                    byte[] content = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    _trace.Trace("Response: {0}, {1} bytes", status, content.Length);

                    if (!response.IsSuccessStatusCode)
                    {
                        string text = Encoding.UTF8.GetString(content);
                        throw Failure(
                            status == 408 || status == 429 || status >= 500,
                            $"Status {status}. {text.Substring(0, Math.Min(text.Length, MaxTracedCharacters))}");
                    }

                    return FromJson<TResponse>(content)
                        ?? throw new SerializationException($"The {_serviceName} returned an empty response.");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException)
            {
                // No complete answer in time
                throw Failure(true, ex.ToString(), ex);
            }
        }

        private Uri ReadAddress(string url)
        {
            // http is only accepted for a function on the same machine, as in the tests
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri address) &&
                (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)))
            {
                return address;
            }

            throw new InvalidPluginExecutionException(
                $"The URL of the {_serviceName} must start with https://. Correct it in the environment variables.");
        }

        private InvalidPluginExecutionException Failure(bool temporary, string detail, Exception cause = null)
        {
            var failure = temporary
                ? new InvalidPluginExecutionException(
                    OperationStatus.Retry,
                    IsvAborted,
                    $"The {_serviceName} is not responding or reported an error. Check that its Azure Function is running, its log and settings, and its URL in the environment variables.")
                : new InvalidPluginExecutionException(
                    $"The {_serviceName} refused the request. Check that its Azure Function is running, and its URL and key in the environment variables.");

            _trace.Trace("Call to the {0} failed: {1}", _serviceName, detail);
            _logger?.LogError(cause ?? failure, "Call to the {0} failed: {1}", _serviceName, detail);
            return failure;
        }

        private static byte[] ToJson<T>(T value)
        {
            using (var stream = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(stream, value);
                return stream.ToArray();
            }
        }

        private static T FromJson<T>(byte[] json) where T : class
        {
            using (var stream = new MemoryStream(json))
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream);
        }
    }
}
