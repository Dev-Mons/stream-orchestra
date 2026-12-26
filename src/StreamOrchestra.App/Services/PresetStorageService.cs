using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

public sealed class PresetStorageService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public PresetStorageService(string? dataFolder = null)
    {
        DataFolder = dataFolder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StreamOrchestra",
            "Data");

        Directory.CreateDirectory(DataFolder);
    }

    public string DataFolder { get; }

    public string WorkspacesFilePath => Path.Combine(DataFolder, "workspaces.json");

    public string AppStateFilePath => Path.Combine(DataFolder, "appstate.json");

    public IReadOnlyList<WorkspacePreset> LoadWorkspaces()
    {
        return NormalizeWorkspaces(JsonFileStorage.LoadList<WorkspacePreset>(WorkspacesFilePath, SerializerOptions));
    }

    public void SaveWorkspaces(IReadOnlyList<WorkspacePreset> workspaces)
    {
        JsonFileStorage.Save(WorkspacesFilePath, NormalizeWorkspaces(workspaces), SerializerOptions);
    }

    private sealed record LegacyState(StoredShortcuts? Shortcuts);
    private sealed record StoredShortcuts(ShortcutKey? FocusKey);

    public AppState? LoadAppState()
    {
        var appState = JsonFileStorage.LoadSingle<AppState>(AppStateFilePath, SerializerOptions);

        var legacyPath = Path.Combine(DataFolder, "focus-key.json");
        if (File.Exists(legacyPath) &&
            JsonFileStorage.LoadSingle<LegacyState>(AppStateFilePath, SerializerOptions)?.Shortcuts?.FocusKey is null)
        {
            try
            {
                if (JsonFileStorage.LoadSingle<ShortcutKey>(legacyPath, SerializerOptions) is { } key)
                    return NormalizeAppState(appState ?? new AppState(), key);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // An inaccessible legacy file must not block loading the session.
            }
        }
        return appState is null ? null : NormalizeAppState(appState);
    }

    public void SaveAppState(AppState appState)
    {
        JsonFileStorage.Save(AppStateFilePath, NormalizeAppState(appState), SerializerOptions);
    }

    public static string CreateWorkspaceId(string name, IReadOnlyCollection<WorkspacePreset> existingWorkspaces)
    {
        var normalizedCharacters = name.Trim()
            .ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '_')
            .ToArray();
        var baseId = string.Join(
            "_",
            new string(normalizedCharacters).Split('_', StringSplitOptions.RemoveEmptyEntries));

        if (string.IsNullOrWhiteSpace(baseId))
        {
            baseId = "workspace";
        }
        else
        {
            baseId = $"workspace_{baseId}";
        }

        var existingIds = existingWorkspaces
            .Select(workspace => workspace.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!existingIds.Contains(baseId))
        {
            return baseId;
        }

        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{baseId}_{suffix}";
            if (!existingIds.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private static IReadOnlyList<WorkspacePreset> NormalizeWorkspaces(IReadOnlyList<WorkspacePreset> workspaces)
    {
        IEnumerable<WorkspacePreset?> sourceWorkspaces = workspaces ?? [];
        var normalizedWorkspaces = new List<WorkspacePreset>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var workspace in sourceWorkspaces)
        {
            if (workspace is null)
            {
                continue;
            }

            normalizedWorkspaces.Add(NormalizeWorkspace(workspace, usedIds));
        }

        return normalizedWorkspaces;
    }

    private static AppState NormalizeAppState(AppState appState, ShortcutKey? legacyFocus = null)
    {
        return new AppState
        {
            Playback = appState.Playback?.Normalize() ?? new(),
            LastWorkspaceId = NormalizeOptionalText(appState.LastWorkspaceId),
            Window = appState.Window ?? new AppWindowState(),
            SelectedSlotId = NormalizeSelectedSlotId(appState.SelectedSlotId),
            LastSession = appState.LastSession is null
                ? null
                : NormalizeWorkspace(appState.LastSession, new HashSet<string>(StringComparer.OrdinalIgnoreCase)),
            IsExplorerPanelVisible = appState.IsExplorerPanelVisible,
            AreSlotUrlEditorsVisible = appState.AreSlotUrlEditorsVisible,
            AreSlotControlBarsAlwaysVisible = appState.AreSlotControlBarsAlwaysVisible,
            AudibleQualityKey = NormalizeQualityKey(appState.AudibleQualityKey, "original"),
            Shortcuts = NormalizeShortcuts(appState.Shortcuts, legacyFocus),
            AutoUpdate = NormalizeAutoUpdate(appState.AutoUpdate)
        };
    }

    private static ShortcutSettings NormalizeShortcuts(ShortcutSettings? shortcuts, ShortcutKey? legacyFocus)
    {
        shortcuts ??= new ShortcutSettings();

        var normalized = shortcuts with
        {
            RemoveKey = NormalizeShortcutKey(shortcuts.RemoveKey),
            SwapKey = NormalizeShortcutKey(shortcuts.SwapKey),
            SwitchKey = NormalizeShortcutKey(shortcuts.SwitchKey),
            ToggleExplorerKey = NormalizeShortcutKey(shortcuts.ToggleExplorerKey),
            MuteAllKey = NormalizeShortcutKey(shortcuts.MuteAllKey),
            SyncModeKey = NormalizeShortcutKey(shortcuts.SyncModeKey)
        };

        // Older settings may already use S for another action. Preserve those bindings.
        if (normalized.GetAction(normalized.SyncModeKey.VirtualKey) != ShortcutAction.SyncMode ||
            normalized.SyncModeKey.VirtualKey == ShortcutSettings.VkEscape)
        {
            var available = "STYUIO".First(key => normalized.GetAction(key) is null);
            normalized = normalized.With(ShortcutAction.SyncMode, ShortcutKey.Create(available, available.ToString()));
        }

        if (legacyFocus is not null)
        {
            var migrated = normalized with { FocusKey = NormalizeShortcutKey(legacyFocus) };
            if (migrated.IsValidPermutation()) normalized = migrated;
        }
        if (!normalized.IsValidPermutation()) normalized = new ShortcutSettings();

        // Freeze both computed defaults only after legacy bindings have settled.
        return normalized with
        {
            FocusKey = NormalizeShortcutKey(normalized.FocusKey),
            HighlightKey = NormalizeShortcutKey(normalized.HighlightKey)
        };
    }

    private static ShortcutKey NormalizeShortcutKey(ShortcutKey? key)
    {
        if (key is null)
        {
            return ShortcutKey.Create(0, "");
        }

        var name = string.IsNullOrWhiteSpace(key.Name) ? $"Key {key.VirtualKey}" : key.Name.Trim();
        return ShortcutKey.Create(key.VirtualKey, name);
    }

    private static string NormalizeQualityKey(string? qualityKey, string fallback)
    {
        return qualityKey?.Trim().ToLowerInvariant() switch
        {
            "q1440" => "q1440",
            "original" => "original",
            "hd4k" => "hd4k",
            "hd" => "hd",
            "sd" => "sd",
            _ => fallback
        };
    }

    private static WorkspacePreset NormalizeWorkspace(WorkspacePreset workspace, HashSet<string> usedIds)
    {
        var id = CreateUniqueWorkspaceId(workspace.Id, usedIds);
        var name = string.IsNullOrWhiteSpace(workspace.Name)
            ? "Imported Workspace"
            : workspace.Name.Trim();

        return new WorkspacePreset
        {
            Id = id,
            Name = name,
            LayoutId = workspace.LayoutId?.Trim() ?? "",
            Slots = workspace.Slots ?? [],
            Sync = SyncPresetNormalizationService.Normalize(workspace.Sync)
        };
    }

    private static AutoUpdateState NormalizeAutoUpdate(AutoUpdateState? autoUpdate)
    {
        if (autoUpdate is null)
        {
            return new AutoUpdateState();
        }

        return new AutoUpdateState
        {
            Enabled = autoUpdate.Enabled,
            SkippedVersion = NormalizeOptionalText(autoUpdate.SkippedVersion),
            LastCheckUtc = autoUpdate.LastCheckUtc
        };
    }

    private static string? NormalizeOptionalText(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static int? NormalizeSelectedSlotId(int? selectedSlotId)
    {
        return selectedSlotId is >= 1 and <= PlaybackTestPlanService.MaxSlotCount
            ? selectedSlotId
            : null;
    }

    private static string CreateUniqueWorkspaceId(string? requestedId, HashSet<string> usedIds)
    {
        var baseId = string.IsNullOrWhiteSpace(requestedId)
            ? "workspace_imported"
            : requestedId.Trim();

        if (usedIds.Add(baseId))
        {
            return baseId;
        }

        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{baseId}_{suffix}";
            if (usedIds.Add(candidate))
            {
                return candidate;
            }
        }
    }
}
