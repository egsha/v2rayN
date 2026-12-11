namespace ServiceLib.Manager;

/// <summary>
///     Запрос, разобранный control-сервером. Путь — без query-string, query — как есть (без «?»).
/// </summary>
public sealed record ControlHttpRequest(string Method, string Path, string Query, JsonObject? Body);

/// <summary>
///     Ответ control-сервера: HTTP-код + JSON-тело. Тело всегда объект — и успех, и ошибка.
/// </summary>
public sealed record ControlHttpResponse(int StatusCode, JsonObject Body)
{
    public static ControlHttpResponse Ok(JsonObject data) =>
        new(200, new JsonObject
        {
            ["ok"] = true,
            ["data"] = data,
        });

    public static ControlHttpResponse Error(int statusCode, string code, string message, JsonObject? extra = null)
    {
        var error = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        };
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                error[key] = value?.DeepClone();
            }
        }
        return new ControlHttpResponse(statusCode, new JsonObject
        {
            ["ok"] = false,
            ["error"] = error,
        });
    }
}

/// <summary>
///     Минимальный HTTP/1.1-сервер локального control-эндпоинта (R-04, канал «б»).
///     <para>
///         Почему не <c>HttpListener</c>/ASP.NET: Desktop-проект не тянет web-стек, а Kestrel сюда не
///         ставится (D6, F-3). Поэтому — тот же приём, что у <see cref="PacManager" />, но с полным
///         HTTP-разбором: только loopback, только <c>Authorization: Bearer</c>, только JSON,
///         одно соединение = один запрос (<c>Connection: close</c>).
///     </para>
///     <para>
///         Безопасность (F-5/F-6): привязка строго к <see cref="IPAddress.Loopback" />; сравнение токена
///         постоянное по времени; отказ при не-loopback <c>Host</c>/<c>Origin</c>; тело запроса ограничено
///         (64 КиБ заголовки, 1 МиБ тело); секрет никогда не пишется в лог.
///     </para>
/// </summary>
public sealed class ControlHttpServer : IDisposable
{
    private const string Tag = "ControlHttpServer";
    private const int MaxHeaderBytes = 64 * 1024;
    private const int MaxBodyBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<ControlHttpRequest, CancellationToken, Task<ControlHttpResponse>> _handler;
    private readonly byte[] _tokenHash;
    private readonly Task _acceptTask;

    /// <summary>Фактический порт (при <c>port = 0</c> его выбирает ОС — порт нигде не хардкодится).</summary>
    public int Port { get; }

    public ControlHttpServer(
        string token,
        Func<ControlHttpRequest, CancellationToken, Task<ControlHttpResponse>> handler,
        int port = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        _handler = handler;
        _tokenHash = TokenHash(token);

        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Logging.SaveLog(Tag, ex);
                continue;
            }

            // Обрабатываем соединения последовательно: клиент у эндпоинта один (CLI/MCP), а
            // последовательный цикл исключает гонку за состояние приложения из транспорта.
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = 10_000;
                    await HandleClientAsync(client, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Logging.SaveLog(Tag, ex);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        await using var stream = client.GetStream();
        ControlHttpRequest? request;
        Dictionary<string, string> headers;
        try
        {
            (request, headers) = await ReadRequestAsync(stream, ct).ConfigureAwait(false);
        }
        catch (ControlHttpFormatException ex)
        {
            await WriteResponseAsync(stream, ControlHttpResponse.Error(400, "bad_request", ex.Message), ct)
                .ConfigureAwait(false);
            return;
        }

        if (request is null)
        {
            return;
        }

        if (!IsAllowedHost(headers.GetValueOrDefault("host")))
        {
            await WriteResponseAsync(stream,
                ControlHttpResponse.Error(403, "forbidden_host", "control endpoint accepts loopback Host only"), ct)
                .ConfigureAwait(false);
            return;
        }

        if (!IsAllowedOrigin(headers.GetValueOrDefault("origin")))
        {
            await WriteResponseAsync(stream,
                ControlHttpResponse.Error(403, "forbidden_origin", "control endpoint accepts loopback Origin only"),
                ct).ConfigureAwait(false);
            return;
        }

        if (!IsAuthorized(headers.GetValueOrDefault("authorization")))
        {
            await WriteResponseAsync(stream,
                ControlHttpResponse.Error(401, "unauthorized", "missing or invalid bearer token"), ct)
                .ConfigureAwait(false);
            return;
        }

        ControlHttpResponse response;
        try
        {
            response = await _handler(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(Tag, ex);
            response = ControlHttpResponse.Error(500, "internal", ex.Message);
        }

        await WriteResponseAsync(stream, response, ct).ConfigureAwait(false);
    }

    private static async Task<(ControlHttpRequest? Request, Dictionary<string, string> Headers)> ReadRequestAsync(
        NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var head = new MemoryStream();
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                return (null, []);
            }
            head.Write(buffer, 0, read);
            if (head.Length > MaxHeaderBytes)
            {
                throw new ControlHttpFormatException("request headers too large");
            }
            headerEnd = IndexOfHeaderEnd(head.GetBuffer(), (int)head.Length);
        }

        var headBytes = head.GetBuffer().AsSpan(0, headerEnd).ToArray();
        var headerText = Encoding.Latin1.GetString(headBytes);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            throw new ControlHttpFormatException("empty request");
        }

        var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 3 || !requestLine[2].StartsWith("HTTP/", StringComparison.Ordinal))
        {
            throw new ControlHttpFormatException("malformed request line");
        }

        var method = requestLine[0].ToUpperInvariant();
        var target = requestLine[1];
        var queryIndex = target.IndexOf('?');
        var path = queryIndex >= 0 ? target[..queryIndex] : target;
        var query = queryIndex >= 0 ? target[(queryIndex + 1)..] : string.Empty;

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

        var contentLength = 0;
        if (headers.TryGetValue("content-length", out var contentLengthText)
            && !int.TryParse(contentLengthText, out contentLength))
        {
            throw new ControlHttpFormatException("invalid Content-Length");
        }
        if (contentLength > MaxBodyBytes)
        {
            throw new ControlHttpFormatException("request body too large");
        }

        var bodyBytes = new byte[contentLength];
        var alreadyRead = (int)head.Length - (headerEnd + 4);
        var copied = 0;
        if (alreadyRead > 0)
        {
            copied = Math.Min(alreadyRead, contentLength);
            Array.Copy(head.GetBuffer(), headerEnd + 4, bodyBytes, 0, copied);
        }
        while (copied < contentLength)
        {
            var read = await stream.ReadAsync(bodyBytes.AsMemory(copied, contentLength - copied), ct)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                throw new ControlHttpFormatException("unexpected end of request body");
            }
            copied += read;
        }

        JsonObject? body = null;
        if (contentLength > 0)
        {
            try
            {
                body = JsonNode.Parse(Encoding.UTF8.GetString(bodyBytes)) as JsonObject;
            }
            catch (JsonException)
            {
                throw new ControlHttpFormatException("request body is not a JSON object");
            }
            if (body is null)
            {
                throw new ControlHttpFormatException("request body is not a JSON object");
            }
        }

        return (new ControlHttpRequest(method, path, query, body), headers);
    }

    private static int IndexOfHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 0; i + 3 < length; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private async Task WriteResponseAsync(NetworkStream stream, ControlHttpResponse response, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(response.Body.ToJsonString(_jsonOptions));
        var reason = response.StatusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            409 => "Conflict",
            503 => "Service Unavailable",
            _ => "Error",
        };
        var head = $"HTTP/1.1 {response.StatusCode} {reason}\r\n"
                   + "Content-Type: application/json; charset=utf-8\r\n"
                   + $"Content-Length: {payload.Length}\r\n"
                   + "Cache-Control: no-store\r\n"
                   + "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private bool IsAuthorized(string? authorization)
    {
        if (string.IsNullOrEmpty(authorization))
        {
            return false;
        }
        const string prefix = "Bearer ";
        if (!authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var provided = authorization[prefix.Length..].Trim();
        return CryptographicOperations.FixedTimeEquals(_tokenHash, TokenHash(provided));
    }

    private static byte[] TokenHash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static bool IsAllowedHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            // HTTP/1.1 требует Host; клиент без него — не наш клиент.
            return false;
        }
        var value = host.Trim();
        var colon = value.LastIndexOf(':');
        if (colon > 0 && !value.Contains("::"))
        {
            value = value[..colon];
        }
        return value is "127.0.0.1" or "localhost";
    }

    private static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return true;
        }
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            return false;
        }
        return uri.Scheme == Uri.UriSchemeHttp
               && uri.Host is "127.0.0.1" or "localhost";
    }

    public void Dispose()
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // ignored
        }
        try
        {
            _listener.Stop();
        }
        catch
        {
            // ignored
        }
        try
        {
            _acceptTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // ignored
        }
        _cts.Dispose();
    }
}

/// <summary>Итог применения конфига через control-эндпоинт (W16: <c>Deferred</c> = подавлено bypass).</summary>
internal readonly record struct ReloadOutcome(bool Ok, long ElapsedMs, string? Error, bool Deferred);

/// <summary>Ошибка разбора HTTP-запроса: клиенту отвечаем 400, соединение закрываем.</summary>
public sealed class ControlHttpFormatException(string message) : Exception(message);
