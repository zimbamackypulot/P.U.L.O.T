using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Pulot.Services;

public sealed class GeminiException(string message, int status = 0) : Exception(message)
{
    public int Status { get; } = status; // HTTP status, 0 if the failure was not an HTTP error
}

/// <summary>Gemini REST client. Replies are streamed over SSE; every call honours its CancellationToken.</summary>
public sealed class GeminiService(HttpClient http, SettingsService settings)
{
    private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta/models/";
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(120);

    private const int MaxToolRounds = 15;

    /// <summary>
    /// Streams the reply. When the model asks for a tool, <paramref name="runTool"/> does it and the
    /// result goes back to the model until it answers in words only.
    /// </summary>
    public async IAsyncEnumerable<string> StreamReplyAsync(
        IEnumerable<ChatMessage> history, string userText,
        Func<string, JsonElement, CancellationToken, Task<string>> runTool,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var contents = history.Append(new ChatMessage(ChatMessage.User, userText))
            .Select(m => (object)new { role = m.Role, parts = new[] { new { text = m.Text } } })
            .ToList();
        var any = false;

        for (var round = 0; round < MaxToolRounds; round++)
        {
            var body = new
            {
                systemInstruction = new { parts = new[] { new { text = PulotPersona.SystemPromptAt(DateTimeOffset.Now) } } },
                contents,
                tools = new[] { new { functionDeclarations = ActionService.Declarations } }
            };

            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(IdleTimeout);

            using var response = await SendAsync(":streamGenerateContent?alt=sse", body, idle.Token, ct);
            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            // Parts are echoed back untouched: Gemini rejects a function call without its thoughtSignature.
            var parts = new List<JsonElement>();
            while (true)
            {
                string? line;
                try { line = await reader.ReadLineAsync(idle.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw TimedOut(); }
                catch (IOException ex) { throw new GeminiException("Naputol ang stream: " + ex.Message); }

                if (line is null) break;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                idle.CancelAfter(IdleTimeout);

                var chunk = ReadParts(line.AsSpan(5).Trim().ToString());
                parts.AddRange(chunk);
                var text = TextOf(chunk);
                if (text.Length == 0) continue;
                any = true;
                yield return text;
            }

            var calls = parts.Where(p => p.TryGetProperty("functionCall", out _))
                             .Select(p => p.GetProperty("functionCall")).ToList();
            if (calls.Count == 0)
            {
                if (!any) throw new GeminiException("Walang sagot si Gemini (empty response).");
                yield break;
            }
            any = true;
            yield return "\n"; // end the sentence spoken before the action

            var results = new List<object>();
            foreach (var call in calls)
            {
                var name = call.GetProperty("name").GetString()!;
                var args = call.TryGetProperty("args", out var a) ? a : default;
                var result = await runTool(name, args, ct);
                var functionResponse = new Dictionary<string, object> { ["name"] = name, ["response"] = new { result } };
                if (call.TryGetProperty("id", out var id)) functionResponse["id"] = id;
                results.Add(new { functionResponse });
            }
            contents.Add(new { role = ChatMessage.Model, parts });
            contents.Add(new { role = ChatMessage.User, parts = results });
        }
        throw new GeminiException("Masyadong maraming hakbang; itinigil ko muna.");
    }

    /// <summary>A separate request, because Google Search is a built-in tool and the reply uses function calling.</summary>
    public async Task<string> SearchAsync(string query, CancellationToken ct)
    {
        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = "Answer briefly with current facts from Google Search." } } },
            contents = new[] { new { role = ChatMessage.User, parts = new[] { new { text = query } } } },
            tools = new[] { new { google_search = new { } } }
        };
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(IdleTimeout);
        using var response = await SendAsync(":generateContent", body, idle.Token, ct);
        return TextOf(ReadParts(await response.Content.ReadAsStringAsync(ct))).Trim();
    }

    public async Task<string> TranscribeAsync(string wavBase64, CancellationToken ct)
    {
        var body = new
        {
            contents = new[]
            {
                new
                {
                    role = ChatMessage.User,
                    parts = new object[]
                    {
                        new { text = PulotPersona.TranscribePrompt },
                        new { inlineData = new { mimeType = "audio/wav", data = wavBase64 } }
                    }
                }
            }
        };

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(IdleTimeout);
        using var response = await SendAsync(":generateContent", body, idle.Token, ct);
        return TextOf(ReadParts(await response.Content.ReadAsStringAsync(ct))).Trim();
    }

    private async Task<HttpResponseMessage> SendAsync(string action, object body, CancellationToken token, CancellationToken userToken)
    {
        var config = settings.Current;
        if (config.ApiKey.Length == 0) throw new GeminiException("Wala pang API key. Buksan ang Settings.");

        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + Uri.EscapeDataString(config.Model) + action)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("x-goog-api-key", config.ApiKey); // header, so the key never appears in a URL

        HttpResponseMessage response;
        try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token); }
        catch (OperationCanceledException) when (!userToken.IsCancellationRequested) { throw TimedOut(); }
        catch (HttpRequestException ex) { throw new GeminiException("Hindi maabot si Gemini: " + ex.Message); }

        if (response.IsSuccessStatusCode) return response;

        using (response)
        {
            var detail = await response.Content.ReadAsStringAsync(userToken);
            try { detail = JsonDocument.Parse(detail).RootElement.GetProperty("error").GetProperty("message").GetString() ?? detail; }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
            throw new GeminiException($"Gemini {(int)response.StatusCode}: {detail}", (int)response.StatusCode);
        }
    }

    /// <summary>The content parts of one response chunk, detached from its JSON document.</summary>
    private static List<JsonElement> ReadParts(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var error))
                throw new GeminiException(error.TryGetProperty("message", out var m) ? m.GetString()! : "Gemini error");

            if (!doc.RootElement.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0 ||
                !candidates[0].TryGetProperty("content", out var content) ||
                !content.TryGetProperty("parts", out var parts))
                return [];

            return parts.EnumerateArray().Select(p => p.Clone()).ToList();
        }
        catch (JsonException) { throw new GeminiException("Sirang sagot mula kay Gemini."); }
    }

    /// <summary>The answer text, skipping "thought" parts.</summary>
    private static string TextOf(List<JsonElement> parts) => string.Concat(parts
        .Where(p => !(p.TryGetProperty("thought", out var t) && t.ValueKind == JsonValueKind.True))
        .Select(p => p.TryGetProperty("text", out var text) ? text.GetString() : ""));

    private static GeminiException TimedOut() => new("Nag-timeout si Gemini.");
}
