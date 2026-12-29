using Microsoft.AspNetCore.Components.WebView.Wpf;
using Microsoft.Extensions.FileProviders;

namespace Pulot;

/// <summary>Serves wwwroot from inside the assembly, so the published .exe needs no loose files.</summary>
public sealed class PulotWebView : BlazorWebView
{
    public override IFileProvider CreateFileProvider(string contentRootDir) =>
        new CompositeFileProvider(
            new ManifestEmbeddedFileProvider(typeof(PulotWebView).Assembly, "wwwroot"),
            base.CreateFileProvider(contentRootDir));
}
