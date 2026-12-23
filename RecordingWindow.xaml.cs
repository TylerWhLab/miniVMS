
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using VideoMonitor.Models;
using VideoMonitor.Services;
using static VideoMonitor.Models.PlaybackChannelStatus;

namespace VideoMonitor
{
    // 녹화 검색 및 재생 전용 화면
    public partial class RecordingWindow : Window
    {
        private readonly DatabaseService _databaseService;

        // MainWindow에서 전달받은 공유 VLC 엔진
        private readonly LibVLC _libVlc;

        private readonly List<PlaybackChannel> _channels = [];
        private readonly List<MediaPlayer> _players = [];
        internal int PlayerCount => _players.Count;
        internal int ProtectedFileCount => _channels.Count(c => c.ProtectedPath != null);
        private readonly MultiChannelPlaybackService _multi;
        private readonly VideoView[] _views;
        private readonly TextBlock[] _titles, _details;
        private readonly DispatcherTimer _positionTimer;
        private readonly List<Task> _logs = [];
        private readonly ObservableCollection<Camera> _selection = [];
        private CancellationTokenSource? _search;
        private Task? _cancelSearch;
        private Task _searchTask = Task.CompletedTask;
        private int _searchVersion;
        private bool _ready, _isDisposed, _singlePaused, _quad = true;
        private Task? _shutdown;
        private bool Multi => MultiMode.IsChecked == true;

        internal string[] CurrentPlaybackPaths => _channels
            .SelectMany(c => new[] { c.ProtectedPath, c.State.Status is ERROR or ENDED or NO_RECORDING
                ? null : c.State.CurrentRecording?.FilePath })
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        internal void InvalidateDeleted(ISet<long> ids)
        {
            if (_isDisposed) return;
            _searchVersion++;
            _cancelSearch ??= _search?.CancelAsync();
            if (Multi)
            {
                _multi.RemoveDeleted(ids);
                RefreshReference();
            }
            else
            {
                foreach (var item in RecordingItems.Where(r => ids.Contains(r.RecordingId)).ToList())
                    RecordingItems.Remove(item);
                _timelineRecordings.RemoveAll(r => ids.Contains(r.RecordingId));
                if (_currentRecording != null)
                    _currentRecordingIndex = _timelineRecordings.IndexOf(_currentRecording);
            }
            SearchResultText.Text = "삭제 결과 반영 · 필요 시 다시 검색하세요.";
            RenderTimeline();
        }

        private Recording? _currentRecording;
        private bool _isUpdatingSlider;
        private List<Recording> _timelineRecordings = new();
        private int _currentRecordingIndex = -1;
        private DateTime _timelineDate = DateTime.Today;
        private Rectangle? _playhead;
        private TimeSpan _singleOffset;

        public ObservableCollection<Camera> Cameras { get; }
            = new ObservableCollection<Camera>();

        public ObservableCollection<Recording> RecordingItems { get; }
            = new ObservableCollection<Recording>();

        public RecordingWindow(
            DatabaseService databaseService,
            LibVLC libVlc,
            IEnumerable<Camera> cameras)
        {
            InitializeComponent();

            _databaseService = databaseService;
            _libVlc = libVlc;

            foreach (var camera in cameras)
            {
                Cameras.Add(camera);
            }

            DataContext = this;

            CameraComboBox.SelectedIndex = 0;

            StartDatePicker.SelectedDate = DateTime.Today;
            EndDatePicker.SelectedDate = DateTime.Today;

            _views = [PlaybackVideoView, PlaybackVideoView2, PlaybackVideoView3, PlaybackVideoView4];
            _titles = [TileTitle1, TileTitle2, TileTitle3, TileTitle4];
            _details = [TileInfo1, TileInfo2, TileInfo3, TileInfo4];
            _multi = new MultiChannelPlaybackService(_channels, QueueLog);
            _multi.ChannelChanged += ShowChannel;
            _multi.StatusChanged += ShowStatus;
            EnsurePlayers(1);
            _positionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _positionTimer.Tick += PositionTimer_Tick;
            _ready = true;
            RefreshLayout();
        }

        private void EnsurePlayers(int count)
        {
            if (count > MultiChannelPlaybackService.MaxChannels) throw new ArgumentOutOfRangeException(nameof(count));
            while (_channels.Count < count)
            {
                var player = new MediaPlayer(_libVlc);
                _players.Add(player);
                _views[_channels.Count].MediaPlayer = player;
                _channels.Add(new PlaybackChannel(_libVlc, player, _databaseService.CanPlayAsync, QueueLog));
            }
        }

        private void QueueLog(string level, string message)
        {
            var safe = CameraWatchdogService.RedactAddress(message);
            var write = Task.Run(async () =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await _databaseService.SaveEventLogAsync(level, safe, timeout.Token); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"재생 로그 저장 실패 {ex.GetType().Name}"); }
            });
            lock (_logs)
            {
                _logs.RemoveAll(t => t.IsCompleted);
                _logs.Add(write);
            }
        }

        private static DateTimeOffset GetLocalDayBoundary(DateTime date) => MasterPlaybackClock.DayBoundary(date);

        private void SearchRecordings_Click(object sender, RoutedEventArgs e)
        {
            if (_isDisposed || !_searchTask.IsCompleted) return;
            Camera[] cameras = Multi ? _selection.ToArray() :
                CameraComboBox.SelectedItem is Camera selected ? [selected] : [];
            if (cameras.Length == 0)
            {
                SearchResultText.Text = "카메라를 선택하세요.";
                return;
            }
            var start = StartDatePicker.SelectedDate;
            var end = Multi ? start : EndDatePicker.SelectedDate;
            if (start == null || end == null || start > end || end.Value.Date == DateTime.MaxValue.Date)
            {
                SearchResultText.Text = "검색 날짜를 확인하세요.";
                return;
            }
            ResetResults();
            _searchTask = SearchAsync(cameras, start.Value.Date, end.Value.Date, _searchVersion);
        }

        private async Task SearchAsync(Camera[] cameras, DateTime start, DateTime end, int version)
        {
            SearchButton.IsEnabled = false;
            SearchResultText.Text = "검색 중…";
            using var source = _search = new CancellationTokenSource();
            try
            {
                var from = GetLocalDayBoundary(start);
                var until = GetLocalDayBoundary(end.AddDays(1));
                var results = await _databaseService.SearchRecordingsAsync(
                    cameras.Select(c => c.CameraId).ToArray(), from, until, source.Token);

                if (version != _searchVersion || _isDisposed) return;
                _timelineDate = start;
                if (Multi)
                {
                    EnsurePlayers(cameras.Length);
                    _multi.Register(cameras, results, from, until);
                    RefreshReference();
                    RefreshLayout();
                    UpdateMaster();
                }
                else
                {
                    _timelineRecordings = results;
                    foreach (var recording in results.AsEnumerable().Reverse()) RecordingItems.Add(recording);
                }
                RenderTimeline();
                SearchResultText.Text = $"{cameras.Length}대 · 녹화 {results.Count:N0}건";
                PlaybackStatusText.Text = "재생 대기";
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (_isDisposed || version != _searchVersion) return;
                SearchResultText.Text = "검색 실패 · DB 연결과 검색 범위를 확인하세요.";
                QueueLog("ERROR", $"녹화 검색 실패 ({ex.GetType().Name})");
            }
            finally
            {
                _search = null;
                if (_cancelSearch != null) await _cancelSearch;
                _cancelSearch = null;
                if (!_isDisposed) SearchButton.IsEnabled = true;
            }
        }

        private void ResetResults()
        {
            _searchVersion++;
            _cancelSearch ??= _search?.CancelAsync();
            StopPlayback();
            _multi.Clear();
            RecordingItems.Clear();
            _timelineRecordings.Clear();
            _currentRecordingIndex = -1;
            MasterTimeText.Text = "";
            SearchResultText.Text = "검색 조건을 선택하세요.";
            PlaybackStatusText.Text = "재생 대기";
            RefreshLayout();
            RenderTimeline();
        }

        // 단일 모드는 파일의 실제 재생 위치와 종료 신호로 다음 파일을 결정한다.
        private void PlayRecording(int index, double startOffsetSeconds = 0)
        {
            if (_isDisposed || Multi || index < 0 || index >= _timelineRecordings.Count) return;
            _currentRecordingIndex = index;
            var recording = _currentRecording = _timelineRecordings[index];
            RecordingGrid.SelectedItem = recording;
            RecordingGrid.ScrollIntoView(recording);
            _singlePaused = false;
            _singleOffset = TimeSpan.FromSeconds(startOffsetSeconds);
            ShowSlider(null);
            UpdateSingle(true);
            PlaybackStatusText.Text = "녹화 파일 준비 중";
            _positionTimer.Start();
        }

        private void UpdateSingle(bool seek)
        {
            _channels[0].Update(_currentRecording, _currentRecordingIndex, _singleOffset,
                _singlePaused, 1, false, seek);
        }

        // 사용자가 타임라인을 클릭하면 해당 시간의 녹화 파일 찾기
        private void TimelineCanvas_MouseLeftButtonDown(
            object sender,
            MouseButtonEventArgs e)
        {
            if (!_ready || _isDisposed || _timelineDate == DateTime.MaxValue.Date) return;
            if (!Multi && _timelineRecordings.Count == 0)
            {
                PlaybackStatusText.Text = "녹화 데이터가 없습니다.";
                return;
            }

            double width = TimelineCanvas.ActualWidth;

            if (width <= 0)
                return;

            Point position = e.GetPosition(TimelineCanvas);

            double ratio = Math.Clamp(
                position.X / width,
                0,
                1);

            DateTimeOffset dayStart =
                GetLocalDayBoundary(_timelineDate);

            DateTimeOffset dayEnd =
                GetLocalDayBoundary(_timelineDate.AddDays(1));

            DateTimeOffset targetTime =
                dayStart.AddSeconds(
                    (dayEnd - dayStart).TotalSeconds * ratio);

            if (Multi)
            {
                SeekAll(targetTime);
                return;
            }
            // 클릭한 시각을 포함하는 녹화 파일 검색
            int index = _timelineRecordings.FindIndex(r =>
            {
                DateTimeOffset start = r.StartedAt.ToLocalTime();
                DateTimeOffset end = r.EndedAt.ToLocalTime();

                return targetTime >= start &&
                       targetTime < end;
            });

            if (index < 0)
            {
                PlaybackStatusText.Text =
                    $"{targetTime.LocalDateTime:HH:mm:ss} " +
                    "- 녹화 데이터 없음";

                return;
            }

            PlayRecording(index, (targetTime - _timelineRecordings[index].StartedAt).TotalSeconds);
        }

        private void TimelineCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!_isDisposed) RenderTimeline();
        }

        // 선택한 녹화 영상 재생
        private void PlaySelected_Click(
    object sender,
    RoutedEventArgs e)
        {
            if (_isDisposed) return;
            if (Multi)
            {
                if (!HasTracks()) return;
                _multi.Play();
                _positionTimer.Start();
                return;
            }
            if (_singlePaused && _currentRecording != null)
            {
                _singlePaused = false;
                UpdateSingle(false);
                _positionTimer.Start();
                return;
            }

            if (RecordingGrid.SelectedItem is not Recording recording)
            {
                MessageBox.Show("재생할 녹화 영상을 선택하세요.");
                return;
            }

            int index = _timelineRecordings.FindIndex(
                r => r.RecordingId == recording.RecordingId);

            if (index < 0)
                return;

            PlayRecording(index);
        }

        // 다음 영상 이동
        private void NextRecording_Click(
    object sender,
    RoutedEventArgs e)
        {
            if (_isDisposed) return;
            if (Multi) { MoveReference(true); return; }
            int nextIndex = _currentRecordingIndex + 1;

            if (nextIndex >= _timelineRecordings.Count)
            {
                PlaybackStatusText.Text =
                    "마지막 녹화 영상입니다.";

                return;
            }

            PlayRecording(nextIndex);
        }

        // 이전 영상 이동
        private void PreviousRecording_Click(
    object sender,
    RoutedEventArgs e)
        {
            if (_isDisposed) return;
            if (Multi) { MoveReference(false); return; }
            int previousIndex = _currentRecordingIndex - 1;

            if (previousIndex < 0)
            {
                PlaybackStatusText.Text =
                    "첫 번째 녹화 영상입니다.";

                return;
            }

            PlayRecording(previousIndex);
        }

        // 일시정지
        private void PausePlayback_Click(object sender, RoutedEventArgs e)
        {
            if (_isDisposed) return;
            if (Multi) { _multi.Pause(); return; }
            if (_currentRecording == null) return;
            _singlePaused = true;
            UpdateSingle(false);
        }

        private void StopPlayback_Click(object sender, RoutedEventArgs e) => StopPlayback();

        private void StopPlayback()
        {
            if (_isDisposed) return;
            _positionTimer.Stop();
            if (_multi.Tracks.Length > 0) _multi.Stop();
            else _channels[0].Stop();
            _currentRecording = null;
            _singlePaused = false;
            ShowSlider(null);
            PlaybackStatusText.Text = "재생 정지";
            if (_playhead != null) _playhead.Visibility = Visibility.Collapsed;
            if (!Multi) _details[0].Text = "";
        }

        // 현재 영상이 재생되는 동안 타임라인의 빨간색 위치 표시선도 이동
        private void UpdatePlayhead(DateTimeOffset currentTime)
        {
            if (_playhead == null || _timelineDate == DateTime.MaxValue.Date)
                return;

            double width = TimelineCanvas.ActualWidth;

            if (width <= 0)
                return;

            DateTimeOffset dayStart =
                GetLocalDayBoundary(_timelineDate);

            DateTimeOffset dayEnd =
                GetLocalDayBoundary(_timelineDate.AddDays(1));

            if (currentTime < dayStart || currentTime > dayEnd || dayStart >= dayEnd)
            {
                _playhead.Visibility = Visibility.Collapsed;
                return;
            }

            double ratio =
                (currentTime - dayStart).TotalSeconds /
                (dayEnd - dayStart).TotalSeconds;

            double x = ratio * width;

            Canvas.SetLeft(_playhead, Math.Min(x, Math.Max(0, width - _playhead.Width)));

            Canvas.SetTop(_playhead, 0);

            _playhead.Visibility = Visibility.Visible;
        }


        private void PositionTimer_Tick(object? sender, EventArgs e)
        {
            if (_isDisposed) return;
            if (Multi)
            {
                _multi.Tick();
                UpdateMaster();
                if (!_multi.Active) _positionTimer.Stop();
                return;
            }
            if (_currentRecording == null) return;
            var state = _channels[0].State;
            if (state.CurrentRecording != _currentRecording) return;
            if (state.Status == ENDED)
            {
                _positionTimer.Stop();
                if (!_singlePaused && _currentRecordingIndex + 1 < _timelineRecordings.Count)
                    PlayRecording(_currentRecordingIndex + 1);
                else
                {
                    PlaybackStatusText.Text = "재생 완료";
                    _details[0].Text = "재생 완료";
                    ShowSlider(null);
                    _currentRecording = null;
                }
                return;
            }
            if (state.Status == ERROR)
            {
                _positionTimer.Stop();
                PlaybackStatusText.Text = state.LastErrorMessage;
                _details[0].Text = state.LastErrorMessage;
                ShowSlider(null);
                _currentRecording = null;
                return;
            }
            PlaybackStatusText.Text = state.Status switch
            {
                PLAYING => "재생 중", PAUSED => "일시정지", SEEKING => "위치 이동 중", _ => "재생 준비 중"
            };
            ShowSlider(state);
            if (state.ActualPlaybackTime is { } time)
            {
                if (time.LocalDateTime.Date != _timelineDate &&
                    time.LocalDateTime.Date >= StartDatePicker.SelectedDate &&
                    time.LocalDateTime.Date <= EndDatePicker.SelectedDate)
                {
                    _timelineDate = time.LocalDateTime.Date;
                    RenderTimeline();
                }
                UpdatePlayhead(time);
                _details[0].Text = $"{time.LocalDateTime:yyyy-MM-dd HH:mm:ss.fff} · {PlaybackStatusText.Text}";
            }
            UpdateSingle(false);
        }

        private void ShowSlider(PlaybackChannelState? state)
        {
            double length = state?.Length?.TotalSeconds ?? 0;
            if (Multi && state?.CurrentRecording is { } file)
                length = Math.Min(length, (file.EndedAt - file.StartedAt).TotalSeconds);
            bool valid = length > 0 && state?.Status is not (NO_RECORDING or ERROR or STOPPED);
            _isUpdatingSlider = true;
            try
            {
                PlaybackPositionSlider.IsEnabled = valid;
                PlaybackPositionSlider.Maximum = valid ? length : 1;
                PlaybackPositionSlider.Value = valid
                    ? Math.Clamp((state?.ActualOffset ?? state?.ExpectedOffset ?? _singleOffset).TotalSeconds, 0, length)
                    : 0;
                CurrentTimeText.Text = FormatTime(PlaybackPositionSlider.Value);
                TotalTimeText.Text = FormatTime(length);
            }
            finally { _isUpdatingSlider = false; }
        }

        private void PlaybackPositionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_ready || _isUpdatingSlider || _isDisposed || !PlaybackPositionSlider.IsEnabled) return;
            if (Multi)
            {
                if (ReferenceState?.CurrentRecording is not { } file) return;
                SeekAll(file.StartedAt.AddSeconds(e.NewValue));
            }
            else if (_currentRecording != null)
            {
                _singleOffset = TimeSpan.FromSeconds(e.NewValue);
                UpdateSingle(true);
            }
        }

        // 시간 표시 형식
        private static string FormatTime(double seconds)
        {
            if (seconds < 0)
                seconds = 0;

            TimeSpan time =
                TimeSpan.FromSeconds(seconds);

            return time.ToString(@"hh\:mm\:ss");
        }

        // 창 종료 및 VLC 리소스 정리
        private async void RecordingWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            e.Cancel = true;
            if (_shutdown != null) return;
            try
            {
                var stop = ShutdownAsync();
                if (await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(10))) != stop)
                    Title = "재생 종료 대기 중 · 파일 보호 유지";
                await stop;
            }
            catch (Exception ex)
            {
                Title = $"재생 종료 실패 · 자원 해제 보류 ({ex.GetType().Name})";
            }
        }

        // 직접 닫기와 메인 창 종료가 겹쳐도 실제 Closed까지 같은 작업을 기다린다.
        internal Task ShutdownAsync() => _shutdown ??= ReleasePlaybackAsync();

        private async Task ReleasePlaybackAsync()
        {
            _isDisposed = true;
            IsEnabled = false;
            _positionTimer.Stop();
            _positionTimer.Tick -= PositionTimer_Tick;
            _multi.StatusChanged -= ShowStatus;
            _multi.ChannelChanged -= ShowChannel;
            _searchVersion++;
            _cancelSearch ??= _search?.CancelAsync();
            var drain = _multi.ShutdownAsync();
            // 첫 Closing 처리가 끝난 뒤에만 Close를 다시 호출한다.
            await Task.Yield();
            bool ok = await ShutdownSteps.RunAsync("재생 작업", () => Task.WhenAll(_searchTask, drain));
            // Stop 실패로 보호 핸들이 남은 플레이어는 해제하지 않는다.
            for (int i = 0; i < _views.Length; i++)
            {
                if (i < _channels.Count && _channels[i].ProtectedPath != null)
                {
                    ok = false;
                    continue;
                }
                var view = _views[i];
                if (!ShutdownSteps.Run("재생 화면 분리", () => view.MediaPlayer = null))
                {
                    ok = false;
                    continue;
                }
                ok &= ShutdownSteps.Run("재생 화면", view.Dispose);
                if (i < _players.Count)
                {
                    var player = _players[i];
                    ok &= await ShutdownSteps.RunAsync("재생 플레이어", () => Task.Run(player.Dispose));
                }
            }
            await Task.WhenAll(_logs);
            if (!ok) throw new InvalidOperationException("재생 종료 확인 실패");
            _players.Clear();
            _channels.Clear();
            // 실시간 관제와 공유하는 LibVLC와 DatabaseService는 MainWindow가 소유한다.
            Closing -= RecordingWindow_Closing;
            Close();
        }

    }
}
