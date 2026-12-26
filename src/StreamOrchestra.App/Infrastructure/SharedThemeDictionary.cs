using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;

namespace StreamOrchestra.App.Infrastructure;

public sealed class SharedThemeDictionary : ResourceDictionary
{
    private static readonly Uri ThemeUri = new("/StreamOrchestra.App;component/Themes/Theme.xaml", UriKind.Relative);
    private static readonly object LoadGate = new();
    private static readonly ConditionalWeakTable<Dispatcher, ThemeCache> Themes = new();

    public SharedThemeDictionary()
    {
        var cache = Themes.GetOrCreateValue(Dispatcher.CurrentDispatcher);
        MergedDictionaries.Add(cache.Theme);
    }

    internal static int GetLoadCount(Dispatcher dispatcher) =>
        Themes.TryGetValue(dispatcher, out var cache) ? cache.LoadCount : 0;

    // Only the owning dispatcher loads its dictionary, including in STA hosts without an Application.
    private sealed class ThemeCache
    {
        private ResourceDictionary? _theme;

        public int LoadCount { get; private set; }

        public ResourceDictionary Theme => _theme ??= LoadTheme();

        private ResourceDictionary LoadTheme()
        {
            ResourceDictionary theme;
            lock (LoadGate)
            {
                theme = (ResourceDictionary)Application.LoadComponent(ThemeUri);
            }

            LoadCount++;
            return theme;
        }
    }
}
