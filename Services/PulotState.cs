namespace Pulot.Services;

public enum HudState { Idle, Listening, Thinking, Speaking }

public sealed class TranscriptLine(string role, string text)
{
    public string Role { get; } = role;
    public string Text { get; set; } = text;
}

/// <summary>Everything the HUD renders. Mutate, then call Notify().</summary>
public sealed class PulotState
{
    private const int TranscriptLimit = 40;
    private readonly List<TranscriptLine> _transcript = new();

    public HudState State { get; private set; } = HudState.Idle;
    public bool MicOn { get; set; }
    public double MicLevel { get; set; }
    public long? SttMs { get; set; }
    public long? LlmMs { get; set; }
    public string Interim { get; set; } = "";
    public string? Error { get; set; }
    public string? Notice { get; set; }
    public IReadOnlyList<TranscriptLine> Transcript => _transcript;

    public event Action? Changed;

    public void Enter(HudState state)
    {
        State = state;
        Notify();
    }

    /// <summary>The resting state between turns.</summary>
    public void Rest() => Enter(MicOn ? HudState.Listening : HudState.Idle);

    public TranscriptLine AddLine(string role, string text)
    {
        var line = new TranscriptLine(role, text);
        _transcript.Add(line);
        if (_transcript.Count > TranscriptLimit) _transcript.RemoveAt(0);
        Notify();
        return line;
    }

    public void RemoveLine(TranscriptLine line) => _transcript.Remove(line);

    public void Notify() => Changed?.Invoke();
}
