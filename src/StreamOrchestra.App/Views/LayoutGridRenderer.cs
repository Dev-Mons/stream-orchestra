using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using StreamOrchestra.App.Infrastructure;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Views;

/// <summary>
/// 정적 <see cref="LayoutPreset"/> 템플릿을 실제 <see cref="StreamSlotView"/>를 담은 WPF 표면으로 렌더링한다.
/// 슬롯별 normalized bounds가 있으면 독립 좌표로 배치하고, 기존 grid 템플릿은 bounds로 변환해 호환한다.
/// </summary>
public static class LayoutGridRenderer
{
    public static FrameworkElement Build(
        LayoutPreset layout,
        IReadOnlyDictionary<int, StreamSlotView> slotsById)
    {
        var theme = new SharedThemeDictionary();
        var canvas = new LayoutCanvas
        {
            Resources = theme,
            Background = (Brush)theme["Brush.Surface.Video"],
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        var placements = canvas.Placements;

        foreach (var slot in layout.Slots.OrderBy(slot => slot.SlotId))
        {
            FrameworkElement child = slotsById.TryGetValue(slot.SlotId, out var slotView)
                ? PrepareSlotView(slotView)
                : CreateMissingSlotPlaceholder(slot.SlotId, theme);

            canvas.Children.Add(child);
            placements.Add((child, LayoutSlotBoundsCalculator.GetBounds(layout, slot)));
        }

        canvas.SizeChanged += (_, _) => canvas.Reflow();
        canvas.Loaded += (_, _) => canvas.Reflow();
        return canvas;
    }

    public static void SetFocus(FrameworkElement surface, int? slotId)
    {
        if (surface is LayoutCanvas canvas)
        {
            canvas.FocusedSlot = slotId;
            canvas.Reflow();
        }
    }

    private sealed class LayoutCanvas : Canvas
    {
        public List<(FrameworkElement Child, LayoutSlotBounds Bounds)> Placements { get; } = [];
        public int? FocusedSlot { get; set; }

        public void Reflow()
        {
            var count = Placements.Count - 1;
            if (count < 1 || !Placements.Any(p => p.Child is StreamSlotView s && s.SlotId == FocusedSlot))
            {
                ArrangeChildren(this, Placements);
                return;
            }

            var columns = (count + 4) / 5;
            var rows = (count + columns - 1) / columns;
            var main = columns == 1 ? .76 : .64;
            var index = 0;
            var focused = new List<(FrameworkElement, LayoutSlotBounds)>();
            foreach (var (child, _) in Placements)
            {
                if (child is StreamSlotView slot && slot.SlotId == FocusedSlot)
                {
                    focused.Add((child, new LayoutSlotBounds(0, 0, main, 1)));
                    continue;
                }

                var width = (1 - main) / columns;
                focused.Add((child, new LayoutSlotBounds(main + index % columns * width,
                    (index / columns) / (double)rows, width, 1d / rows)));
                index++;
            }
            ArrangeChildren(this, focused);
        }
    }

    private static StreamSlotView PrepareSlotView(StreamSlotView slotView)
    {
        RemoveFromCurrentParent(slotView);
        return slotView;
    }

    private static Border CreateMissingSlotPlaceholder(int slotId, ResourceDictionary theme)
    {
        return new Border
        {
            Style = (Style)theme["Card.Surface"],
            Margin = (Thickness)theme["Thickness.4"],
            Padding = (Thickness)theme["Thickness.0"],
            Child = new TextBlock
            {
                Text = $"{slotId}번 화면을 찾을 수 없습니다.",
                Foreground = (Brush)theme["Brush.Text.Primary"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private static void ArrangeChildren(
        FrameworkElement surface,
        IReadOnlyList<(FrameworkElement Child, LayoutSlotBounds Bounds)> placements)
    {
        var width = Math.Max(0, surface.ActualWidth);
        var height = Math.Max(0, surface.ActualHeight);
        foreach (var (child, bounds) in placements)
        {
            Canvas.SetLeft(child, width * bounds.Left);
            Canvas.SetTop(child, height * bounds.Top);
            child.Width = Math.Max(1, width * bounds.Width);
            child.Height = Math.Max(1, height * bounds.Height);
        }
    }

    private static void RemoveFromCurrentParent(FrameworkElement element)
    {
        switch (element.Parent)
        {
            case Panel panel:
                panel.Children.Remove(element);
                break;
            case Decorator decorator when ReferenceEquals(decorator.Child, element):
                decorator.Child = null;
                break;
            case ContentControl contentControl when ReferenceEquals(contentControl.Content, element):
                contentControl.Content = null;
                break;
        }
    }
}
