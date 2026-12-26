using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using StreamOrchestra.App.Infrastructure;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Views;

public static class LayoutPreviewBuilder
{
    private static readonly Brush[] SlotBrushes = new Brush[16];
    private static readonly Brush VideoBrush;
    private static readonly Brush SlotBorderBrush;

    static LayoutPreviewBuilder()
    {
        var theme = new SharedThemeDictionary();
        VideoBrush = GetFrozenBrush("Brush.Surface.Video");
        SlotBorderBrush = GetFrozenBrush("Brush.Border.Subtle");
        for (var i = 0; i < SlotBrushes.Length; i++)
        {
            SlotBrushes[i] = GetFrozenBrush($"Slot.{i + 1:00}");
        }

        Brush GetFrozenBrush(string key)
        {
            var brush = (Brush)theme[key];
            if (!brush.IsFrozen)
            {
                brush.Freeze();
            }

            return brush;
        }
    }

    public static FrameworkElement Build(LayoutPreset layout, double width, double height, bool showSlotNumbers)
    {
        var surfaceWidth = Math.Max(120, layout.GridColumns * 72);
        var surfaceHeight = Math.Max(90, layout.GridRows * 54);
        var canvas = new Canvas
        {
            Width = surfaceWidth,
            Height = surfaceHeight,
            Background = VideoBrush
        };

        foreach (var slot in layout.Slots.OrderBy(slot => slot.SlotId))
        {
            var bounds = LayoutSlotBoundsCalculator.GetBounds(layout, slot);
            var border = new Border
            {
                Margin = new Thickness(3),
                Background = GetSlotBrush(slot.SlotId),
                BorderBrush = SlotBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Opacity = 0.88
            };

            if (showSlotNumbers)
            {
                border.Child = new TextBlock
                {
                    Text = slot.SlotId.ToString(),
                    Foreground = VideoBrush,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            Canvas.SetLeft(border, surfaceWidth * bounds.Left);
            Canvas.SetTop(border, surfaceHeight * bounds.Top);
            border.Width = Math.Max(1, surfaceWidth * bounds.Width);
            border.Height = Math.Max(1, surfaceHeight * bounds.Height);
            canvas.Children.Add(border);
        }

        return new Viewbox
        {
            Width = width,
            Height = height,
            Stretch = Stretch.Uniform,
            Child = canvas
        };
    }

    public static Brush GetSlotBrush(int slotId)
    {
        return SlotBrushes[(slotId - 1) % SlotBrushes.Length];
    }
}
