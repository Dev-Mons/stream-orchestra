using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using StreamOrchestra.App.Infrastructure;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Views;

/// <summary>카드 오버레이의 용도.</summary>
public enum LayoutCardMode
{
    /// <summary>채널 드래그로 화면을 추가(N → N+1)할 때.</summary>
    Add,

    /// <summary>슬롯 제거 버튼으로 화면을 줄일(N → N-1) 때.</summary>
    Remove,

    /// <summary>전체 레이아웃 중 하나를 직접 선택해 화면 수와 배치를 함께 전환할 때.</summary>
    Switch
}

/// <summary>
/// 영상 영역 상단에 레이아웃 카드 리스트를 띄운다.
/// - 추가(Add): 탐색 패널에서 채널 드래그가 시작되면 N+1 템플릿 카드를 노출하고, 카드 위에 드롭하면 전환한다.
/// - 제거(Remove): 슬롯 제거 버튼을 누르면 N-1 템플릿 카드를 노출하고, 카드를 클릭하면 전환한다.
/// 직접 전환(Switch)은 모든 템플릿을 화면 수별로 묶어 한 번에 표시한다.
/// 모든 모드의 첫 번째에는 "아무것도 안 함"(취소) 카드가 들어간다(<see cref="CardChosen"/>의 template이 null).
/// </summary>
public sealed class LayoutCardPresenter
{
    private const uint SetWindowPosNoSize = 0x0001;
    private const uint SetWindowPosNoZOrder = 0x0004;
    private const uint SetWindowPosNoActivate = 0x0010;

    private readonly SharedThemeDictionary _theme = new();
    private readonly Popup _popup;
    private readonly Border _root;
    private readonly StackPanel _cardPanel;
    private readonly ScrollViewer _cardScroller;
    private readonly TextBlock _title;
    private readonly TextBlock _emptyMessage;
    private FrameworkElement? _placementTarget;
    private Rect _lastPlacementBounds = Rect.Empty;

    public LayoutCardPresenter()
    {
        _cardPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        _emptyMessage = new TextBlock
        {
            Text = "현재 화면 수에 맞는 레이아웃 템플릿이 없습니다.",
            Foreground = (Brush)_theme["Brush.Text.Secondary"],
            FontSize = (double)_theme["Font.Size.Body"],
            Margin = new Thickness(4, 8, 4, 8),
            Visibility = Visibility.Collapsed
        };

        _title = new TextBlock
        {
            Foreground = (Brush)_theme["Brush.Text.Primary"],
            FontSize = (double)_theme["Font.Size.Caption"],
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 8, 0)
        };

        var closeButton = new Button
        {
            Style = (Style)_theme["Button.Ghost.Compact"],
            Content = "닫기 (Esc)",
            ToolTip = "레이아웃 선택 닫기 (Esc)"
        };
        closeButton.Click += (_, _) => CardChosen?.Invoke(null, null);

        var headerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(closeButton, Dock.Right);
        headerRow.Children.Add(closeButton);
        headerRow.Children.Add(_title);

        _cardScroller = new ScrollViewer
        {
            Style = (Style)_theme["ScrollViewer.Dark"],
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _cardPanel
        };

        var contentPanel = new Grid { Margin = new Thickness(14, 10, 14, 12) };
        contentPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contentPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contentPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(headerRow, 0);
        Grid.SetRow(_emptyMessage, 1);
        Grid.SetRow(_cardScroller, 2);
        contentPanel.Children.Add(headerRow);
        contentPanel.Children.Add(_emptyMessage);
        contentPanel.Children.Add(_cardScroller);

        _root = new Border
        {
            Resources = _theme,
            Background = (Brush)_theme["Brush.Surface.Overlay"],
            BorderBrush = (Brush)_theme["Brush.Border.Subtle"],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = contentPanel
        };

        _root.SetValue(TextBlock.FontFamilyProperty, _theme["Font.Family.Default"]);

        _popup = new Popup
        {
            AllowsTransparency = true,
            Focusable = false,
            Placement = PlacementMode.Relative,
            PopupAnimation = PopupAnimation.Fade,
            StaysOpen = true,
            Child = _root
        };
    }

    /// <summary>
    /// 카드 선택 결과. template이 null이면 "아무것도 안 함"(취소)이다.
    /// 드래그 드롭이면 <paramref name="data"/>에 드롭 데이터가 들어오고, 클릭/키보드면 null이다.
    /// </summary>
    public event Action<LayoutPreset?, IDataObject?>? CardChosen;

    public bool IsOpen => _popup.IsOpen;

    public void Show(
        IReadOnlyList<LayoutPreset> candidates,
        FrameworkElement placementTarget,
        LayoutCardMode mode,
        string? selectedLayoutId = null,
        int? currentPlayingCount = null,
        string? preferredStreamName = null)
    {
        _cardPanel.Children.Clear();

        _title.Text = mode switch
        {
            LayoutCardMode.Remove => "삭제 후 전환할 레이아웃을 선택하세요",
            LayoutCardMode.Switch => string.IsNullOrWhiteSpace(preferredStreamName)
                ? "레이아웃 선택 · 화면 축소 시 앞쪽 방송부터 유지"
                : $"레이아웃 선택 · 축소 시 '{preferredStreamName}' 우선 유지",
            _ => "채널을 카드 위에 드롭하여 레이아웃 전환"
        };

        ConfigureCardLayout(mode);

        _emptyMessage.Visibility = candidates.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        _emptyMessage.Text = mode == LayoutCardMode.Switch
            ? "선택할 수 있는 레이아웃이 없습니다. 설정 → 레이아웃에서 먼저 생성하세요."
            : "현재 화면 수에 맞는 레이아웃 템플릿이 없습니다.";

        if (mode == LayoutCardMode.Switch)
        {
            BuildDirectSelectionCards(candidates, selectedLayoutId, currentPlayingCount);
        }
        else
        {
            // 첫 번째 카드는 항상 "아무것도 안 함"(취소) 카드.
            _cardPanel.Children.Add(CreateCancelCard());
            foreach (var template in candidates)
            {
                _cardPanel.Children.Add(CreateCard(template));
            }
        }

        SetPlacementTarget(placementTarget);
        _popup.HorizontalOffset = 0;
        _popup.VerticalOffset = 0;
        _popup.IsOpen = true;
        RefreshPlacement(force: true);
        QueueRefreshPlacement();

        // 직접 전환은 메인 창이 ESC와 전환 단축키를 계속 받도록 포커스를 옮기지 않는다.
        if (mode != LayoutCardMode.Switch &&
            _cardPanel.Children.Count > 0 && _cardPanel.Children[0] is Button firstCard)
        {
            firstCard.Focus();
        }
    }

    public void Hide()
    {
        _popup.IsOpen = false;
        _cardPanel.Children.Clear();
        SetPlacementTarget(null);
    }

    public void RefreshPlacement()
    {
        RefreshPlacement(force: true);
    }

    private void ConfigureCardLayout(LayoutCardMode mode)
    {
        var isDirectSelection = mode == LayoutCardMode.Switch;
        _cardPanel.Orientation = isDirectSelection
            ? Orientation.Vertical
            : Orientation.Horizontal;
        _cardScroller.HorizontalScrollBarVisibility = isDirectSelection
            ? ScrollBarVisibility.Disabled
            : ScrollBarVisibility.Auto;
        _cardScroller.VerticalScrollBarVisibility = isDirectSelection
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Disabled;
    }

    private void BuildDirectSelectionCards(
        IReadOnlyList<LayoutPreset> candidates,
        string? selectedLayoutId,
        int? currentPlayingCount)
    {
        foreach (var group in candidates.GroupBy(template => template.Slots.Count))
        {
            var section = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            section.Children.Add(new TextBlock
            {
                Text = $"{group.Key}화면",
                Foreground = (Brush)_theme["Brush.Text.Secondary"],
                FontSize = (double)_theme["Font.Size.Caption"],
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(4, 0, 0, 6)
            });

            var cards = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var template in group)
            {
                var isSelected = !string.IsNullOrWhiteSpace(selectedLayoutId) &&
                    template.Id.Equals(selectedLayoutId, StringComparison.OrdinalIgnoreCase);
                cards.Children.Add(CreateCard(template, isSelected, currentPlayingCount));
            }

            section.Children.Add(cards);
            _cardPanel.Children.Add(section);
        }
    }

    private Button CreateCancelCard()
    {
        var content = new StackPanel
        {
            Width = 110,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        content.Children.Add(new TextBlock
        {
            Text = "✕",
            Foreground = (Brush)_theme["Brush.Text.Primary"],
            FontSize = 28,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center
        });

        content.Children.Add(new TextBlock
        {
            Text = "아무것도 안 함",
            Foreground = (Brush)_theme["Brush.Text.Secondary"],
            FontSize = (double)_theme["Font.Size.Caption"],
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0)
        });

        var card = CreateCardShell(tag: null, content: content);
        card.ToolTip = "레이아웃을 변경하지 않습니다.";
        WireCard(card, template: null);
        return card;
    }

    private Button CreateCard(
        LayoutPreset template,
        bool isSelected = false,
        int? currentPlayingCount = null)
    {
        var content = new StackPanel { Width = 150 };

        content.Children.Add(LayoutPreviewBuilder.Build(template, 150, 84, showSlotNumbers: true));

        content.Children.Add(new TextBlock
        {
            Text = template.Name,
            Foreground = (Brush)_theme["Brush.Text.Primary"],
            FontSize = (double)_theme["Font.Size.Caption"],
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 8, 0, 0)
        });

        var displayedSlotCount = currentPlayingCount is null
            ? template.EffectiveSlotCount
            : template.Slots.Count;

        if (currentPlayingCount is null)
        {
            content.Children.Add(new TextBlock
            {
                Text = $"슬롯 {displayedSlotCount}개",
                Foreground = (Brush)_theme["Brush.Text.Muted"],
                FontSize = (double)_theme["Font.Size.Micro"],
                Margin = new Thickness(0, 2, 0, 0)
            });
        }

        if (currentPlayingCount is { } playingCount)
        {
            var targetCount = template.Slots.Count;
            var differenceText = playingCount > targetCount
                ? $"방송 {playingCount - targetCount}개 종료"
                : playingCount < targetCount
                    ? $"빈 화면 {targetCount - playingCount}개 추가"
                    : "현재 방송 유지";
            content.Children.Add(new TextBlock
            {
                Text = differenceText,
                Foreground = (Brush)_theme[playingCount > targetCount ? "Brush.Text.Warning" : "Brush.Text.Muted"],
                FontSize = (double)_theme["Font.Size.Micro"],
                Margin = new Thickness(0, 2, 0, 0)
            });
        }

        var card = CreateCardShell(template, content, isSelected);
        card.ToolTip = isSelected
            ? $"{template.Name} · 슬롯 {displayedSlotCount}개 · 현재 레이아웃"
            : $"{template.Name} · 슬롯 {displayedSlotCount}개";
        WireCard(card, template);
        return card;
    }

    // 편집기와 팝업 모두 Button의 입력 동작은 유지하고, 외형은 Card.Selectable에 맡긴다.
    internal static Button CreateCardShell(LayoutPreset? tag, UIElement content, bool isSelected = false)
    {
        var surface = new Border { Child = content };
        surface.SetResourceReference(FrameworkElement.StyleProperty, "Card.Selectable");
        surface.SetResourceReference(Border.PaddingProperty, "Thickness.8");
        Selector.SetIsSelected(surface, isSelected);
        if (isSelected)
        {
            surface.SetResourceReference(Border.BorderThicknessProperty, "Thickness.Focus");
        }

        if (tag is null)
        {
            surface.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Panel");
            surface.SetResourceReference(Border.BorderBrushProperty, "Brush.Border.Control");
        }

        var card = new Button
        {
            Tag = tag,
            Content = surface,
            Template = new ControlTemplate(typeof(Button))
            {
                VisualTree = new FrameworkElementFactory(typeof(ContentPresenter))
            },
            Cursor = Cursors.Hand,
            Focusable = true,
            IsTabStop = true
        };
        card.IsKeyboardFocusedChanged += (_, _) =>
        {
            if (card.IsKeyboardFocused)
            {
                surface.SetResourceReference(Border.BorderBrushProperty, "Brush.Border.Focus");
            }
            else
            {
                surface.ClearValue(Border.BorderBrushProperty);
            }
        };
        return card;
    }

    private void WireCard(Button card, LayoutPreset? template)
    {
        var surface = (Border)card.Content;
        var isSelected = Selector.GetIsSelected(surface);
        card.Margin = new Thickness(0, 0, 8, 0);
        card.AllowDrop = true;
        card.Click += (_, _) => CardChosen?.Invoke(template, null);
        card.DragEnter += (_, e) => OnCardDragOver(surface, e);
        card.DragOver += (_, e) => OnCardDragOver(surface, e);
        card.DragLeave += (_, _) => Selector.SetIsSelected(surface, isSelected);
        card.Drop += (_, e) =>
        {
            Selector.SetIsSelected(surface, isSelected);
            CardChosen?.Invoke(template, e.Data);
            e.Handled = true;
        };
    }

    private static void OnCardDragOver(Border surface, DragEventArgs e)
    {
        Selector.SetIsSelected(surface, true);
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void SetPlacementTarget(FrameworkElement? placementTarget)
    {
        if (ReferenceEquals(_placementTarget, placementTarget))
        {
            return;
        }

        if (_placementTarget is not null)
        {
            _placementTarget.SizeChanged -= PlacementTarget_Changed;
            _placementTarget.LayoutUpdated -= PlacementTarget_LayoutUpdated;
        }

        _placementTarget = placementTarget;
        _lastPlacementBounds = Rect.Empty;
        _popup.PlacementTarget = placementTarget;

        if (_placementTarget is not null)
        {
            _placementTarget.SizeChanged += PlacementTarget_Changed;
            _placementTarget.LayoutUpdated += PlacementTarget_LayoutUpdated;
        }
    }

    private void PlacementTarget_Changed(object sender, SizeChangedEventArgs e)
    {
        RefreshPlacement(force: false);
    }

    private void PlacementTarget_LayoutUpdated(object? sender, EventArgs e)
    {
        RefreshPlacement(force: false);
    }

    private void QueueRefreshPlacement()
    {
        _placementTarget?.Dispatcher.BeginInvoke(
            () => RefreshPlacement(force: true),
            DispatcherPriority.Render);
    }

    private void RefreshPlacement(bool force)
    {
        if (!_popup.IsOpen || _placementTarget is null)
        {
            return;
        }

        _root.Width = Math.Max(1, _placementTarget.ActualWidth);
        _root.MaxHeight = Math.Max(220, _placementTarget.ActualHeight * 0.72);

        var bounds = GetScreenBounds(_placementTarget);
        if (!force && !HasBoundsChanged(_lastPlacementBounds, bounds))
        {
            return;
        }

        _lastPlacementBounds = bounds;
        NudgePopupPlacement(_popup);
        SetPopupScreenPosition(_popup, bounds.TopLeft);
    }

    private static Rect GetScreenBounds(FrameworkElement element)
    {
        if (!element.IsVisible)
        {
            return Rect.Empty;
        }

        var topLeft = element.PointToScreen(new Point(0, 0));
        return new Rect(topLeft.X, topLeft.Y, element.ActualWidth, element.ActualHeight);
    }

    private static bool HasBoundsChanged(Rect previous, Rect current)
    {
        return previous.IsEmpty ||
               Math.Abs(previous.X - current.X) > 0.5 ||
               Math.Abs(previous.Y - current.Y) > 0.5 ||
               Math.Abs(previous.Width - current.Width) > 0.5 ||
               Math.Abs(previous.Height - current.Height) > 0.5;
    }

    private static void NudgePopupPlacement(Popup popup)
    {
        var offset = popup.HorizontalOffset;
        popup.HorizontalOffset = offset + 0.01;
        popup.HorizontalOffset = offset;
    }

    private static void SetPopupScreenPosition(Popup popup, Point screenPoint)
    {
        if (popup.Child is not { } child ||
            PresentationSource.FromVisual(child) is not HwndSource source ||
            source.Handle == IntPtr.Zero)
        {
            return;
        }

        SetWindowPos(
            source.Handle,
            IntPtr.Zero,
            (int)Math.Round(screenPoint.X),
            (int)Math.Round(screenPoint.Y),
            0,
            0,
            SetWindowPosNoSize | SetWindowPosNoZOrder | SetWindowPosNoActivate);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);
}
