using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Views;

public partial class ChannelLibraryDialog : Window
{
    private readonly ChannelLibrary library;
    private readonly ChannelMonitor monitor;
    private readonly Func<IEnumerable<string>> openUrls;
    private readonly Action refresh;
    private string? editing;
    private Row[] rows = [];
    private string Group => CurrentGroup.SelectedItem as string ?? ChannelLibrary.All;
    private StreamEntry[] Selected => rows.Where(r => Rows.SelectedItems.Contains(r)).Select(r => r.Entry).ToArray();
    internal string[] Addresses { get; private set; } = [];
    internal ChannelBatch? LiveSelection { get; private set; }

    internal ChannelLibraryDialog(ChannelLibrary library, ChannelMonitor monitor, Func<IEnumerable<string>> openUrls,
        Action refresh, string initialAddress = "")
    {
        InitializeComponent();
        this.library = library;
        this.monitor = monitor;
        this.openUrls = openUrls;
        this.refresh = refresh;
        Address.Text = initialAddress;
        Message.Text = "SOOP 공개 채널을 자동 확인합니다. 확인 지연 중에도 선택한 주소를 열 수 있습니다.";
        LoadGroups(ChannelLibrary.All);
        monitor.Changed += UpdateStatus;
        Closed += (_, _) => monitor.Changed -= UpdateStatus;
        Loaded += (_, _) => { Address.Focus(); refresh(); };
    }

    private void LoadGroups(string name)
    {
        var names = library.Names.ToArray();
        Destination.ItemsSource = names.Skip(1);
        Destination.SelectedItem = name == ChannelLibrary.All ? ChannelLibrary.Waiting : name;
        CurrentGroup.ItemsSource = names;
        CurrentGroup.SelectedItem = name;
        LoadRows();
    }

    private void Group_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CurrentGroup.SelectedItem != null) LoadRows();
    }

    private void LoadRows(string? select = null)
    {
        DeleteGroup.IsEnabled = Group is not (ChannelLibrary.All or ChannelLibrary.Waiting);
        Remove.Content = Group == ChannelLibrary.All ? "고정 삭제" : "목록에서 빼기";
        rows = library.Members(Group).Select(f => new Row(f, library, monitor)).ToArray();
        Rows.ItemsSource = rows;
        if (rows.FirstOrDefault(r => r.Entry.Id == select) is { } selected)
        {
            Rows.SelectedItem = selected;
            Rows.ScrollIntoView(selected);
        }
        UpdateButtons();
        UpdateStatus();
    }

    private void Rows_Changed(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        var count = Rows.SelectedItems.Count;
        Edit.IsEnabled = count == 1;
        Up.IsEnabled = count == 1 && Rows.SelectedIndex > 0;
        Down.IsEnabled = count == 1 && Rows.SelectedIndex < rows.Length - 1;
        Remove.IsEnabled = AddTo.IsEnabled = OpenSelected.IsEnabled = count > 0;
    }

    private ChannelBatch Batch() => monitor.LiveBatch(rows.Select(r => r.Entry), openUrls());

    internal void UpdateStatus()
    {
        foreach (var row in rows) row.Refresh();
        var batch = Batch();
        OpenLive.IsEnabled = batch.Urls.Length > 0;
        Summary.Text = $"전체 {rows.Length} · 방송 중 {batch.Urls.Length + batch.AlreadyOpen + batch.Overflow}" +
            $" · 열기 {batch.Urls.Length} · 이미 열림 {batch.AlreadyOpen} · 초과 제외 {batch.Overflow}";
    }

    private void Change(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            Message.Text = ex.Message;
            LoadRows();
        }
    }

    private void Address_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Save_Click(sender, e);
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Change(() =>
    {
        var adding = editing == null;
        var entry = library.SaveChannel(editing, LabelInput.Text, Address.Text);
        if (adding && Group != ChannelLibrary.All) library.Add(Group, [entry]);
        Reset_Click(sender, e);
        LoadRows(entry.Id);
        Message.Text = $"{entry.Name} 저장 완료";
        refresh();
    });

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        var entry = Selected.Single();
        editing = entry.Id;
        LabelInput.Text = entry.Name;
        Address.Text = entry.Url;
        SaveEntry.Content = "수정 저장";
        ResetEntry.Visibility = Visibility.Visible;
        LabelInput.Focus();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        editing = null;
        LabelInput.Clear();
        Address.Clear();
        SaveEntry.Content = "채널 고정";
        ResetEntry.Visibility = Visibility.Collapsed;
    }

    private void Move_Click(object sender, RoutedEventArgs e) => Change(() =>
    {
        var entry = Selected.Single();
        library.Move(Group, entry, sender == Up ? -1 : 1);
        LoadRows(entry.Id);
    });

    private void Remove_Click(object sender, RoutedEventArgs e) => Change(() =>
    {
        var selected = Selected;
        library.Remove(Group, selected);
        if (selected.Any(f => f.Id == editing)) Reset_Click(sender, e);
        Message.Text = Group == ChannelLibrary.All ? $"모든 목록에서 {selected.Length}개를 삭제했습니다."
            : $"이 목록에서 {selected.Length}개를 뺐습니다.";
        LoadRows();
    });

    private void Alert_Click(object sender, RoutedEventArgs e) => Change(() =>
    {
        var box = (CheckBox)sender;
        var row = (Row)box.DataContext;
        library.SetAlerts([row.Entry], box.IsChecked == true);
        row.Refresh();
        Message.Text = "앱 실행 중 오프라인에서 방송 중으로 바뀌면 한 번 알립니다.";
        refresh();
    });

    private void CreateGroup_Click(object sender, RoutedEventArgs e) => Change(() =>
    {
        var name = GroupName.Text.Trim();
        library.CreateGroup(name);
        GroupName.Clear();
        LoadGroups(ChannelLibrary.All);
        Destination.SelectedItem = name;
        Message.Text = $"채널을 선택하고 ‘선택 담기’를 눌러 {name}에 추가하세요.";
    });

    private void DeleteGroup_Click(object sender, RoutedEventArgs e) => Change(() =>
    {
        library.DeleteGroup(Group);
        LoadGroups(ChannelLibrary.All);
        Message.Text = "묶음을 삭제했습니다. 고정 채널은 유지됩니다.";
    });

    private void AddTo_Click(object sender, RoutedEventArgs e) => Change(() =>
    {
        var name = (string)Destination.SelectedItem;
        library.Add(name, Selected);
        CurrentGroup.SelectedItem = name;
        Message.Text = $"{name}에 담았습니다. 이미 담긴 채널은 한 번만 표시합니다.";
    });

    private void OpenSelected_Click(object sender, RoutedEventArgs e)
    {
        Addresses = Selected.Select(f => f.Url).ToArray();
        Close();
    }

    private void OpenLive_Click(object sender, RoutedEventArgs e)
    {
        LiveSelection = Batch();
        Addresses = LiveSelection.Urls;
        if (Addresses.Length > 0) Close();
        else
        {
            LiveSelection = null;
            UpdateStatus();
        }
    }

    private sealed class Row(StreamEntry entry, ChannelLibrary library, ChannelMonitor monitor) : INotifyPropertyChanged
    {
        public StreamEntry Entry => entry;
        public bool Supported => SoopChannel.Id(entry.Url) != null;
        public string AlertName => $"{entry.Name} 방송 시작 알림";
        public bool Alert => library.AlertsEnabled(entry);
        public string State => SoopChannel.Id(entry.Url) is { } id
            ? monitor.Check(id).Describe(monitor.Now) : "수동 열기";
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
}
