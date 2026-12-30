using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoProdScripts.Ai.Tests;

/// <summary>Отвечает как Gemini API и так же строг: без подписи вызова или с неполными ответами на вызовы — отказ 400.</summary>
public static class FakeGemini
{
    /// <summary>Служебная подпись Google для вызовов, которые сделала не эта модель.</summary>
    public static readonly string Foreign = Convert.ToBase64String(Encoding.UTF8.GetBytes("skip_thought_signature_validator"));

    public const string SignatureError = "Function call is missing a thought_signature in functionCall parts. текст сервера";

    public static bool Is(FakeRequest request) => request.Path.Contains("enerateContent", StringComparison.Ordinal);

    public static string Signature(string id) => Convert.ToBase64String(Encoding.UTF8.GetBytes("podpis-" + id));

    public static FakeReply Error(int status, string code, string message = "текст сервера", params object[] details) => new(status,
        JsonSerializer.Serialize(new { error = new { code = status, message, status = code, details } }));

    public static FakeReply For(FakeRequest request, string? text, FakeCall[] calls)
    {
        if (Refuse(request) is { } refused)
            return refused;
        var parts = calls.Select((c, i) =>
        {
            var call = new JsonObject { ["name"] = c.Name, ["args"] = JsonNode.Parse(c.Arguments) };
            if (c.CallId.Length > 0)
                call["id"] = c.CallId;
            var part = new JsonObject { ["functionCall"] = call };
            // Подписан только первый из одновременных вызовов.
            if (i == 0)
                part["thoughtSignature"] = Signature(c.CallId);
            return part;
        }).ToList();
        if (!request.Streams)
            return new FakeReply(200, Chunk(parts.Prepend(Text(text)), "STOP"));

        var body = new StringBuilder();
        foreach (var piece in (text ?? "").Chunk(7))
            body.Append(Sse(Chunk([Text(new string(piece))])));
        foreach (var part in parts)
            body.Append(Sse(Chunk([part])));
        // Последняя часть бывает пустой и с подписью.
        body.Append(Sse(Chunk([new JsonObject { ["text"] = "", ["thoughtSignature"] = Signature("text") }], "STOP")));
        return new FakeReply(200, body.ToString(), "text/event-stream");
    }

    public static string Sse(string chunk) => "data: " + chunk + "\r\n\r\n";

    public static JsonObject? Text(string? text) => text is null ? null : new JsonObject { ["text"] = text };

    public static string Chunk(IEnumerable<JsonObject?> parts, string? finish = null)
    {
        var candidate = new JsonObject { ["index"] = 0,
            ["content"] = new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(parts.OfType<JsonNode>().ToArray()) } };
        if (finish is not null)
            candidate["finishReason"] = finish;
        var result = new JsonObject { ["candidates"] = new JsonArray(candidate), ["modelVersion"] = "m", ["responseId"] = "r" };
        if (finish is not null)
            result["usageMetadata"] = new JsonObject { ["promptTokenCount"] = 10, ["candidatesTokenCount"] = 5, ["totalTokenCount"] = 15 };
        return result.ToJsonString();
    }

    public static List<JsonObject> Calls(JsonObject body) => Parts(body, "functionCall");

    /// <summary>Ответы инструментов, как их увидела модель.</summary>
    public static List<string> Results(JsonObject body) =>
        Parts(body, "functionResponse").Select(p => (string)p["functionResponse"]!["response"]!["result"]!).ToList();

    private static List<JsonObject> Parts(JsonObject body, string kind) =>
        body["contents"]!.AsArray().SelectMany(c => c!["parts"]!.AsArray()).OfType<JsonObject>().Where(p => p[kind] is not null).ToList();

    private static FakeReply? Refuse(FakeRequest request)
    {
        var contents = request.Json["contents"]!.AsArray().Select(c => c!.AsObject()).ToList();
        List<JsonNode> Of(JsonObject content, string kind) => content["parts"]!.AsArray().Where(p => p![kind] is not null).Select(p => p!).ToList();
        var question = contents.FindLastIndex(c => (string?)c["role"] == "user" && Of(c, "text").Count > 0);
        for (var i = 0; i < contents.Count; i++)
        {
            var calls = Of(contents[i], "functionCall");
            if (calls.Count == 0)
                continue;
            var results = i + 1 < contents.Count ? Of(contents[i + 1], "functionResponse") : [];
            if (results.Count != calls.Count)
                return Error(400, "INVALID_ARGUMENT", "number of function response parts is not equal to the number of function call parts");
            var signature = (string?)calls[0]["thoughtSignature"];
            // После вопроса — вызовы этой же модели: принимается только её подпись.
            var issued = Signature((string?)calls[0]["functionCall"]!["id"] ?? "");
            if (signature is null || i > question && signature != issued)
                return Error(400, "INVALID_ARGUMENT", SignatureError);
        }

        return null;
    }
}
