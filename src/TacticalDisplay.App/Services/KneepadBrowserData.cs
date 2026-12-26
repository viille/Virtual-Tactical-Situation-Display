using System.IO;
using Microsoft.Web.WebView2.Core;

namespace TacticalDisplay.App.Services;

/// <summary>The cookies and other data that web pages in the kneepad have stored.</summary>
internal static class KneepadBrowserData
{
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Only the browser itself can clear its data safely, also when no page is open. It needs a window, but shows nothing in it.
    /// </summary>
    public static async Task ClearAsync(string folder, nint window)
    {
        if (!Directory.Exists(folder)) return;
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: folder).WaitAsync(TimeLimit);
        var controller = await environment.CreateCoreWebView2ControllerAsync(window).WaitAsync(TimeLimit);
        try
        {
            controller.IsVisible = false;
            await controller.CoreWebView2.Profile.ClearBrowsingDataAsync().WaitAsync(TimeLimit);
        }
        finally
        {
            controller.Close();
        }
    }
}
