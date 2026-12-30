using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VideoMonitor.Models;
using VideoMonitor.Services;

namespace VideoMonitor;

public partial class DiagnosticsWindow : Window
{
    private readonly SystemDiagnosticsService _service;
    private readonly List<(TextBlock Cell, Func<SystemDiagnosticsSnapshot, string> Read)> _values = [];
    private Size _trendSize;

    internal DiagnosticsWindow(SystemDiagnosticsService service)
    {
        InitializeComponent();
        _service = service;
        CreateTables();
        service.Updated += Refresh;
        service.RecordingChanged += RecordingChanged;
        Closed += (_, _) => PrepareForShutdown();
        TrendArea.SizeChanged += (_, _) => ResizeTrend();
        TrendArea.Loaded += (_, _) => ResizeTrend();
        UpdateButtons();
        if (service.Current is { } sample) ShowSample(sample);
    }

    private void Refresh(SystemDiagnosticsSnapshot sample)
    {
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.InvokeAsync(() => { if (!_stopping) ShowSample(sample); });
    }

    private void CreateTables()
    {
        static string Count(int? value) => value?.ToString() ?? "UNKNOWN";
        static string Cpu(double? percent) => percent is >= 0 and <= 100 ? $"{percent:N2}%" : "UNKNOWN";
        static string Memory(long? bytes) => bytes is >= 0 ? $"{bytes.Value / 1048576d:N1} MiB" : "UNKNOWN";
        AddTable(ProcessTable, 0,
            ("CPU 사용률", s => Cpu(s.CpuPercent)),
            ("RAM 사용량 (Working Set)", s => Memory(s.WorkingSetBytes)),
            ("스레드 수", s => Count(s.ThreadCount)),
            ("핸들 수", s => Count(s.HandleCount)),
            ("전용 메모리 (Private Bytes)", s => Memory(s.PrivateMemoryBytes)),
            (".NET 관리 힙", s => Memory(s.ManagedHeapBytes)),
            ("마지막 GC 힙 크기", s => Memory(s.GcHeapSizeBytes)),
            ("Gen 0 GC 횟수", s => Count(s.Gen0)),
            ("Gen 1 GC 횟수", s => Count(s.Gen1)),
            ("Gen 2 GC 횟수", s => Count(s.Gen2)),
            ("소유 FFmpeg CPU 사용률", s => Cpu(s.FfmpegCpuPercent)),
            ("소유 FFmpeg RAM 사용량 (Working Set)", s => Memory(s.Vms.Ffmpeg?.WorkingSetBytes)));
        AddTable(VideoTable, 1,
            ("관제 플레이어", s => Count(s.Vms.LivePlayers)),
            ("재생 플레이어", s => Count(s.Vms.PlaybackPlayers)),
            ("재생 파일 보호 핸들", s => Count(s.Vms.PlaybackHandles)),
            ("ONLINE 카메라", s => Count(s.Vms.OnlineCameras)),
            ("녹화 프로세스", s => Count(s.Vms.RecordingProcesses)),
            ("녹화 실행 카메라", s => Count(s.Vms.RecordingCameras)),
            ("재접속 시도·검증 중인 카메라", s => Count(s.Vms.ReconnectingCameras)));
        AddTable(ServiceTable, 2,
            ("Watchdog", s => s.Vms.Watchdog),
            ("자동 재접속", s => s.Vms.Reconnect),
            ("디스크 감시", s => s.Vms.Storage),
            ("자동 보존", s => s.Vms.Retention),
            ("PostgreSQL 상태", s => s.Database),
            ("PostgreSQL 마지막 확인 시각", s => s.LastDatabaseCheck?.ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "UNKNOWN"));
    }

    // 넓은 창에서는 두 항목을 한 행에 두고 마지막 wideRows개 항목은 한 행을 모두 사용한다.
    private void AddTable(Grid table, int wideRows, params (string Label, Func<SystemDiagnosticsSnapshot, string> Read)[] fields)
    {
        const double compactWidth = 560;
        foreach (double weight in new[] { 1.55, 1, 1.55, 1 })
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });

        var cells = new List<(TextBlock Label, TextBlock Value, Border Rule)>();
        foreach (var field in fields)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock
            {
                Text = field.Label, Padding = new Thickness(8, 2, 4, 2),
                Foreground = (Brush)Resources["LabelColor"], VerticalAlignment = VerticalAlignment.Center
            };
            var value = new TextBlock
            {
                Text = "UNKNOWN", Padding = new Thickness(4, 2, 8, 2), TextAlignment = TextAlignment.Right,
                FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center
            };
            var rule = new Border
            {
                BorderBrush = (Brush)Resources["RuleColor"], BorderThickness = new Thickness(0, 0, 0, 1)
            };
            table.Children.Add(rule);
            table.Children.Add(label);
            table.Children.Add(value);
            cells.Add((label, value, rule));
            _values.Add((value, field.Read));
        }

        void ArrangeCells(bool narrow)
        {
            int paired = narrow ? 0 : fields.Length - wideRows;
            for (int i = 0; i < cells.Count; i++)
            {
                var (label, value, rule) = cells[i];
                int row = i < paired ? i / 2 : i - paired / 2;
                int column = i < paired ? i % 2 * 2 : 0;
                int span = i < paired ? 2 : 4;
                Grid.SetRow(rule, row);
                Grid.SetRow(label, row);
                Grid.SetRow(value, row);
                Grid.SetColumn(rule, column);
                Grid.SetColumnSpan(rule, span);
                Grid.SetColumn(label, column);
                Grid.SetColumnSpan(label, span / 2);
                Grid.SetColumn(value, column + span / 2);
                Grid.SetColumnSpan(value, span / 2);
            }
        }

        ArrangeCells(true);
        table.SizeChanged += (_, e) =>
        {
            if ((e.PreviousSize.Width < compactWidth) != (e.NewSize.Width < compactWidth))
                ArrangeCells(e.NewSize.Width < compactWidth);
        };
    }

    internal void ShowSample(SystemDiagnosticsSnapshot s)
    {
        Stamp.Text = $"측정 시각 {s.MeasuredAt:yyyy-MM-dd HH:mm:ss zzz}   ·   실행 시간 {s.Uptime?.ToString(@"d\.hh\:mm\:ss") ?? "UNKNOWN"}";
        foreach (var (cell, read) in _values) cell.Text = read(s);
        if (TrendArea.ActualWidth > 0) DrawTrend(_service.History);
        UpdateButtons();
    }

    private void ResizeTrend()
    {
        // 최초 배치와 Loaded가 같은 크기로 연달아 통지될 수 있다.
        if (!_stopping && _trendSize != TrendArea.RenderSize) DrawTrend(_service.History);
    }

    internal void DrawTrend(SystemDiagnosticsSnapshot[] samples)
    {
        if (_stopping) return;
        // Path의 펜 외곽이 다음 배치의 좌표 범위를 키우지 않도록 부모 안쪽만 사용한다.
        _trendSize = TrendArea.RenderSize;
        double inset = Math.Ceiling(Math.Max(CpuLine.StrokeThickness, MemoryLine.StrokeThickness) / 2) + 1;
        double width = TrendArea.ActualWidth - 2 * inset, height = TrendArea.ActualHeight - 2 * inset;
        long? peak = samples.Max(s => s.WorkingSetBytes is >= 0 ? s.WorkingSetBytes : null);
        string range = peak.HasValue ? $"0–{peak.Value / 1048576d:N1} MiB" : "UNKNOWN";
        TrendInfo.Text = $"그래프에 표시한 최근 진단 측정 데이터: {samples.Length}건 (최대 {SystemDiagnosticsService.Capacity}건)";
        MemoryLegend.Text = $"초록선: RAM 사용량 ({range})";

        StreamGeometry? Plot(Func<SystemDiagnosticsSnapshot, double?> value, double maximum)
        {
            if (samples.Length < 2 || width <= 0 || height <= 0) return null;
            var geometry = new StreamGeometry();
            bool hasLine = false;
            using (var line = geometry.Open())
            {
                bool connected = false;
                for (int i = 0; i < samples.Length; i++)
                {
                    if (value(samples[i]) is not double y || !double.IsFinite(y) || y < 0 || y > maximum)
                    {
                        connected = false;
                        continue;
                    }
                    var point = new Point(inset + width * i / (samples.Length - 1), inset + (1 - y / maximum) * height);
                    if (connected && samples[i].MissingSamples == 0)
                    {
                        line.LineTo(point, true, false);
                        hasLine = true;
                    }
                    else line.BeginFigure(point, false, false);
                    connected = true;
                }
            }
            if (!hasLine) return null;
            geometry.Freeze();
            return geometry;
        }
        CpuLine.Data = Plot(s => s.CpuPercent, 100);
        MemoryLine.Data = peak.HasValue ? Plot(s => s.WorkingSetBytes, Math.Max(1, peak.Value)) : null;
        TrendStatus.Text = samples.Length switch
        {
            0 => "첫 측정 대기 중",
            1 => "다음 측정 대기 중",
            _ when width <= 0 || height <= 0 => "",
            _ when CpuLine.Data == null && MemoryLine.Data == null => "CPU와 RAM의 연속된 유효 측정값이 부족합니다.",
            _ when CpuLine.Data == null => "CPU의 연속된 유효 측정값이 부족합니다.",
            _ when MemoryLine.Data == null => "RAM의 연속된 유효 측정값이 부족합니다.",
            _ => ""
        };
    }

    private bool _busy, _stopping;
    private string? _result;

    private void RecordingChanged()
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.InvokeAsync(UpdateButtons);
    }

    private void UpdateButtons()
    {
        if (_stopping) return;
        var state = _service.Recording;
        ExportButton.IsEnabled = !_busy && _service.Current != null;
        RecordButton.IsEnabled = !_busy;
        RecordButton.Content = state?.Recording == true ? "성능 로그 기록 중지" : "성능 로그 기록 시작";
        ExportInfo.Text = _busy ? "파일 작업 중…" : _result ??
            (_service.Current == null ? "첫 측정 후 최근 진단 데이터를 내보낼 수 있습니다." :
            $"내보내기 범위: 최근 진단 측정 데이터 최대 {SystemDiagnosticsService.Capacity}건 · UNKNOWN: 미측정");
        RecordingInfo.Text = state == null ? "" :
            $"성능 로그 기록 {(state.Recording ? "중" : "종료")} · CSV 저장 {state.Written}건 · 누락 {state.Missing}건" +
            (state.Error == null ? "" : $" · 오류: {state.Error}");
        RecordingPath.Text = state == null ? "" : DiagnosticText.Redact(state.Path);
    }

    internal void PrepareForShutdown()
    {
        _stopping = true;
        IsEnabled = false;
        _service.Updated -= Refresh;
        _service.RecordingChanged -= RecordingChanged;
    }

    private string? SelectPath()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "CSV|*.csv", FileName = $"VideoMonitor-{DateTime.Now:yyyyMMdd-HHmmss-fff}.csv",
            OverwritePrompt = false
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private async void Export_Click(object sender, RoutedEventArgs e) => await SaveAsync(false, SelectPath);
    private async void Record_Click(object sender, RoutedEventArgs e) => await SaveAsync(true, SelectPath);

    internal async Task SaveAsync(bool continuous, Func<string?> select)
    {
        if (_stopping || _busy || (!continuous && _service.Current == null)) return;
        _busy = true;
        _result = null;
        UpdateButtons();
        try
        {
            if (continuous && _service.Recording?.Recording == true)
            {
                await _service.StopRecordingAsync();
                return;
            }
            var path = select();
            if (path == null || _stopping) return;
            if (continuous) await _service.StartRecordingAsync(path);
            else
            {
                await _service.ExportAsync(path);
                _result = "최근 진단 데이터 내보내기 완료";
            }
        }
        catch (Exception)
        {
            _result = (continuous ? "성능 로그 기록 실패" : "최근 진단 데이터 내보내기 실패") +
                " · 새 CSV 파일 이름과 쓰기 권한을 확인하세요.";
        }
        finally { _busy = false; UpdateButtons(); }
    }
}
