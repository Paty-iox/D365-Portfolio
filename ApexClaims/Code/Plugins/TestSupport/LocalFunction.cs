using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ApexClaims.Plugins.Tests
{
    /// <summary>A small HTTP server on localhost that stands in for an Azure Function.</summary>
    internal sealed class LocalFunction : IDisposable
    {
        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly byte[] _response;

        /// <param name="rawResponse">Sent as it is before the connection closes. Empty drops the connection without an answer.</param>
        public LocalFunction(string rawResponse)
        {
            _response = Encoding.UTF8.GetBytes(rawResponse);
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/api/test";
            Task.Run(Serve);
        }

        public string Url { get; }

        public List<string> Requests { get; } = new List<string>();

        /// <summary>Runs after a request came in and before it is answered.</summary>
        public Action WhileCalled { get; set; }

        /// <summary>How long to wait after each byte of the answer.</summary>
        public TimeSpan PausePerByte { get; set; }

        public static LocalFunction Answering(int status, string body)
        {
            return new LocalFunction(
                $"HTTP/1.1 {status} Test\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
        }

        public void Dispose() => _listener.Stop();

        private void Serve()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException)
                {
                    return;
                }

                using (client)
                using (var stream = client.GetStream())
                {
                    Requests.Add(ReadRequest(stream));
                    WhileCalled?.Invoke();
                    WriteResponse(stream);
                }
            }
        }

        private void WriteResponse(Stream stream)
        {
            if (PausePerByte == TimeSpan.Zero)
            {
                stream.Write(_response, 0, _response.Length);
                return;
            }

            try
            {
                foreach (byte next in _response)
                {
                    stream.WriteByte(next);
                    Thread.Sleep(PausePerByte);
                }
            }
            catch (IOException)
            {
                // The caller hung up
            }
        }

        private static string ReadRequest(Stream stream)
        {
            var received = new StringBuilder();
            while (!received.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                int next = stream.ReadByte();
                if (next < 0)
                    return received.ToString();
                received.Append((char)next);
            }

            string headers = received.ToString();
            if (Regex.IsMatch(headers, "^Expect: 100-continue", RegexOptions.IgnoreCase | RegexOptions.Multiline))
            {
                byte[] proceed = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                stream.Write(proceed, 0, proceed.Length);
            }

            var length = Regex.Match(headers, @"^Content-Length: (\d+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            var body = new byte[length.Success ? int.Parse(length.Groups[1].Value) : 0];
            int read = 0;
            while (read < body.Length)
            {
                int count = stream.Read(body, read, body.Length - read);
                if (count == 0)
                    break;
                read += count;
            }

            return headers + Encoding.UTF8.GetString(body, 0, read);
        }
    }
}
