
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

        // 현재 재생 중인 녹화 정보
        private Recording? _currentRecording;

        // 프로그램에 의해 Slider가 변경되는지 구분
        private bool _isUpdatingSlider;

        private bool _isDisposed;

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

                var results =
                    await _databaseService.SearchRecordingsAsync(
                        camera.CameraId,
                        from,
                        toExclusive);

                foreach (var recording in results)
                {
                    RecordingItems.Add(recording);
                }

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
                MessageBox.Show(
                    "재생할 녹화 영상을 선택하세요.");

                return;
            }

            if (!File.Exists(recording.FilePath))
            {
                MessageBox.Show(
                    $"녹화 파일을 찾을 수 없습니다.\n{recording.FilePath}");

                PlaybackStatusText.Text = "파일 없음";

                return;
            }

            try
            {
                StopPlayback();

                _currentRecording = recording;

                _isUpdatingSlider = true;

                PlaybackPositionSlider.Minimum = 0;

                PlaybackPositionSlider.Maximum =
                    Math.Max(1, recording.DurationSeconds);

                PlaybackPositionSlider.Value = 0;

                PlaybackPositionSlider.IsEnabled = true;

                _isUpdatingSlider = false;

                TotalTimeText.Text =
                    FormatTime(recording.DurationSeconds);

                CurrentTimeText.Text = "00:00:00";

                // 로컬 MP4 파일 재생
                using var media = new Media(
                    _libVlc,
                    recording.FilePath,
                    FromType.FromPath);

                bool result = _player.Play(media);

                if (!result)
                {
                    PlaybackStatusText.Text = "재생 시작 실패";

                    MessageBox.Show(
                        "VLC 영상 재생을 시작하지 못했습니다.");
                }
                else
                {
                    PlaybackStatusText.Text =
                        $"{recording.CameraId} 녹화 영상 로딩 중";
                }
            }
            catch (Exception ex)
            {
                PlaybackStatusText.Text = "재생 오류";

                MessageBox.Show(
                    $"영상 재생 오류\n{ex.Message}");
            }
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

        // 영상 종료
        private void Player_EndReached(
            object? sender,
            EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isDisposed)
                    return;

                _positionTimer.Stop();

                PlaybackStatusText.Text =
                    "재생 완료";
            }));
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
            if (!_player.IsPlaying)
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

            // 공유 LibVLC 엔진은 여기서 Dispose 하지 않음
        }
    }
}
