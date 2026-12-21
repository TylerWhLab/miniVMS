using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using VideoMonitor.Services;

namespace VideoMonitor
{
    public partial class StorageWindow : Window
    {
        private readonly StorageManagementService _storageService;

        private bool _isRefreshing;
        private bool _refreshPending;
        internal bool IsDeleting => _retentionWindow?.IsDeleting == true;

        internal Task RefreshAfterDeletionAsync()
        {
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

        public StorageWindow(string recordingPath, DatabaseService? databaseService)
        {
            InitializeComponent();
            Closing += (_, e) =>
            {
                if (IsDeleting)
                    e.Cancel = true;
            };
            _database = databaseService;
            RetentionButton.IsEnabled = databaseService != null;

            _storageService =
                new StorageManagementService(recordingPath);

            if (databaseService != null)
                _integrityService = new RecordingIntegrityService(databaseService, recordingPath);
            else
                IntegrityButton.IsEnabled = false;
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
            await RefreshStorageInfoAsync();
        }

        private async void RefreshButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            await RefreshStorageInfoAsync();
        }

        private async Task RefreshStorageInfoAsync()
        {
            if (_isRefreshing)
                return;

            _isRefreshing = true;
            RefreshButton.IsEnabled = false;

            StatusText.Text = "저장소 정보를 조회하는 중...";

            try
            {
                var info =
                    await _storageService.GetStorageInfoAsync();

                RecordingPathText.Text = info.RecordingPath;

                DriveNameText.Text =
                    $"{info.DriveName} 드라이브 사용 현황";

                TotalSizeText.Text =
                    FormatBytes(info.TotalBytes);

                UsedSizeText.Text =
                    FormatBytes(info.UsedBytes);

                FreeSizeText.Text =
                    FormatBytes(info.FreeBytes);

                RecordingSizeText.Text =
                    FormatBytes(info.RecordingBytes);

                FileCountText.Text =
                    $"{info.RecordingFileCount:N0}개";

                StorageUsageBar.Value =
                    info.UsedPercent;

                UsagePercentText.Text =
                    $"{info.UsedPercent:F1}%";

                if (info.UsedPercent >= 90)
                {
                    StorageUsageBar.Foreground =
                        Brushes.IndianRed;
                }
                else if (info.UsedPercent >= 80)
                {
                    StorageUsageBar.Foreground =
                        Brushes.Orange;
                }
                else
                {
                    StorageUsageBar.Foreground =
                        Brushes.DodgerBlue;
                }

                StatusText.Text =
                    $"마지막 조회: {info.CheckedAt:yyyy-MM-dd HH:mm:ss}";

                if (info.ScanErrorCount > 0)
                {
                    StatusText.Text +=
                        $" (파일 조회 실패: {info.ScanErrorCount}개)";
                }
            }
            catch (Exception ex)
            {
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
