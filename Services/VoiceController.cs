using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.JSInterop;

namespace Pulot.Services;

/// <summary>
/// Drives the pipeline: speech -> Gemini stream -> sentence queue -> TTS, plus barge-in.
/// All entry points run on the Blazor dispatcher, so no locking is needed.
/// </summary>
public sealed partial class VoiceController(
    IJSRuntime js, PulotState state, SettingsService settings, GeminiService gemini, ActionService actions) : IAsyncDisposable
{
    private DotNetObjectReference<VoiceController>? _self;
    private CancellationTokenSource? _turn;
    private bool _webSpeechBroken;
    private TranscriptLine? _unansweredLine;
    private bool _acting;                        // doing a task: only Space or typing may interrupt
    private string _spoken = "";                 // what PULOT is saying, for echo rejection
    private long _spokeUntil;                    // Environment.TickCount64
    private string _unanswered = "";             // user text whose reply was cut off before any sound

    public const string ActionRole = "action";

    private bool Busy => state.State is HudState.Thinking or HudState.Speaking;

    private bool UseGeminiStt => settings.Current.SttEngine == SttEngine.Gemini ||
                                 (settings.Current.SttEngine == SttEngine.Auto && _webSpeechBroken);

    public async Task InitializeAsync()
    {
        _self = DotNetObjectReference.Create(this);
        await js.InvokeVoidAsync("pulot.init", _self);
        await js.InvokeVoidAsync("pulot.playSfx", "bark");
    }

    public async Task ToggleMicAsync()
    {
        if (state.MicOn) { await StopMicAsync(); return; }

        await InterruptAsync();
        state.Error = null;
        try
        {
            await js.InvokeVoidAsync("pulot.startMic", UseGeminiStt ? "gemini" : "webspeech",
                settings.Current.SttLanguage, settings.Current.VoiceBargeIn);
            state.MicOn = true;
            state.Rest();
        }
        catch (JSException ex)
        {
            await FailAsync("Hindi mabuksan ang mic: " + ex.Message.Split('\n')[0]);
        }
    }

    private async Task StopMicAsync()
    {
        await InterruptAsync();
        await js.InvokeVoidAsync("pulot.stopMic");
        state.MicOn = false;
        state.MicLevel = 0;
        state.Interim = "";
        state.Rest();
    }

    /// <summary>Re-opens the mic so changed STT settings take effect.</summary>
    public async Task ApplySettingsAsync()
    {
        if (!state.MicOn) return;
        await StopMicAsync();
        await ToggleMicAsync();
    }

    [JSInvokable]
    public async Task OnSpace()
    {
        if (Busy) { await InterruptAsync(); state.Rest(); }
        else await ToggleMicAsync();
    }

    [JSInvokable]
    public void OnLevel(double level)
    {
        state.MicLevel = level;
        state.Notify();
    }

    [JSInvokable]
    public async Task OnInterim(string text)
    {
        if (!state.MicOn || _acting || IsEcho(text)) return;
        if (Busy)
        {
            if (!settings.Current.VoiceBargeIn || text.Trim().Length < 3) return;
            await InterruptAsync();
            state.Rest();
        }
        state.Interim = text;
        state.Notify();
    }

    [JSInvokable]
    public async Task OnFinal(string text, double sttMs)
    {
        if (!state.MicOn || _acting || IsEcho(text)) return;
        if (Busy && !settings.Current.VoiceBargeIn) return;
        state.SttMs = (long)sttMs;
        state.Interim = "";
        await SubmitAsync(text);
    }

    /// <summary>Recorder mode: the VAD heard speech start.</summary>
    [JSInvokable]
    public async Task OnSpeechStart()
    {
        if (!state.MicOn || _acting) return;
        if (Busy)
        {
            if (!settings.Current.VoiceBargeIn) return;
            await InterruptAsync();
            state.Rest();
        }
        state.Interim = "(nakikinig…)";
        state.Notify();
    }

    /// <summary>Recorder mode: a finished utterance to transcribe.</summary>
    [JSInvokable]
    public async Task OnUtterance(string wavBase64)
    {
        if (!state.MicOn || Busy) return;
        var cts = BeginTurn();
        state.Interim = "(tina-transcribe…)";
        state.Enter(HudState.Thinking);
        var clock = Stopwatch.StartNew();
        try
        {
            var text = await gemini.TranscribeAsync(wavBase64, cts.Token);
            state.SttMs = clock.ElapsedMilliseconds;
            state.Interim = "";
            if (text.Length > 0) await SubmitAsync(text);
            else state.Rest();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (GeminiException ex) { state.Interim = ""; await FailAsync(ex.Message); }
    }

    [JSInvokable]
    public async Task OnSttError(string code)
    {
        var unusable = code is "network" or "service-not-allowed" or "language-not-supported" or "unsupported";
        if (unusable && settings.Current.SttEngine == SttEngine.Auto && !_webSpeechBroken)
        {
            _webSpeechBroken = true;
            state.Notice = $"Web Speech STT unavailable ({code}). Gemini transcription na ang gamit (walang live words).";
            await ApplySettingsAsync();
        }
        else
        {
            await StopMicAsync();
            await FailAsync("Speech recognition error: " + code);
        }
    }

    public async Task SubmitAsync(string userText)
    {
        userText = userText.Trim();
        if (userText.Length == 0) return;

        await InterruptAsync();
        // The user paused mid-thought and kept talking: answer both halves together.
        if (_unanswered.Length > 0)
        {
            userText = $"{_unanswered} {userText}";
            if (_unansweredLine is not null) state.RemoveLine(_unansweredLine); // replaced by the joined line
        }

        var cts = BeginTurn();
        var ct = cts.Token;
        _unanswered = userText;
        state.Error = null;
        state.LlmMs = null;
        _unansweredLine = state.AddLine(ChatMessage.User, userText);
        state.Enter(HudState.Thinking);

        var config = settings.Current;
        var chunker = new SentenceChunker();
        TranscriptLine? reply = null;
        var said = new StringBuilder();
        var clock = Stopwatch.StartNew();
        var spokeAny = false;
        var actedOn = new List<string>();

        async Task SpeakAsync(string sentence)
        {
            ct.ThrowIfCancellationRequested();
            if (!spokeAny)
            {
                spokeAny = true;
                _spoken = "";
                await js.InvokeVoidAsync("pulot.playSfx", ct, "bark");
                ct.ThrowIfCancellationRequested();
            }
            if (state.State != HudState.Speaking) state.Enter(HudState.Speaking);
            _spoken += " " + sentence;
            await js.InvokeVoidAsync("pulot.speak", ct, sentence, config.Rate, config.Pitch, config.VoiceName);
        }

        async Task<string> RunToolAsync(string tool, JsonElement args, CancellationToken token)
        {
            _acting = true;
            state.Enter(HudState.Thinking);
            var target = new[] { "name", "account", "url", "title", "path", "query", "command" }
                .Select(k => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(k, out var v) ? v.ToString() : null)
                .FirstOrDefault(v => v is not null);
            var label = $"{tool} {target}".Trim();
            var line = state.AddLine(ActionRole, label);
            reply = null; // later words start below the action
            try
            {
                var result = await actions.RunAsync(tool, args, token);
                actedOn.Add(label);
                if (result.StartsWith("Error") || result.StartsWith("The user declined"))
                    line.Text = $"{label} — {result}";
                state.Notify();
                return result;
            }
            finally { _acting = false; }
        }

        try
        {
            await foreach (var token in gemini.StreamReplyAsync(settings.Memory, userText, RunToolAsync, ct))
            {
                ct.ThrowIfCancellationRequested();
                state.LlmMs ??= clock.ElapsedMilliseconds;
                said.Append(token);
                if (reply is not null || token.Trim().Length > 0)
                {
                    reply ??= state.AddLine(ChatMessage.Model, "");
                    reply.Text += token;
                    state.Notify();
                }
                foreach (var sentence in chunker.Push(token)) await SpeakAsync(sentence);
            }
            if (chunker.Flush() is { } rest) await SpeakAsync(rest);

            await js.InvokeVoidAsync("pulot.waitForSpeech", ct);
            ct.ThrowIfCancellationRequested();

            _unanswered = "";
            settings.Remember(userText, Memorable());
            _spokeUntil = Environment.TickCount64;
            state.Rest();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Barge-in. Keep what was heard or done so the next turn has context.
            if (spokeAny || actedOn.Count > 0)
            {
                _unanswered = "";
                _spokeUntil = Environment.TickCount64;
                settings.Remember(userText, Memorable());
            }
            else if (reply is not null) state.RemoveLine(reply);
        }
        catch (Exception ex) when (ex is GeminiException or JSException)
        {
            _unanswered = "";
            await js.InvokeVoidAsync("pulot.cancelSpeech");
            await FailAsync(ex.Message);
        }

        // Without the action list the next turn would not know which files or apps "that" means.
        string Memorable()
        {
            var text = said.ToString().Trim();
            if (actedOn.Count > 0) text += $"\n[Actions done: {string.Join("; ", actedOn)}]";
            return text.Length > 0 ? text : "Okay.";
        }
    }

    /// <summary>Barge-in: silence TTS and abort the in-flight request.</summary>
    public async Task InterruptAsync()
    {
        var turn = _turn;
        _turn = null;
        turn?.Cancel();
        state.Interim = "";
        await js.InvokeVoidAsync("pulot.cancelSpeech");
    }

    private CancellationTokenSource BeginTurn()
    {
        _turn?.Cancel();
        return _turn = new CancellationTokenSource(); // no Dispose: no timer, and cancelled callers still read it
    }

    private async Task FailAsync(string message)
    {
        state.Error = message;
        state.Rest();
        await js.InvokeVoidAsync("pulot.playSfx", "whimper");
    }

    /// <summary>True when the recognizer is most likely hearing PULOT's own voice from the speakers.</summary>
    private bool IsEcho(string heard)
    {
        var speaking = state.State == HudState.Speaking;
        if (!speaking && Environment.TickCount64 - _spokeUntil > 1500) return false;

        var words = Words(heard);
        if (words.Length == 0 || (!speaking && words.Length < 3)) return false;
        var said = Words(_spoken).ToHashSet();
        return words.Count(said.Contains) >= words.Length * 0.6;
    }

    private static string[] Words(string s) =>
        NonWord().Split(s.ToLowerInvariant()).Where(w => w.Length > 0).ToArray();

    [GeneratedRegex(@"\W+")]
    private static partial Regex NonWord();

    public async ValueTask DisposeAsync()
    {
        _turn?.Cancel();
        try
        {
            await js.InvokeVoidAsync("pulot.cancelSpeech");
            await js.InvokeVoidAsync("pulot.stopMic");
        }
        catch (Exception ex) when (ex is JSDisconnectedException or ObjectDisposedException or TaskCanceledException) { }
        _self?.Dispose();
    }
}
