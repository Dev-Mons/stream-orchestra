namespace StreamOrchestra.App.Models;

/// <summary>단축키로 토글되는 화면 조작 동작.</summary>
public enum ShortcutAction
{
    /// <summary>화면 제거 모드(제거 버튼 표시).</summary>
    Remove,

    /// <summary>화면 교체 모드(드래그 오버레이 표시).</summary>
    Swap,

    /// <summary>전체 레이아웃 직접 선택기 열기/닫기.</summary>
    Switch,

    /// <summary>왼쪽 탐색(사이드바) 패널 열기/닫기 토글.</summary>
    ToggleExplorer,

    /// <summary>모든 화면의 볼륨을 0%로 내림(단발성).</summary>
    MuteAll,

    SyncMode,
    FocusView,
    Highlight
}

/// <summary>
/// 단축키로 쓰는 키 하나. Win32 가상 키 코드(<see cref="VirtualKey"/>)로 식별하며,
/// UI 표시용 이름(<see cref="Name"/>)을 함께 보관한다. ESC를 제외한 임의 키를 담을 수 있다.
/// </summary>
public sealed class ShortcutKey
{
    public int VirtualKey { get; init; }

    public string Name { get; init; } = "";

    public static ShortcutKey Create(int virtualKey, string name) =>
        new() { VirtualKey = virtualKey, Name = name };
}

/// <summary>각 화면 조작 동작에 어떤 키를 매핑할지 정의한다. 모든 동작은 서로 다른 키를 가져야 한다(순열).</summary>
public sealed record ShortcutSettings
{
    // Win32 가상 키 코드 기본값: Ctrl=0x11, Shift=0x10, Alt=0x12.
    public ShortcutKey RemoveKey { get; init; } = ShortcutKey.Create(0x11, "Ctrl");

    public ShortcutKey SwapKey { get; init; } = ShortcutKey.Create(0x10, "Shift");

    public ShortcutKey SwitchKey { get; init; } = ShortcutKey.Create(0x12, "Alt");

    // 사이드바 토글 기본값: Tab(0x09).
    public ShortcutKey ToggleExplorerKey { get; init; } = ShortcutKey.Create(0x09, "Tab");

    // 전체 볼륨 0% 기본값: M(0x4D).
    public ShortcutKey MuteAllKey { get; init; } = ShortcutKey.Create(0x4D, "M");

    public ShortcutKey SyncModeKey { get; init; } = ShortcutKey.Create(0x53, "S");

    internal ShortcutKey ResolveSyncModeKey()
    {
        // Older settings may already use S for another action, including focus or highlight.
        ReadOnlySpan<int> occupied = [FocusKey.VirtualKey, HighlightKey.VirtualKey];
        var key = SyncModeKey.VirtualKey;
        return key is not (0 or VkEscape) && IsAvailable(key, occupied)
            ? SyncModeKey
            : FirstAvailable("STYUIOPL", occupied);
    }

    private readonly ShortcutKey? focusKey;
    public ShortcutKey FocusKey
    {
        get => focusKey ?? FirstAvailable("FGHJKLU", [SyncModeKey.VirtualKey]);
        init => focusKey = value;
    }

    private readonly ShortcutKey? highlightKey;
    public ShortcutKey HighlightKey
    {
        get => highlightKey ?? FirstAvailable("HBPNKJLV", [SyncModeKey.VirtualKey, FocusKey.VirtualKey]);
        init => highlightKey = value;
    }

    private bool IsAvailable(int key, ReadOnlySpan<int> additionalKeys) =>
        key != RemoveKey.VirtualKey && key != SwapKey.VirtualKey &&
        key != SwitchKey.VirtualKey && key != ToggleExplorerKey.VirtualKey &&
        key != MuteAllKey.VirtualKey && !additionalKeys.Contains(key);

    private ShortcutKey FirstAvailable(string candidates, ReadOnlySpan<int> additionalKeys)
    {
        foreach (var key in candidates)
        {
            if (IsAvailable(key, additionalKeys)) return ShortcutKey.Create(key, key.ToString());
        }

        // A zero key triggers the existing invalid-permutation fallback during normalization.
        return ShortcutKey.Create(0, "");
    }

    /// <summary>지정한 동작에 매핑된 키를 돌려준다.</summary>
    public ShortcutKey GetKey(ShortcutAction action) => action switch
    {
        ShortcutAction.Remove => RemoveKey,
        ShortcutAction.Swap => SwapKey,
        ShortcutAction.Switch => SwitchKey,
        ShortcutAction.ToggleExplorer => ToggleExplorerKey,
        ShortcutAction.MuteAll => MuteAllKey,
        ShortcutAction.SyncMode => SyncModeKey,
        ShortcutAction.FocusView => FocusKey,
        ShortcutAction.Highlight => HighlightKey,
        _ => RemoveKey
    };

    /// <summary>지정한 가상 키 코드에 매핑된 동작을 돌려준다(없으면 null).</summary>
    public ShortcutAction? GetAction(int virtualKey)
    {
        if (virtualKey == 0)
        {
            return null;
        }

        if (RemoveKey.VirtualKey == virtualKey)
        {
            return ShortcutAction.Remove;
        }

        if (SwapKey.VirtualKey == virtualKey)
        {
            return ShortcutAction.Swap;
        }

        if (SwitchKey.VirtualKey == virtualKey)
        {
            return ShortcutAction.Switch;
        }

        if (ToggleExplorerKey.VirtualKey == virtualKey)
        {
            return ShortcutAction.ToggleExplorer;
        }

        if (MuteAllKey.VirtualKey == virtualKey)
        {
            return ShortcutAction.MuteAll;
        }

        if (SyncModeKey.VirtualKey == virtualKey) return ShortcutAction.SyncMode;
        if (FocusKey.VirtualKey == virtualKey) return ShortcutAction.FocusView;
        return HighlightKey.VirtualKey == virtualKey ? ShortcutAction.Highlight : null;
    }

    /// <summary>모든 동작이 서로 다른(0·ESC가 아닌) 키를 가지는 유효한 순열인지 검사한다.</summary>
    public bool IsValidPermutation()
    {
        int[] keys =
        [
            RemoveKey.VirtualKey,
            SwapKey.VirtualKey,
            SwitchKey.VirtualKey,
            ToggleExplorerKey.VirtualKey,
            MuteAllKey.VirtualKey,
            SyncModeKey.VirtualKey,
            FocusKey.VirtualKey,
            HighlightKey.VirtualKey
        ];

        if (keys.Any(virtualKey => virtualKey == 0 || virtualKey == VkEscape))
        {
            return false;
        }

        return keys.Distinct().Count() == keys.Length;
    }

    public ShortcutSettings With(ShortcutAction action, ShortcutKey key) => action switch
    {
        ShortcutAction.Remove => this with { RemoveKey = key },
        ShortcutAction.Swap => this with { SwapKey = key },
        ShortcutAction.Switch => this with { SwitchKey = key },
        ShortcutAction.ToggleExplorer => this with { ToggleExplorerKey = key },
        ShortcutAction.MuteAll => this with { MuteAllKey = key },
        ShortcutAction.SyncMode => this with { SyncModeKey = key },
        ShortcutAction.FocusView => this with { FocusKey = key },
        ShortcutAction.Highlight => this with { HighlightKey = key },
        _ => this
    };

    /// <summary>ESC(취소 전용) 가상 키 코드. 단축키로는 쓸 수 없다.</summary>
    public const int VkEscape = 0x1B;
}
