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

    internal RecordingRetentionWindow(DatabaseService database, StorageManagementService storage)
    {
        InitializeComponent();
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
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync("정책 저장", async () =>
        {
            var time = await _database.SaveRetentionPolicyAsync(ReadPolicy());
            Updated.Text = $"설정 수정 시각  {time.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
            Status.Text = "정책을 저장했습니다.";
        });
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync("미리보기", async () =>
        {
            var policy = ReadPolicy();
            var result = await _service.PreviewAsync(policy, () => Dispatcher.Invoke(() =>
                Application.Current.Windows.OfType<RecordingWindow>()
                    .Select(w => w.CurrentPlaybackPath).OfType<string>().ToArray()), _closed.Token);
            string met = result.MeetsMinimum ? "충족" : "미달";
            Summary.Text = $"현재 여유 공간  {FormatBytes(result.FreeBytes)}     후보  {result.CandidateCount:N0}개" +
                $"     예상 확보  {FormatBytes(result.ReclaimedBytes)}     예상 여유 공간  {FormatBytes(result.ExpectedFreeBytes)}" +
                $"     최소 {policy.MinimumGb:N0} GB  {met}" + (policy.SpaceEnabled ? "" : " (정책 꺼짐)");
            Excluded.Text = $"검사 제외  {result.ExcludedCount:N0}개    " +
                string.Join("  ·  ", result.Exclusions.Select(p => $"{p.Key} {p.Value:N0}"));
            Candidates.ItemsSource = result.Candidates;
            Status.Text = $"마지막 검사  {result.CheckedAt:yyyy-MM-dd HH:mm:ss}";
        });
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
            Status.Text = $"{action} 실패  {ex.Message}";
        }
        finally
        {
            _busy = false;
            ControlsPanel.IsEnabled = Days.SelectedItem != null;
        }
    }
}
