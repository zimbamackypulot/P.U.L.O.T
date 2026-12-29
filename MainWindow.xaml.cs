using System.IO;
using System.Net.Http;
using System.Windows;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Web.WebView2.Core;
using Pulot.Services;

namespace Pulot;

public partial class MainWindow : Window, IWindowService
{
    private const string AppOrigin = "https://0.0.0.0"; // BlazorWebView's virtual host on .NET 8

    public MainWindow()
    {
        InitializeComponent();

        // Open no larger than the screen; a borderless window would otherwise maximize over the taskbar.
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        MaxHeight = SystemParameters.MaximizedPrimaryScreenHeight;
        StateChanged += (_, _) => Frame.Padding = new Thickness(WindowState == WindowState.Maximized ? 7 : 5);

        var services = new ServiceCollection();
        services.AddWpfBlazorWebView();
        services.AddSingleton<IWindowService>(this);
        services.AddSingleton(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }); // GeminiService enforces its own idle timeout
        services.AddSingleton(new SettingsService(SettingsService.DefaultFolder));
        services.AddSingleton<GeminiService>();
        services.AddSingleton<ActionService>();
        services.AddScoped<PulotState>();
        services.AddScoped<VoiceController>(); // scoped: needs the WebView's IJSRuntime

        WebView.BlazorWebViewInitializing += OnWebViewInitializing;
        WebView.BlazorWebViewInitialized += OnWebViewInitialized;
        WebView.Services = services.BuildServiceProvider();
    }

    private void OnWebViewInitializing(object? sender, BlazorWebViewInitializingEventArgs e)
    {
        e.UserDataFolder = Path.Combine(SettingsService.DefaultFolder, "WebView2");
        e.EnvironmentOptions = new CoreWebView2EnvironmentOptions
        {
            // Lets the launch bark and TTS play before the first click.
            AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required"
        };
    }

    private void OnWebViewInitialized(object? sender, BlazorWebViewInitializedEventArgs e)
    {
        var core = e.WebView.CoreWebView2;
        core.Settings.IsNonClientRegionSupportEnabled = true; // CSS "app-region: drag" moves the window
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsZoomControlEnabled = false;

        // Grant the microphone to our own page only.
        core.PermissionRequested += (_, args) =>
        {
            if (args.PermissionKind == CoreWebView2PermissionKind.Microphone &&
                args.Uri.StartsWith(AppOrigin, StringComparison.OrdinalIgnoreCase))
            {
                args.State = CoreWebView2PermissionState.Allow;
            }
        };
    }

    void IWindowService.Minimize() => WindowState = WindowState.Minimized;

    void IWindowService.ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    void IWindowService.Close() => Close();

    // Default No, so an accidental Space or Enter never approves a command.
    bool IWindowService.Confirm(string title, string message) =>
        MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            == MessageBoxResult.Yes;
}
