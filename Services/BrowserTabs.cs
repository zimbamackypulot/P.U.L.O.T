using System.Diagnostics;
using System.Windows.Automation;

namespace Pulot.Services;

/// <summary>Finds and closes Chrome tabs through Windows UI Automation (the same interface screen readers use).</summary>
public static class BrowserTabs
{
    public static List<AutomationElement> Find(string title)
    {
        var found = new List<AutomationElement>();
        var chromeIds = Process.GetProcessesByName("chrome").Select(p => p.Id).ToHashSet();
        var windows = AutomationElement.RootElement.FindAll(TreeScope.Children,
            new PropertyCondition(AutomationElement.ClassNameProperty, "Chrome_WidgetWin_1"));
        foreach (AutomationElement window in windows)
        {
            try
            {
                if (!chromeIds.Contains(window.Current.ProcessId)) continue;
                var tabs = window.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
                foreach (AutomationElement tab in tabs)
                {
                    // The class check skips tab-like controls inside web pages.
                    if (tab.Current.ClassName.Contains("Tab") &&
                        tab.Current.Name.Contains(title, StringComparison.OrdinalIgnoreCase))
                        found.Add(tab);
                }
            }
            catch (ElementNotAvailableException) { } // window closed while we looked
        }
        return found;
    }

    public static bool Close(AutomationElement tab)
    {
        try
        {
            var button = tab.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            // Pinned or very narrow tabs expose no close button.
            if (button is null || !button.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) return false;
            ((InvokePattern)pattern).Invoke();
            return true;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException) { return false; }
    }
}
