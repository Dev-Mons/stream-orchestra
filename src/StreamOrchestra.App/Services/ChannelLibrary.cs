using System.IO;
using System.Text.Json;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

// The original favorites array remains the ordered source of channel data.
// Lists reference stable favorite IDs so renaming a participant keeps memberships.
internal sealed class ChannelLibrary
{
    public const string All = "고정 채널";
    public const string Waiting = "대기 목록";
    private sealed record Lists
    {
        public Dictionary<string, string[]> Groups { get; init; } = [];
        public string[] Alerts { get; init; } = [];
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly FavoriteStorageService storage;
    private readonly string path;
    private Lists lists;
    public IReadOnlyList<StreamEntry> Favorites { get; private set; }
    public IEnumerable<string> Names => [All, .. lists.Groups.Keys];

    public ChannelLibrary(FavoriteStorageService storage)
    {
        this.storage = storage;
        Favorites = storage.LoadFavorites();
        path = Path.Combine(storage.DataFolder, "channel-lists.json");
        var saved = JsonFileStorage.LoadSingle<Lists>(path, Options) ?? new();
        var ids = Favorites.Select(f => f.Id).ToHashSet();
        var groups = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { [Waiting] = [] };
        foreach (var (name, members) in saved.Groups ?? [])
            if (!string.IsNullOrWhiteSpace(name) && name != All)
                groups[name] = (members ?? []).Where(ids.Contains).Distinct().ToArray();
        lists = new Lists { Groups = groups, Alerts = (saved.Alerts ?? []).Where(ids.Contains).Distinct().ToArray() };
    }

    public bool AlertsEnabled(StreamEntry entry) => lists.Alerts.Contains(entry.Id);

    public IReadOnlyList<StreamEntry> Members(string name)
    {
        if (name == All) return Favorites;
        var byId = Favorites.ToDictionary(f => f.Id);
        return lists.Groups[name].Where(byId.ContainsKey).Select(id => byId[id]).ToArray();
    }

    public StreamEntry SaveChannel(string? existingId, string name, string address)
    {
        var input = address.Trim();
        if (SoopChannel.IsId(input)) input = SoopChannel.Play(input.ToLowerInvariant());
        var parsed = new StreamBatchService().Parse(input);
        if (parsed.Count != 1 || parsed[0].Url is not { } url)
            throw new ArgumentException("SOOP 채널 ID 또는 웹 주소를 입력하세요.");
        var key = SoopChannel.Id(url);
        if (Favorites.Any(f => f.Id != existingId && (key != null ? SoopChannel.Id(f.Url) == key : f.Url == url)))
            throw new ArgumentException("이미 고정한 채널입니다.");
        var old = existingId == null ? null : Favorites.Single(f => f.Id == existingId);
        var label = string.IsNullOrWhiteSpace(name) ? key ?? new StreamNavigationService().CreateDisplayName(url) : name.Trim();
        var entry = new StreamEntry
        {
            Id = old?.Id ?? FavoriteStorageService.CreateFavoriteId(label, Favorites),
            Name = label, Url = url, Memo = old?.Memo ?? "", LastUsedAt = old?.LastUsedAt ?? DateTimeOffset.Now,
            Platform = old?.Platform ?? (key == null ? "Web" : "SOOP")
        };
        if (old != null && AlertsEnabled(old) && SoopChannel.Id(old.Url) != key)
            SetAlerts([old], false);
        SaveFavorites(old == null ? [.. Favorites, entry] : Favorites.Select(f => f == old ? entry : f).ToArray());
        return entry;
    }

    public void SetAlerts(IEnumerable<StreamEntry> entries, bool enabled)
    {
        var ids = entries.Where(f => !enabled || SoopChannel.Id(f.Url) != null).Select(f => f.Id).ToArray();
        if (ids.Length == 0) throw new ArgumentException("공개 SOOP 채널에서 알림을 켤 수 있습니다.");
        Save(lists with { Alerts = enabled ? lists.Alerts.Union(ids).ToArray() : lists.Alerts.Except(ids).ToArray() });
    }

    public void CreateGroup(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name == All || lists.Groups.ContainsKey(name))
            throw new ArgumentException("사용하지 않은 묶음 이름을 입력하세요.");
        SetGroup(name, []);
    }

    public void DeleteGroup(string name)
    {
        if (name is All or Waiting) throw new ArgumentException("기본 목록은 삭제할 수 없습니다.");
        SetGroup(name, null);
    }

    public void Add(string name, IEnumerable<StreamEntry> entries) =>
        SetGroup(name, lists.Groups[name].Union(entries.Select(f => f.Id)).ToArray());

    public void Remove(string name, IEnumerable<StreamEntry> entries)
    {
        var ids = entries.Select(f => f.Id).ToHashSet();
        if (name != All)
        {
            SetGroup(name, lists.Groups[name].Except(ids).ToArray());
            return;
        }
        Save(lists with
        {
            Groups = lists.Groups.ToDictionary(g => g.Key, g => g.Value.Except(ids).ToArray(), StringComparer.OrdinalIgnoreCase),
            Alerts = lists.Alerts.Except(ids).ToArray()
        });
        SaveFavorites(Favorites.Where(f => !ids.Contains(f.Id)).ToArray());
    }

    public void Move(string name, StreamEntry entry, int delta)
    {
        var members = Members(name).ToList();
        var from = members.IndexOf(entry);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= members.Count) return;
        (members[from], members[to]) = (members[to], members[from]);
        if (name == All) SaveFavorites(members);
        else SetGroup(name, members.Select(f => f.Id).ToArray());
    }

    private void SetGroup(string name, string[]? ids)
    {
        var groups = new Dictionary<string, string[]>(lists.Groups, StringComparer.OrdinalIgnoreCase);
        if (ids == null) groups.Remove(name);
        else groups[name] = ids;
        Save(lists with { Groups = groups });
    }

    private void Save(Lists next)
    {
        JsonFileStorage.Save(path, next, Options);
        lists = next;
    }

    private void SaveFavorites(IReadOnlyList<StreamEntry> entries)
    {
        storage.SaveFavorites(entries);
        Favorites = entries;
    }
}
