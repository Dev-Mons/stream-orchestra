using System.IO;
using System.Text;
using System.Text.Json;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

// This is the entire wire format. Local models, labels and URLs never enter the serializer.
internal sealed record SharedSlot(int SlotId, string? ChannelId, double Left, double Top, double Width, double Height)
{
    public LayoutSlot ToLayoutSlot() => new()
    {
        SlotId = SlotId, Left = Left, Top = Top, Width = Width, Height = Height, W = 1, H = 1
    };
}

internal sealed record PresetPreview(IReadOnlyList<SharedSlot> Slots, IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings)
{
    public bool CanApply => Errors.Count == 0 && Slots.Count is >= 1 and <= 16;

    public LayoutPreset Layout(string id, string name) => new()
    {
        Id = id, Name = name, GridColumns = 1, GridRows = 1, SlotCount = Slots.Count,
        Slots = Slots.Select(s => s.ToLayoutSlot()).ToArray()
    };
}

internal static class PresetShareService
{
    private const int MaxBytes = 65536;
    private sealed record ShareCode(int Version, IReadOnlyList<SharedSlot> Slots);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static (string Code, PresetPreview Preview) Export(LayoutPreset layout, WorkspacePreset workspace)
    {
        var urls = workspace.Slots.OfType<WorkspaceSlot>().GroupBy(s => s.SlotId)
            .ToDictionary(g => g.Key, g => g.Last().StreamUrl);
        var preview = Project(layout, urls, [], []);
        return (preview.CanApply ? JsonSerializer.Serialize(new ShareCode(1, preview.Slots), Json) : "", preview);
    }

    private static PresetPreview Project(LayoutPreset layout, Dictionary<int, string> urls,
        List<string> errors, List<string> warnings)
    {
        var slots = new List<SharedSlot>();
        foreach (var slot in layout.Slots)
        {
            var bounds = LayoutSlotBoundsCalculator.GetBounds(layout, slot);
            var url = urls.GetValueOrDefault(slot.SlotId);
            var id = SoopChannel.Id(url);
            if (id == null && !string.IsNullOrWhiteSpace(url) && url != "about:blank")
                warnings.Add($"{slot.SlotId}번 · 지원하지 않는 주소를 제외했습니다.");
            slots.Add(new(slot.SlotId, id, bounds.Left, bounds.Top, bounds.Width, bounds.Height));
        }
        return Validate(slots, errors, warnings);
    }

    public static string ReadFile(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > MaxBytes) throw new InvalidDataException("64KB 이하의 JSON 파일을 선택하세요.");
        using var reader = new StreamReader(file, Utf8, detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd().TrimStart('\uFEFF');
    }

    public static PresetPreview Preview(string input, IReadOnlyList<LayoutPreset> knownLayouts)
    {
        if (input.Length > MaxBytes || Encoding.UTF8.GetByteCount(input) > MaxBytes)
            return Invalid("공유 코드가 64KB를 초과합니다.");
        try
        {
            using var document = JsonDocument.Parse(input, new JsonDocumentOptions
            {
                MaxDepth = 16, AllowDuplicateProperties = false
            });
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                if (root.GetArrayLength() != 1) return Invalid("이전 프리셋은 하나씩 가져오세요.");
                root = root[0];
            }
            if (root.ValueKind != JsonValueKind.Object) return Invalid("공유 코드 형식이 올바르지 않습니다.");
            if (!root.TryGetProperty("version", out var version))
                return root.TryGetProperty("layoutId", out _) ? Legacy(root, knownLayouts) : Invalid("형식 버전 누락");
            if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number))
                return Invalid("지원하지 않는 버전입니다.");
            if (number == 0) return Legacy(root, knownLayouts);
            if (number != 1) return Invalid("지원하지 않는 버전입니다.");
            if (!root.TryGetProperty("slots", out var entries) || entries.ValueKind != JsonValueKind.Array)
                return Invalid("슬롯 목록 누락 또는 형식 오류");

            List<string> errors = [];
            if (root.EnumerateObject().Any(p => p.Name is not ("version" or "slots")))
                errors.Add("지원하지 않는 필드가 있습니다.");
            var slots = new List<SharedSlot>();
            if (entries.GetArrayLength() > 16) errors.Add($"16칸 초과 · 전체 {entries.GetArrayLength()}칸");
            var index = 0;
            foreach (var item in entries.EnumerateArray().Take(16))
            {
                index++;
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("slotId", out var slotId) ||
                    slotId.ValueKind != JsonValueKind.Number || !slotId.TryGetInt32(out var id) ||
                    !Coordinate(item, "left", out var left) || !Coordinate(item, "top", out var top) ||
                    !Coordinate(item, "width", out var width) || !Coordinate(item, "height", out var height))
                {
                    errors.Add($"{index}번째 · 슬롯 번호 또는 위치 누락·형식 오류");
                    continue;
                }
                if (item.EnumerateObject().Any(p => p.Name is not
                    ("slotId" or "channelId" or "left" or "top" or "width" or "height")))
                    errors.Add($"{index}번째 · 지원하지 않는 필드");
                string? channel = null;
                if (!item.TryGetProperty("channelId", out var value))
                    errors.Add($"{index}번째 · 채널 ID 누락 (빈 칸은 null)");
                else if (value.ValueKind == JsonValueKind.String && SoopChannel.IsId(value.GetString()!))
                    channel = value.GetString()!.ToLowerInvariant();
                else if (value.ValueKind != JsonValueKind.Null)
                    errors.Add($"{index}번째 · 지원하지 않는 채널 ID");
                slots.Add(new(id, channel, left, top, width, height));
            }
            return Validate(slots, errors, []);
        }
        catch (JsonException) { return Invalid("손상된 JSON 또는 중복된 필드입니다."); }
        catch (InvalidOperationException) { return Invalid("공유 코드의 값이 올바르지 않습니다."); }
    }

    private static bool Coordinate(JsonElement item, string field, out double value)
    {
        value = 0;
        return item.TryGetProperty(field, out var property) && property.ValueKind == JsonValueKind.Number &&
            property.TryGetDouble(out value) && double.IsFinite(value);
    }

    // Older local workspaces have layoutId and streamUrl, but no embedded geometry.
    private static PresetPreview Legacy(JsonElement root, IReadOnlyList<LayoutPreset> layouts)
    {
        if (!root.TryGetProperty("layoutId", out var key) || key.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("slots", out var entries) || entries.ValueKind != JsonValueKind.Array)
            return Invalid("이전 형식의 레이아웃 또는 슬롯 목록 누락");
        if (entries.GetArrayLength() == 0) return Invalid("이전 프리셋의 슬롯이 누락되었습니다.");
        if (entries.GetArrayLength() > 16) return Invalid("이전 프리셋이 16칸을 초과합니다.");
        var layout = RuntimeLayout.ForRestore(layouts, key.GetString()).FirstOrDefault(l => l.Id == key.GetString());
        if (layout == null) return Invalid("이전 형식의 레이아웃이 이 PC에 없습니다. 보낸 PC에서 공유 코드로 내보내세요.");
        List<string> errors = [];
        List<string> warnings = ["이전 형식 · 이 PC의 레이아웃을 사용하고 개인 설정은 제외합니다."];
        var urls = new Dictionary<int, string>();
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("slotId", out var slotId) ||
                slotId.ValueKind != JsonValueKind.Number || !slotId.TryGetInt32(out var id) || id is < 1 or > 16 ||
                !entry.TryGetProperty("streamUrl", out var url) || url.ValueKind != JsonValueKind.String)
                return Invalid("이전 형식의 슬롯 번호 또는 주소 누락·오류");
            if (!urls.TryAdd(id, url.GetString()!)) errors.Add($"{id}번 · 중복 슬롯");
        }
        foreach (var slot in layout.Slots.Where(s => !urls.ContainsKey(s.SlotId)))
            warnings.Add($"{slot.SlotId}번 · 누락된 슬롯을 비웁니다.");
        return Project(layout, urls, errors, warnings);
    }

    private static PresetPreview Validate(IReadOnlyList<SharedSlot> slots, List<string> errors, List<string> warnings)
    {
        if (slots.Count is < 1 or > 16) errors.Add("슬롯은 1~16칸이어야 합니다.");
        var ids = new HashSet<int>();
        var channels = new HashSet<string>();
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (slot.SlotId is < 1 or > 16) errors.Add($"{i + 1}번째 · 슬롯 번호가 1~16 범위를 벗어났습니다.");
            else if (!ids.Add(slot.SlotId)) errors.Add($"{slot.SlotId}번 · 중복 슬롯");
            if (!LayoutSlotBoundsCalculator.IsValidExplicitBounds(slot.ToLayoutSlot()) ||
                slot.Left + slot.Width > 1 + 1e-12 || slot.Top + slot.Height > 1 + 1e-12)
                errors.Add($"{slot.SlotId}번 · 지원하지 않는 위치 또는 크기");
            else if (slots.Take(i).Any(other => Overlaps(slot, other)))
                errors.Add($"{slot.SlotId}번 · 다른 슬롯과 위치가 겹칩니다.");
            if (slot.ChannelId == null) warnings.Add($"{slot.SlotId}번 · 빈 칸");
            else if (!channels.Add(slot.ChannelId)) warnings.Add($"{slot.SlotId}번 · 중복 채널");
        }
        return new(slots, errors, warnings);
    }

    private static bool Overlaps(SharedSlot a, SharedSlot b) =>
        Math.Min(a.Left + a.Width, b.Left + b.Width) - Math.Max(a.Left, b.Left) > 1e-12 &&
        Math.Min(a.Top + a.Height, b.Top + b.Height) - Math.Max(a.Top, b.Top) > 1e-12;

    private static PresetPreview Invalid(string reason) => new([], [reason], []);
}
