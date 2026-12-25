using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

internal static class RuntimeLayout
{
    public static LayoutPreset Grid(int count, string? name = null, string? id = null)
    {
        if (count is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(count));
        var columns = (int)Math.Ceiling(Math.Sqrt(count));
        var rows = (count + columns - 1) / columns;
        return new LayoutPreset
        {
            Id = id ?? $"grid:{count}", Name = name ?? $"임시 {count}화면",
            SlotCount = count, GridColumns = columns, GridRows = rows,
            Slots = Enumerable.Range(0, count).Select(i =>
            {
                var row = i / columns;
                var cells = Math.Min(columns, count - row * columns);
                return new LayoutSlot
                {
                    SlotId = i + 1, Left = (double)(i % columns) / cells, Top = (double)row / rows,
                    Width = 1d / cells, Height = 1d / rows,
                    X = i % columns, Y = row, W = 1, H = 1
                };
            }).ToArray()
        };
    }

    public static LayoutPreset Start(LayoutPresetService storage, int count)
    {
        var name = count switch { 1 => "1화면", 2 => "2분할", 4 => "2×2", _ => throw new ArgumentOutOfRangeException(nameof(count)) };
        var saved = storage.LoadCustomLayouts();
        var layout = Grid(count, name, LayoutPresetService.CreateCustomLayoutId(name, saved));
        storage.SaveCustomLayouts([.. saved, layout]);
        return layout;
    }

    // Keep each browser with its physical slot. Only the template's positions change owners.
    public static LayoutPreset Bind(LayoutPreset template, IReadOnlyList<int> ids)
    {
        if (ids.SequenceEqual(template.Slots.Select(s => s.SlotId))) return template;
        if (ids.Count != template.Slots.Count || ids.Any(i => i is < 1 or > 16) || ids.Distinct().Count() != ids.Count)
            throw new ArgumentException("Invalid slot mapping.", nameof(ids));

        return new LayoutPreset
        {
            Id = $"slots:{string.Join(',', ids)}:{template.Id}", Name = template.Name,
            GridColumns = template.GridColumns, GridRows = template.GridRows,
            ColumnWeights = template.ColumnWeights, RowWeights = template.RowWeights, SlotCount = ids.Count,
            Slots = template.Slots.Select((s, i) => new LayoutSlot
            {
                SlotId = ids[i], X = s.X, Y = s.Y, W = s.W, H = s.H,
                Left = s.Left, Top = s.Top, Width = s.Width, Height = s.Height
            }).ToArray()
        };
    }

    public static IReadOnlyList<LayoutPreset> ForRestore(IReadOnlyList<LayoutPreset> saved, string? id)
    {
        if (saved.Count == 0 || id is null || saved.Any(l => l.Id == id)) return saved;
        var parts = id.Split(':', 3);
        var mapped = parts.Length == 3 && parts[0] == "slots";
        var key = mapped ? parts[2] : id;
        var template = saved.FirstOrDefault(l => l.Id == key);
        if (template is null && key.StartsWith("grid:", StringComparison.Ordinal) &&
            int.TryParse(key[5..], out var n) && n is >= 1 and <= 16) template = Grid(n);
        if (template is null) return saved;
        if (mapped)
        {
            var ids = parts[1].Split(',').Select(v => int.TryParse(v, out var i) ? i : 0).ToArray();
            if (ids.Length != template.Slots.Count || ids.Any(i => i is < 1 or > 16) || ids.Distinct().Count() != ids.Length)
                return saved;
            template = Bind(template, ids);
        }
        return [.. saved, template];
    }
}
