using Microsoft.Win32;
using System.Windows;
using System.Windows.Media;
using VideoMonitor.Models;
using VideoMonitor.Services;

namespace VideoMonitor;

public partial class DiagnosticsWindow : Window
{
    private readonly SystemDiagnosticsService _service;

    internal DiagnosticsWindow(SystemDiagnosticsService service)
    {
        InitializeComponent();
        _service = service;
        service.Updated += Refresh;
        service.RecordingChanged += RecordingChanged;
        Closed += (_, _) => PrepareForShutdown();
        CpuLine.SizeChanged += (_, _) => DrawTrend();
        UpdateButtons();
        if (service.Current is { } sample) ShowSample(sample);
    }

    private void Refresh(SystemDiagnosticsSnapshot sample)
    {
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.InvokeAsync(() => { if (!_stopping) ShowSample(sample); });
    }

    private void ShowSample(SystemDiagnosticsSnapshot s)
    {
        static string Count(int? value) => value?.ToString() ?? "UNKNOWN";
        static string Memory(long? bytes) => bytes == null ? "UNKNOWN" : $"{bytes.Value / 1048576d:N1} MiB";
        var v = s.Vms;
        string ff = s.FfmpegCpuPercent is double value ? $"{value:N2}%" : "UNKNOWN";
        Stamp.Text = $"{s.MeasuredAt:yyyy-MM-dd HH:mm:ss zzz}    ·    실행 시간 {s.Uptime?.ToString(@"d\.hh\:mm\:ss") ?? "UNKNOWN"}";
        ProcessInfo.Text =
            $"CPU   {(s.CpuPercent is double cpu ? $"{cpu:N2}%" : "UNKNOWN")}      스레드   {Count(s.ThreadCount)}      핸들   {Count(s.HandleCount)}\n" +
            $"Working Set   {Memory(s.WorkingSetBytes)}      Private   {Memory(s.PrivateMemoryBytes)}\n" +
            $"관리 힙   {Memory(s.ManagedHeapBytes)}      마지막 GC 힙   {Memory(s.GcHeapSizeBytes)}\n" +
            $"GC 횟수    Gen 0   {s.Gen0}       Gen 1   {s.Gen1}       Gen 2   {s.Gen2}\n" +
            $"소유 FFmpeg    CPU   {ff}      Working Set   {Memory(v.Ffmpeg?.WorkingSetBytes)}";
        VideoInfo.Text =
            $"플레이어    관제   {Count(v.LivePlayers)}      재생   {Count(v.PlaybackPlayers)}      파일 보호   {Count(v.PlaybackHandles)}\n" +
            $"카메라    ONLINE   {Count(v.OnlineCameras)}      재접속 시도·검증   {Count(v.ReconnectingCameras)}\n" +
            $"녹화 프로세스   {Count(v.RecordingProcesses)}      녹화 실행 카메라   {Count(v.RecordingCameras)}";
        ServiceInfo.Text =
            $"Watchdog   {v.Watchdog}      자동 재접속   {v.Reconnect}\n" +
            $"디스크 감시   {v.Storage}      자동 보존   {v.Retention}\n" +
            $"PostgreSQL   {s.Database}      마지막 확인   {s.LastDatabaseCheck?.ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "UNKNOWN"}";
        DrawTrend();
        UpdateButtons();
    }

    private void DrawTrend()
    {
        double width = CpuLine.ActualWidth, height = CpuLine.ActualHeight;
        if (width <= 0 || height <= 0) return;
        var samples = _service.History;
        double peak = Math.Max(1, samples.Max(s => (double?)s.WorkingSetBytes) ?? 1);
        TrendInfo.Text = $"최근 {samples.Length}개 · 파랑 CPU 0–100% · 초록 Working Set 0–{peak / 1048576:N1} MiB";
        StreamGeometry Plot(Func<SystemDiagnosticsSnapshot, double?> value)
        {
            var geometry = new StreamGeometry();
            using (var line = geometry.Open())
            {
                bool first = true;
                for (int i = 0; i < samples.Length; i++)
                {
                    if (value(samples[i]) is not double y) { first = true; continue; }
                    var point = new Point(width * i / Math.Max(1, samples.Length - 1), height - y * height);
                    if (first || samples[i].MissingSamples > 0) line.BeginFigure(point, false, false);
                    else line.LineTo(point, true, false);
                    first = false;
                }
            }
            geometry.Freeze();
            return geometry;
        }
        CpuLine.Data = Plot(s => s.CpuPercent / 100);
        MemoryLine.Data = Plot(s => s.WorkingSetBytes / peak);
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
        RecordButton.Content = state?.Recording == true ? "연속 기록 중지" : "연속 기록 시작";
        ExportInfo.Text = _busy ? "파일 작업 중…" : _result ??
            (_service.Current == null ? "첫 샘플 수신 후 내보낼 수 있습니다." : "5초 주기 · 최근 720개 · UNKNOWN은 미측정");
        RecordingInfo.Text = state == null ? "연속 기록은 진단 창을 닫아도 계속됩니다." :
            $"{state.Error ?? (state.Recording ? "기록 중" : "기록 종료")} · 저장 {state.Written}개 · 누락 {state.Missing}개\n" +
            DiagnosticText.Redact(state.Path);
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
                _result = "최근 이력 저장 완료";
            }
        }
        catch (Exception)
        {
            _result = "저장 실패 · 새 CSV 파일 이름과 쓰기 권한을 확인하세요.";
        }
        finally { _busy = false; UpdateButtons(); }
    }
}
