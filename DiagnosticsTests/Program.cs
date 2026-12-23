using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using VideoMonitor;
using VideoMonitor.Models;
using VideoMonitor.Services;

internal static class Program
{
    private static int _count;
    private static void Check(bool ok, string title)
    {
        if (!ok) throw new Exception(title);
        Console.WriteLine($"{DateTimeOffset.Now:O} PASS {++_count} {title}");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        int result = 1;
        var dispatcher = Dispatcher.CurrentDispatcher;
        dispatcher.InvokeAsync(async () =>
        {
            try
            {
                if (args is ["--measure", var output]) await MeasureAsync(output);
                else await TestAsync();
                result = 0;
            }
            catch (Exception ex) { Console.WriteLine($"FAIL {_count + 1} {ex.GetType().Name}"); }
            finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
        });
        Dispatcher.Run();
        return result;
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    // 실제 프로세스의 기본 주기 표본이다. 앱과 DB, 카메라를 시작하지 않는다.
    private static async Task MeasureAsync(string output)
    {
        var target = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int samples = 0, probes = 0;
        var service = new SystemDiagnosticsService(
            _ => Task.FromResult(new VmsDiagnostics(0,0,0,0,0,0,0, Ffmpeg: new("", TimeSpan.Zero, 0))),
            _ => { Interlocked.Increment(ref probes); return Task.FromResult<bool?>(null); });
        service.Updated += _ => { if (Interlocked.Increment(ref samples) == 25) target.TrySetResult(); };
        await service.StartRecordingAsync(output);
        service.Start();
        try { await target.Task.WaitAsync(TimeSpan.FromMinutes(3)); }
        finally { await service.ShutdownAsync(); }
        Console.WriteLine($"samples={samples} probes={probes} rows={service.Recording?.Written} missing={service.Recording?.Missing}");
        if (service.Recording is not { Written: 25, Missing: 0, Error: null }) throw new Exception();
    }

    private sealed class BlockedStream : MemoryStream
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task FlushAsync(CancellationToken token)
        {
            Entered.TrySetResult();
            return Release.Task;
        }
    }

    private static async Task TestAsync()
    {
        var service = new SystemDiagnosticsService(_ => Task.FromResult(new VmsDiagnostics(4,4,4,4,4,0,4)),
            _ => Task.FromResult<bool?>(true));
        var waiting = new DiagnosticsWindow(service);
        Check(!waiting.ExportButton.IsEnabled, "첫 샘플 대기");
        waiting.Close();
        var sample = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Updated += _ => sample.TrySetResult();
        service.Start();
        await sample.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var window = new DiagnosticsWindow(service);
        Check(window.ExportButton.IsEnabled, "4+4+4 계수 대역 내보내기 활성");
        var root = Directory.CreateTempSubdirectory("VM-Diagnostics-").FullName;
        string PathFor(string name) => Path.Combine(root, name + ".csv");
        var path = PathFor("one");
        await window.SaveAsync(false, () =>
        {
            Check(!window.ExportButton.IsEnabled && !window.RecordButton.IsEnabled, "모달 선택 대역 중 재진입 차단");
            return null;
        });
        Check(window.ExportButton.IsEnabled && !File.Exists(path), "취소 후 복구");
        await window.SaveAsync(false, () => path);
        var bytes = File.ReadAllBytes(path);
        Check(File.ReadLines(path).All(line => line.Split(',').Length == 25), "단회 25열");
        await window.SaveAsync(false, () => path);
        Check(window.ExportButton.IsEnabled && window.ExportInfo.Text.Contains("실패") &&
            bytes.SequenceEqual(File.ReadAllBytes(path)), "기존 파일 보존·실패 후 복구");
        await window.SaveAsync(true, () => path);
        Check(service.Recording?.Error != null && window.RecordButton.IsEnabled, "연속 파일 생성 실패 표시");
        await window.SaveAsync(true, () => PathFor("first"));
        Check(service.Recording is { Recording: true, Error: null }, "실패 후 재시작");
        try { await service.StartRecordingAsync(PathFor("duplicate")); throw new Exception(); }
        catch (InvalidOperationException) { Check(true, "단일 writer"); }
        window.Close();
        for (int i = 0; i < 20; i++)
        {
            var next = new DiagnosticsWindow(service);
            next.Measure(new Size(700,720));
            next.Arrange(new Rect(0,0,700,720));
            if (!next.ExportButton.IsEnabled || !next.RecordingInfo.Text.Contains("기록 중")) throw new Exception();
            next.Close();
        }
        Check(service.Recording!.Recording, "비표시 진단 창 20회 생성·배치·종료 중 기록 유지");
        var last = new DiagnosticsWindow(service);
        await last.SaveAsync(true, () => throw new Exception());
        Check(!service.Recording.Recording && service.Recording.Error == null, "수집 유지 중 기록 종료");
        last.PrepareForShutdown();
        await last.SaveAsync(false, () => PathFor("late"));
        Check(!last.IsEnabled && !File.Exists(PathFor("late")), "종료 중 창 작업 차단");
        last.Close();
        await service.ShutdownAsync();
        try { await service.StartRecordingAsync(PathFor("late")); throw new Exception(); }
        catch (ObjectDisposedException) { Check(true, "종료 후 기록 차단"); }

        var first = service.Current!;
        var escaped = DiagnosticsCsv.Row(first with
        {
            Vms = first.Vms with { Storage = "a,\"b\"\nx", Retention = "token=masked-marker" }
        }, true);
        Check(escaped.Contains("\"a,\"\"b\"\"\nx\"") && !escaped.Contains("masked-marker"), "이중따옴표·줄바꿈·가림");
        var blocked = new BlockedStream();
        var slow = new DiagnosticsCsv("unused", _ => blocked);
        await blocked.Entered.Task.WaitAsync(Limit);
        for (int i = 0; i < 65; i++) slow.Append(first);
        Check(slow.Status is { Missing: 1, Error: not null } && !slow.StopAsync().IsCompleted, "대기열 초과 감지·배출 대기");
        blocked.Release.SetResult();
        await slow.Completion.WaitAsync(Limit);
        Check(slow.Status.Written == 64 && !blocked.CanWrite, "대기분 배출·닫기");
        var failing = new MemoryStream();
        var broken = new DiagnosticsCsv("unused", _ => failing);
        await broken.Ready;
        failing.Dispose();
        broken.Append(first);
        await broken.Completion.WaitAsync(Limit);
        Check(broken.Status is { Recording: false, Missing: 1, Error: not null }, "기록 도중 쓰기 실패");

        var enough = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0, dbCalls = 0, active = 0, overlap = 0;
        var states = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var fast = new SystemDiagnosticsService(_ => Task.FromResult(new VmsDiagnostics(
            Ffmpeg: new("owned", TimeSpan.FromTicks(count * 10L), 42))), async token =>
        {
            if (Interlocked.Increment(ref active) > 1) overlap++;
            try
            {
                int n = ++dbCalls;
                if (n == 2) await Task.Delay(80, token);
                return n switch { 1 => null, 2 => false, _ => true };
            }
            finally { Interlocked.Decrement(ref active); }
        }, TimeSpan.FromMilliseconds(3), TimeSpan.FromMilliseconds(50));
        fast.Updated += x =>
        {
            if (states.IsEmpty || states.Last() != x.Database) states.Enqueue(x.Database);
            if (++count == 740) enough.TrySetResult();
        };
        var all = PathFor("continuous");
        await fast.StartRecordingAsync(all);
        fast.Start();
        await enough.Task.WaitAsync(Limit);
        await fast.ShutdownAsync().WaitAsync(Limit);
        Check(fast.History.Length == 720 && fast.Recording?.Written == count &&
            File.ReadLines(all).Count() == count + 1, "720개 순환 후에도 전체 파일 유지");
        Check(states.SequenceEqual(new[]{"UNKNOWN","ERROR","ONLINE"}) && fast.Current!.LastDatabaseCheck != null,
            "DB 미확인·오류·복구 통지");
        Check(dbCalls < count && overlap == 0 && active == 0, "느린 DB 중첩 없음·종료 확인");
        var rows = File.ReadLines(all).Skip(1).Take(2).Select(x => x.Split(',')).ToArray();
        Check(rows.All(r => r.Length == 28) && rows[0][25] == "UNKNOWN" && rows[1][25] != "UNKNOWN" &&
            rows[1][26] == "42", "연속 28열과 별도 FFmpeg 계수");
        using var exclusive = File.Open(all, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Check(exclusive.Length > 0, "종료 후 파일 독점 열기");
    }
}
