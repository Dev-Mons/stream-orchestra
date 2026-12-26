using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml.Linq;
using StreamOrchestra.App.Infrastructure;

namespace StreamOrchestra.Tests;

public sealed class ThemeResourceTests
{
    [Fact]
    public Task NamedStaticResourcesResolveEvenInInactiveTemplatesAndTriggers() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            var theme = new SharedThemeDictionary();
            var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "..", "..", "..", "..", "StreamOrchestra.App", "Themes"));
            const string prefix = "{StaticResource ";
            foreach (var file in Directory.EnumerateFiles(folder, "*.xaml", SearchOption.AllDirectories))
            {
                var document = XDocument.Load(file, LoadOptions.SetLineInfo);
                foreach (var attribute in document.Descendants().Attributes())
                {
                    var value = attribute.Value.Trim();
                    if (!value.StartsWith(prefix, StringComparison.Ordinal) || !value.EndsWith('}'))
                        continue;

                    var key = value[prefix.Length..^1].Trim();
                    if (key.StartsWith('{')) continue; // Type and system keys are resolved by WPF.
                    Assert.True(theme[key] != null,
                        $"{file}:{((System.Xml.IXmlLineInfo)attribute).LineNumber} missing {key}");
                }
            }
            return Task.CompletedTask;
        });

    [Fact]
    public Task MergedResourcesResolveWithoutCollisionsImplicitStylesOrMutableBrushes() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            var theme = Assert.Single(new SharedThemeDictionary().MergedDictionaries);
            var origins = new Dictionary<object, Uri>();
            Visit(theme, origins);
            Assert.Contains("Button.Base", origins.Keys);
            Assert.Contains("TextBox.Default", origins.Keys);
            Assert.Contains("Menu.TopBar", origins.Keys);
            return Task.CompletedTask;
        });

    private static Uri SourceOf(ResourceDictionary dictionary)
    {
        var baseUri = ((IUriContext)dictionary).BaseUri;
        return dictionary.Source == null ? baseUri : new Uri(baseUri, dictionary.Source);
    }

    private static void Visit(ResourceDictionary dictionary, Dictionary<object, Uri> origins)
    {
        var source = SourceOf(dictionary);
        foreach (var key in dictionary.Keys)
        {
            // Force deferred BAML entries, including BasedOn and static setter references.
            var value = dictionary[key];
            Assert.NotNull(value);
            Assert.False(key is Type && value is Style, $"Global implicit style {key} in {source}");
            if (value is SolidColorBrush brush)
                Assert.True(brush.IsFrozen, $"Mutable brush {key} in {source}");

            // A control may import the same token file for standalone StaticResource resolution.
            if (!origins.TryAdd(key, source))
            {
                Assert.True(source == origins[key] && source.AbsolutePath.Contains("/Themes/Tokens/")
                    && value is not Style, $"Duplicate key {key} in {origins[key]} and {source}");
            }
        }

        var siblings = new HashSet<Uri>();
        foreach (var child in dictionary.MergedDictionaries)
        {
            if (child.Source != null)
                Assert.True(siblings.Add(SourceOf(child)), $"Repeated import {child.Source} in {source}");
            Visit(child, origins);
        }
    }

    [Fact]
    public Task ProtectedColorsAndSlotIdentitiesMatchExactly() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            var theme = new SharedThemeDictionary();
            Assert.Equal("#FF09090B", ColorOf(theme, "Brush.Surface.Video").ToString());
            Assert.Equal("#FF151518", ColorOf(theme, "Brush.Surface.Disabled").ToString());
            Assert.Equal("#FFF4F4F5", ColorOf(theme, "Brush.Text.Primary").ToString());
            Assert.Equal("#FF09090B", ColorOf(theme, "Brush.Text.OnPrimary").ToString());
            Assert.Equal("#FFFFFFFF", ColorOf(theme, "Brush.Text.OnAccent").ToString());
            Assert.Equal("#FFF4F4F5", ColorOf(theme, "Brush.Action.Primary").ToString());

            string[] slots =
            [
                "7A9EC4", "C97B7E", "6FA88B", "CBB06A", "9E87C2", "6AAAB8", "C9946B", "89B387",
                "B688B0", "5E997F", "6E99B8", "C97F6B", "9A9AA3", "5EA39B", "C48A92", "8A84C4"
            ];
            for (var i = 0; i < slots.Length; i++)
                Assert.Equal("#FF" + slots[i], ColorOf(theme, $"Slot.{i + 1:00}").ToString());
            return Task.CompletedTask;
        });

    [Fact]
    public Task TextAndInputBordersMeetMinimumContrast() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            var theme = new SharedThemeDictionary();
            Check("Brush.Text.OnPrimary", "Brush.Action.Primary", 4.5);
            Check("Brush.Text.OnAccent", "Brush.Action.Danger", 4.5);
            foreach (var surface in new[] { "Window", "Dialog", "Card", "Input" })
            {
                Check("Brush.Text.Primary", $"Brush.Surface.{surface}", 4.5);
                Check("Brush.Text.Secondary", $"Brush.Surface.{surface}", 4.5);
                Check("Brush.Text.Muted", $"Brush.Surface.{surface}", 4.5);
            }
            Check("Brush.Border.Input", "Brush.Surface.Input", 3.0);
            return Task.CompletedTask;

            void Check(string foreground, string background, double minimum)
            {
                var a = Luminance(ColorOf(theme, foreground));
                var b = Luminance(ColorOf(theme, background));
                var ratio = (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
                Assert.True(ratio >= minimum, $"{foreground} on {background}: {ratio:F3} < {minimum}");
            }
        });

    private static Color ColorOf(ResourceDictionary theme, string key)
    {
        var brush = Assert.IsType<SolidColorBrush>(theme[key]);
        Assert.Equal(1.0, brush.Opacity);
        Assert.Equal(byte.MaxValue, brush.Color.A);
        return brush.Color;
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }
}
