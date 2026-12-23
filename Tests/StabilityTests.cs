using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using VideoMonitor.Models;
using VideoMonitor.Services;

internal static class StabilityTests
{
    private static int _count;
    private static void Check(bool result, string label)
    {
        if (!result) throw new Exception(label);
        Console.WriteLine($"안정성 PASS {++_count} {label}");
    }

    private static async Task Until(Func<bool> ready)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!ready()) await Task.Delay(10, limit.Token);
    }

    // 테스트 앱 자체를 FFmpeg 대역으로 실행한다. 이 프로세스는 네트워크를 사용하지 않는다.
    internal static int Child(string[] args)
    {
        string root = AppContext.BaseDirectory;
        string csv = Path.GetFullPath(args[Array.IndexOf(args, "-segment_list") + 1]);
        if (!Path.GetFileName(Path.TrimEndingDirectorySeparator(root)).StartsWith("VM-Stability-") ||
            !csv.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return 3;
        string input = args[Array.IndexOf(args, "-i") + 1];
        for (int i = 0; i < 1500; i++) Console.Error.WriteLine($"error {input} test-marker {i}");
        if (input.EndsWith("exit")) return 8;
        string name = Path.GetFileName(args[^1]).Replace("%Y%m%d_%H%M%S", "20261220_122344");
        string file = Path.Combine(Path.GetDirectoryName(csv)!, name);
        if (input.EndsWith("bad")) File.WriteAllText(file, "broken");
        else File.Copy(Path.Combine(root, "video.mp4"), file);
        File.WriteAllText(csv, $"../other.mp4,0,3\n{name},0,1\n");
        return Console.ReadLine() == "q" ? 0 : 2;
    }

    internal static async Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("VM-Stability-");
        try
        {
            await Diagnostics(temp.FullName);
            await Recording(temp.FullName);
        }
        finally { temp.Delete(true); }
    }

    private static async Task Diagnostics(string root)
    {
        var s = TimeSpan.FromSeconds(1);
        Check(SystemDiagnosticsService.Cpu(null, s, s, 4) == null, "CPU 첫 표본");
        Check(SystemDiagnosticsService.Cpu(s, 3 * s, 5 * s, 4) == 10, "CPU 실제 간격과 코어");
        Check(SystemDiagnosticsService.Cpu(s, s, TimeSpan.Zero, 1) == null, "0초 경과");
        int checks = 0;
        var service = new SystemDiagnosticsService(_ => Task.FromResult(new VmsDiagnostics(4, 2, 1, 1, 1, 0, 2)),
            _ => ++checks == 1 ? throw new IOException() : Task.FromResult<bool?>(true),
            TimeSpan.FromMilliseconds(10), databaseInterval: TimeSpan.Zero);
        service.Updated += _ => throw new InvalidOperationException();
        service.Start();
        service.Start();
        await Until(() => service.History.Length >= 3);
        await Task.WhenAll(service.StopAsync(), service.StopAsync());
        var first = service.History[0];
        var last = service.Current!;
        Check(first.CpuPercent == null && first.Database == "ERROR", "DB 오류 격리");
        Check(last.CpuPercent != null && last.Database == "ONLINE" && last.LastDatabaseCheck != null,
            "DB 상태 복구 및 통지 실패 격리");
        Check(last.Vms.PlaybackHandles == 2 && last.HandleCount > 0 && last.ThreadCount > 0 &&
            last.WorkingSetBytes > 0 && last.PrivateMemoryBytes > 0, "프로세스·재생 보호 계수");
        int published = service.History.Length;
        int stoppedChecks = checks;
        await Task.Delay(40);
        Check(service.Current == last && checks == stoppedChecks && checks - published is 0 or 1, "중복 시작 및 정지");
        string csv = Path.Combine(root, "test.csv");
        await service.ExportAsync(csv);
        var lines = File.ReadAllLines(csv);
        Check(lines.Length == published + 1 && lines.All(line => line.Split(',').Length == 25) &&
            lines[1].Split(',')[2] == "UNKNOWN", "CSV 필드 및 미측정");
        try { await service.ExportAsync(csv); throw new Exception("덮어쓰기"); }
        catch (IOException) { Check(true, "기존 파일 유지"); }
        service.Start();
        await Until(() => service.Current != last);
        await service.StopAsync();
        Check(service.History[published].CpuPercent == null && service.Current!.Database == "ONLINE", "진단 재시작");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new SystemDiagnosticsService(_ => Task.FromResult(new VmsDiagnostics()), async token =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return null;
        });
        pending.Start();
        await entered.Task;
        await pending.StopAsync().WaitAsync(s);
        Check(pending.Current == null, "종료 시 DB 확인 취소");
        var racing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shutdown = new SystemDiagnosticsService(_ => Task.FromResult(new VmsDiagnostics()), async token =>
        {
            racing.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { throw new IOException(); }
            return false;
        });
        shutdown.Start();
        await racing.Task;
        await shutdown.StopAsync().WaitAsync(s);
        Check(shutdown.Current == null, "취소와 DB I/O 실패 경합 격리");
    }

    private static async Task Recording(string root)
    {
        Check(new[] { "..", ".", "../cam", "cam\\a", @"C:\tmp", "nul", "%x", "cam." }
            .All(id => !RecordingService.ValidCameraId(id)) && RecordingService.ValidCameraId("CAM-01"), "경로 입력");
        Check(!RecordingService.ValidAddress("rtsp:///") && !RecordingService.ValidAddress("file:///c:/abc") &&
            RecordingService.ValidAddress("rtsp://localhost:8554/stream"), "호스트와 스킴");
        Check(!DatabaseService.SafeLog("rtsp://localhost/marker token=marker").Contains("marker"), "로그 가림");
        var statuses = new[] { "RECORDING", "ERROR", "INTERRUPTED" };
        var warnings = RecordingIntegrityService.Scan(root, statuses.Select((status, index) =>
            new RecordingIntegrityRow("cam", Path.Combine(root, $"{index}.mp4"), 0, status,
                index + 1, DateTimeOffset.UtcNow, null)), DateTime.UtcNow, default);
        Check(warnings.Counts[IntegrityStatus.ERROR] == 3, "미완료 상태는 검사에서 경고로 유지");

        string ffmpeg = Environment.GetEnvironmentVariable("VIDEOMONITOR_FFMPEG")
            ?? @"C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin\ffmpeg.exe";
        string probe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        string video = Path.Combine(root, "video.mp4");
        using (var proc = Process.Start(new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=160x90:r=5",
                "-t", "1", "-c:v", "mpeg4", video }
        })!) { await proc.WaitForExitAsync(); Check(proc.ExitCode == 0, "임시 MP4 생성"); }
        Check(await RecordingService.VerifyVideoAsync(probe, video), "MP4 영상 패킷 확인");
        var partial = Path.Combine(root, "partial.mp4");
        File.WriteAllBytes(partial, File.ReadAllBytes(video)[..100]);
        Check(!await RecordingService.VerifyVideoAsync(probe, partial), "잘린 MP4 차단");
        // 이 테스트가 만든 루프백 수신자만 연결한다. 실제 스트림과 별도인 FFmpeg를 사용한다.
        using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            await using var actual = new RecordingManager(ffmpeg, root);
            var events = new ConcurrentQueue<bool>();
            actual.RecordingStateChanged += (_, state) => events.Enqueue(state);
            await actual.StartAsync(new() { CameraId = "TEST", RtspUrl = $"rtsp://127.0.0.1:{port}/stream" });
            using (var client = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5)))
                Check(actual.Counts() == (1, 1), "실제 녹화 FFmpeg 소유 확인");
            await Until(() => events.Count == 2);
            await actual.StopAllAsync();
            Check(events.SequenceEqual([true, false]) && actual.Counts() == (0, 0), "실제 FFmpeg 입력 단절 후 회수");
        }
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory, "AutomaticRetentionTests.*"))
            File.Copy(file, Path.Combine(root, Path.GetFileName(file)));
        File.Copy(probe, Path.Combine(root, "ffprobe.exe"));
        await using var manager = new RecordingManager(Path.Combine(root, "AutomaticRetentionTests.exe"), root);
        var camera = new Camera { CameraId = "CAM-01", RtspUrl = "rtsp://localhost/ok" };
        var logs = new ConcurrentQueue<string>();
        var states = new ConcurrentQueue<bool>();
        var rows = new ConcurrentQueue<Recording>();
        manager.LogGenerated += (_, message) => logs.Enqueue(message);
        manager.RecordingStateChanged += (_, state) => states.Enqueue(state);
        int attempts = 0;
        manager.SegmentCompleted += row =>
        {
            if (++attempts == 1) throw new IOException();
            rows.Enqueue(row);
            return Task.CompletedTask;
        };
        await manager.StartAsync(camera);
        try { await manager.StartAsync(camera); throw new Exception("중복"); }
        catch (InvalidOperationException) { Check(manager.Counts() == (1, 1), "중복 녹화 차단"); }
        await Until(() => rows.Count == 1);
        Check(attempts == 2 && rows.First().Status == "COMPLETED", "일시적 DB 실패 후 등록 및 외부 행 제외");
        Check(!RecordingService.ReserveDeletion(rows.First().FilePath), "녹화 세션 삭제 예약 차단");
        var stop = manager.StopAsync(camera.CameraId);
        camera.RtspUrl = "rtsp://localhost/bad";
        await Task.WhenAll(stop, manager.StartAsync(camera));
        Check(states.SequenceEqual([true, false, true]), "종료 중 재녹화 순서와 REC");
        await Until(() => rows.Count == 2);
        Check(rows.Last().Status == "ERROR", "손상 파일 ERROR");
        await manager.StopAllAsync();
        Check(RecordingService.ReserveDeletion(rows.First().FilePath), "녹화 종료 후 예약 가능");
        RecordingService.ReleaseDeletion(rows.First().FilePath);
        camera.RtspUrl = "rtsp://localhost/exit";
        await manager.StartAsync(camera);
        await Until(() => states.Count >= 6 && logs.Any(m => m.Contains("비정상 종료")));
        Check(!states.Last() && manager.Counts() == (0, 0), "비정상 종료 REC 해제");
        Check(!logs.Any(m => m.Contains("test-marker") || m.Contains("rtsp://")), "stderr 배출과 원문 차단");
        camera.RtspUrl = "rtsp://localhost/ok";
        var start = manager.StartAsync(camera);
        await Task.WhenAll(start, manager.DisposeAsync().AsTask());
        Check(!states.Last() && manager.Counts() == (0, 0), "시작 중 종료 및 소유 프로세스 회수");
        try { await manager.StartAsync(camera); throw new Exception("종료 후 등록"); }
        catch (ObjectDisposedException) { Check(true, "종료 후 시작 차단"); }
    }
}
