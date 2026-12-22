using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using VideoMonitor.Models;
using VideoMonitor.Services;
using static VideoMonitor.Models.PlaybackChannelStatus;

namespace VideoMonitor;

public partial class RecordingWindow
{
    private int ReferenceIndex => Math.Max(0, CameraComboBox.SelectedIndex);
    private PlaybackChannelState? ReferenceState => ReferenceIndex < _multi.Tracks.Length
        ? _multi.GetChannel(ReferenceIndex) : null;

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready || _isDisposed) return;
        _ready = false;
        CameraComboBox.ItemsSource = Multi ? _selection : Cameras;
        CameraComboBox.SelectedIndex = 0;
        _ready = true;
        CameraLabel.Text = Multi ? "기준 채널 · 이전 / 다음 / 슬라이더" : "카메라";
        CameraLabel.FontSize = Multi ? 11 : 12;
        DateLabel.Text = Multi ? "검색일" : "시작일";
        EndDatePanel.Visibility = Multi ? Visibility.Collapsed : Visibility.Visible;
        LayoutPanel.Visibility = MultiSelection.Visibility = SpeedBox.Visibility =
            TimelineNames.Visibility = Multi ? Visibility.Visible : Visibility.Collapsed;
        ResetResults();
    }

    private void ChannelChecked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _isDisposed || sender is not CheckBox { DataContext: Camera camera } box) return;
        if (box.IsChecked == true)
        {
            if (_selection.Count == MultiChannelPlaybackService.MaxChannels)
            {
                box.IsChecked = false;
                SearchResultText.Text = "카메라는 최대 4대까지 선택할 수 있습니다.";
                return;
            }
            if (_selection.Contains(camera)) return;
            _ready = false;
            _selection.Add(camera);
        }
        else
        {
            if (!_selection.Contains(camera)) return;
            _ready = false;
            _selection.Remove(camera);
        }
        if (CameraComboBox.SelectedIndex < 0 && _selection.Count > 0) CameraComboBox.SelectedIndex = 0;
        _ready = true;
        ResetResults();
    }

    private void CameraSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _isDisposed) return;
        if (!Multi) { ResetResults(); return; }
        RefreshReference();
        RefreshLayout();
        UpdateMaster();
    }

    private void SearchDateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _isDisposed) return;
        _timelineDate = StartDatePicker.SelectedDate?.Date ?? DateTime.Today;
        ResetResults();
    }

    private void RefreshReference()
    {
        RecordingItems.Clear();
        if (ReferenceIndex >= _multi.Tracks.Length) return;
        var track = _multi.Tracks[ReferenceIndex];
        foreach (var file in track.Files.Reverse()) RecordingItems.Add(file);
        ListTitle.Text = $"{track.CameraId} · 녹화 {track.Files.Length:N0}건";
    }

    private void RefreshLayout()
    {
        SelectionCount.Text = $"재생 카메라    {_selection.Count} / 4";
        if (!Multi || _multi.Tracks.Length == 0) ListTitle.Text = "RECORDING LIST";
        bool four = Multi && _quad;
        PlaybackTiles.Columns = PlaybackTiles.Rows = four ? 2 : 1;
        for (int i = 0; i < _views.Length; i++)
        {
            var tile = (Border)PlaybackTiles.Children[i];
            tile.Visibility = four || i == (Multi ? ReferenceIndex : 0) ? Visibility.Visible : Visibility.Collapsed;
            Camera? camera = Multi ? _selection.ElementAtOrDefault(i) : CameraComboBox.SelectedItem as Camera;
            _titles[i].Text = camera?.DisplayName ?? "미배정";
            _titles[i].ToolTip = _titles[i].Text;
            tile.BorderBrush = Multi && i == ReferenceIndex && camera != null ? Brushes.DodgerBlue : Brushes.SlateGray;
            if (Multi && i < _multi.Tracks.Length) ShowChannel(i, _multi.GetChannel(i));
            else
            {
                _details[i].Text = camera == null ? "" : "재생 대기";
                _details[i].ToolTip = null;
                _details[i].Foreground = Brushes.LightSkyBlue;
            }
        }
        SliderLabel.Text = Multi ? "기준 채널 파일 내 위치" : "파일 내 위치";
    }

    private void SingleLayout_Click(object sender, RoutedEventArgs e)
    {
        _quad = false;
        RefreshLayout();
    }

    private void QuadLayout_Click(object sender, RoutedEventArgs e)
    {
        _quad = true;
        RefreshLayout();
    }

    private void SpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _isDisposed || !Multi || SpeedBox.SelectedIndex < 0) return;
        double[] rates = [0.5, 1, 2, 4];
        _multi.SetRate(rates[SpeedBox.SelectedIndex]);
    }

    private bool HasTracks()
    {
        if (_multi.Tracks.Length > 0) return true;
        PlaybackStatusText.Text = "카메라 선택 후 검색하세요.";
        return false;
    }

    private void SeekAll(DateTimeOffset target)
    {
        if (!HasTracks()) return;
        _multi.Seek(target);
        UpdateMaster();
        _positionTimer.Start();
    }

    private void MoveReference(bool forward)
    {
        if (!HasTracks()) return;
        var files = _multi.Tracks[ReferenceIndex].Files;
        var now = _multi.Clock.Current;
        var start = _multi.Clock.Start;
        var current = _multi.Tracks[ReferenceIndex].Find(now);
        var boundary = current < 0 ? now : files[current].StartedAt;
        var target = forward ? files.FirstOrDefault(f => f.StartedAt > now)
            : boundary <= start ? null : files.LastOrDefault(f => f.StartedAt < boundary);
        if (target != null) SeekAll(target.StartedAt < start ? start : target.StartedAt);
        else PlaybackStatusText.Text = forward ? "기준 채널의 마지막 구간입니다." : "기준 채널의 첫 구간입니다.";
    }

    private void RecordingDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RecordingGrid.SelectedItem is not Recording file || _isDisposed) return;
        if (Multi) SeekAll(file.StartedAt);
        else PlayRecording(_timelineRecordings.IndexOf(file));
    }

    private void ShowStatus(PlaybackChannelStatus status)
    {
        PlaybackStatusText.Text = status switch
        {
            SEEKING => "채널 준비 중", PAUSED => "전체 일시정지", PLAYING => "동시 재생 중",
            STOPPED => "전체 재생 정지", _ => "재생 대기"
        };
    }

    private void ShowChannel(int i, PlaybackChannelState state)
    {
        if (!Multi || i >= _selection.Count) return;
        var drift = state.SynchronizationOffset;
        string sync = drift is { } d ? $"{d.TotalMilliseconds:+0;-0;0} ms" : "측정 불가";
        string time = state.ActualPlaybackTime is { } t ? t.LocalDateTime.ToString("HH:mm:ss.fff") : "—";
        string detail = state.LastErrorMessage ?? (state.Status == NO_RECORDING ? "녹화 없음" : time);
        _titles[i].Text = $"{state.Status}  ·  {_selection[i].DisplayName}";
        _titles[i].ToolTip = _titles[i].Text;
        _details[i].Text = $"{detail}   |   오차 {sync}";
        _details[i].ToolTip = _details[i].Text;
        _details[i].Foreground = state.Status == ERROR ? Brushes.Salmon :
            drift?.Duration() > PlaybackSynchronization.Target ? Brushes.Gold : Brushes.LightSkyBlue;
    }

    private void UpdateMaster()
    {
        if (_multi.Tracks.Length == 0) return;
        var time = _multi.Clock.Current;
        MasterTimeText.Text = time == _multi.Clock.End ? "24:00:00" : time.LocalDateTime.ToString("HH:mm:ss.fff");
        UpdatePlayhead(time);
        ShowSlider(ReferenceState);
        SliderLabel.Text = $"{_selection[ReferenceIndex].CameraId} · " +
            (ReferenceState?.Status == NO_RECORDING ? "녹화 없음" : "기준 파일 내 위치");
    }

    // 검색, 삭제 또는 크기 변경 때만 구간을 다시 그린다. 타이머는 공통 표시선만 이동한다.
    private void RenderTimeline()
    {
        if (!_ready || _isDisposed) return;
        TimelineCanvas.Children.Clear();
        TimelineNames.Children.Clear();
        TimeScale.Children.Clear();
        _playhead = null;
        double width = TimelineCanvas.ActualWidth;
        int rows = Multi ? Math.Max(1, _multi.Tracks.Length) : 1;
        double rowHeight = Multi ? 22 : 34;
        double height = TimelineCanvas.Height = rows * rowHeight;
        if (width <= 0 || _timelineDate == DateTime.MaxValue.Date) return;
        var start = GetLocalDayBoundary(_timelineDate);
        var end = GetLocalDayBoundary(_timelineDate.AddDays(1));
        if (end <= start) return;
        double X(DateTimeOffset value) => (value - start).TotalSeconds / (end - start).TotalSeconds * width;

        for (int row = 0; row < rows; row++)
        {
            if (Multi && row >= _multi.Tracks.Length) break;
            IEnumerable<Recording> files = _timelineRecordings;
            if (Multi)
            {
                var track = _multi.Tracks[row];
                files = track.Files;
                TimelineNames.Children.Add(new TextBlock
                {
                    Text = $"{track.CameraId} · {track.CameraName}", Height = rowHeight, Padding = new Thickness(0, 2, 8, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brushes.LightSteelBlue, FontSize = 11
                });
            }
            var segments = new GeometryGroup { FillRule = FillRule.Nonzero };
            foreach (var file in files)
            {
                var left = file.StartedAt < start ? start : file.StartedAt;
                var right = file.EndedAt > end ? end : file.EndedAt;
                if (left >= right) continue;
                var bounds = new Rect(X(left), row * rowHeight + 2, X(right) - X(left), rowHeight - 4);
                if (Multi) segments.Children.Add(new RectangleGeometry(bounds));
                else
                {
                    var rect = new Rectangle
                    {
                        Width = Math.Max(2, bounds.Width), Height = bounds.Height, Fill = Brushes.RoyalBlue,
                        ToolTip = $"{file.StartedAt.LocalDateTime:HH:mm:ss} ~ {file.EndedAt.LocalDateTime:HH:mm:ss}"
                    };
                    Canvas.SetLeft(rect, bounds.Left);
                    Canvas.SetTop(rect, 2);
                    TimelineCanvas.Children.Add(rect);
                }
            }
            if (Multi)
            {
                segments.Freeze();
                TimelineCanvas.Children.Add(new Path { Data = segments, Fill = Brushes.DodgerBlue, IsHitTestVisible = false });
            }
        }
        for (int hour = 0; hour <= 24; hour += 6)
        {
            var local = DateTime.SpecifyKind(_timelineDate.AddHours(hour), DateTimeKind.Unspecified);
            if (TimeZoneInfo.Local.IsInvalidTime(local)) continue;
            double x = hour == 24 ? width : hour == 0 ? 0 : X(TimeZoneInfo.ConvertTimeToUtc(local));
            TimelineCanvas.Children.Add(new Line { X1 = x, X2 = x, Y2 = height, Stroke = Brushes.SlateGray, IsHitTestVisible = false });
            var label = new TextBlock { Text = $"{hour:00}:00", FontSize = 11, Foreground = Brushes.LightSlateGray };
            Canvas.SetLeft(label, Math.Clamp(x - 14, 0, Math.Max(0, width - 31)));
            TimeScale.Children.Add(label);
        }
        _playhead = new Rectangle { Width = 2, Height = height, Fill = Brushes.OrangeRed,
            Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        TimelineCanvas.Children.Add(_playhead);
        if (Multi && _multi.Tracks.Length > 0) UpdatePlayhead(_multi.Clock.Current);
        else if (_currentRecording != null && _channels[0].State.ActualPlaybackTime is { } time) UpdatePlayhead(time);
    }
}
