using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TeamSlopworks.TestSupport;

public sealed record FakeOcrRequest(
    string Method,
    string Path,
    string? LanguageHeader,
    string? ContentTypeHeader,
    byte[] BodyBytes);

public sealed record FakeOcrResponse(
    int StatusCode = 200,
    string? ContentType = "application/json; charset=utf-8",
    string? ContractVersion = "1",
    string Body = "{\"status\":\"ok\",\"language\":\"ru\",\"text\":\"Recognized text\",\"pageCount\":1}",
    TimeSpan DelayBeforeHeaders = default,
    bool HangForever = false,
    IReadOnlyDictionary<string, string>? ExtraHeaders = null);

public sealed class FakeOcrServer : IAsyncDisposable
{
    private static readonly byte[] HeaderTerminator = "\r\n\r\n"u8.ToArray();

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _sync = new();
    private readonly List<FakeOcrRequest> _requests = [];
    private readonly Queue<FakeOcrResponse> _responses = new();
    private readonly HashSet<TcpClient> _activeClients = [];
    private readonly HashSet<Task> _activeHandlers = [];
    private readonly Task _acceptLoop;

    private FakeOcrResponse _defaultResponse = new();
    private bool _disposed;

    public FakeOcrServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUri = new Uri($"http://127.0.0.1:{port}/");
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public Uri BaseUri { get; }

    public IReadOnlyList<FakeOcrRequest> Requests
    {
        get
        {
            lock (_sync)
            {
                return [.. _requests];
            }
        }
    }

    public void Enqueue(FakeOcrResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        lock (_sync)
        {
            _responses.Enqueue(response);
        }
    }

    public void SetDefaultResponse(FakeOcrResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        lock (_sync)
        {
            _defaultResponse = response;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _cts.CancelAsync();
        _listener.Stop();

        TcpClient[] clientsToClose;
        Task[] handlersToAwait;
        lock (_sync)
        {
            clientsToClose = [.. _activeClients];
            handlersToAwait = [.. _activeHandlers];
        }

        foreach (var client in clientsToClose)
        {
            try
            {
                client.Close();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        try
        {
            await _acceptLoop;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        if (handlersToAwait.Length > 0)
        {
            try
            {
                await Task.WhenAll(handlersToAwait);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }

        _cts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                break;
            }

            lock (_sync)
            {
                _activeClients.Add(client);
                Task? handlerTask = null;
                handlerTask = Task.Run(async () =>
                {
                    try
                    {
                        await HandleClientAsync(client, ct);
                    }
                    finally
                    {
                        lock (_sync)
                        {
                            _activeClients.Remove(client);
                            if (handlerTask is not null)
                            {
                                _activeHandlers.Remove(handlerTask);
                            }
                        }

                        client.Dispose();
                    }
                });
                _activeHandlers.Add(handlerTask);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using var stream = client.GetStream();
            var parsed = await ReadHttpRequestAsync(stream, ct);
            if (parsed is null)
            {
                return;
            }

            FakeOcrResponse response;
            lock (_sync)
            {
                _requests.Add(parsed);
                response = _responses.Count > 0 ? _responses.Dequeue() : _defaultResponse;
            }

            if (response.HangForever)
            {
                await HoldConnectionOpenAsync(stream, ct);
                return;
            }

            if (response.DelayBeforeHeaders > TimeSpan.Zero)
            {
                await Task.Delay(response.DelayBeforeHeaders, ct);
            }

            var payload = BuildHttpResponseBytes(response);
            await stream.WriteAsync(payload, ct);
            await stream.FlushAsync(ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    private static async Task<FakeOcrRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        var headerEndIndex = -1;

        while (headerEndIndex < 0)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
            headerEndIndex = FindSequence(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), HeaderTerminator);
        }

        var rawBuffer = buffer.GetBuffer();
        var totalLength = (int)buffer.Length;
        var headerText = Encoding.ASCII.GetString(rawBuffer, 0, headerEndIndex);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            return null;
        }

        var requestLineParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLineParts.Length < 2)
        {
            return null;
        }

        var method = requestLineParts[0];
        var path = requestLineParts[1];

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var name = lines[i][..colon].Trim();
            var value = lines[i][(colon + 1)..].Trim();
            headers[name] = value;
        }

        if (headers.TryGetValue("Expect", out var expectValue) &&
            expectValue.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct);
            await stream.FlushAsync(ct);
        }

        var bodyStart = headerEndIndex + HeaderTerminator.Length;
        var alreadyReadBodyCount = totalLength - bodyStart;
        byte[] bodyBytes;

        if (headers.TryGetValue("Content-Length", out var contentLengthRaw) &&
            int.TryParse(contentLengthRaw, out var contentLength) &&
            contentLength > 0)
        {
            bodyBytes = new byte[contentLength];
            var copied = Math.Min(alreadyReadBodyCount, contentLength);
            if (copied > 0)
            {
                Buffer.BlockCopy(rawBuffer, bodyStart, bodyBytes, 0, copied);
            }

            var offset = copied;
            while (offset < contentLength)
            {
                var read = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), ct);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }
        }
        else if (headers.TryGetValue("Transfer-Encoding", out var transferEncoding) &&
                 transferEncoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            var initialBytes = new byte[alreadyReadBodyCount];
            if (alreadyReadBodyCount > 0)
            {
                Buffer.BlockCopy(rawBuffer, bodyStart, initialBytes, 0, alreadyReadBodyCount);
            }

            bodyBytes = await ReadChunkedBodyAsync(stream, initialBytes, ct);
        }
        else
        {
            bodyBytes = [];
        }

        headers.TryGetValue("X-Ocr-Language", out var languageHeader);
        headers.TryGetValue("Content-Type", out var contentTypeHeader);

        return new FakeOcrRequest(method, path, languageHeader, contentTypeHeader, bodyBytes);
    }

    private static async Task<byte[]> ReadChunkedBodyAsync(NetworkStream stream, byte[] initialBytes, CancellationToken ct)
    {
        using var raw = new MemoryStream();
        if (initialBytes.Length > 0)
        {
            raw.Write(initialBytes, 0, initialBytes.Length);
        }

        using var decoded = new MemoryStream();
        var readPos = 0;
        var scratch = new byte[4096];

        async Task<bool> FillMoreAsync()
        {
            var read = await stream.ReadAsync(scratch, ct);
            if (read == 0)
            {
                return false;
            }

            raw.Position = raw.Length;
            raw.Write(scratch, 0, read);
            return true;
        }

        while (true)
        {
            int lineEnd;
            while ((lineEnd = FindCrlf(raw.GetBuffer().AsSpan(readPos, (int)raw.Length - readPos))) < 0)
            {
                if (!await FillMoreAsync())
                {
                    return decoded.ToArray();
                }
            }

            var sizeLine = Encoding.ASCII.GetString(raw.GetBuffer(), readPos, lineEnd);
            readPos += lineEnd + 2;
            var semiIndex = sizeLine.IndexOf(';');
            if (semiIndex >= 0)
            {
                sizeLine = sizeLine[..semiIndex];
            }

            if (!int.TryParse(sizeLine.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var chunkSize) ||
                chunkSize <= 0)
            {
                return decoded.ToArray();
            }

            while ((int)raw.Length - readPos < chunkSize + 2)
            {
                if (!await FillMoreAsync())
                {
                    return decoded.ToArray();
                }
            }

            decoded.Write(raw.GetBuffer(), readPos, chunkSize);
            readPos += chunkSize + 2;
        }
    }

    private static async Task HoldConnectionOpenAsync(NetworkStream stream, CancellationToken ct)
    {
        var probe = new byte[1];
        while (!ct.IsCancellationRequested)
        {
            var read = await stream.ReadAsync(probe, ct);
            if (read == 0)
            {
                break;
            }
        }
    }

    private static byte[] BuildHttpResponseBytes(FakeOcrResponse response)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(response.Body ?? string.Empty);
        var builder = new StringBuilder();
        builder.Append("HTTP/1.1 ")
            .Append(response.StatusCode)
            .Append(' ')
            .Append(GetReasonPhrase(response.StatusCode))
            .Append("\r\n");

        if (response.ContentType is not null)
        {
            builder.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
        }

        if (response.ContractVersion is not null)
        {
            builder.Append("X-Ocr-Contract-Version: ").Append(response.ContractVersion).Append("\r\n");
        }

        if (response.ExtraHeaders is not null)
        {
            foreach (var (key, value) in response.ExtraHeaders)
            {
                builder.Append(key).Append(": ").Append(value).Append("\r\n");
            }
        }

        builder.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
        builder.Append("Connection: close\r\n");
        builder.Append("\r\n");

        var headerBytes = Encoding.ASCII.GetBytes(builder.ToString());
        var result = new byte[headerBytes.Length + bodyBytes.Length];
        Buffer.BlockCopy(headerBytes, 0, result, 0, headerBytes.Length);
        Buffer.BlockCopy(bodyBytes, 0, result, headerBytes.Length, bodyBytes.Length);
        return result;
    }

    private static int FindSequence(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) =>
        haystack.IndexOf(needle);

    private static int FindCrlf(ReadOnlySpan<byte> span) =>
        span.IndexOf("\r\n"u8);

    private static string GetReasonPhrase(int statusCode) => statusCode switch
    {
        200 => "OK",
        400 => "Bad Request",
        408 => "Request Timeout",
        422 => "Unprocessable Entity",
        500 => "Internal Server Error",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        _ => "Status"
    };
}
