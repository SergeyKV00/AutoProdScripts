using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoProdScripts.Ai.Tests;

public sealed record FakeRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public JsonObject Json => JsonNode.Parse(Body)!.AsObject();
    public bool Streams => Path.Contains(":stream", StringComparison.Ordinal) || (bool?)Json["stream"] == true;
}

/// <param name="Tear">Оборвать соединение, не дослав ответ.</param>
public sealed record FakeReply(int Status, string Body, string ContentType = "application/json", bool Tear = false)
{
    public Dictionary<string, string> Headers { get; } = [];

    /// <summary>Держать соединение открытым после тела, пока не отменят.</summary>
    public bool Hang { get; init; }

    public static FakeReply Error(int status, string code, string message = "текст сервера") =>
        new(status, JsonSerializer.Serialize(new { error = new { message, type = "x", code } }));
}

/// <summary>Подставной сервер модели на этом компьютере: запоминает все запросы целиком.</summary>
public sealed class FakeServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly List<FakeRequest> _requests = [];

    public FakeServer(Func<FakeRequest, FakeReply>? reply = null)
    {
        Reply = reply ?? (_ => new FakeReply(404, "{}"));
        _listener.Start();
        _loop = AcceptAsync();
    }

    public Func<FakeRequest, FakeReply> Reply { get; set; }
    public string Address => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1";

    public IReadOnlyList<FakeRequest> Requests
    {
        get
        {
            lock (_requests)
                return [.. _requests];
        }
    }

    /// <summary>Всё, что ушло «в сеть»: адреса, заголовки, тела.</summary>
    public string Traffic => string.Join('\n', Requests.Select(r =>
        $"{r.Path}\n{string.Join('\n', r.Headers.Select(h => h.Key + ": " + h.Value))}\n{r.Body}\n{Decode(r.Body)}"));

    private static string Decode(string body)
    {
        try
        {
            return System.Text.RegularExpressions.Regex.Unescape(body);
        }
        catch (ArgumentException)
        {
            return body;
        }
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var request = await ReadAsync(stream);
            if (request is null)
                return;
            lock (_requests)
                _requests.Add(request);
            var reply = Reply(request);
            var body = Encoding.UTF8.GetBytes(reply.Body);
            var head = new StringBuilder($"HTTP/1.1 {reply.Status} X\r\nContent-Type: {reply.ContentType}\r\nConnection: close\r\n");
            if (!reply.Hang)
                head.Append($"Content-Length: {body.Length + (reply.Tear ? 100 : 0)}\r\n");
            foreach (var (name, value) in reply.Headers)
                head.Append($"{name}: {value}\r\n");
            await stream.WriteAsync(Encoding.UTF8.GetBytes(head + "\r\n"));
            await stream.WriteAsync(body);
            await stream.FlushAsync();
            if (reply.Hang)
                await Task.Delay(Timeout.Infinite, _stop.Token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private static async Task<FakeRequest?> ReadAsync(NetworkStream stream)
    {
        var data = new List<byte>();
        var buffer = new byte[16 * 1024];
        int end;
        while ((end = Encoding.Latin1.GetString(data.ToArray()).IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0)
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0)
                return null;
            data.AddRange(buffer.AsSpan(0, read));
        }

        var lines = Encoding.Latin1.GetString(data.ToArray(), 0, end).Split("\r\n");
        var headers = lines.Skip(1).Select(l => l.Split(": ", 2)).ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);
        var body = data.Skip(end + 4).ToList();
        if (headers.TryGetValue("Content-Length", out var text))
        {
            while (body.Count < int.Parse(text))
                body.AddRange(buffer.AsSpan(0, await stream.ReadAsync(buffer)));
        }
        else if (headers.ContainsKey("Transfer-Encoding"))
        {
            while (!Encoding.Latin1.GetString(body.ToArray()).EndsWith("0\r\n\r\n", StringComparison.Ordinal))
                body.AddRange(buffer.AsSpan(0, await stream.ReadAsync(buffer)));
            body = Unchunk(body.ToArray());
        }

        var first = lines[0].Split(' ');
        return new FakeRequest(first[0], first[1], headers, Encoding.UTF8.GetString(body.ToArray()));
    }

    private static List<byte> Unchunk(byte[] data)
    {
        var result = new List<byte>();
        for (var at = 0; ;)
        {
            var end = Array.IndexOf(data, (byte)'\r', at);
            var size = Convert.ToInt32(Encoding.Latin1.GetString(data, at, end - at), 16);
            if (size == 0)
                return result;
            result.AddRange(data.AsSpan(end + 2, size));
            at = end + 2 + size + 2;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
    }
}

/// <summary>Вызов инструмента, который «хочет» модель.</summary>
public sealed record FakeCall(string Name, string Arguments, string? Id = null)
{
    public string CallId { get; } = Id ?? "call_" + Guid.NewGuid().ToString("N")[..8];
}

/// <summary>Ответы в формате настоящих API: целиком и по частям.</summary>
public static class FakeAnswers
{
    private const string Sse = "text/event-stream";

    /// <summary>Кириллица без \u.</summary>
    public static readonly JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Ответ в том протоколе и виде, в котором пришёл запрос.</summary>
    public static FakeReply For(FakeRequest request, string? text, params FakeCall[] calls) =>
        FakeGemini.Is(request) ? FakeGemini.For(request, text, calls)
            : request.Path.EndsWith("/responses", StringComparison.Ordinal)
            ? Responses(request.Streams, text, calls)
            : request.Streams ? ChatStream(text, calls) : Chat(text, calls);

    private static FakeReply Chat(string? text, FakeCall[] calls) => new(200, JsonSerializer.Serialize(new
    {
        id = "c1", @object = "chat.completion", created = 1, model = "m",
        choices = new[]
        {
            new
            {
                index = 0, finish_reason = calls.Length > 0 ? "tool_calls" : "stop",
                message = new { role = "assistant", content = text, tool_calls = calls.Length == 0 ? null : calls.Select(c => new
                    { id = c.CallId, type = "function", function = new { name = c.Name, arguments = c.Arguments } }) }
            }
        },
        usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 }
    }, Skip));

    public static string ChatChunk(object delta, string? finish = null, bool usage = false) => "data: " + JsonSerializer.Serialize(new
    {
        id = "c1", @object = "chat.completion.chunk", created = 1, model = "m",
        choices = new[] { new { index = 0, delta, finish_reason = finish } },
        usage = usage ? new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 } : null
    }, Skip) + "\n\n";

    public static FakeReply ChatStream(string? text, FakeCall[] calls)
    {
        var body = new StringBuilder(ChatChunk(new { role = "assistant", content = "" }));
        foreach (var part in (text ?? "").Chunk(7))
            body.Append(ChatChunk(new { content = new string(part) }));
        for (var i = 0; i < calls.Length; i++)
        {
            body.Append(ChatChunk(new { tool_calls = new[] { new { index = i, id = calls[i].CallId, type = "function",
                function = new { name = calls[i].Name, arguments = "" } } } }));
            // Аргументы по частям, разрыв посреди слова.
            foreach (var part in calls[i].Arguments.Chunk(5))
                body.Append(ChatChunk(new { tool_calls = new[] { new { index = i, function = new { arguments = new string(part) } } } }));
        }

        body.Append(ChatChunk(new { }, calls.Length > 0 ? "tool_calls" : "stop", usage: true)).Append("data: [DONE]\n\n");
        return new FakeReply(200, body.ToString(), Sse);
    }

    private static FakeReply Responses(bool stream, string? text, FakeCall[] calls)
    {
        var items = new List<object>();
        if (text is not null)
        {
            items.Add(new { id = "msg_1", type = "message", status = "completed", role = "assistant",
                content = new[] { new { type = "output_text", text, annotations = Array.Empty<object>() } } });
        }

        items.AddRange(calls.Select(c => (object)new { id = "fc_" + c.CallId, type = "function_call", status = "completed",
            call_id = c.CallId, name = c.Name, arguments = c.Arguments }));
        object Response(string status, IEnumerable<object> output) => new { id = "resp_1", @object = "response", created_at = 1, status, model = "m",
            output, store = false, parallel_tool_calls = true, tool_choice = "auto", tools = Array.Empty<object>(),
            usage = new { input_tokens = 10, output_tokens = 5, total_tokens = 15,
                input_tokens_details = new { cached_tokens = 0 }, output_tokens_details = new { reasoning_tokens = 0 } } };
        if (!stream)
            return new FakeReply(200, JsonSerializer.Serialize(Response("completed", items)));

        var body = new StringBuilder();
        var number = 0;
        void Add(string type, Func<int, object> data) =>
            body.Append($"event: {type}\ndata: {JsonSerializer.Serialize(data(number++))}\n\n");
        Add("response.created", n => new { type = "response.created", sequence_number = n, response = Response("in_progress", []) });
        for (var i = 0; i < items.Count; i++)
        {
            var (item, index) = (items[i], i);
            Add("response.output_item.added", n => new { type = "response.output_item.added", sequence_number = n, output_index = index, item });
            if (i == 0 && text is not null)
            {
                foreach (var part in text.Chunk(7))
                {
                    Add("response.output_text.delta", n => new { type = "response.output_text.delta", sequence_number = n, item_id = "msg_1",
                        output_index = index, content_index = 0, delta = new string(part), logprobs = Array.Empty<object>() });
                }
            }

            Add("response.output_item.done", n => new { type = "response.output_item.done", sequence_number = n, output_index = index, item });
        }

        Add("response.completed", n => new { type = "response.completed", sequence_number = n, response = Response("completed", items) });
        return new FakeReply(200, body.ToString(), Sse);
    }

    private static readonly JsonSerializerOptions Skip = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
}
