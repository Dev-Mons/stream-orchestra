using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace StreamOrchestra.App.Views;

internal static class BrowserMenu
{
    public static CoreWebView2ContextMenuItem Command(CoreWebView2 core, string label,
        Dispatcher dispatcher, Action action)
    {
        var item = core.Environment.CreateContextMenuItem(label, null, CoreWebView2ContextMenuItemKind.Command);
        // A modal window must be opened after leaving the WebView2 callback.
        item.CustomItemSelected += (_, _) => dispatcher.BeginInvoke(action);
        return item;
    }
}
