using Microsoft.Win32;
using System.Windows;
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
        Closed += (_, _) => service.Updated -= Refresh;
        if (service.Current is { } sample) ShowSample(sample);
    }

    private void Refresh(SystemDiagnosticsSnapshot sample)
    {
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.InvokeAsync(() => { if (!_stopping && IsVisible) ShowSample(sample); });
    }

    private void ShowSample(SystemDiagnosticsSnapshot s)
    {
        static string Count(int? value) => value?.ToString() ?? "UNKNOWN";
        static string Memory(long? bytes) => bytes == null ? "UNKNOWN" : $"{bytes.Value / 1048576d:N1} MiB";
        var v = s.Vms;
        Stamp.Text = $"{s.MeasuredAt:yyyy-MM-dd HH:mm:ss zzz}    ·    실행 시간 {s.Uptime?.ToString(@"d\.hh\:mm\:ss") ?? "UNKNOWN"}";
        ProcessInfo.Text =
            $"CPU   {(s.CpuPercent is double cpu ? $"{cpu:N2}%" : "UNKNOWN")}      스레드   {Count(s.ThreadCount)}      핸들   {Count(s.HandleCount)}\n" +
            $"Working Set   {Memory(s.WorkingSetBytes)}      Private   {Memory(s.PrivateMemoryBytes)}\n" +
            $"관리 힙   {Memory(s.ManagedHeapBytes)}      마지막 GC 힙   {Memory(s.GcHeapSizeBytes)}\n" +
            $"GC 횟수    Gen 0   {s.Gen0}       Gen 1   {s.Gen1}       Gen 2   {s.Gen2}";
        VideoInfo.Text =
            $"플레이어    관제   {Count(v.LivePlayers)}      재생   {Count(v.PlaybackPlayers)}      파일 보호   {Count(v.PlaybackHandles)}\n" +
            $"카메라    ONLINE   {Count(v.OnlineCameras)}      재접속 시도·검증   {Count(v.ReconnectingCameras)}\n" +
            $"녹화 프로세스   {Count(v.RecordingProcesses)}      녹화 실행 카메라   {Count(v.RecordingCameras)}";
        ServiceInfo.Text =
            $"Watchdog   {v.Watchdog}      자동 재접속   {v.Reconnect}\n" +
            $"디스크 감시   {v.Storage}      자동 보존   {v.Retention}\n" +
            $"PostgreSQL   {s.Database}      마지막 확인   {s.LastDatabaseCheck?.ToString("yyyy-MM-dd HH:mm:ss") ?? "UNKNOWN"}";
        ExportButton.IsEnabled = !_exporting;
    }

    private bool _exporting, _stopping;

    internal void PrepareForShutdown()
    {
        _stopping = true;
        IsEnabled = false;
        _service.Updated -= Refresh;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_stopping || _exporting) return;
        var dialog = new SaveFileDialog
        {
            Filter = "CSV|*.csv", FileName = $"VideoMonitor-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            OverwritePrompt = false
        };
        if (dialog.ShowDialog(this) != true || _stopping) return;
        _exporting = true;
        ExportButton.IsEnabled = false;
        try { await _service.ExportAsync(dialog.FileName); }
        catch (Exception)
        {
            if (IsVisible) MessageBox.Show(this, "새 CSV 파일 이름과 쓰기 권한을 확인하세요.", "진단 내보내기 실패");
        }
        finally { _exporting = false; ExportButton.IsEnabled = true; }
    }
}
