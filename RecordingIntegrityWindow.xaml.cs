using System.Threading;
using System.Windows;
using VideoMonitor.Models;
using VideoMonitor.Services;
using static VideoMonitor.Models.IntegrityStatus;

namespace VideoMonitor
{
    public partial class RecordingIntegrityWindow : Window
    {
        private readonly RecordingIntegrityService _service;
        private readonly CancellationTokenSource _lifetime = new();
        private RecordingIntegrityResult? _result;

        private readonly WindowWork _work;
        private Task _check = Task.CompletedTask;

        internal RecordingIntegrityWindow(RecordingIntegrityService service, WindowWork work)
        {
            InitializeComponent();
            _service = service;
            _work = work;
        }

        private void RunCheck(object sender, RoutedEventArgs e)
        {
            if (CheckButton.IsEnabled && !_lifetime.IsCancellationRequested)
                _check = _work.Run(CheckAsync);
        }

        private async Task CheckAsync()
        {
            if (!CheckButton.IsEnabled)
                return;

            CheckButton.IsEnabled = false;
            StatusText.Text = "녹화 이력과 MP4 파일을 비교하는 중...";
            _result = null;
            ResultsGrid.ItemsSource = null;
            SummaryGrid.ItemsSource = null;
            var token = _lifetime.Token;

            try
            {
                var result = await _service.CheckAsync(token);
                token.ThrowIfCancellationRequested();
                _result = result;
                var counts = result.Counts;
                SummaryGrid.ItemsSource = new[]
                {
                    new
                    {
                        ACTIVE = counts[ACTIVE],
                        PENDING = counts[PENDING],
                        NORMAL = counts[NORMAL],
                        MISSING = counts[MISSING],
                        ORPHAN = counts[ORPHAN],
                        SIZE_MISMATCH = counts[SIZE_MISMATCH],
                        EMPTY = counts[EMPTY],
                        ERROR = counts[ERROR]
                    }
                };
                UpdateResults();
                StatusText.Text =
                    $"전체 {result.Items.Count:N0}건  ·  이상·보류 {result.Issues.Count:N0}건  ·  " +
                    $"제외 {result.Skipped:N0}건 (삭제 이력, 검사 중 변경, 쓰기 중 또는 최근 2분 내 미등록 파일)";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // 창 닫힘
            }
            catch (Exception ex)
            {
                StatusText.Text = $"검사 실패: {DatabaseService.FailureReason(ex)}";
            }
            finally
            {
                CheckButton.IsEnabled = true;
            }
        }

        private void Filter_Click(object sender, RoutedEventArgs e)
        {
            UpdateResults();
        }

        private void UpdateResults()
        {
            ResultsGrid.ItemsSource = IssuesOnly.IsChecked == true
                ? _result?.Issues : _result?.Items;
        }

        private Task? _cancel;
        internal void PrepareForShutdown()
        {
            IsEnabled = false;
            _cancel ??= _work.Run(_lifetime.CancelAsync);
        }

        private async void Window_Closed(object? sender, EventArgs e)
        {
            PrepareForShutdown();
            try { await Task.WhenAll(_check, _cancel!); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError(DatabaseService.FailureReason(ex)); }
            finally { _lifetime.Dispose(); }
        }
    }
}
