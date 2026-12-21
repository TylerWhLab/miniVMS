using System.Threading;
using System.Windows;
using VideoMonitor.Models;
using VideoMonitor.Services;
using static VideoMonitor.StorageWindow;

namespace VideoMonitor;

public partial class RecordingRetentionWindow : Window
{
    private readonly DatabaseService _database;
    private readonly RecordingRetentionService _service;
    private readonly CancellationTokenSource _closed = new();
    private bool _busy;
    private readonly StorageManagementService _storage;
    private RecordingRetentionPolicy? _previewPolicy;
    private List<RecordingDeletionCandidate> _items = [];
    internal bool IsDeleting { get; private set; }

    internal RecordingRetentionWindow(DatabaseService database, StorageManagementService storage)
    {
        InitializeComponent();
        _storage = storage;
        Closing += (_, e) =>
        {
            if (IsDeleting)
                e.Cancel = true;
        };
        _database = database;
        _service = new(database, storage);
        Closed += (_, _) => _closed.Cancel();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await RunAsync("정책 조회", async () =>
        {
            var policy = await _database.LoadRetentionPolicyAsync();
            Days.ItemsSource = RecordingRetentionPolicy.AllowedDays;
            Days.SelectedItem = policy.Days;
            Age.IsChecked = policy.AgeEnabled;
            Space.IsChecked = policy.SpaceEnabled;
            Minimum.Text = policy.MinimumGb.ToString();
            Updated.Text = policy.UpdatedAt is { } time
                ? $"설정 수정 시각  {time.ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "기본 설정";
            Status.Text = "미리보기를 실행하세요.";
        });
    }

    private RecordingRetentionPolicy ReadPolicy()
    {
        if (!long.TryParse(Minimum.Text, out long gb) || Days.SelectedItem is not int days)
            throw new ArgumentException("보존 기간을 선택하고 최소 여유 공간을 정수로 입력하세요.");
        var policy = new RecordingRetentionPolicy(Age.IsChecked == true, days, Space.IsChecked == true, gb);
        policy.Validate();
        return policy;
    }

    private void PolicyChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _busy)
            return;
        ClearPreview();
        Status.Text = "입력값이 변경되었습니다. 다시 미리보기를 실행하세요.";
    }

    private void ClearPreview()
    {
        Summary.Text = "현재 여유 공간  —     후보  —     예상 확보  —     예상 여유 공간  —     최소 기준 충족  —";
        Excluded.Text = "검사 제외  —";
        Candidates.ItemsSource = null;
        _previewPolicy = null;
        _items = [];
        UpdateSelection();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync("정책 저장", async () =>
        {
            var time = await _database.SaveRetentionPolicyAsync(ReadPolicy());
            if (Owner is StorageWindow owner)
                owner.RequestDiskCheck();
            Updated.Text = $"설정 수정 시각  {time.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
            Status.Text = "정책을 저장했습니다.";
        });
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync("미리보기", RefreshPreviewAsync);
    }

    private string[] PlayingPaths() => Dispatcher.Invoke(() =>
        Application.Current.Windows.OfType<RecordingWindow>()
            .Select(w => w.CurrentPlaybackPath).OfType<string>().ToArray());

    private async Task RefreshPreviewAsync()
    {
        var policy = ReadPolicy();
        var saved = await _database.LoadRetentionPolicyAsync();
        var result = await _service.PreviewAsync(policy, PlayingPaths, _closed.Token);
        string met = result.MeetsMinimum ? "충족" : "미달";
        Summary.Text = $"현재 여유 공간  {FormatBytes(result.FreeBytes)}     후보  {result.CandidateCount:N0}개" +
            $"     예상 확보  {FormatBytes(result.ReclaimedBytes)}     예상 여유 공간  {FormatBytes(result.ExpectedFreeBytes)}" +
            $"     최소 {policy.MinimumGb:N0} GB  {met}" + (policy.SpaceEnabled ? "" : " (정책 꺼짐)");
        Excluded.Text = $"검사 제외  {result.ExcludedCount:N0}개    " +
            string.Join("  ·  ", result.Exclusions.Select(p => $"{p.Key} {p.Value:N0}"));
        _items = result.Candidates;
        Candidates.ItemsSource = _items;
        _previewPolicy = policy == (saved with { UpdatedAt = null }) ? saved : null;
        Status.Text = $"마지막 검사  {result.CheckedAt:yyyy-MM-dd HH:mm:ss}" +
            (_previewPolicy?.UpdatedAt == null ? "   삭제하려면 정책 저장 후 다시 검사하세요." : "");
    }

    private void Selection_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (sender == SelectAllButton || sender == ClearButton)
        {
            foreach (var item in _items)
                item.IsSelected = sender == SelectAllButton;
            Candidates.Items.Refresh();
        }
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var selected = _items.Where(c => c.IsSelected).ToArray();
        SelectedSummary.Text = $"선택 {selected.Length:N0}개   예상 확보 {FormatBytes(selected.Sum(c => c.FileSizeBytes))}";
        SelectAllButton.IsEnabled = ClearButton.IsEnabled = !_busy && _items.Count != 0;
        DeleteButton.IsEnabled = !_busy && selected.Length > 0 && _previewPolicy?.UpdatedAt != null;
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var policy = _previewPolicy;
        var selected = _items.Where(c => c.IsSelected).ToArray();
        if (_busy || policy?.UpdatedAt == null || selected.Length == 0 ||
            ReadPolicy() != (policy with { UpdatedAt = null }))
            return;
        string estimate = FormatBytes(selected.Sum(c => c.FileSizeBytes));
        if (MessageBox.Show(this,
            $"선택 파일 {selected.Length:N0}개  ·  예상 확보 {estimate}\n저장소 {_storage.RecordingPath}\n\n" +
            "삭제한 영상은 복구하기 어려울 수 있습니다. 선택한 파일을 삭제하시겠습니까?",
            "녹화 파일 삭제 확인", MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        IsDeleting = true;
        try
        {
            await RunAsync("삭제", async () =>
            {
                Details.ItemsSource = null;
                ResultSummary.Text = "";
                DeleteProgress.Visibility = Visibility.Visible;
                DeleteProgress.Maximum = selected.Length;
                DeleteProgress.Value = 0;
                Status.Text = $"삭제 준비 0/{selected.Length}   성공 0   실패 0   제외 0";
                var progress = new Progress<(int Count, string Text)>(p =>
                {
                    DeleteProgress.Value = p.Count;
                    Status.Text = $"삭제 중   {p.Text}";
                });
                var result = await new RecordingDeletionService(_database, _storage)
                    .DeleteAsync(selected, policy, PlayingPaths, progress);
                string delta = result.FreeSpaceChange is long bytes ? $"{bytes:+#,0;-#,0;0} B" : "확인 불가";
                ResultSummary.Text = $"{result.StartedAt:HH:mm:ss}~{result.EndedAt:HH:mm:ss}  {result}  " +
                    $"예상 {estimate}  성공 파일 {FormatBytes(result.DeletedBytes)}  디스크 여유 변화 {delta}";
                Details.ItemsSource = result.Items.Select(i =>
                    $"{i.Status}  #{i.RecordingId}  {i.Detail}  {i.FilePath}").ToArray();
                Status.Text = "삭제 완료 · 저장소 및 미리보기 갱신 중…";
                var ids = result.Items.Where(i => i.Status != DeletionStatus.SKIPPED)
                    .Select(i => i.RecordingId).ToHashSet();
                foreach (var window in Application.Current.Windows.OfType<RecordingWindow>().ToArray())
                    window.InvalidateDeleted(ids);
                if (Owner is StorageWindow owner)
                    await owner.RefreshAfterDeletionAsync();
                await RefreshPreviewAsync();
            });
        }
        finally
        {
            DeleteProgress.Visibility = Visibility.Collapsed;
            IsDeleting = false;
        }
    }

    private async Task RunAsync(string action, Func<Task> work)
    {
        if (_busy)
            return;
        _busy = true;
        ControlsPanel.IsEnabled = false;
        ClearPreview();
        Status.Text = $"{action} 중…";
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            ClearPreview();
            Status.Text = $"{action} 또는 화면 갱신 실패  {ex.Message}";
        }
        finally
        {
            _busy = false;
            ControlsPanel.IsEnabled = Days.SelectedItem != null;
            UpdateSelection();
        }
    }
}
