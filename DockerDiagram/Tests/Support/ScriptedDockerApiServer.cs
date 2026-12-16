using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

internal sealed class ScriptedDockerApiServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentQueue<(string Request, Response Response)> _script;
    private readonly Func<Request, Response>? _respond;
    private readonly ConcurrentQueue<Request> _requests = new();
    private readonly Task _acceptLoop;
    private string? _scriptError;

    public ScriptedDockerApiServer(string[] expectedRequests, params Response[] responses)
        : this(Correlate(expectedRequests, responses), null)
    {
    }

    public ScriptedDockerApiServer(Func<Request, Response> respond)
        : this([], respond)
    {
    }

    private ScriptedDockerApiServer(IEnumerable<(string, Response)> script, Func<Request, Response>? respond)
    {
        _script = new(script);
        _respond = respond;
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        DockerEndpoint = new Uri($"tcp://127.0.0.1:{port}");
        _acceptLoop = AcceptLoopAsync();
    }

    public Uri DockerEndpoint { get; }
    public IReadOnlyList<Request> Requests => _requests.ToArray();

    private static IEnumerable<(string, Response)> Correlate(string[] expectedRequests, Response[] responses)
    {
        if (expectedRequests.Length != responses.Length)
            throw new ArgumentException("Every response must have one expected request.", nameof(expectedRequests));
        return expectedRequests.Zip(responses);
    }

    public DockerApiService CreateService(RuntimeKind runtimeKind) =>
        new(new ConnectionProfile
        {
            Type = EndpointType.DockerContext,
            RuntimeKind = runtimeKind,
            DockerEndpoint = DockerEndpoint.ToString()
        });

    public static Response Json(string body, int statusCode = 200) =>
        new(statusCode, body, "application/json");

    public static Response Empty(int statusCode = 200) =>
        new(statusCode, string.Empty, "application/json");

    public static Response Bytes(
        byte[] body,
        string contentType = "application/octet-stream",
        int statusCode = 200) =>
        new(statusCode, body, contentType);

    public static Response Archive(byte[] body)
    {
        string pathStat = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "{\"name\":\"archive\",\"size\":0,\"mode\":493,\"mtime\":\"2026-09-20T00:00:00Z\",\"linkTarget\":\"\"}"));
        return new Response(
            200,
            body,
            "application/x-tar",
            new Dictionary<string, string>
            {
                ["X-Docker-Container-Path-Stat"] = pathStat
            });
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _listener.Stop();
            _shutdown.Dispose();
        }

        if (_scriptError != null)
            throw new InvalidOperationException(_scriptError);
        if (_script.TryPeek(out var remaining))
            throw new InvalidOperationException($"Expected Docker request was never received: {remaining.Request}");
    }

    private async Task AcceptLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException) when (_shutdown.IsCancellationRequested)
            {
                break;
            }

            using (client)
            {
                await HandleClientAsync(client, _shutdown.Token).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        NetworkStream stream = client.GetStream();
        byte[] received = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);
        int headerEnd = FindHeaderEnd(received);
        if (headerEnd < 0) return;

        string headerText = Encoding.ASCII.GetString(received, 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
        string[] requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2) return;

        var headers = lines
            .Skip(1)
            .Select(line => line.Split(':', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0].Trim(), parts => parts[1].Trim(), StringComparer.OrdinalIgnoreCase);
        var payload = received.AsSpan(headerEnd + 4);
        string body = headers.TryGetValue("Transfer-Encoding", out var encoding) &&
            encoding.Contains("chunked", StringComparison.OrdinalIgnoreCase)
            ? DecodeChunks(payload)
            : Encoding.UTF8.GetString(payload);
        var request = new Request(requestLine[0], requestLine[1], body, headers);
        _requests.Enqueue(request);

        Response response;
        if (_respond != null)
        {
            response = _respond(request);
        }
        else if (_script.TryDequeue(out var scripted) && MatchesRequest(scripted.Request, request))
        {
            response = scripted.Response;
        }
        else
        {
            _scriptError ??= $"Expected Docker request '{scripted.Request ?? "<none>"}', received '{request.Method} {request.Target}'.";
            response = Json("{\"message\":\"unexpected request\"}", 500);
        }
        await WriteResponseAsync(stream, response, cancellationToken).ConfigureAwait(false);
    }

    private static bool MatchesRequest(string expected, Request actual)
    {
        string target = actual.Target;
        int queryStart = target.IndexOf('?');
        if (expected.EndsWith("?*", StringComparison.Ordinal))
        {
            // Generated names and timestamps are verified separately by their calling test.
            return queryStart >= 0 && string.Equals(expected[..^2], $"{actual.Method} {target[..queryStart]}",
                StringComparison.Ordinal);
        }
        return string.Equals(expected, $"{actual.Method} {target}", StringComparison.Ordinal);
    }

    private static async Task<byte[]> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int headerEnd = -1;
        int contentLength = 0;
        bool chunked = false;

        while (true)
        {
            int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            buffer.Write(chunk, 0, read);
            byte[] bytes = buffer.GetBuffer();

            if (headerEnd < 0)
            {
                headerEnd = FindHeaderEnd(bytes.AsSpan(0, (int)buffer.Length));
                if (headerEnd >= 0)
                {
                    string headers = Encoding.ASCII.GetString(bytes, 0, headerEnd);
                    Match match = Regex.Match(headers, @"(?im)^Content-Length:\s*(\d+)\s*$");
                    if (match.Success)
                    {
                        contentLength = int.Parse(
                            match.Groups[1].Value,
                            System.Globalization.CultureInfo.InvariantCulture);
                    }
                    chunked = Regex.IsMatch(
                        headers,
                        @"(?im)^Transfer-Encoding:\s*.*\bchunked\b.*$");
                }
            }

            if (headerEnd >= 0)
            {
                if (!chunked && buffer.Length >= headerEnd + 4 + contentLength)
                    break;
                if (chunked && HasChunkedTerminator(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), headerEnd + 4))
                    break;
            }
        }

        return buffer.ToArray();
    }

    private static bool HasChunkedTerminator(ReadOnlySpan<byte> bytes, int bodyOffset)
    {
        ReadOnlySpan<byte> terminator = "0\r\n\r\n"u8;
        return bytes.Length >= bodyOffset + terminator.Length && bytes.EndsWith(terminator);
    }

    private static string DecodeChunks(ReadOnlySpan<byte> bytes)
    {
        using var body = new MemoryStream();
        while (!bytes.IsEmpty)
        {
            int divider = bytes.IndexOf("\r\n"u8);
            if (divider < 0) throw new InvalidDataException("Missing HTTP chunk header.");
            int size = int.Parse(Encoding.ASCII.GetString(bytes[..divider]),
                System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
            if (size == 0) break;
            bytes = bytes[(divider + 2)..];
            body.Write(bytes[..size]);
            bytes = bytes[(size + 2)..];
        }
        return Encoding.UTF8.GetString(body.ToArray());
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> bytes)
    {
        for (int index = 0; index <= bytes.Length - 4; index++)
        {
            if (bytes[index] == '\r' && bytes[index + 1] == '\n' &&
                bytes[index + 2] == '\r' && bytes[index + 3] == '\n')
            {
                return index;
            }
        }

        return -1;
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        Response response,
        CancellationToken cancellationToken)
    {
        byte[] body = response.Body;
        string reason = response.StatusCode is >= 200 and < 300 ? "OK" : "Error";
        string customHeaders = response.Headers == null
            ? string.Empty
            : string.Concat(response.Headers.Select(header => $"{header.Key}: {header.Value}\r\n"));
        byte[] headers = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {response.StatusCode} {reason}\r\n" +
            $"Content-Type: {response.ContentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            customHeaders +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(headers, cancellationToken).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }

    internal sealed record Response(
        int StatusCode,
        byte[] Body,
        string ContentType,
        IReadOnlyDictionary<string, string>? Headers = null)
    {
        public Response(int statusCode, string body, string contentType)
            : this(statusCode, Encoding.UTF8.GetBytes(body), contentType, null)
        {
        }
    }

    internal sealed record Request(
        string Method,
        string RawTarget,
        string Body,
        IReadOnlyDictionary<string, string> Headers)
    {
        public string Target => Regex.Replace(RawTarget, @"^/v\d+(?:\.\d+)?", string.Empty);

        public (string Method, string Target) MethodAndTarget => (Method, Target);
    }
}
