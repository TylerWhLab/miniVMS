using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using VideoMonitor.Models;
using VideoMonitor.Services;
using static VideoMonitor.Models.StorageMonitoringResult;

namespace VideoMonitor
{
    public partial class StorageWindow : Window
    {
        private readonly StorageManagementService _storageService;
        private readonly StorageMonitoringService _monitor;
        private bool _closed;

        internal void PrepareForShutdown()
        {
            IsEnabled = false;
            if (_retentionWindow != null)
                _retentionWindow.IsEnabled = false;
        }

        internal void RequestDiskCheck() => _monitor.CheckNow();

        private bool _isRefreshing;
        private bool _refreshPending;
        internal bool IsDeleting => _retentionWindow?.IsDeleting == true;

        internal Task RefreshAfterDeletionAsync()
        {
            RequestDiskCheck();
            if (_isRefreshing)
                _refreshPending = true;
            return RefreshStorageInfoAsync();
        }
        private readonly DatabaseService? _database;
        private RecordingRetentionWindow? _retentionWindow;

        private void RetentionButton_Click(object sender, RoutedEventArgs e)
        {
            if (_database == null)
                return;

            if (_retentionWindow == null)
            {
                _retentionWindow = new RecordingRetentionWindow(_database, _storageService) { Owner = this };
                _retentionWindow.Closed += (_, _) => _retentionWindow = null;
                _retentionWindow.Show();
                return;
            }

            if (_retentionWindow.WindowState == WindowState.Minimized)
                _retentionWindow.WindowState = WindowState.Normal;
            _retentionWindow.Activate();
        }

        private readonly RecordingIntegrityService? _integrityService;
        private RecordingIntegrityWindow? _integrityWindow;

        internal StorageWindow(string recordingPath, DatabaseService? databaseService,
            StorageMonitoringService monitor)
        {
            InitializeComponent();
            Closing += (_, e) =>
            {
                if (IsDeleting)
                    e.Cancel = true;
            };
            _monitor = monitor;
            _database = databaseService;
            RetentionButton.IsEnabled = databaseService != null;

            _storageService =
                new StorageManagementService(recordingPath);

            if (databaseService != null)
                _integrityService = new RecordingIntegrityService(databaseService, recordingPath);
            else
                IntegrityButton.IsEnabled = false;

            _monitor.ResultUpdated += OnDiskUpdated;
            Closed += (_, _) =>
            {
                _closed = true;
                _monitor.ResultUpdated -= OnDiskUpdated;
            };
            RecordingPathText.Text = _storageService.RecordingPath;
            if (_monitor.LastResult is { } result)
                ShowDisk(result);
            else
                MonitoringText.Text = $"자동 감시 준비 중 · 검사 주기 {_monitor.Interval.TotalSeconds}초";
        }

        internal static Brush HealthBrush(StorageHealthStatus status) => status switch
        {
            StorageHealthStatus.NORMAL => Brushes.LightGreen,
            StorageHealthStatus.WARNING => Brushes.Gold,
            StorageHealthStatus.CRITICAL => Brushes.Salmon,
            _ => Brushes.LightGray
        };

        private void OnDiskUpdated(StorageMonitoringResult result)
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.InvokeAsync(() =>
            {
                if (!_closed) ShowDisk(result);
            });
        }

        private void ShowDisk(StorageMonitoringResult result)
        {
            string running = _monitor.IsRunning ? "실행 중" : "중지";
            MonitoringText.Foreground = HealthBrush(result.Status);
            MonitoringText.Text = $"자동 감시 {running}   ·   {result.Status}   ·   {_monitor.Interval.TotalSeconds}초 주기" +
                $"   ·   마지막 검사 {result.CheckedAt:HH:mm:ss}";
            string warning = result.WarningThresholdBytes == null && result.MinimumFreeBytes != null
                ? "표현 범위 초과" : Capacity(result.WarningThresholdBytes);
            ThresholdText.Text = $"최소 여유 공간 {Capacity(result.MinimumFreeBytes)}    |    WARNING 기준 {warning}";
            if (_monitor.LastError is { } lastError)
            {
                MonitoringErrorText.Visibility = Visibility.Visible;
                MonitoringErrorText.Foreground = result.Status == StorageHealthStatus.ERROR
                    ? Brushes.LightSalmon : Brushes.LightGray;
                MonitoringErrorText.Text = result.ErrorMessage ??
                    $"최근 오류 (복구됨) {lastError.CheckedAt:MM-dd HH:mm:ss} · {lastError.ErrorMessage}";
            }

            DriveNameText.Text = result.DriveName == null ? "드라이브 확인 불가" : $"{result.DriveName} 드라이브 사용 현황";
            TotalSizeText.Text = result.TotalBytes is long total ? FormatBytes(total) : "—";
            UsedSizeText.Text = result.UsedBytes is long used ? FormatBytes(used) : "—";
            FreeSizeText.Text = result.FreeBytes is long free ? FormatBytes(free) : "—";
            FreeSizeText.Foreground = HealthBrush(result.Status);
            StorageUsageBar.Value = result.UsedPercent ?? 0;
            UsagePercentText.Text = result.UsedPercent is double percent ? $"{percent:F1}%" : "—";
            StorageUsageBar.Foreground = result.UsedPercent switch
            {
                >= 90 => Brushes.IndianRed,
                >= 80 => Brushes.Orange,
                _ => Brushes.DodgerBlue
            };
        }

        private void IntegrityButton_Click(object sender, RoutedEventArgs e)
        {
            if (_integrityService == null)
                return;

            if (_integrityWindow != null)
            {
                if (_integrityWindow.WindowState == WindowState.Minimized)
                    _integrityWindow.WindowState = WindowState.Normal;

                _integrityWindow.Activate();
                return;
            }

            _integrityWindow = new RecordingIntegrityWindow(_integrityService) { Owner = this };
            _integrityWindow.Closed += (_, _) => _integrityWindow = null;
            _integrityWindow.Show();
        }

        private async void Window_Loaded(
            object sender,
            RoutedEventArgs e)
        {
            RequestDiskCheck();
            await RefreshStorageInfoAsync();
        }

        private async void RefreshButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            RequestDiskCheck();
            await RefreshStorageInfoAsync();
        }

        private async Task RefreshStorageInfoAsync()
        {
            if (_closed || _isRefreshing)
                return;

            _isRefreshing = true;
            RefreshButton.IsEnabled = false;

            StatusText.Text = "저장소 정보를 조회하는 중...";

            try
            {
                var info =
                    await _storageService.GetRecordingStatsAsync();

                if (_closed) return;
                RecordingSizeText.Text =
                    FormatBytes(info.RecordingBytes);

                FileCountText.Text =
                    $"{info.RecordingFileCount:N0}개";

                StatusText.Text =
                    $"파일 집계: {info.CheckedAt:yyyy-MM-dd HH:mm:ss}";

                if (info.ScanErrorCount > 0)
                {
                    StatusText.Text +=
                        $" (파일 조회 실패: {info.ScanErrorCount}개)";
                }
            }
            catch (Exception ex)
            {
                if (_closed) return;
                StatusText.Text = "저장소 조회 실패";

                MessageBox.Show(
                    this,
                    ex.Message,
                    "저장소 조회 오류",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            finally
            {
                _isRefreshing = false;
                if (_refreshPending)
                {
                    _refreshPending = false;
                    await RefreshStorageInfoAsync();
                }
                RefreshButton.IsEnabled = true;
            }
        }

        internal static string FormatBytes(long bytes)
        {
            string[] units =
            {
                "B", "KB", "MB", "GB", "TB"
            };

            double size = bytes;
            int index = 0;

            while (size >= 1024 &&
                   index < units.Length - 1)
            {
                size /= 1024;
                index++;
            }

            return $"{size:N2} {units[index]}";
        }
    }
}
