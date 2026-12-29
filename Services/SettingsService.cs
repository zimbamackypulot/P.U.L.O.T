using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Pulot.Services;

public enum SttEngine { Auto, WebSpeech, Gemini }

public sealed record PulotSettings
{
    public const string DefaultModel = "gemini-3.5-flash-lite";

    [JsonIgnore] public string ApiKey { get; set; } = "";   // never serialized in clear text
    public string ProtectedApiKey { get; set; } = "";
    public string Model { get; set; } = DefaultModel;
    public double Pitch { get; set; } = 1.2;
    public double Rate { get; set; } = 1.05;
    public string VoiceName { get; set; } = "";
    public string SttLanguage { get; set; } = "fil-PH";
    public SttEngine SttEngine { get; set; } = SttEngine.Auto;
    public bool VoiceBargeIn { get; set; } = true;
}

public sealed record ChatMessage(string Role, string Text) // Role: "user" | "model"
{
    public const string User = "user";
    public const string Model = "model";
}

/// <summary>Settings and short-term memory, stored per Windows user. The API key is DPAPI-encrypted.</summary>
public sealed class SettingsService
{
    private const int MemoryLimit = 20; // 10 exchanges
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _settingsPath;
    private readonly string _memoryPath;
    private readonly List<ChatMessage> _memory;

    public static string DefaultFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pulot");

    public PulotSettings Current { get; private set; }
    public IReadOnlyList<ChatMessage> Memory => _memory;

    public SettingsService(string folder)
    {
        Directory.CreateDirectory(folder);
        _settingsPath = Path.Combine(folder, "settings.json");
        _memoryPath = Path.Combine(folder, "memory.json");
        Current = Load<PulotSettings>(_settingsPath) ?? new PulotSettings();
        Current.ApiKey = Unprotect(Current.ProtectedApiKey);
        _memory = (Load<List<ChatMessage>>(_memoryPath) ?? new())
            .Select(m => m with { Text = Regex.Replace(m.Text, @"\s*(…|\.\.\.)\s*\(naputol\)", "") })
            .ToList();
    }

    public void Save(PulotSettings settings)
    {
        settings.ApiKey = settings.ApiKey.Trim();
        settings.Model = string.IsNullOrWhiteSpace(settings.Model) ? PulotSettings.DefaultModel : settings.Model.Trim();
        settings.ProtectedApiKey = Protect(settings.ApiKey);
        Current = settings;
        Write(_settingsPath, settings);
    }

    public void Remember(string userText, string reply)
    {
        _memory.Add(new ChatMessage(ChatMessage.User, userText));
        _memory.Add(new ChatMessage(ChatMessage.Model, reply));
        if (_memory.Count > MemoryLimit) _memory.RemoveRange(0, _memory.Count - MemoryLimit);
        Write(_memoryPath, _memory);
    }

    public void ClearMemory()
    {
        _memory.Clear();
        Write(_memoryPath, _memory);
    }

    private static T? Load<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null; }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; } // corrupt file: start fresh
    }

    private static void Write<T>(string path, T value)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
        File.Move(temp, path, overwrite: true);
    }

    private static string Protect(string plain) => plain.Length == 0 ? "" :
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));

    private static string Unprotect(string cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return "";
        try
        {
            return Encoding.UTF8.GetString(
                ProtectedData.Unprotect(Convert.FromBase64String(cipher), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return ""; }
    }
}
