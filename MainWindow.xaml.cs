
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input; // 화면 모드 관리 필드
using System.Windows.Media; // 화면 모드 관리 필드
using System.Windows.Threading;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Threading;

using LibVLCSharp.Shared; // 영상 재생 객체
using LibVLCSharp.WPF;

using VideoMonitor.Models;
using VideoMonitor.Services;

using System.IO;



namespace VideoMonitor
{
    public partial class MainWindow : Window
    {
        public ObservableCollection<EventLogItem> EventLogs { get; }
            = new ObservableCollection<EventLogItem>();

        public ObservableCollection<CameraGroup> CameraGroups { get; }
            = new ObservableCollection<CameraGroup>();

        private Camera? SelectedCamera;

        private DatabaseService? _databaseService;

        // VLC 엔진
        private LibVLC? _libVlc; // 영상 디코딩 및 미디어 처리 엔진

        // 단일 화면 모드 여부
        private bool _isSingleView;

        // 전체 화면 모드 여부
        private bool _isFullScreen;

        // 기존 윈도우 상태 저장
        private WindowStyle _previousWindowStyle;

        private ResizeMode _previousResizeMode;

        private WindowState _previousWindowState;


        // 프로그램 종료 중인지 여부
        private volatile bool _isClosing;

        // 카메라별 독립 영상 세션
        private readonly Dictionary<string, CameraStreamSession>
            _streamSessions = new(
                StringComparer.OrdinalIgnoreCase);

        private readonly CameraWatchdogService _watchdog = new();
        private readonly CameraReconnectService _reconnect;
        private CameraReconnectPolicy _reconnectPolicy = new();
        private readonly Dictionary<string, (TextBlock Title, TextBlock Status)> _tiles =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<CameraGroup> _observedGroups = [];
        private readonly HashSet<Camera> _observedCameras = [];
        private readonly List<Task> _cameraLogWrites = [];
        private int _refreshQueued;
        private bool _listChanged;

        // 녹화 서비스
        private RecordingManager? _recordingManager;
        private readonly CancellationTokenSource _registrationStop = new();
        private Task _registrationWorker = Task.CompletedTask;

        private readonly string _recordingStoragePath =
            Environment.GetEnvironmentVariable("VIDEOMONITOR_RECORDINGS")
            ?? @"C:\VideoMonitor\Recordings";

        private StorageWindow? _storageWindow;
        private RecordingWindow? _recordingWindow;
        private readonly StorageMonitoringService _monitor;
        private bool _cameraLogsClosed;
        private RecordingDeletionService? _deletion;
        private AutomaticRetentionService? _automatic;
        private Task _initialization = Task.CompletedTask;
        private bool _initialized;
        private readonly SystemDiagnosticsService _diagnostics;
        private DiagnosticsWindow? _diagnosticsWindow;

        public MainWindow()
        {
            InitializeComponent();

            DataContext = this;
            _diagnostics = new SystemDiagnosticsService(
                token => Dispatcher.InvokeAsync(ReadResources, DispatcherPriority.Background, token).Task,
                async token => _databaseService == null ? null : await _databaseService.CheckConnectionAsync(token));

            var storage = new Lazy<StorageManagementService>(() => new(_recordingStoragePath));
            _monitor = new StorageMonitoringService(_recordingStoragePath,
                () => storage.Value.GetDiskInfo(),
                token => (_databaseService ?? throw new InvalidOperationException("DB 연결 없음"))
                    .LoadRetentionPolicyAsync(token: token), WriteMonitoringLogAsync);
            _monitor.ResultUpdated += OnDiskUpdated;
            CameraGroups.CollectionChanged += CameraListChanged;
            _watchdog.ResultUpdated += OnCameraResult;
            _watchdog.LogGenerated += OnCameraLog;
            _reconnect = new CameraReconnectService(_watchdog, ReconnectAsync);
            _reconnect.StateChanged += OnReconnectChanged;
            _reconnect.LogGenerated += OnCameraLog;
            Loaded += MainWindow_Loaded;
            Closing += MainWindow_Closing;

            PreviewKeyDown += MainWindow_PreviewKeyDown; // 전체 화면
        }

        private VmsDiagnostics ReadResources()
        {
            var recording = _recordingManager?.Counts();
            return new(_streamSessions.Count, _recordingWindow?.PlayerCount ?? 0, recording?.Processes,
                recording?.Cameras, _watchdog.GetAll().Count(c => c.IsMonitoring && c.Status == CameraHealthStatus.ONLINE),
                _reconnect.GetAll().Count(c => c.ReconnectStatus is CameraReconnectStatus.RECONNECTING or CameraReconnectStatus.VERIFYING),
                _recordingWindow?.ProtectedFileCount ?? 0, _watchdog.IsRunning ? "RUNNING" : "STOPPED",
                _reconnect.ServiceState, _monitor.IsRunning ? _monitor.LastResult?.Status.ToString() ?? "STARTING" : "STOPPED",
                _automatic?.IsRunning == true ? _automatic.Status.State.ToString() : "STOPPED");
        }

        private void Diagnostics_Click(object sender, RoutedEventArgs e)
        {
            if (_isClosing) return;
            if (_diagnosticsWindow != null) { _diagnosticsWindow.Activate(); return; }
            _diagnosticsWindow = new DiagnosticsWindow(_diagnostics) { Owner = this };
            _diagnosticsWindow.Closed += (_, _) => _diagnosticsWindow = null;
            _diagnosticsWindow.Show();
        }

        // 저장소 관리 버튼 클릭
        private void StorageManagement_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (!_initialization.IsCompleted || _isClosing) return;
            if (_storageWindow != null) // _storageWindow -> 화면 중복 생성 방지
            {
                if (_storageWindow.WindowState ==
                    WindowState.Minimized)
                {
                    _storageWindow.WindowState =
                        WindowState.Normal;
                }

                _storageWindow.Activate();
                return;
            }

            try
            {
                _storageWindow = new StorageWindow(_recordingStoragePath, _databaseService, _monitor, _automatic, _deletion, _windowWork)
                {
                    Owner = this
                };
            }
            catch (Exception ex) when (RecordingIntegrityService.IsFileError(ex))
            {
                AddLog("ERROR", $"녹화 저장 경로 확인 실패 {DatabaseService.FailureReason(ex)}");
                return;
            }

            _storageWindow.Closed += (_, _) =>
            {
                _storageWindow = null;
            };

            _storageWindow.Show(); // 저장소 관리 창을 열어 놓은 상태에서도 실시간 영상 관제와 녹화 조작이 가능 // ShowDialog()는 불가능
        }

        // 전체 화면 전환 메서드
        private void ToggleFullScreen_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (!_isFullScreen)
            {
                // 기존 창 상태 저장
                _previousWindowStyle = WindowStyle;
                _previousResizeMode = ResizeMode;
                _previousWindowState = WindowState;

                // 전체 화면 전환
                WindowState = System.Windows.WindowState.Normal;

                WindowStyle = System.Windows.WindowStyle.None;

                ResizeMode = System.Windows.ResizeMode.NoResize;

                WindowState = System.Windows.WindowState.Maximized;

                _isFullScreen = true;

                FullScreenButton.Content = "창 모드 복귀";

                AddLog(
                    "INFO",
                    "전체 화면 모드 전환");
            }
            else
            {
                ExitFullScreen();
            }
        }

        // 전체 화면 해제
        private void ExitFullScreen()
        {
            if (!_isFullScreen)
                return;

            WindowState = System.Windows.WindowState.Normal;

            WindowStyle = _previousWindowStyle;

            ResizeMode = _previousResizeMode;

            WindowState = _previousWindowState;

            _isFullScreen = false;

            FullScreenButton.Content = "전체 화면";

            AddLog(
                "INFO",
                "전체 화면 모드 해제");
        }

        // ESC 키 처리(전체화면에서 ESC -> 분할 창)
        private void MainWindow_PreviewKeyDown(
            object sender,
            System.Windows.Input.KeyEventArgs e)
        {
            if (_isClosing) return;
            if (e.Key == System.Windows.Input.Key.Escape
                && _isFullScreen)
            {
                ExitFullScreen();

                e.Handled = true;
            }
        }


        // 카메라 ID를 입력받으면 해당 영상 영역을 반환
        private Border? GetCameraTile(string cameraId)
        {
            return cameraId switch
            {
                "CAM-01" => Cam01Tile,
                "CAM-02" => Cam02Tile,
                "CAM-03" => Cam03Tile,
                "CAM-04" => Cam04Tile,

                _ => null
            };
        }

        // 전체 타일 반환
        private Border[] GetAllCameraTiles()
        {
            return new[]
            {
                Cam01Tile,
                Cam02Tile,
                Cam03Tile,
                Cam04Tile
            };
        }

        // 현재 선택한 카메라 강조 표시(테두리 파란색)
        private void UpdateSelectedTile(string? cameraId)
        {
            Brush normalBrush =
                new SolidColorBrush(Color.FromRgb(51, 65, 85));

            Brush selectedBrush =
                new SolidColorBrush(Color.FromRgb(96, 165, 250));

            foreach (Border tile in GetAllCameraTiles())
            {
                tile.BorderBrush = normalBrush;
                tile.BorderThickness = new Thickness(1);
            }

            if (string.IsNullOrWhiteSpace(cameraId))
                return;

            Border? selectedTile = GetCameraTile(cameraId);

            if (selectedTile == null)
                return;

            selectedTile.BorderBrush = selectedBrush;
            selectedTile.BorderThickness = new Thickness(3);
        }

        // 단일 화면 확대


        private void SetSingleCameraView(string cameraId)
        {
            Border? selectedTile = GetCameraTile(cameraId);

            if (selectedTile == null)
            {
                AddLog(
                    "WARNING",
                    $"확대할 영상 영역을 찾을 수 없습니다: {cameraId}");

                return;
            }

            // 단일 화면 모드 활성화
            _isSingleView = true;

            // 선택한 타일만 표시
            foreach (Border tile in GetAllCameraTiles())
            {
                tile.Visibility =
                    tile == selectedTile
                        ? Visibility.Visible
                        : Visibility.Collapsed;
            }

            // 선택 타일을 전체 영상 영역으로 확장
            Grid.SetRow(selectedTile, 0);
            Grid.SetColumn(selectedTile, 0);

            /* 해당 Border가 두 개의 행과 두 개의 열을 차지하도록 설정 -> 전체 화면 */
            /* 다른 타일은 Collapsed로 숨겨짐 */
            /* 단, 타일만 숨기는 것이므로 나머지 세 카메라의 MediaPlayer와 RTSP 연결은 유지, 숨긴 채널도 감시를 계속한다. */
            Grid.SetRowSpan(selectedTile, 2);
            Grid.SetColumnSpan(selectedTile, 2);

            UpdateSelectedTile(cameraId);

            VideoGrid.UpdateLayout();

            AddLog(
                "INFO",
                $"{cameraId} 단일 화면 모드 전환");
        }


        // 4분할 화면 복귀
        private void SetQuadView()
        {
            _isSingleView = false;

            Border[] tiles = GetAllCameraTiles();

            for (int i = 0; i < tiles.Length; i++)
            {
                Border tile = tiles[i];

                tile.Visibility = Visibility.Visible;

                // 원래 2×2 위치 복원
                Grid.SetRow(tile, i / 2);
                Grid.SetColumn(tile, i % 2);

                Grid.SetRowSpan(tile, 1);
                Grid.SetColumnSpan(tile, 1);
            }

            if (SelectedCamera != null)
            {
                UpdateSelectedTile(SelectedCamera.CameraId);
            }
            else
            {
                UpdateSelectedTile(null);
            }

            VideoGrid.UpdateLayout();

            AddLog(
                "INFO",
                "4분할 영상관제 화면으로 전환");
        }


        // 4분할 버튼 클릭 이벤트
        private void QuadView_Click(
            object sender,
            RoutedEventArgs e)
        {
            SetQuadView();
        }

        // 선택 화면 확대 버튼 클릭 이벤트 -> 좌측 CAM-01~04 중 원하는 카메라를 선택하고 버튼 클릭 시 확대
        private void SingleView_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (SelectedCamera == null)
            {
                AddLog(
                    "WARNING",
                    "확대할 카메라를 먼저 선택하세요.");

                return;
            }

            SetSingleCameraView(
                SelectedCamera.CameraId);
        }

        // 상태와 로그를 MainWindow에 전달
        private void RegisterStreamSession(string cameraId, VideoView videoView,
            TextBlock title, TextBlock status)
        {
            if (_libVlc == null) throw new InvalidOperationException("VLC 엔진 초기화 필요");
            _streamSessions.Add(cameraId, new CameraStreamSession(cameraId, videoView, _libVlc, _watchdog,
                _reconnect, camera => !_isClosing && CameraGroups.Any(g => g.Cameras.Contains(camera))));
            _tiles.Add(cameraId, (title, status));
        }

        private void CameraListChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            // 그룹 이동 중의 일시적인 Remove/Add를 한 번에 반영한다.
            _listChanged = true;
            QueueCameraRefresh();
        }

        private void CameraPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(Camera.CameraId) or nameof(Camera.RtspUrl))
            {
                // 주소 변경과 ID 교체는 다음 화면 갱신을 기다리지 않고 연결 의도를 철회한다.
                SyncCameras();
                QueueCameraRefresh();
                return;
            }
            if (e.PropertyName == nameof(Camera.Name))
            {
                _listChanged = true;
                QueueCameraRefresh();
            }
        }

        private void UnsubscribeCameraList()
        {
            foreach (var group in _observedGroups) group.Cameras.CollectionChanged -= CameraListChanged;
            foreach (var camera in _observedCameras) camera.PropertyChanged -= CameraPropertyChanged;
            _observedGroups.Clear();
            _observedCameras.Clear();
        }

        private void SyncCameras()
        {
            _listChanged = false;
            UnsubscribeCameraList();
            foreach (var group in CameraGroups)
            {
                if (_observedGroups.Add(group)) group.Cameras.CollectionChanged += CameraListChanged;
                foreach (var camera in group.Cameras)
                    if (_observedCameras.Add(camera)) camera.PropertyChanged += CameraPropertyChanged;
            }

            foreach (var (id, session) in _streamSessions)
            {
                var camera = _observedCameras.FirstOrDefault(c =>
                    StringComparer.OrdinalIgnoreCase.Equals(c.CameraId, id));
                session.UpdateCamera(camera);
                _tiles[id].Title.Text = camera?.DisplayName ?? $"{id} | 미등록";
            }
            if (SelectedCamera != null) SelectedCameraText.Text = SelectedCamera.DisplayName;
        }

        private void OnCameraResult(CameraHealthResult _) => QueueCameraRefresh();
        private void OnReconnectChanged(CameraReconnectState _) => QueueCameraRefresh();

        private Task ReconnectAsync(string id, long expected, CancellationToken token) =>
            Dispatcher.InvokeAsync(() =>
            {
                if (_isClosing || token.IsCancellationRequested) return Task.CompletedTask;
                if (_listChanged) SyncCameras();
                return _streamSessions.TryGetValue(id, out var session)
                    ? session.ReconnectAsync(expected, token) : Task.CompletedTask;
            }, DispatcherPriority.Normal, token).Task.Unwrap();

        private void ReconnectSettings_Click(object sender, RoutedEventArgs e)
        {
            if (_isClosing) return;
            if (!_initialization.IsCompleted || _databaseService == null)
            {
                MessageBox.Show(this, "설정 저장 위치를 확인하려면 DB 초기화가 필요합니다.");
                return;
            }
            var window = new CameraReconnectWindow(_databaseService, _reconnectPolicy) { Owner = this };
            if (ShowSettingsDialog(window) != true || _isClosing) return;
            _reconnectPolicy = window.Policy;
            _reconnect.ApplyPolicy(_reconnectPolicy);
            QueueCameraRefresh();
        }

        private void OnCameraLog(string level, string message)
        {
            lock (_cameraLogWrites)
            {
                if (_cameraLogsClosed) return;
                var write = WriteCameraLogAsync(level, message);
                _cameraLogWrites.RemoveAll(task => task.IsCompleted);
                _cameraLogWrites.Add(write);
            }
        }

        private async Task WriteCameraLogAsync(string level, string message)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await WriteMonitoringLogAsync(level, message, timeout.Token); }
            catch (Exception ex) { Debug.WriteLine($"카메라 로그 저장 실패 {ex.GetType().Name}"); }
        }

        private void QueueCameraRefresh()
        {
            if (_isClosing || Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _refreshQueued, 1) != 0)
                return;
            Dispatcher.InvokeAsync(() =>
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                if (_isClosing) return;
                if (_listChanged) SyncCameras();
                // Dispatcher 대기 중 교체된 세션의 결과를 화면에 다시 쓰지 않는다.
                var results = _watchdog.GetAll().ToDictionary(x => x.CameraId, StringComparer.OrdinalIgnoreCase);
                var retries = _reconnect.GetAll().Where(r =>
                    results.GetValueOrDefault(r.CameraId)?.SessionId == r.ConnectionSessionId)
                    .ToDictionary(r => r.CameraId, StringComparer.OrdinalIgnoreCase);
                foreach (var camera in _observedCameras)
                {
                    camera.Health = results.GetValueOrDefault(camera.CameraId);
                    camera.Reconnect = retries.GetValueOrDefault(camera.CameraId);
                }
                foreach (var (id, tile) in _tiles)
                {
                    var health = results.GetValueOrDefault(id);
                    var retry = retries.GetValueOrDefault(id);
                    tile.Status.Text = health == null ? "●  연결 중지" :
                        $"●  {health.StatusText}   {health.DurationText}   {retry?.Label}";
                    tile.Status.TextTrimming = TextTrimming.CharacterEllipsis;
                    tile.Status.ToolTip = $"{tile.Status.Text}   {retry?.LastErrorMessage ?? health?.LastErrorMessage}";
                    tile.Status.Foreground = health?.Status switch
                    {
                        CameraHealthStatus.ONLINE => Brushes.LightGreen,
                        CameraHealthStatus.CONNECTING => Brushes.LightSkyBlue,
                        CameraHealthStatus.BUFFERING => Brushes.Gold,
                        CameraHealthStatus.STALLED or CameraHealthStatus.OFFLINE or CameraHealthStatus.ERROR => Brushes.Salmon,
                        _ => Brushes.LightGray
                    };
                }

                var active = results.Values.Where(h => h.IsMonitoring).ToArray();
                int Count(CameraHealthStatus state) => active.Count(h => h.Status == state);
                CameraSummaryText.Text = $"카메라 등록 {_observedCameras.Count}    감시 {active.Length}    " +
                    $"정상 {Count(CameraHealthStatus.ONLINE)}    연결 중 {Count(CameraHealthStatus.CONNECTING)}    " +
                    $"버퍼링 {Count(CameraHealthStatus.BUFFERING)}    장애 {active.Count(h => h.IsFault)}    " +
                    $"중지 {_observedCameras.Count - active.Length}    |    " +
                    (_reconnectPolicy.Enabled
                        ? $"재접속 대기 {retries.Values.Count(r => r.ReconnectStatus == CameraReconnectStatus.WAITING)}    " +
                          $"진행 {retries.Values.Count(r => r.ReconnectStatus is CameraReconnectStatus.RECONNECTING or CameraReconnectStatus.VERIFYING)}"
                        : "자동 재접속 꺼짐");
            });
        }

        private void InitializeStreamSessions()
        {
            Core.Initialize();

            // VLC 엔진은 한 번만 생성
            _libVlc = new LibVLC(
                "--no-video-title-show", "--stats", "--quiet");
            _watchdog.Start();

            RegisterStreamSession(
                "CAM-01",
                Cam01VideoView, Cam01Title,
                Cam01StatusText);

            RegisterStreamSession(
                "CAM-02",
                Cam02VideoView, Cam02Title,
                Cam02StatusText);

            RegisterStreamSession(
                "CAM-03",
                Cam03VideoView, Cam03Title,
                Cam03StatusText);

            RegisterStreamSession(
                "CAM-04",
                Cam04VideoView, Cam04Title,
                Cam04StatusText);

            ConnectionStateText.Text = "VLC READY";
        }

        // 실제 스트림을 재생하는 메서드(RTSP 영상 재생 기능)
        private async Task PlayCameraStreamAsync(Camera camera)
        {
            if (_isClosing) return;
            if (!_streamSessions.TryGetValue(
                camera.CameraId,
                out CameraStreamSession? session))
            {
                AddLog(
                    "WARNING",
                    $"{camera.CameraId}는 현재 영상 출력 영역에 할당되지 않았습니다.");

                return;
            }

            try
            {
                await session.StartAsync(camera);
            }
            catch (Exception ex)
            {
                AddLog(
                    "ERROR",
                    $"{camera.CameraId} 영상 연결 실패 ({ex.GetType().Name})");
            }
        }

        



        // 프로그램 시작 시 DB 접속
        private async void MainWindow_Loaded(
            object sender,
            RoutedEventArgs e)
        {
            if (_initialized || _isClosing) return;
            _initialized = true;
            _initialization = InitializeMainAsync();
            try { await _initialization; }
            finally
            {
                if (!_isClosing)
                {
                    _reconnect.Start(_reconnectPolicy);
                    _monitor.Start();
                    _automatic?.Start();
                    _diagnostics.Start();
                }
            }
        }

        private async Task InitializeMainAsync()
        {
            // VLC 초기화
            try
            {
                InitializeStreamSessions();
            }
            catch (Exception ex)
            {
                ConnectionStateText.Text = "VLC ERROR";

                AddLog(
                    "ERROR",
                    $"VLC 초기화 실패: {DatabaseService.FailureReason(ex)}");

                MessageBox.Show(
                    $"VLC 초기화 실패\n{DatabaseService.FailureReason(ex)}");

                return;
            }

            string? connectionString =
                Environment.GetEnvironmentVariable("VIDEOMONITOR_DB");

            if (string.IsNullOrWhiteSpace(connectionString))
            {
                ConnectionStateText.Text = "DB CONFIG ERROR";

                MessageBox.Show(
                    "VIDEOMONITOR_DB 환경변수를 설정하세요.");

                return;
            }

            try
            {
                _databaseService =
                    new DatabaseService(connectionString);

                // DB 테이블 초기화
                await _databaseService.InitializeAsync();
                if (_isClosing) return;
                try { _reconnectPolicy = await _databaseService.LoadReconnectPolicyAsync(); }
                catch (Exception)
                {
                    _reconnectPolicy = new() { Enabled = false };
                    AddLog("ERROR", "재접속 설정 읽기 실패 · 자동 재접속을 끕니다. 설정을 다시 저장하세요.");
                }
                if (_isClosing) return;
                var storage = new StorageManagementService(_recordingStoragePath);
                _deletion = new RecordingDeletionService(_databaseService, storage);
                await _deletion.RecoverAsync();
                if (_isClosing) return;

                // 카메라 목록 조회
                var groups =
                    await _databaseService.LoadCameraGroupsAsync();

                if (_isClosing) return;
                CameraGroups.Clear();

                foreach (var group in groups)
                {
                    CameraGroups.Add(group);
                }

                // 과거 이벤트 로그 조회
                var logs =
                    await _databaseService.LoadRecentEventLogsAsync();

                if (_isClosing) return;
                EventLogs.Clear();

                foreach (var log in logs)
                {
                    EventLogs.Add(log);
                }

                _automatic = new AutomaticRetentionService(_monitor, storage, _databaseService, _deletion,
                    () => Dispatcher.Invoke(() => Application.Current.Windows.OfType<RecordingWindow>()
                        .SelectMany(w => w.CurrentPlaybackPaths).ToArray()), WriteMonitoringLogAsync);
                _automatic.StatusChanged += OnAutomaticChanged;
                _listChanged = true;
                QueueCameraRefresh();
                ConnectionStateText.Text = "DB CONNECTED";

                AddLog(
                    "SYSTEM",
                    "PostgreSQL 연결 및 데이터 조회 완료");
            }
            catch (Exception ex)
            {
                if (_isClosing) return;
                ConnectionStateText.Text = "DB ERROR";

                Debug.WriteLine(ex.GetType().Name);

                MessageBox.Show(
                    $"데이터베이스 연결 실패\n{ex.GetType().Name} · 서버와 환경변수를 확인하세요.",
                    "DB Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }

            // 녹화
            if (!_isClosing) InitializeRecordingManager();
        }



        private void InitializeRecordingManager()
        {
            string ffmpegPath =
                Environment.GetEnvironmentVariable(
                    "VIDEOMONITOR_FFMPEG")
                ?? @"C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin\ffmpeg.exe";

            if (_databaseService == null) return;
            var journal = new RecordingJournal(_recordingStoragePath, _databaseService.RecordingScope);
            string probe = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ffmpegPath))!, "ffprobe.exe");
            bool databaseOffline = false;
            _registrationUpdate = sample =>
            {
                if (databaseOffline && sample.Database == "ONLINE") journal.RequestRecovery();
                databaseOffline = sample.Database == "ERROR";
            };
            _diagnostics.Updated += _registrationUpdate;
            _registrationWorker = Task.Run(() => journal.RunAsync(_databaseService, probe,
                RecordingManager_LogGenerated, _registrationStop.Token));
            _recordingManager = new RecordingManager(
                ffmpegPath,
                _recordingStoragePath,
                segmentSeconds: 30) { Journal = journal };

            // 녹화 파일 DB 저장 이벤트
            _recordingManager.SegmentCompleted +=
                SaveRecordingSegmentAsync;

            // 로그 이벤트
            _recordingManager.LogGenerated +=
                RecordingManager_LogGenerated;

            // 카메라별 녹화 상태 이벤트
            _recordingManager.RecordingStateChanged +=
                RecordingManager_RecordingStateChanged;

            AddLog(
                "SYSTEM",
                "다중 카메라 녹화 관리자 초기화 완료");
        }

        // 녹화 상태 전달
        private void RecordingManager_RecordingStateChanged(
            string cameraId,
            bool isRecording)
        {
            if (_isClosing || Dispatcher.HasShutdownStarted)
                return;

            _ = Dispatcher.InvokeAsync(() =>
            {
                if (_isClosing) return;
                TextBlock? statusText = cameraId switch
                {
                    "CAM-01" => Cam01RecordingStatusText,
                    "CAM-02" => Cam02RecordingStatusText,
                    "CAM-03" => Cam03RecordingStatusText,
                    "CAM-04" => Cam04RecordingStatusText,
                    _ => null
                };

                if (statusText == null)
                    return;

                isRecording = _recordingManager?.IsRecording(cameraId) == true;
                statusText.Text = isRecording
                    ? "REC: ON"
                    : "REC: OFF";

                statusText.Foreground = isRecording
                    ? Brushes.Red
                    : Brushes.LightGray;
            });
        }



        // 녹화 시작 버튼

        private async void StartRecording_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (_isClosing) return;
            if (SelectedCamera == null)
            {
                AddLog("WARNING", "녹화할 카메라를 선택하세요.");
                return;
            }

            if (_recordingManager == null)
            {
                AddLog("ERROR", "녹화 관리자가 초기화되지 않았습니다.");
                return;
            }

            var camera = SelectedCamera;
            try
            {
                await _recordingManager.StartAsync(camera);
            }
            catch (Exception ex)
            {
                AddLog(
                    "ERROR",
                    $"{camera.CameraId} 녹화 시작 실패: {DatabaseService.FailureReason(ex)}");

                if (_isClosing) return;
                MessageBox.Show(
                    $"녹화 시작 실패\n{DatabaseService.FailureReason(ex)}");
            }
        }


        // 녹화 정지 버튼

        private async void StopRecording_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (_isClosing) return;
            if (SelectedCamera == null)
            {
                AddLog("WARNING", "녹화를 정지할 카메라를 선택하세요.");
                return;
            }

            if (_recordingManager == null)
                return;

            var id = SelectedCamera.CameraId;
            try
            {
                await _recordingManager.StopAsync(id);
            }
            catch (Exception ex)
            {
                AddLog(
                    "ERROR",
                    $"{id} 녹화 정지 실패: {ex.GetType().Name}");
            }
        }


        // 전체 카메라 녹화 시작
        private async void StartAllRecording_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (_isClosing) return;
            if (_recordingManager == null)
            {
                AddLog("ERROR", "녹화 관리자가 초기화되지 않았습니다.");
                return;
            }

            var cameras = CameraGroups
                .SelectMany(g => g.Cameras)
                .ToList();

            if (cameras.Count == 0)
            {
                AddLog("WARNING", "등록된 카메라가 없습니다.");
                return;
            }

            await _recordingManager.StartAllAsync(cameras);
        }


        // 전체 녹화 정지
        private async void StopAllRecording_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (_isClosing) return;
            if (_recordingManager == null)
                return;

            await _recordingManager.StopAllAsync();
        }

        // 녹화 로그 이벤트 연결
        private void RecordingManager_LogGenerated(
            string level,
            string message)
        {
            if (_isClosing)
            {
                OnCameraLog(level, message);
                return;
            }
            if (!Dispatcher.HasShutdownStarted)
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (_isClosing) OnCameraLog(level, message);
                    else AddLog(level, message);
                });
        }


        // 저장 실패는 세그먼트 감시자에게 전달한다. DB 성공 전에 완료로 표시하지 않는다.
        private async Task SaveRecordingSegmentAsync(
            Recording recording)
        {
            if (_databaseService == null)
            {
                throw new InvalidOperationException(
                    "데이터베이스가 연결되지 않았습니다.");
            }

            recording.RecordingId = await _databaseService.InsertRecordingAsync(recording);
            RecordingManager_LogGenerated(recording.Status == "COMPLETED" ? "INFO" : "ERROR",
                $"녹화 DB 등록 {recording.Status} · {Path.GetFileName(recording.FilePath)} (ID: {recording.RecordingId})");
        }

        // RecordingService에서 발생한 로그 수신
        private void RecordingService_LogGenerated(
            string level,
            string message)
        {
            if (_isClosing || Dispatcher.HasShutdownStarted)
                return;

            _ = Dispatcher.InvokeAsync(() =>
            {
                AddLog(level, message);
            });
        }



        private AutomaticRetentionResult? _shownExecution;

        private void OnAutomaticChanged(AutomaticRetentionStatus status)
        {
            if (_isClosing || Dispatcher.HasShutdownStarted) return;
            Dispatcher.InvokeAsync(() =>
            {
                if (_isClosing) return;
                AutoStatusText.Text = status.Label;
                AutoStatusText.ToolTip = status.Message;
                if (status.LastExecution is not { } execution || _shownExecution == execution) return;
                _shownExecution = execution;
                var ids = execution.Deletion.Items.Where(i => i.Status != DeletionStatus.SKIPPED)
                    .Select(i => i.RecordingId).ToHashSet();
                if (ids.Count == 0) return;
                foreach (var window in Application.Current.Windows.OfType<RecordingWindow>().ToArray())
                    window.InvalidateDeleted(ids);
            });
        }

        private void OnDiskUpdated(StorageMonitoringResult result)
        {
            if (_isClosing || Dispatcher.HasShutdownStarted) return;
            Dispatcher.InvokeAsync(() =>
            {
                if (_isClosing) return;
                string used = result.UsedPercent is double percent ? $"{percent:F1}%" : "—";
                DiskStatusText.Foreground = StorageWindow.HealthBrush(result.Status);
                DiskStatusText.Text = $"디스크  {result.Status}    |    여유 {StorageMonitoringResult.Capacity(result.FreeBytes)}" +
                    $"    |    최소 {StorageMonitoringResult.Capacity(result.MinimumFreeBytes)}    |    사용률 {used}" +
                    $"    |    {result.CheckedAt:HH:mm:ss}    {result.ErrorMessage}";
                DiskStatusText.ToolTip = result.ErrorMessage ?? "저장소 관리 열기";
            });
        }

        private async Task WriteMonitoringLogAsync(string level, string message, System.Threading.CancellationToken token)
        {
            if (!_isClosing && !Dispatcher.HasShutdownStarted)
                await Dispatcher.InvokeAsync(() => { if (!_isClosing) DisplayLog(level, message); },
                    DispatcherPriority.Normal, token);
            if (_databaseService != null)
                await _databaseService.SaveEventLogAsync(level, message, token);
        }

        internal bool IsShuttingDown => _isClosing;
        private Window? _settingsDialog;

        private bool? ShowSettingsDialog(Window dialog)
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _settingsDialog = dialog;
            _ = _windowWork.Run(() => closed.Task);
            try { return dialog.ShowDialog(); }
            finally
            {
                _settingsDialog = null;
                closed.TrySetResult();
            }
        }

        private bool _closeReady;
        private readonly WindowWork _windowWork = new();
        private Action<SystemDiagnosticsSnapshot>? _registrationUpdate;

        private async void MainWindow_Closing(object? sender, CancelEventArgs e)
        {
            if (_closeReady) return;
            e.Cancel = true;
            if (_isClosing) return;
            _isClosing = true;
            IsEnabled = false;
            Title = "VideoMonitor · 안전하게 종료하는 중";
            try
            {
                var shutdown = ShutdownAsync();
                await Task.Yield(); // 첫 Closing이 반환된 후에만 Close를 다시 호출한다.
                if (await Task.WhenAny(shutdown, Task.Delay(TimeSpan.FromSeconds(10))) != shutdown)
                    Title = "종료 대기 중 · 녹화 파일과 사용 중인 자원을 보호하고 있습니다";
                if (await shutdown)
                {
                    _closeReady = true;
                    Close();
                    return;
                }
            }
            catch (Exception ex) { Trace.TraceError($"종료 오류 · {ex.GetType().Name}"); }
            Title = "종료 실패 · 미확인 자원 유지 · 녹화 및 DB 상태 확인 필요";
        }

        private async Task<bool> ShutdownAsync()
        {
            // 독립 작업에 먼저 중지를 전달한다. 초기화 도중에는 새 관리자를 만들지 않는다.
            var recording = ShutdownSteps.RunAsync("녹화", () =>
                _recordingManager?.DisposeAsync().AsTask() ?? Task.CompletedTask);
            var playback = ShutdownSteps.RunAsync("재생", () =>
                _recordingWindow?.ShutdownAsync() ?? Task.CompletedTask);
            var deletion = ShutdownSteps.RunAsync("삭제 배치", () => _deletion?.StopAsync() ?? Task.CompletedTask);
            var automatic = ShutdownSteps.RunAsync("자동 보존", () => _automatic?.StopAsync() ?? Task.CompletedTask);
            var diagnostics = ShutdownSteps.RunAsync("진단·CSV", _diagnostics.ShutdownAsync);
            var monitor = ShutdownSteps.RunAsync("저장소 감시", _monitor.StopAsync);
            var journal = ShutdownSteps.RunAsync("등록 재처리", () =>
                Task.WhenAll(_registrationStop.CancelAsync(), _registrationWorker));

            bool windows = ShutdownSteps.Run("저장소 창", () => _storageWindow?.PrepareForShutdown());
            windows &= ShutdownSteps.Run("진단 창", () => _diagnosticsWindow?.PrepareForShutdown());
            windows &= ShutdownSteps.Run("설정 창", () => _settingsDialog?.Close());
            var pending = ShutdownSteps.RunAsync("창 작업", _windowWork.StopAsync);
            CameraGroups.CollectionChanged -= CameraListChanged;
            UnsubscribeCameraList();
            _monitor.ResultUpdated -= OnDiskUpdated;
            if (_automatic != null) _automatic.StatusChanged -= OnAutomaticChanged;
            if (_registrationUpdate != null) _diagnostics.Updated -= _registrationUpdate;
            _watchdog.ResultUpdated -= OnCameraResult;
            _reconnect.StateChanged -= OnReconnectChanged;
            foreach (var session in _streamSessions.Values) session.BeginShutdown();
            var live = ShutdownSteps.RunAsync("관제", StopLiveAsync);

            bool initialized = await ShutdownSteps.RunAsync("초기화", () => _initialization);
            bool registered = await journal;
            if (registered) _registrationStop.Dispose();
            bool recorded = await recording;
            if (recorded && _recordingManager != null)
            {
                _recordingManager.SegmentCompleted -= SaveRecordingSegmentAsync;
                _recordingManager.LogGenerated -= RecordingManager_LogGenerated;
                _recordingManager.RecordingStateChanged -= RecordingManager_RecordingStateChanged;
                _recordingManager = null;
            }

            bool played = await playback;
            bool stoppedLive = await live;
            var completed = await Task.WhenAll(diagnostics, pending, deletion, automatic, monitor);
            bool databaseSafe = initialized && registered && recorded && played && windows && completed.All(ok => ok);
            // 카메라 로그는 통지 큐의 마지막 구독자까지 반환된 후에만 확정된다.
            await Dispatcher.Yield(DispatcherPriority.Background);
            Task[] cameraLogs;
            lock (_cameraLogWrites)
            {
                _cameraLogsClosed = true;
                cameraLogs = _cameraLogWrites.ToArray();
            }
            databaseSafe &= await ShutdownSteps.RunAsync("이벤트 로그", () =>
                Task.WhenAll(cameraLogs.Concat(_logWrites)));

            bool engineSafe = played && stoppedLive;
            if (engineSafe && _libVlc != null)
            {
                engineSafe = await ShutdownSteps.RunAsync("LibVLC", () => Task.Run(_libVlc.Dispose));
                if (engineSafe) _libVlc = null;
            }
            if (databaseSafe && _databaseService != null)
            {
                databaseSafe = await ShutdownSteps.RunAsync("DB 풀", () => _databaseService.DisposeAsync().AsTask());
                if (databaseSafe) _databaseService = null;
            }
            return engineSafe && databaseSafe;
        }

        private async Task StopLiveAsync()
        {
            var reconnect = ShutdownSteps.RunAsync("재접속", _reconnect.StopAsync);
            var watchdog = ShutdownSteps.RunAsync("카메라 감시", _watchdog.StopAsync);
            bool stopped = (await Task.WhenAll(reconnect, watchdog)).All(ok => ok);
            _reconnect.LogGenerated -= OnCameraLog;
            _watchdog.LogGenerated -= OnCameraLog;
            if (!stopped) throw new InvalidOperationException("관제 작업 종료 미확인");

            // 같은 타일에서만 작업 꼬리와 세마포어를 공유한다.
            var releases = _streamSessions.Values.Select(session => ShutdownSteps.RunAsync(
                "관제 플레이어", () => session.DisposeAsync().AsTask())).ToArray();
            if ((await Task.WhenAll(releases)).Contains(false))
                throw new InvalidOperationException("관제 플레이어 종료 미확인");
            _streamSessions.Clear();
        }


        // 카메라 관리 창
        private void ManageCameras_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (_isClosing) return;
            if (_databaseService == null)
            {
                MessageBox.Show("데이터베이스에 연결되지 않았습니다.");
                return;
            }

            CameraManagementWindow window =
                new CameraManagementWindow(
                    CameraGroups,
                    _databaseService, _recordingManager);

            window.Owner = this;

            window.LogGenerated += message =>
            {
                AddLog("INFO", message);
            };

            ShowSettingsDialog(window);

            // 삭제된 카메라 선택 상태 초기화
            if (SelectedCamera != null &&
                !CameraGroups.Any(
                    g => g.Cameras.Contains(SelectedCamera)))
            {
                SelectedCamera = null;

                SelectedCameraText.Text =
                    "선택된 카메라 없음";
            }
        }

        // 카메라 선택, 확대된 상태에서 다른 카메라 선택하면 영상도 확대된 상태로 변경
        private void CameraTree_SelectedItemChanged(
            object sender,
            RoutedPropertyChangedEventArgs<object> e)
        {
            if (_isClosing) return;
            if (e.NewValue is Camera camera)
            {
                SelectedCamera = camera;

                SelectedCameraText.Text = camera.DisplayName;

                UpdateSelectedTile(camera.CameraId);

                // 단일 화면 상태에서 다른 카메라를 선택하면
                // 해당 카메라로 즉시 확대 화면 변경
                if (_isSingleView)
                {
                    SetSingleCameraView(camera.CameraId);
                }

                AddLog(
                    "INFO",
                    $"카메라 선택: {camera.DisplayName}");
            }
            else
            {
                SelectedCamera = null;

                SelectedCameraText.Text =
                    "선택된 카메라 없음";

                UpdateSelectedTile(null);
            }
        }

        // 연결 테스트
        private async void ConnectTest_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (SelectedCamera == null)
            {
                AddLog("WARNING", "카메라를 먼저 선택하세요.");
                return;
            }

            if (_isClosing) return;
            await PlayCameraStreamAsync(SelectedCamera); // 실제 RTSP 영상을 재생
        }

        // 연결 해제
        // CAM-01을 중지해도 CAM-02, CAM-03, CAM-04는 영향을 받지 않음
        private void DisconnectTest_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (_isClosing) return;
            if (SelectedCamera == null)
            {
                AddLog("WARNING", "카메라를 먼저 선택하세요.");
                return;
            }

            if (!_streamSessions.TryGetValue(
                SelectedCamera.CameraId,
                out CameraStreamSession? session))
            {
                AddLog(
                    "WARNING",
                    "해당 카메라의 영상 세션을 찾을 수 없습니다.");

                return;
            }

            session.StopByUser();
        }

        // 이벤트 로그 추가
        private readonly List<Task> _logWrites = [];
        private void AddLog(
            string level,
            string message)
        {
            if (_isClosing) return;
            message = DatabaseService.SafeLog(message);
            DisplayLog(level, message);
            _logWrites.RemoveAll(t => t.IsCompleted);
            _logWrites.Add(PersistEventLogSafelyAsync(level, message));
        }

        private void DisplayLog(string level, string message)
        {
            EventLogs.Insert(0, new EventLogItem
            {
                Time = DateTime.Now.ToString(
                    "yyyy-MM-dd HH:mm:ss"),

                Level = level,
                Message = DatabaseService.SafeLog(message)
            });

            while (EventLogs.Count > 100)
            {
                EventLogs.RemoveAt(EventLogs.Count - 1);
            }
        }

        private async Task PersistEventLogSafelyAsync(
            string level,
            string message)
        {
            if (_databaseService == null)
                return;

            try
            {
                await _databaseService.SaveEventLogAsync(
                    level,
                    message);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    $"이벤트 로그 저장 실패: {ex.GetType().Name}");
            }
        }

        // 녹화 검색 및 재생 화면으로 이동하는 버튼 클릭
        private void OpenRecordingWindow_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (_isClosing) return;
            if (_recordingWindow != null)
            {
                if (!_recordingWindow.IsEnabled) return; // 비동기 종료 중
                if (_recordingWindow.WindowState == WindowState.Minimized)
                    _recordingWindow.WindowState = WindowState.Normal;

                _recordingWindow.Activate();
                return;
            }

            if (_databaseService == null)
            {
                MessageBox.Show(
                    "데이터베이스 연결이 필요합니다.");

                return;
            }

            if (_libVlc == null)
            {
                MessageBox.Show(
                    "VLC 엔진이 초기화되지 않았습니다.");

                return;
            }

            var cameras = CameraGroups
                .SelectMany(g => g.Cameras)
                .ToList();

            _recordingWindow = new RecordingWindow(
                _databaseService,
                _libVlc,
                cameras)
            {
                Owner = this
            };

            _recordingWindow.Closed += RecordingWindow_Closed;
            _recordingWindow.Show();
        }

        private void RecordingWindow_Closed(object? sender, EventArgs e)
        {
            if (sender is not RecordingWindow window) return;
            window.Closed -= RecordingWindow_Closed;
            _recordingWindow = null;
        }



    }
}
