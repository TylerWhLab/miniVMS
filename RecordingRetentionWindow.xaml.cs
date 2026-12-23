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
    private readonly RecordingDeletionService _deletion;
    private readonly AutomaticRetentionService _automatic;
    private AutomaticRetentionResult? _shownExecution;
    private readonly CancellationTokenSource _closed = new();
    private readonly WindowWork _work;
    private Task _active = Task.CompletedTask;
    private Task? _cancel;
    private bool _busy;
    private readonly StorageManagementService _storage;
    private RecordingRetentionPolicy? _previewPolicy;
    private List<RecordingDeletionCandidate> _items = [];
    internal bool IsDeleting { get; private set; }

    internal RecordingRetentionWindow(DatabaseService database, StorageManagementService storage,
        RecordingDeletionService deletion, AutomaticRetentionService automatic, WindowWork work)
    {
        InitializeComponent();
        _storage = storage;
        _work = work;
        Closing += (_, e) =>
        {
            if (IsDeleting)
                e.Cancel = true;
        };
        _database = database;
        _service = new(database, storage);
        _deletion = deletion;
        _automatic = automatic;
        _automatic.StatusChanged += OnAutomaticChanged;
        _shownExecution = automatic.Status.LastExecution;
        ShowAutomatic(automatic.Status);
        Closed += async (_, _) =>
        {
            PrepareForShutdown();
            try { await Task.WhenAll(_active, _cancel!); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError(DatabaseService.FailureReason(ex)); }
            finally { _closed.Dispose(); }
        };
    }

    internal void PrepareForShutdown()
    {
        IsEnabled = false;
        _automatic.StatusChanged -= OnAutomaticChanged;
        _cancel ??= _work.Run(_closed.CancelAsync);
    }

    private void OnAutomaticChanged(AutomaticRetentionStatus status)
    {
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.InvokeAsync(() => { if (!_closed.IsCancellationRequested) ShowAutomatic(status); });
    }

    private void ShowAutomatic(AutomaticRetentionStatus status)
    {
        static string Time(DateTimeOffset? value) => value?.ToLocalTime().ToString("MM-dd HH:mm:ss") ?? "—";
        var last = status.LastExecution;
        AutoStatus.Text = status.Label + (status.Message == null ? "" : $" · {status.Message}");
        AutoTimes.Text = $"마지막 검사 {Time(status.LastCheck)}    다음 주기 검사 {Time(status.NextCheck)}" +
            $"    마지막 자동 삭제 {Time(last?.StartedAt)}";
        AutoResult.Text = last == null ? "자동 삭제 실행 이력 없음" :
            $"{last.Trigger}    성공 {last.Success}    실패 {last.Failed}    제외 {last.Skipped}" +
            $"    복구 필요 {last.Recovery}    삭제 파일 {FormatBytes(last.DeletedBytes)}" +
            "    여유 변화 " + (last.Deletion.FreeSpaceChange is long change ? $"{change:+#,0;-#,0;0} B" : "확인 불가");
        AutoError.Text = status.LastError == null ? "" : $"최근 오류 · {status.LastError}";
        AutoError.ToolTip = status.LastError;
        if (last != _shownExecution && !_busy)
        {
            ClearPreview();
            Status.Text = "자동 정리 후 미리보기를 다시 실행하세요.";
        }
        _shownExecution = last;
        UpdateSelection();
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
            Auto.IsChecked = policy.AutoEnabled;
            AutoAge.IsChecked = policy.AutoAge;
            AutoSpace.IsChecked = policy.AutoSpace;
            Interval.ItemsSource = RecordingRetentionPolicy.Intervals;
            Interval.SelectedItem = policy.IntervalMinutes;
            Retry.ItemsSource = RecordingRetentionPolicy.Retries;
            Retry.SelectedItem = policy.RetryMinutes;
            MaxFiles.Text = policy.MaxFiles.ToString();
            MaxGb.Text = policy.MaxGb.ToString();
            Updated.Text = policy.UpdatedAt is { } time
                ? $"설정 수정 시각  {time.ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "기본 설정";
            Status.Text = "미리보기를 실행하세요.";
        });
    }

    private RecordingRetentionPolicy ReadPolicy()
    {
        if (!long.TryParse(Minimum.Text, out long gb) || Days.SelectedItem is not int days)
            throw new ArgumentException("보존 기간을 선택하고 최소 여유 공간을 정수로 입력하세요.");
        if (Interval.SelectedItem is not int interval || Retry.SelectedItem is not int retry ||
            !int.TryParse(MaxFiles.Text, out int count) || !long.TryParse(MaxGb.Text, out long size))
            throw new ArgumentException("자동 검사·재시도 주기를 선택하고 한도를 정수로 입력하세요.");
        var policy = new RecordingRetentionPolicy(Age.IsChecked == true, days, Space.IsChecked == true, gb,
            null, Auto.IsChecked == true, AutoAge.IsChecked == true, AutoSpace.IsChecked == true,
            interval, retry, count, size);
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
            var policy = ReadPolicy();
            var saved = await _database.LoadRetentionPolicyAsync();
            if (_closed.IsCancellationRequested) return;
            bool Confirm(string message) => MessageBox.Show(this, message, "자동 삭제 확인",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
            if (policy.AutoEnabled && !saved.AutoEnabled &&
                !Confirm($"저장소 {_storage.RecordingPath}의 실제 녹화 파일이 별도 확인 없이 자동 삭제될 수 있습니다. 활성화하시겠습니까?"))
            {
                Auto.IsChecked = false;
                Status.Text = "자동 삭제 승인을 취소했습니다. 정책을 저장하지 않았습니다.";
                return;
            }
            bool volumeChanged = saved.DiskActive && (await Task.Run(() => _storage.Measure(saved))).Error != null;
            if (_closed.IsCancellationRequested) return;
            if (policy.AutoSpace && (volumeChanged || !saved.AutoSpace || (policy.AutoEnabled && !saved.AutoEnabled) ||
                (policy.DiskActive && !saved.DiskActive)) &&
                !Confirm("디스크 부족 시 보존 기간이 지나지 않은 영상도 오래된 순서로 삭제할 수 있습니다. 승인하시겠습니까?"))
            {
                AutoSpace.IsChecked = false;
                Status.Text = "디스크 부족 자동 정리 승인을 취소했습니다. 정책을 저장하지 않았습니다.";
                return;
            }
            if (_closed.IsCancellationRequested) return;
            var time = await _database.SaveRetentionPolicyAsync(policy);
            if (Owner is StorageWindow owner)
                owner.RequestDiskCheck();
            if (policy.AutoEnabled != saved.AutoEnabled || policy.AutoSpace != saved.AutoSpace ||
                policy.AutoAge != saved.AutoAge)
                await _automatic.LogPolicyChangeAsync(policy);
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
            .SelectMany(w => w.CurrentPlaybackPaths).ToArray());

    private async Task RefreshPreviewAsync()
    {
        var policy = ReadPolicy();
        var saved = await _database.LoadRetentionPolicyAsync();
        var execution = _automatic.Status.LastExecution;
        bool matches = policy == saved.Inputs;
        var result = await _service.PreviewAsync(matches ? saved : policy, PlayingPaths, _closed.Token);
        if (_automatic.Status.LastExecution != execution)
        {
            ClearPreview();
            Status.Text = "검사 중 자동 정리가 실행됐습니다. 미리보기를 다시 실행하세요.";
            return;
        }
        string met = result.MeetsMinimum ? "충족" : "미달";
        Summary.Text = $"현재 여유 공간  {FormatBytes(result.FreeBytes)}     후보  {result.CandidateCount:N0}개" +
            $"     예상 확보  {FormatBytes(result.ReclaimedBytes)}     예상 여유 공간  {FormatBytes(result.ExpectedFreeBytes)}" +
            $"     최소 {policy.MinimumGb:N0} GiB  {met}" + (policy.SpaceEnabled ? "" : " (정책 꺼짐)");
        if (result.SpaceError != null)
            Summary.Text = $"공간 기준 적용 불가 · {result.SpaceError} · 기간 후보 {result.CandidateCount:N0}개";
        Excluded.Text = $"검사 제외  {result.ExcludedCount:N0}개    " +
            string.Join("  ·  ", result.Exclusions.Select(p => $"{p.Key} {p.Value:N0}"));
        _items = result.Candidates;
        Candidates.ItemsSource = _items;
        _previewPolicy = matches ? saved : null;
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
        DeleteButton.IsEnabled = !_busy && selected.Length > 0 && _previewPolicy?.UpdatedAt != null &&
            _automatic.Status.State is not (AutomaticRetentionState.RUNNING or AutomaticRetentionState.CHECKING);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var policy = _previewPolicy;
        var selected = _items.Where(c => c.IsSelected).ToArray();
        if (_busy || policy?.UpdatedAt == null || selected.Length == 0 ||
            ReadPolicy() != policy.Inputs)
            return;
        string estimate = FormatBytes(selected.Sum(c => c.FileSizeBytes));
        if (MessageBox.Show(this,
            $"선택 파일 {selected.Length:N0}개  ·  예상 확보 {estimate}\n저장소 {_storage.RecordingPath}\n\n" +
            "삭제한 영상은 복구하기 어려울 수 있습니다. 선택한 파일을 삭제하시겠습니까?",
            "녹화 파일 삭제 확인", MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        if (_closed.IsCancellationRequested) return;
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
                var result = await _deletion
                    .DeleteAsync(selected, policy, PlayingPaths, progress);
                if (_closed.IsCancellationRequested) return;
                string delta = result.FreeSpaceChange is long bytes ? $"{bytes:+#,0;-#,0;0} B" : "확인 불가";
                ResultSummary.Text = $"{result.StartedAt:HH:mm:ss}~{result.EndedAt:HH:mm:ss}  {result}  " +
                    $"예상 {estimate}  성공 파일 {FormatBytes(result.DeletedBytes)}  디스크 여유 변화 {delta}";
                Details.ItemsSource = result.Items.Select(i =>
                    $"{i.Status}  #{i.RecordingId}  {i.Detail}  {i.FilePath}").ToArray();
                Status.Text = result.StopReason ?? "삭제 완료 · 저장소 및 미리보기 갱신 중…";
                var ids = result.Items.Where(i => i.Status is not (DeletionStatus.SKIPPED or DeletionStatus.NOT_PROCESSED))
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

    private Task RunAsync(string action, Func<Task> work)
    {
        if (_busy || _closed.IsCancellationRequested) return Task.CompletedTask;
        return _active = _work.Run(() => RunCoreAsync(action, work));
    }

    private async Task RunCoreAsync(string action, Func<Task> work)
    {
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
            Status.Text = $"{action} 또는 화면 갱신 실패  {DatabaseService.FailureReason(ex)}";
        }
        finally
        {
            _busy = false;
            ControlsPanel.IsEnabled = Days.SelectedItem != null;
            UpdateSelection();
        }
    }
}
