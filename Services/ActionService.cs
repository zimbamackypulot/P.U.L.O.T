using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pulot.Services;

/// <summary>
/// The things PULOT can do on this PC. Files are confined to the workspace folder, and every command
/// needs a click on "Yes": speech can be misheard and a model can be wrong or be steered by web text.
/// </summary>
public sealed class ActionService(IWindowService window, GeminiService gemini)
{
    private const int MaxCommandLength = 800; // the whole command must be readable in the prompt
    private const int MaxOutput = 4000;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);
    private static readonly string[] SafeToOpen = [".html", ".htm", ".txt", ".md", ".png", ".jpg", ".pdf"];

    public string Workspace { get; init; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PulotProjects");

    public static object[] Declarations { get; } =
    [
        Declare("open_app", "Open a program installed on the user's PC.", ("name", "string", "Program name, e.g. Chrome")),
        Declare("open_url", "Open a web page in the default browser.", ("url", "string", "Full https URL")),
        Declare("web_search", "Search Google: shows the results page in the user's browser and returns a summary.",
            ("query", "string", "Search query")),
        Declare("open_chrome", "Open Chrome signed in to one of the user's Chrome accounts, optionally on a website.",
            ("account", "string", "Profile name or email the user mentioned"),
            ("url", "string", "Full https URL, or empty for a new window")),
        Declare("play_youtube", "Play a song or video: opens the top YouTube result, which starts playing.",
            ("query", "string", "Song title and artist, or video topic")),
        Declare("close_tabs", "Close Chrome tabs whose title contains some text. The user approves first.",
            ("title", "string", "Part of the tab title, e.g. YouTube")),
        Declare("write_file", "Create or replace a text or code file in the project workspace.",
            ("path", "string", "Relative path, e.g. my-site/index.html"), ("content", "string", "Complete file content")),
        Declare("read_file", "Read a file from the project workspace.", ("path", "string", "Relative path")),
        Declare("list_files", "List the files in the project workspace."),
        Declare("open_project", "Show a workspace folder in VS Code (or Explorer), or open a finished page or document.",
            ("path", "string", "Relative path of a folder or file")),
        Declare("run_command", "Run a PowerShell command inside a workspace folder. The user must approve it first.",
            ("command", "string", "One short command"), ("folder", "string", "Relative folder, or . for the root")),
    ];

    private static object Declare(string name, string description, params (string Name, string Type, string Help)[] args)
    {
        if (args.Length == 0) return new { name, description };
        return new
        {
            name,
            description,
            parameters = new
            {
                type = "object",
                properties = args.ToDictionary(a => a.Name, a => new { type = a.Type, description = a.Help }),
                required = args.Select(a => a.Name).ToArray()
            }
        };
    }

    /// <summary>Runs one tool call. Failures come back as text so the model can explain or retry.</summary>
    public async Task<string> RunAsync(string tool, JsonElement args, CancellationToken ct)
    {
        string Arg(string key) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) ? v.ToString() : "";

        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Workspace);
        try
        {
            return tool switch
            {
                "open_app" => OpenApp(Arg("name")),
                "open_url" => OpenUrl(Arg("url")),
                "web_search" => await SearchAsync(Arg("query"), ct),
                "open_chrome" => OpenChrome(Arg("account"), Arg("url")),
                "play_youtube" => await PlayYouTubeAsync(Arg("query"), ct),
                "close_tabs" => await CloseTabsAsync(Arg("title"), ct),
                "write_file" => WriteFile(Arg("path"), Arg("content")),
                "read_file" => Truncate(File.ReadAllText(Resolve(Arg("path")))),
                "list_files" => ListFiles(),
                "open_project" => OpenProject(Arg("path")),
                "run_command" => await RunCommandAsync(Arg("command"), Arg("folder"), ct),
                _ => "Error: unknown tool " + tool
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or Win32Exception or GeminiException)
        {
            return "Error: " + ex.Message;
        }
    }

    private async Task<string> SearchAsync(string query, CancellationToken ct)
    {
        if (query.Trim().Length == 0) return "Error: nothing to search for.";
        OpenUrl("https://www.google.com/search?q=" + Uri.EscapeDataString(query));
        try { return "The results page is now open in the browser. Summary: " + await gemini.SearchAsync(query, ct); }
        catch (GeminiException ex)
        {
            return "Error: the results page is open in the browser, but you could not read it: " + ex.Message;
        }
    }

    private static readonly HttpClient Web = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>Video id of the first ordinary result on a YouTube results page.</summary>
    public static async Task<string?> TopVideoAsync(string query, CancellationToken ct)
    {
        try
        {
            var page = await Web.GetStringAsync(
                "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query), ct);
            var match = Regex.Match(page, "\"videoRenderer\":\\{\"videoId\":\"([\\w-]{11})\"");
            return match.Success ? match.Groups[1].Value : null;
        }
        catch (Exception ex) when (ex is HttpRequestException ||
                                   ex is TaskCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    private async Task<string> PlayYouTubeAsync(string query, CancellationToken ct)
    {
        if (query.Trim().Length == 0) return "Error: nothing to play.";
        var id = await TopVideoAsync(query, ct);
        if (id is null)
        {
            OpenUrl("https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query));
            return "Error: could not pick a video; the search results are open so the user can click one.";
        }
        return OpenUrl("https://www.youtube.com/watch?v=" + id);
    }

    private async Task<string> CloseTabsAsync(string title, CancellationToken ct)
    {
        if (title.Trim().Length < 2) return "Error: say which tabs, by part of their title.";
        var tabs = await Task.Run(() => BrowserTabs.Find(title.Trim()), ct);
        if (tabs.Count == 0) return "Error: no open Chrome tab has that in its title.";

        var names = string.Join("\n", tabs.Take(10).Select(t => "• " + t.Current.Name));
        if (!window.Confirm("PULOT: isara ang tabs?", $"Isasara ang {tabs.Count} tab:\n\n{names}"))
            return "The user declined to close the tabs.";
        ct.ThrowIfCancellationRequested();

        var closed = await Task.Run(() => tabs.Count(BrowserTabs.Close), ct);
        return closed == tabs.Count ? $"Closed {closed} tab(s)."
            : $"Error: closed {closed} of {tabs.Count} tabs; the rest have no close button.";
    }

    private static string ChromeData => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "User Data", "Local State");

    /// <summary>Chrome's own list of profiles: folder name, display name and signed-in email.</summary>
    public static List<(string Folder, string Name, string Email)> ChromeProfiles(string localState)
    {
        if (!File.Exists(localState)) return [];
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(localState));
            return doc.RootElement.GetProperty("profile").GetProperty("info_cache").EnumerateObject()
                .Select(p => (p.Name,
                    p.Value.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    p.Value.TryGetProperty("user_name", out var e) ? e.GetString() ?? "" : ""))
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return []; }
    }

    /// <summary>The single profile matching a spoken name or email; null if none or several do.</summary>
    public static string? MatchProfile(List<(string Folder, string Name, string Email)> profiles, string account)
    {
        var wanted = account.Trim();
        if (wanted.Length == 0) return null;
        var exact = profiles.Where(p => p.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase) ||
                                        p.Email.Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        var found = exact.Count > 0 ? exact : profiles.Where(p =>
            p.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase) ||
            p.Email.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        return found.Count == 1 ? found[0].Folder : null;
    }

    private static string OpenChrome(string account, string url)
    {
        var chrome = new[]
            {
                Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.LocalApplicationData
            }
            .Select(f => Path.Combine(Environment.GetFolderPath(f), "Google", "Chrome", "Application", "chrome.exe"))
            .FirstOrDefault(File.Exists);
        if (chrome is null) return "Error: Chrome is not installed.";

        var info = new ProcessStartInfo(chrome);
        var profiles = ChromeProfiles(ChromeData);
        var folder = MatchProfile(profiles, account);
        if (folder is null && account.Trim().Length > 0)
            return "Error: no single Chrome account matches. Ask which one: " +
                   string.Join(", ", profiles.Select(p => p.Name));
        if (folder is not null) info.ArgumentList.Add("--profile-directory=" + folder);

        if (url.Length > 0)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
                return "Error: only http and https links can be opened.";
            info.ArgumentList.Add(uri.AbsoluteUri);
        }
        Process.Start(info);
        return "Opened Chrome" + (folder is null ? "" : $" ({profiles.First(p => p.Folder == folder).Name})");
    }

    private string Resolve(string relative)
    {
        var root = Path.GetFullPath(Workspace);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var inside = full.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                     full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (!inside || relative.Contains(':')) throw new ArgumentException("Path must stay inside the project workspace.");
        return full;
    }

    private string WriteFile(string path, string content)
    {
        var full = Resolve(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (File.Exists(full)) File.Copy(full, full + ".bak", overwrite: true); // one step of undo
        File.WriteAllText(full, content);
        return "Saved " + full;
    }

    private string ListFiles()
    {
        var files = Directory.EnumerateFiles(Workspace, "*", new EnumerationOptions { RecurseSubdirectories = true })
            .Select(f => Path.GetRelativePath(Workspace, f))
            .Where(f => !f.Contains("node_modules") && !f.EndsWith(".bak"))
            .Take(100).ToArray();
        return files.Length == 0 ? "The workspace is empty." : string.Join('\n', files);
    }

    private string OpenProject(string path)
    {
        var full = Resolve(path);
        if (Directory.Exists(full))
        {
            var code = new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles }
                .Select(f => Path.Combine(Environment.GetFolderPath(f),
                    f == Environment.SpecialFolder.LocalApplicationData ? "Programs" : "", "Microsoft VS Code", "Code.exe"))
                .FirstOrDefault(File.Exists);
            if (code is null) Start(full);
            else Process.Start(new ProcessStartInfo(code) { ArgumentList = { full } });
            return "Opened " + full;
        }
        // Never "open" scripts or programs this way: that would run them without approval.
        if (!File.Exists(full) || !SafeToOpen.Contains(Path.GetExtension(full).ToLowerInvariant()))
            return "Error: only folders, web pages, documents and images can be opened.";
        Start(full);
        return "Opened " + full;
    }

    private static string OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            return "Error: only http and https links can be opened.";
        Start(uri.AbsoluteUri);
        return "Opened " + uri.AbsoluteUri;
    }

    private static string OpenApp(string name)
    {
        var target = FindApp(name);
        if (target is null) return $"Error: no installed program matches '{name}'.";
        Start(target);
        return "Opened " + Path.GetFileNameWithoutExtension(target);
    }

    /// <summary>Only Windows basics and Start Menu shortcuts, so the model cannot launch an arbitrary file.</summary>
    public static string? FindApp(string name)
    {
        var wanted = name.Trim().ToLowerInvariant();
        if (wanted.Length < 2) return null;
        switch (wanted)
        {
            case "notepad": return "notepad.exe";
            case "calculator" or "calc": return "calc.exe";
            case "paint": return "mspaint.exe";
            case "explorer" or "file explorer": return "explorer.exe";
            case "settings": return "ms-settings:";
        }
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        return new[] { Environment.SpecialFolder.CommonStartMenu, Environment.SpecialFolder.StartMenu }
            .Select(Environment.GetFolderPath)
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*.lnk", options))
            .Select(path => (path, label: Path.GetFileNameWithoutExtension(path).ToLowerInvariant()))
            .Where(a => a.label.Contains(wanted) && !a.label.Contains("uninstall"))
            .OrderBy(a => a.label == wanted ? 0 : 1).ThenBy(a => a.label.Length)
            .Select(a => a.path)
            .FirstOrDefault();
    }

    private static void Start(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    private async Task<string> RunCommandAsync(string command, string folder, CancellationToken ct)
    {
        if (command.Length is 0 or > MaxCommandLength)
            return $"Error: the command must be 1 to {MaxCommandLength} characters. Put long scripts in a file.";
        var directory = Resolve(folder.Length == 0 ? "." : folder);
        Directory.CreateDirectory(directory);

        if (!window.Confirm("PULOT: patakbuhin ang command?",
                $"Folder:\n{directory}\n\nCommand:\n{command}\n\nPindutin ang Yes lang kung naiintindihan mo ito."))
            return "The user declined to run this command. Do not try it again.";
        ct.ThrowIfCancellationRequested();

        var info = new ProcessStartInfo("powershell.exe")
        {
            WorkingDirectory = directory,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", command },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        using var process = Process.Start(info)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CommandTimeout);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            ct.ThrowIfCancellationRequested();
            return "Error: the command took over 2 minutes and was stopped.";
        }
        return Truncate($"Exit code {process.ExitCode}\n{await output}\n{await errors}");
    }

    private static string Truncate(string text) => text.Length <= MaxOutput ? text : text[..MaxOutput] + "\n…(truncated)";
}
