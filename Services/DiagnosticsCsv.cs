using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Channels;
using VideoMonitor.Models;

namespace VideoMonitor.Services;

internal sealed record CsvStatus(string Path, bool Recording, long Written, long Missing, string? Error);

// 한 파일에 한 소비자만 쓴다. 큐가 가득 차면 수집은 유지하고 파일 기록만 실패로 종료한다.
internal sealed class DiagnosticsCsv
{
    internal const string Header = "MeasuredAt,UptimeSeconds,CpuPercent,WorkingSetBytes,PrivateMemoryBytes," +
        "ManagedHeapBytes,GcHeapSizeBytes,Threads,Handles,Gen0,Gen1,Gen2,LivePlayers,PlaybackPlayers," +
        "RecordingProcesses,RecordingCameras,OnlineCameras,ReconnectingCameras,PlaybackHandles," +
        "Watchdog,Reconnect,Storage,Retention,Database,LastDatabaseCheck";
    private readonly Channel<SystemDiagnosticsSnapshot> _queue = Channel.CreateBounded<SystemDiagnosticsSnapshot>(
        new BoundedChannelOptions(64) { SingleReader = true });
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _sync = new();
    private CsvStatus _status;
    internal CsvStatus Status { get { lock (_sync) return _status; } }
    internal Task Ready => _opened.Task;
    internal Task Completion { get; }

    internal DiagnosticsCsv(string path, Func<string, Stream>? open = null)
    {
        _status = new(path, true, 0, 0, null);
        Completion = Task.Run(() => ConsumeAsync(open ?? Open));
    }

    private static Stream Open(string path)
    {
        if (!Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("CSV 경로가 필요합니다.");
        return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, true);
    }

    internal void Append(SystemDiagnosticsSnapshot sample)
    {
        lock (_sync)
        {
            if (!_status.Recording) return;
            if (!_queue.Writer.TryWrite(sample))
            {
                _status = _status with { Recording = false, Error = "기록 대기열 초과", Missing = _status.Missing + 1 };
                _queue.Writer.TryComplete();
            }
        }
    }

    internal Task StopAsync()
    {
        lock (_sync)
        {
            _status = _status with { Recording = false };
            _queue.Writer.TryComplete();
            return Completion;
        }
    }

    private async Task ConsumeAsync(Func<string, Stream> open)
    {
        bool pending = false;
        try
        {
            await using var writer = new StreamWriter(open(Status.Path), new UTF8Encoding(true));
            await writer.WriteLineAsync(Header + ",FfmpegCpuPercent,FfmpegWorkingSetBytes,MissingSamples");
            await writer.FlushAsync();
            _opened.TrySetResult();
            await foreach (var sample in _queue.Reader.ReadAllAsync())
            {
                pending = true;
                await writer.WriteLineAsync(Row(sample, true));
                await writer.FlushAsync();
                pending = false;
                lock (_sync) _status = _status with
                {
                    Written = _status.Written + 1, Missing = _status.Missing + sample.MissingSamples
                };
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _queue.Writer.TryComplete();
                long missing = _status.Missing + (pending ? 1 : 0);
                while (_queue.Reader.TryRead(out _)) missing++;
                _status = _status with { Recording = false, Missing = missing, Error = $"CSV 쓰기 실패 ({ex.GetType().Name})" };
            }
            _opened.TrySetException(ex);
        }
    }

    internal static async Task ExportAsync(string path, SystemDiagnosticsSnapshot[] samples)
    {
        await using var writer = new StreamWriter(Open(path), new UTF8Encoding(true));
        await writer.WriteLineAsync(Header);
        foreach (var sample in samples) await writer.WriteLineAsync(Row(sample, false));
    }

    private static string Field(object? value)
    {
        string text = DatabaseService.SafeLog(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
        if (text.Length == 0) return "UNKNOWN";
        return text.IndexOfAny([',', '"', '\r', '\n']) < 0 ? text : "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    internal static string Row(SystemDiagnosticsSnapshot s, bool continuous)
    {
        var r = s.Vms;
        object?[] values = [s.MeasuredAt.ToString("O", CultureInfo.InvariantCulture), s.Uptime?.TotalSeconds, s.CpuPercent,
            s.WorkingSetBytes, s.PrivateMemoryBytes, s.ManagedHeapBytes, s.GcHeapSizeBytes, s.ThreadCount,
            s.HandleCount, s.Gen0, s.Gen1, s.Gen2, r.LivePlayers, r.PlaybackPlayers, r.RecordingProcesses,
            r.RecordingCameras, r.OnlineCameras, r.ReconnectingCameras, r.PlaybackHandles, r.Watchdog,
            r.Reconnect, r.Storage, r.Retention, s.Database, s.LastDatabaseCheck?.ToString("O", CultureInfo.InvariantCulture)];
        if (continuous) values = [..values, s.FfmpegCpuPercent, r.Ffmpeg?.WorkingSetBytes, s.MissingSamples];
        return string.Join(",", values.Select(Field));
    }
}
