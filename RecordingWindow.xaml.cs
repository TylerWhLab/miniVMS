
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using VideoMonitor.Models;
using VideoMonitor.Services;

using MediaPlayer = LibVLCSharp.Shared.MediaPlayer; // LibVLCSharp.Shared // System.Windows.Media // 모두에 MediaPlayer가 있어서 별칭 지정

using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Input;

namespace VideoMonitor
{
    // 녹화 검색 및 재생 전용 화면
    public partial class RecordingWindow : Window
    {
        private readonly DatabaseService _databaseService;

        // MainWindow에서 전달받은 공유 VLC 엔진
        private readonly LibVLC _libVlc;

        // 녹화 재생 전용 MediaPlayer
        private readonly MediaPlayer _player;

        // 재생 위치 업데이트 타이머
        private readonly DispatcherTimer _positionTimer;

        private Microsoft.Win32.SafeHandles.SafeFileHandle? _playbackHandle;
        private int _searchVersion;

        internal void InvalidateDeleted(ISet<long> ids)
        {
            _searchVersion++;
            foreach (var item in RecordingItems.Where(r => ids.Contains(r.RecordingId)).ToList())
                RecordingItems.Remove(item);
            _timelineRecordings.RemoveAll(r => ids.Contains(r.RecordingId));
            if (_currentRecording != null)
                _currentRecordingIndex = _timelineRecordings.IndexOf(_currentRecording);
            SearchResultText.Text = $"삭제 작업 후 {RecordingItems.Count}건 · 필요 시 다시 검색하세요.";
            RenderTimeline();
        }

        // 현재 재생 중인 녹화 정보
        private Recording? _currentRecording;
        internal string? CurrentPlaybackPath => _currentRecording?.FilePath;

        // 프로그램에 의해 Slider가 변경되는지 구분
        private bool _isUpdatingSlider;

        private bool _isDisposed;

        // 현재 재생 목록
        private List<Recording> _timelineRecordings = new();

        // 현재 재생 중인 파일의 인덱스
        private int _currentRecordingIndex = -1;

        // 현재 선택된 날짜
        private DateTime _timelineDate = DateTime.Today;

        // 타임라인 재생 위치 표시
        private Rectangle? _playhead;

        // 자동 연속 재생 여부
        private bool _autoPlayNext = true;

        // 사용자가 직접 타임라인을 클릭했는지 구분
        private bool _isTimelineSeeking;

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

            // 녹화 영상 전용 플레이어 생성
            _player = new MediaPlayer(_libVlc);

            PlaybackVideoView.MediaPlayer = _player;

            // VLC 재생 이벤트
            _player.Playing += Player_Playing;

            _player.Paused += Player_Paused;

            _player.EndReached += Player_EndReached;

            _player.EncounteredError += Player_EncounteredError;

            // 재생 위치 업데이트
            _positionTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };

            _positionTimer.Tick += PositionTimer_Tick;
        }

        // 로컬 날짜를 해당 날짜의 시작 시각(UTC)으로 변환
        private static DateTimeOffset GetLocalDayBoundary(
            DateTime date)
        {
            DateTime localDate = DateTime.SpecifyKind(
                date.Date,
                DateTimeKind.Unspecified);

            TimeSpan offset =
                TimeZoneInfo.Local.GetUtcOffset(localDate);

            return new DateTimeOffset(
                localDate,
                offset).ToUniversalTime();
        }

        // 녹화 검색
        private async void SearchRecordings_Click(
            object sender,
            RoutedEventArgs e)
        {
            Camera? camera =
                CameraComboBox.SelectedItem as Camera;

            if (camera == null)
            {
                MessageBox.Show("카메라를 선택하세요.");
                return;
            }

            if (StartDatePicker.SelectedDate == null ||
                EndDatePicker.SelectedDate == null)
            {
                MessageBox.Show("검색 날짜를 선택하세요.");
                return;
            }

            DateTime startDate =
                StartDatePicker.SelectedDate.Value;

            DateTime endDate =
                EndDatePicker.SelectedDate.Value;

            if (startDate.Date > endDate.Date)
            {
                MessageBox.Show(
                    "시작일은 종료일보다 늦을 수 없습니다.");

                return;
            }

            // 기존 영상이 재생 중이면 먼저 정지
            StopPlayback();

            RecordingItems.Clear();

            SearchResultText.Text = "검색 중...";

            try
            {
                DateTimeOffset from =
                    GetLocalDayBoundary(startDate);

                DateTimeOffset toExclusive =
                    GetLocalDayBoundary(endDate.AddDays(1));

                int version = ++_searchVersion;
                var results =
                    await _databaseService.SearchRecordingsAsync(
                        camera.CameraId,
                        from,
                        toExclusive);

                
                if (version != _searchVersion || _isDisposed)
                    return;
                _timelineDate = startDate.Date;

                // 시간순으로 정렬된 타임라인 재생 데이터
                _timelineRecordings = results
                    .Where(r => r.StartedAt.LocalDateTime.Date == _timelineDate)
                    .OrderBy(r => r.StartedAt)
                    .ToList();

                foreach (var recording in _timelineRecordings
                    .OrderByDescending(r => r.StartedAt))
                {
                    RecordingItems.Add(recording); // RecordingItems: 화면에 표시할 검색 결과
                }

                RenderTimeline();

                SearchResultText.Text =
                    $"검색 결과: {RecordingItems.Count}건";

                PlaybackStatusText.Text = "재생 대기";

                if (RecordingItems.Count == 0)
                {
                    SearchResultText.Text =
                        "검색 결과가 없습니다.";
                }
            }
            catch (Exception ex)
            {
                SearchResultText.Text = "검색 실패";

                MessageBox.Show(
                    $"녹화 검색 오류\n{ex.Message}");
            }
        }


        // 공통 재생 메서드

        private void PlayRecording(
            int index,
            double startOffsetSeconds = 0)
        {
            if (index < 0 ||
                index >= _timelineRecordings.Count)
                return;

            Recording recording =
                _timelineRecordings[index];

            if (!File.Exists(recording.FilePath))
            {
                PlaybackStatusText.Text = "파일 없음";
                return;
            }

            try
            {
                var nextHandle = RecordingService.OpenPlayback(recording.FilePath);
                if (nextHandle == null)
                {
                    PlaybackStatusText.Text = "삭제 처리 중인 파일입니다.";
                    return;
                }
                try
                {
                    _positionTimer.Stop();
                    _player.Stop();
                }
                catch
                {
                    nextHandle.Dispose();
                    throw;
                }
                _playbackHandle?.Dispose();
                _playbackHandle = nextHandle;

                _currentRecordingIndex = index;
                _currentRecording = recording;

                RecordingGrid.SelectedItem = recording;
                RecordingGrid.ScrollIntoView(recording);

                _isUpdatingSlider = true;

                PlaybackPositionSlider.Minimum = 0;

                PlaybackPositionSlider.Maximum =
                    Math.Max(1, recording.DurationSeconds);

                PlaybackPositionSlider.Value =
                    Math.Clamp(
                        startOffsetSeconds,
                        0,
                        recording.DurationSeconds);

                PlaybackPositionSlider.IsEnabled = true;

                _isUpdatingSlider = false;

                TotalTimeText.Text =
                    FormatTime(recording.DurationSeconds);

                CurrentTimeText.Text =
                    FormatTime(startOffsetSeconds);

                UpdatePlayhead(
                    recording.StartedAt.ToLocalTime()
                        .AddSeconds(startOffsetSeconds));

                // 파일을 열고 재생
                using var media = new Media(
                    _libVlc,
                    recording.FilePath,
                    FromType.FromPath);

                if (!_player.Play(media))
                {
                    PlaybackStatusText.Text =
                        "재생 시작 실패";

                    return;
                }

                // 파일 로딩이 완료된 후 실제 위치 이동
                if (startOffsetSeconds > 0)
                {
                    Dispatcher.BeginInvoke(
                        new Action(() =>
                        {
                            if (_currentRecordingIndex != index)
                                return;

                            if (_player.IsSeekable)
                            {
                                _player.Time =
                                    (long)(startOffsetSeconds * 1000);
                            }
                        }),
                        DispatcherPriority.ApplicationIdle);
                }

                PlaybackStatusText.Text =
                    $"{recording.CameraId} 재생 중";
            }
            catch (Exception ex)
            {
                PlaybackStatusText.Text = "재생 오류";

                MessageBox.Show(
                    $"영상 재생 오류\n{ex.Message}");
            }
        }




        // 사용자가 타임라인을 클릭하면 해당 시간의 녹화 파일 찾기
        private void TimelineCanvas_MouseLeftButtonDown(
            object sender,
            MouseButtonEventArgs e)
        {
            if (_timelineRecordings.Count == 0)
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

            _isTimelineSeeking = true;

            try
            {
                _currentRecordingIndex = index;

                Recording recording =
                    _timelineRecordings[index];

                RecordingGrid.SelectedItem = recording;

                RecordingGrid.ScrollIntoView(recording);

                // 파일 내부의 재생 시작 위치
                double offsetSeconds =
                    (targetTime -
                     recording.StartedAt.ToLocalTime()).TotalSeconds;

                PlayRecording(index, offsetSeconds);
            }
            finally
            {
                _isTimelineSeeking = false;
            }
        }


        // 창 크기 변경 시 타임라인 다시 그리기
        private void TimelineCanvas_SizeChanged(
    object sender,
    SizeChangedEventArgs e)
        {
            RenderTimeline();
        }


        // 24시간 타임라인 그리기
        private void RenderTimeline()
        {
            TimelineCanvas.Children.Clear();

            double width = TimelineCanvas.ActualWidth;
            double height = TimelineCanvas.ActualHeight;

            if (width <= 0 || height <= 0)
                return;

            // 24시간 기본 배경
            var background = new Rectangle
            {
                Width = width,
                Height = height,
                Fill = new SolidColorBrush(
                    Color.FromRgb(30, 41, 59))
            };

            TimelineCanvas.Children.Add(background);

            DateTimeOffset dayStart =
                GetLocalDayBoundary(_timelineDate);

            DateTimeOffset dayEnd =
                GetLocalDayBoundary(_timelineDate.AddDays(1));

            double totalSeconds =
                (dayEnd - dayStart).TotalSeconds;

            if (totalSeconds <= 0)
                return;

            // 6시간 간격 눈금
            for (int hour = 0; hour <= 24; hour += 6)
            {
                double x = width * hour / 24.0;

                var line = new Line
                {
                    X1 = x,
                    X2 = x,
                    Y1 = 0,
                    Y2 = height,
                    Stroke = new SolidColorBrush(
                        Color.FromRgb(71, 85, 105)),
                    StrokeThickness = 1
                };

                TimelineCanvas.Children.Add(line);
            }

            // 녹화 구간 표시
            foreach (Recording recording in _timelineRecordings)
            {
                DateTimeOffset segmentStart =
                    recording.StartedAt.ToLocalTime();

                DateTimeOffset segmentEnd =
                    recording.EndedAt.ToLocalTime();

                // 해당 날짜의 타임라인 범위로 제한
                DateTimeOffset visibleStart =
                    segmentStart < dayStart
                        ? dayStart
                        : segmentStart;

                DateTimeOffset visibleEnd =
                    segmentEnd > dayEnd
                        ? dayEnd
                        : segmentEnd;

                if (visibleEnd <= visibleStart)
                    continue;

                double startPosition =
                    (visibleStart - dayStart).TotalSeconds /
                    totalSeconds * width;

                double endPosition =
                    (visibleEnd - dayStart).TotalSeconds /
                    totalSeconds * width;

                double segmentWidth =
                    Math.Max(2, endPosition - startPosition);

                var segment = new Rectangle
                {
                    Width = segmentWidth,
                    Height = height - 4,
                    Fill = new SolidColorBrush(
                        Color.FromRgb(37, 99, 235)),
                    RadiusX = 2,
                    RadiusY = 2,
                    ToolTip =
                        $"{segmentStart:HH:mm:ss} ~ " +
                        $"{segmentEnd:HH:mm:ss}"
                };

                Canvas.SetLeft(segment, startPosition);
                Canvas.SetTop(segment, 2);

                TimelineCanvas.Children.Add(segment);
            }

            // 재생 위치 표시선
            _playhead = new Rectangle
            {
                Width = 2,
                Height = height,
                Fill = Brushes.OrangeRed,
                Visibility = Visibility.Collapsed
            };

            TimelineCanvas.Children.Add(_playhead);

            // 검색 시 재생 위치 초기화
            if (_playhead != null)
            {
                _playhead.Visibility = Visibility.Collapsed;
            }

        }



        // 선택한 녹화 영상 재생
        private void PlaySelected_Click(
    object sender,
    RoutedEventArgs e)
        {
            if (_player.State == VLCState.Paused &&
                _currentRecording != null)
            {
                _player.SetPause(false);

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
        private void PausePlayback_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (!_player.IsPlaying)
                return;

            _player.SetPause(true);

            _positionTimer.Stop();
        }

        // 정지
        private void StopPlayback_Click(
            object sender,
            RoutedEventArgs e)
        {
            StopPlayback();
        }

        private void StopPlayback()
        {
            _positionTimer.Stop();

            if (_player.State != VLCState.Stopped)
            {
                _player.Stop();
            }

            _isUpdatingSlider = true;

            PlaybackPositionSlider.Value = 0;

            _isUpdatingSlider = false;

            _currentRecording = null;
            _playbackHandle?.Dispose();
            _playbackHandle = null;

            CurrentTimeText.Text = "00:00:00";

            PlaybackStatusText.Text = "재생 대기";
        }

        // VLC 재생 시작
        private void Player_Playing(
            object? sender,
            EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isDisposed)
                    return;

                PlaybackStatusText.Text =
                    "재생 중";

                _positionTimer.Start();
            }));
        }

        // VLC 일시정지
        private void Player_Paused(
            object? sender,
            EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isDisposed)
                    return;

                PlaybackStatusText.Text =
                    "일시정지";

                _positionTimer.Stop();
            }));
        }

        // 영상 종료 시 다음 영상 자동 재생

        private void Player_EndReached(
            object? sender,
            EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isDisposed)
                    return;

                _positionTimer.Stop();

                int nextIndex =
                    _currentRecordingIndex + 1;

                if (_autoPlayNext &&
                    nextIndex < _timelineRecordings.Count)
                {
                    PlaybackStatusText.Text =
                        "다음 녹화 영상으로 이동 중...";

                    PlayRecording(nextIndex);
                }
                else
                {
                    PlaybackStatusText.Text =
                        "재생 완료";
                }
            }));
        }

        // 현재 영상이 재생되는 동안 타임라인의 빨간색 위치 표시선도 이동
        private void UpdatePlayhead(DateTimeOffset currentTime)
        {
            if (_playhead == null)
                return;

            double width = TimelineCanvas.ActualWidth;

            if (width <= 0)
                return;

            DateTimeOffset dayStart =
                GetLocalDayBoundary(_timelineDate);

            DateTimeOffset dayEnd =
                GetLocalDayBoundary(_timelineDate.AddDays(1));

            if (currentTime < dayStart ||
                currentTime >= dayEnd)
            {
                _playhead.Visibility = Visibility.Collapsed;
                return;
            }

            double ratio =
                (currentTime - dayStart).TotalSeconds /
                (dayEnd - dayStart).TotalSeconds;

            double x = ratio * width;

            Canvas.SetLeft(_playhead, x);

            Canvas.SetTop(_playhead, 0);

            _playhead.Visibility = Visibility.Visible;
        }


        // 재생 오류
        private void Player_EncounteredError(
            object? sender,
            EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isDisposed)
                    return;

                _positionTimer.Stop();

                PlaybackStatusText.Text =
                    "재생 오류";
            }));
        }

        // 재생 위치 갱신
        private void PositionTimer_Tick(
            object? sender,
            EventArgs e)
        {
            if (!_player.IsPlaying ||
                _currentRecording == null)
                return;

            long currentMilliseconds = _player.Time;

            if (currentMilliseconds < 0)
                return;

            double currentSeconds =
                currentMilliseconds / 1000.0;

            _isUpdatingSlider = true;

            PlaybackPositionSlider.Value =
                Math.Clamp(
                    currentSeconds,
                    PlaybackPositionSlider.Minimum,
                    PlaybackPositionSlider.Maximum);

            _isUpdatingSlider = false;

            CurrentTimeText.Text =
                FormatTime(currentSeconds);

            DateTimeOffset actualTime =
                _currentRecording.StartedAt.ToLocalTime()
                    .AddSeconds(currentSeconds);

            UpdatePlayhead(actualTime);
        }

        // 사용자가 타임라인을 이동했을 때
        private void PlaybackPositionSlider_ValueChanged(
            object sender,
            RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdatingSlider ||
                _currentRecording == null)
                return;

            if (!_player.IsSeekable)
                return;

            long targetMilliseconds =
                (long)(e.NewValue * 1000);

            _player.Time = targetMilliseconds;

            CurrentTimeText.Text =
                FormatTime(e.NewValue);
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
        private void RecordingWindow_Closed(
            object? sender,
            EventArgs e)
        {
            _isDisposed = true;

            _positionTimer.Stop();

            _player.Stop();

            PlaybackVideoView.MediaPlayer = null;

            _player.Playing -= Player_Playing;
            _player.Paused -= Player_Paused;
            _player.EndReached -= Player_EndReached;
            _player.EncounteredError -= Player_EncounteredError;

            _player.Dispose();
            _playbackHandle?.Dispose();

            // 공유 LibVLC 엔진은 여기서 Dispose 하지 않음
        }
    }
}
