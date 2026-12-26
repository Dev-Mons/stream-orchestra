using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

internal sealed record PresetImport(PresetPreview Preview, string Name, string? OverwriteId);

internal static class PresetImportService
{
    public static WorkspacePreset[] Matches(IEnumerable<WorkspacePreset> existing, string name) =>
        existing.Where(p => string.Equals(p.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();

    public static string NewName(IEnumerable<WorkspacePreset> existing, string name)
    {
        var stem = string.IsNullOrWhiteSpace(name) ? "공유 프리셋" : name.Trim();
        var candidate = stem;
        for (var suffix = 2; Matches(existing, candidate).Length != 0; suffix++)
            candidate = $"{stem} ({suffix})";
        return candidate;
    }

    public static PreparedWorkspace SaveConfirmed(PresetImport request, PresetStorageService storage,
        LayoutPresetService layoutStorage)
    {
        var preview = request.Preview;
        var name = request.Name.Trim();
        if (!preview.CanApply || name.Length == 0) throw new InvalidOperationException("미리보기와 이름을 확인하세요.");
        var existing = storage.LoadWorkspaces();
        var matches = Matches(existing, name);
        if (request.OverwriteId == null ? matches.Length != 0 :
            matches.Length != 1 || matches[0].Id != request.OverwriteId)
            throw new InvalidOperationException("같은 이름의 프리셋을 확인하고 저장 방식을 다시 선택하세요.");

        var layouts = layoutStorage.LoadCustomLayouts();
        var layout = layouts.FirstOrDefault(l => SamePositions(l, preview));
        var addLayout = layout == null;
        if (layout == null)
        {
            var layoutName = $"{name} 배치";
            for (var n = 2; layouts.Any(l => string.Equals(l.Name, layoutName, StringComparison.OrdinalIgnoreCase)); n++)
                layoutName = $"{name} 배치 ({n})";
            layout = preview.Layout(LayoutPresetService.CreateCustomLayoutId(layoutName, layouts), layoutName);
        }

        // Only fresh local slots enter the normalizer. It assigns the receiver's profile groups.
        var workspace = new WorkspacePreset
        {
            Id = request.OverwriteId ?? PresetStorageService.CreateWorkspaceId(name, existing),
            Name = name,
            LayoutId = layout.Id,
            Slots = preview.Slots.Select(s => new WorkspaceSlot
            {
                SlotId = s.SlotId,
                StreamUrl = s.ChannelId == null ? "about:blank" : SoopChannel.Play(s.ChannelId),
                StreamName = s.ChannelId ?? "Empty"
            }).ToArray()
        };
        var normalized = new WorkspacePresetNormalizationService(new StreamNavigationService())
            .Normalize(workspace, [layout]);

        if (addLayout) layoutStorage.SaveCustomLayouts([.. layouts, layout]);
        try
        {
            storage.SaveWorkspaces(request.OverwriteId == null
                ? [.. existing, normalized]
                : existing.Select(p => p.Id == request.OverwriteId ? normalized : p).ToArray());
        }
        catch
        {
            if (addLayout) layoutStorage.SaveCustomLayouts(layouts);
            throw;
        }
        return new(normalized, layout);
    }

    private static bool SamePositions(LayoutPreset layout, PresetPreview preview) =>
        layout.Slots.Count == preview.Slots.Count && layout.Slots.Zip(preview.Slots).All(pair =>
            pair.First.SlotId == pair.Second.SlotId &&
            LayoutSlotBoundsCalculator.GetBounds(layout, pair.First) ==
                new LayoutSlotBounds(pair.Second.Left, pair.Second.Top, pair.Second.Width, pair.Second.Height));
}
