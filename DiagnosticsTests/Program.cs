using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
    private const string Guide = "시스템 성능 및 동작 상태를 5초마다 CSV 파일에 저장합니다. 진단 창을 닫아도 기록은 계속됩니다.";
    private const string ExportRange = "내보내기 범위: 최근 진단 측정 데이터 최대 720건 · UNKNOWN: 미측정";
    private static string TrendCount(int count) => $"그래프에 표시한 최근 진단 측정 데이터: {count}건 (최대 720건)";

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
        Check(!waiting.ExportButton.IsEnabled && waiting.ExportButton.Content is "최근 진단 데이터 내보내기" &&
            waiting.RecordButton.Content is "성능 로그 기록 시작" && waiting.RecordingGuide.Text == Guide, "첫 샘플 대기");
        waiting.Close();
        var sample = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Updated += _ => sample.TrySetResult();
        service.Start();
        await sample.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var window = new DiagnosticsWindow(service);
        Check(window.ExportButton.IsEnabled && window.ExportInfo.Text == ExportRange, "4+4+4 계수 대역 내보내기 활성");
        var root = Directory.CreateTempSubdirectory("VM-Diagnostics-").FullName;
        string PathFor(string name) => Path.Combine(root, name + ".csv");
        var path = PathFor("one");
        await window.SaveAsync(false, () =>
        {
            Check(!window.ExportButton.IsEnabled && !window.RecordButton.IsEnabled, "모달 선택 대역 중 재진입 차단");
            return null;
        });
        Check(window.ExportButton.IsEnabled && !File.Exists(path) && window.RecordingGuide.Text == Guide, "취소 후 복구");
        await window.SaveAsync(false, () => path);
        var bytes = File.ReadAllBytes(path);
        Check(File.ReadLines(path).All(line => line.Split(',').Length == 25) &&
            window.ExportInfo.Text == "최근 진단 데이터 내보내기 완료", "단회 25열");
        await window.SaveAsync(false, () => path);
        Check(window.ExportButton.IsEnabled && window.ExportInfo.Text.Contains("실패") &&
            bytes.SequenceEqual(File.ReadAllBytes(path)), "기존 파일 보존·실패 후 복구");
        await window.SaveAsync(true, () => path);
        Check(service.Recording?.Error != null && window.RecordButton.IsEnabled && window.RecordingInfo.Text.Contains("오류") &&
            window.RecordingGuide.Text == Guide, "연속 파일 생성 실패 표시");
        var log = PathFor("first");
        await window.SaveAsync(true, () => log);
        Check(service.Recording is { Recording: true, Error: null } && window.RecordButton.Content is "성능 로그 기록 중지" &&
            window.RecordingGuide.Text == Guide && window.RecordingPath.Text == DiagnosticText.Redact(log), "실패 후 재시작");
        try { await service.StartRecordingAsync(PathFor("duplicate")); throw new Exception(); }
        catch (InvalidOperationException) { Check(true, "단일 writer"); }
        window.Close();
        for (int i = 0; i < 20; i++)
        {
            var next = new DiagnosticsWindow(service);
            next.Measure(new Size(700,720));
            next.Arrange(new Rect(0,0,700,720));
            if (!next.ExportButton.IsEnabled || !next.RecordingInfo.Text.Contains("성능 로그 기록 중") ||
                next.RecordButton.Content is not "성능 로그 기록 중지" || next.RecordingGuide.Text != Guide) throw new Exception();
            next.Close();
        }
        Check(service.Recording!.Recording, "비표시 진단 창 20회 생성·배치·종료 중 기록 유지");
        var written = service.Recording.Written;
        await Task.Delay(TimeSpan.FromSeconds(15.2));
        var last = new DiagnosticsWindow(service);
        Layout(last);
        bool advanced = service.Recording.Written > written && last.RecordButton.Content is "성능 로그 기록 중지" &&
            last.RecordingInfo.Text.Contains($"CSV 저장 {service.Recording.Written}건") && last.RecordingGuide.Text == Guide;
        await last.SaveAsync(true, () => throw new Exception());
        var stopped = service.Recording;
        Check(!stopped.Recording && stopped.Error == null && last.RecordButton.Content is "성능 로그 기록 시작" &&
            last.RecordingGuide.Text == Guide && last.RecordingInfo.Text ==
            $"성능 로그 기록 종료 · CSV 저장 {stopped.Written}건 · 누락 {stopped.Missing}건", "수집 유지 중 기록 종료");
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

        await TestTrendAsync(first);
        await TestHeaderAsync();
        var saved = File.ReadLines(log).Skip(1).ToArray();
        Check(advanced && saved.Length == stopped.Written && saved.All(row => row.Split(',').Length == 28),
            "기본 5초 주기·창 종료 15초 후 재열기와 성능 로그 저장 건수 증가");
        var summary = new DiagnosticsWindow(fast);
        Layout(summary);
        Check(summary.TrendInfo.Text == TrendCount(720) && count > 720 &&
            summary.RecordingInfo.Text.Contains($"CSV 저장 {count}건 · 누락 {fast.Recording!.Missing}건"),
            "그래프 측정 720건과 전체 CSV 저장·누락 건수 분리");
        summary.Close();
        TestTables(first);
    }

    // 창을 표시하지 않고 콘텐츠를 배치한다. SizeChanged까지 전달해야 최초 그래프가 그려진다.
    private static void Layout(Window window, double width = 704, double height = 731)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    private static int Lines(System.Windows.Shapes.Path path, Grid area)
    {
        if (path.Data == null) return 0;
        var bounds = new Rect(area.RenderSize);
        bounds.Inflate(-path.StrokeThickness / 2, -path.StrokeThickness / 2);
        int count = 0;
        foreach (var figure in PathGeometry.CreateFromGeometry(path.Data).Figures)
        {
            var previous = figure.StartPoint;
            foreach (var segment in figure.Segments)
            {
                IEnumerable<Point> points = segment switch
                {
                    LineSegment line => [line.Point],
                    PolyLineSegment poly => poly.Points,
                    _ => throw new Exception("예상하지 않은 선분 형식")
                };
                foreach (var point in points)
                {
                    if (!segment.IsStroked || !bounds.Contains(previous) || !bounds.Contains(point) || point.X <= previous.X)
                        throw new Exception("표시 범위 또는 선분 오류");
                    previous = point;
                    count++;
                }
            }
        }
        return count;
    }

    private static bool HasBothColors(DiagnosticsWindow window)
    {
        var root = (FrameworkElement)window.Content;
        var area = window.TrendArea;
        var origin = area.TranslatePoint(new Point(), root) + VisualTreeHelper.GetOffset(root);
        var rect = new Int32Rect((int)Math.Ceiling(origin.X), (int)Math.Ceiling(origin.Y),
            (int)area.ActualWidth - 1, (int)area.ActualHeight - 1);
        var bitmap = new RenderTargetBitmap(rect.X + rect.Width, rect.Y + rect.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var pixels = new uint[rect.Width * rect.Height];
        bitmap.CopyPixels(rect, pixels, rect.Width * 4, 0);
        return pixels.Count(p => (p & 255) > 150 && (p & 255) > ((p >> 8) & 255)) > rect.Width / 2 &&
               pixels.Count(p => ((p >> 8) & 255) > 130 && ((p >> 8) & 255) > (p & 255)) > rect.Width / 2;
    }

    private static async Task TestTrendAsync(SystemDiagnosticsSnapshot sample)
    {
        var service = new SystemDiagnosticsService(_ => Task.FromResult(new VmsDiagnostics()),
            _ => Task.FromResult<bool?>(null), TimeSpan.FromMilliseconds(200));
        var window = new DiagnosticsWindow(service);
        var area = window.TrendArea;
        var cpu = window.CpuLine;
        var memory = window.MemoryLine;
        var low = sample with { CpuPercent = 0, WorkingSetBytes = 1048576, MissingSamples = 0 };
        var high = low with { CpuPercent = 100, WorkingSetBytes = 2097152 };
        window.DrawTrend([low, high]);
        Check(area.RenderSize == new Size() && cpu.Data == null && memory.Data == null, "크기 0에서 그리기 보류");
        Layout(window);
        Check(area.ActualWidth > 0 && window.TrendInfo.Text == TrendCount(0) && window.TrendStatus.Text.Contains("첫 측정 대기") &&
            window.MemoryLegend.Text == "초록선: RAM 사용량 (UNKNOWN)" &&
            cpu.Data == null && memory.Data == null, "표본 0개 최초 배치");
        window.DrawTrend([low]);
        Check(cpu.Data == null && memory.Data == null && window.TrendInfo.Text == TrendCount(1) &&
            window.MemoryLegend.Text == $"초록선: RAM 사용량 (0–{1:N1} MiB)" &&
            window.TrendStatus.Text.Contains("다음 측정 대기"), "표본 1개에 선분 없음");
        window.DrawTrend([low, high, low]);
        Check(window.TrendInfo.Text == TrendCount(3) && window.TrendStatus.Text == "" &&
            window.MemoryLegend.Text == $"초록선: RAM 사용량 (0–{2:N1} MiB)" &&
            Lines(cpu, area) == 2 && Lines(memory, area) == 2 && cpu.Data?.Bounds.Top < 4 &&
            cpu.Data.Bounds.Bottom > area.ActualHeight - 4 && memory.Data?.Bounds.Top < 4 &&
            Math.Abs(memory.Data.Bounds.Bottom - area.ActualHeight / 2) < 0.01, "CPU 0·100%와 메모리 최대값 비례 좌표");

        window.DrawTrend([low, low, low with { CpuPercent = null }, high, high]);
        Check(Lines(cpu, area) == 2 && Lines(memory, area) == 4, "CPU 미측정 구간만 분리");
        window.DrawTrend([low, high, low with { WorkingSetBytes = null }, low, high with { MissingSamples = 2 }, low]);
        Check(Lines(cpu, area) == 4 && Lines(memory, area) == 2, "메모리 null 및 누락 직전 연결 차단·이후 재개");
        window.DrawTrend([low, high with { CpuPercent = double.NaN }, high with { CpuPercent = double.PositiveInfinity },
            high with { CpuPercent = double.NegativeInfinity }, low with { CpuPercent = -1 }, high with { CpuPercent = 101 }, low]);
        Check(cpu.Data == null && Lines(memory, area) == 6 && window.TrendStatus.Text.StartsWith("CPU의"), "NaN·무한대·범위 밖 CPU 제외");
        window.DrawTrend([low with { WorkingSetBytes = null }, high with { WorkingSetBytes = -1 }]);
        Check(memory.Data == null && Lines(cpu, area) == 1 && window.TrendStatus.Text.StartsWith("RAM의") &&
            window.MemoryLegend.Text == "초록선: RAM 사용량 (UNKNOWN)", "유효 RAM 측정값 없음은 UNKNOWN");

        var size = area.RenderSize;
        int changes = 0;
        cpu.SizeChanged += (_, _) => changes++;
        var full = Enumerable.Repeat(low, 720).ToArray();
        for (int i = 0; i < 50; i++)
        {
            window.DrawTrend(full);
            Layout(window);
        }
        Check(area.RenderSize == size && cpu.RenderSize == size && memory.RenderSize == size && changes == 0,
            "50회 반복 배치 후 부모와 Path 크기 안정");
        Check(Lines(cpu, area) == 719 && Lines(memory, area) == 719 && memory.Data?.Bounds.Height == 0,
            "720개 표본의 CPU 0%·일정 메모리 수평선");
        Check(HasBothColors(window) && window.TrendInfo.Text == TrendCount(720) &&
            window.CpuLegend.Text == "파란선: CPU 사용률 (0–100%)" && window.CpuLegend.Foreground == cpu.Stroke &&
            window.MemoryLegend.Foreground == memory.Stroke &&
            window.MemoryLegend.Text == $"초록선: RAM 사용량 (0–{1:N1} MiB)",
            "비표시 파랑·초록 선 픽셀과 범례·동적 최대값 확인");
        window.DrawTrend([]);
        Check(cpu.Data == null && memory.Data == null, "빈 이력으로 이전 선 제거");

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int consecutive = 0;
        service.Updated += s =>
        {
            consecutive = s.MissingSamples == 0 && s.CpuPercent != null && s.WorkingSetBytes != null ? consecutive + 1 : 0;
            if (consecutive >= 2) ready.TrySetResult();
        };
        service.Start();
        try { await ready.Task.WaitAsync(Limit); }
        finally { await service.StopAsync(); }
        await Dispatcher.Yield(DispatcherPriority.Background);
        Check(Lines(cpu, area) > 0 && Lines(memory, area) > 0, "Dispatcher 실측 표본 갱신");
        Layout(window, 490, 600);
        Check(area.ActualWidth < size.Width && Lines(cpu, area) > 0 && Lines(memory, area) > 0 &&
            cpu.Data?.Bounds.Right > area.ActualWidth - 4, "부모 폭 변경 시 선분 재배치");
        window.Close();
        var reopened = new DiagnosticsWindow(service);
        Layout(reopened);
        Check(Lines(reopened.CpuLine, reopened.TrendArea) > 0 && Lines(reopened.MemoryLine, reopened.TrendArea) > 0,
            "진단 창 재열기 직후 기존 이력 표시");
        reopened.Close();
        await service.ShutdownAsync();
    }

    private static void TestTables(SystemDiagnosticsSnapshot sample)
    {
        var window = new DiagnosticsWindow(new SystemDiagnosticsService(_ => throw new Exception(), _ => throw new Exception()));
        Grid[] tables = [window.ProcessTable, window.VideoTable, window.ServiceTable];
        static TextBlock[] Cells(Grid table) => table.Children.OfType<TextBlock>()
            .OrderBy(Grid.GetRow).ThenBy(Grid.GetColumn).ToArray();
        static Dictionary<string, string> Values(Grid table) =>
            Cells(table).Chunk(2).ToDictionary(pair => pair[0].Text, pair => pair[1].Text);

        Layout(window);
        var cells = tables.SelectMany(Cells).ToArray();
        Check(cells.Length == 50 && tables.All(t => Values(t).Values.All(v => v == "UNKNOWN")),
            "첫 측정 전 25개 값은 모두 UNKNOWN");
        const long mib = 1048576;
        var time = new DateTimeOffset(2026, 12, 30, 9, 10, 11, TimeSpan.FromHours(9));
        var data = sample with
        {
            MeasuredAt = time, Uptime = new TimeSpan(1, 2, 3, 4), CpuPercent = 12.34, WorkingSetBytes = 101 * mib,
            PrivateMemoryBytes = 102 * mib, ManagedHeapBytes = 103 * mib, GcHeapSizeBytes = 104 * mib,
            ThreadCount = 21, HandleCount = 22, Gen0 = 31, Gen1 = 32, Gen2 = 33, FfmpegCpuPercent = 5.67,
            Vms = new(41, 42, 43, 44, 45, 46, 47, "RUNNING", "DISABLED", "NORMAL", "BLOCKED", new("test", TimeSpan.Zero, 105 * mib)),
            Database = "ONLINE", LastDatabaseCheck = time.AddMinutes(-1)
        };
        window.ShowSample(data);
        var process = Values(window.ProcessTable);
        Check(process.Count == 12 && process["CPU 사용률"] == $"{12.34:N2}%" &&
            process["RAM 사용량 (Working Set)"] == $"{101:N1} MiB" &&
            process["전용 메모리 (Private Bytes)"] == $"{102:N1} MiB" &&
            process[".NET 관리 힙"] == $"{103:N1} MiB" && process["마지막 GC 힙 크기"] == $"{104:N1} MiB" &&
            process["스레드 수"] == "21" && process["핸들 수"] == "22" &&
            process["Gen 0 GC 횟수"] == "31" && process["Gen 1 GC 횟수"] == "32" && process["Gen 2 GC 횟수"] == "33" &&
            process["소유 FFmpeg CPU 사용률"] == $"{5.67:N2}%" &&
            process["소유 FFmpeg RAM 사용량 (Working Set)"] == $"{105:N1} MiB",
            "프로세스 12개 항목·메모리 명칭·정밀도·MiB 매핑");
        var video = Values(window.VideoTable);
        Check(video.Count == 7 && video["관제 플레이어"] == "41" && video["재생 플레이어"] == "42" &&
            video["녹화 프로세스"] == "43" && video["녹화 실행 카메라"] == "44" && video["ONLINE 카메라"] == "45" &&
            video["재접속 시도·검증 중인 카메라"] == "46" && video["재생 파일 보호 핸들"] == "47", "영상 및 녹화 7개 항목 매핑");
        var services = Values(window.ServiceTable);
        Check(services.Count == 6 && services["Watchdog"] == "RUNNING" && services["자동 재접속"] == "DISABLED" &&
            services["디스크 감시"] == "NORMAL" && services["자동 보존"] == "BLOCKED" && services["PostgreSQL 상태"] == "ONLINE" &&
            services["PostgreSQL 마지막 확인 시각"] == "2026-12-30 09:09:11 +09:00" &&
            window.Stamp.Text.Contains("2026-12-30 09:10:11 +09:00") && window.Stamp.Text.Contains("1.02:03:04"),
            "서비스 6개 항목·마지막 확인 시각·시간대·실행 시간 매핑");

        window.RecordingPath.Text = new string('W', 600) + ".csv";
        foreach (double scale in new[] { 1.0, 1.25, 1.5 })
        {
            VisualTreeHelper.SetRootDpi((Visual)window.Content, new DpiScale(scale, scale));
            bool fits = true;
            foreach (var (width, height) in new[] { (704, 731), (474, 361), (1084, 861), (704, 731) })
            {
                Layout(window, width, height);
                var rects = cells.Select(c => new Rect(c.TranslatePoint(new Point(), window.Details), c.RenderSize)).ToArray();
                var root = (FrameworkElement)window.Content;
                var export = new Rect(window.ExportButton.TranslatePoint(new Point(), root), window.ExportButton.RenderSize);
                var record = new Rect(window.RecordButton.TranslatePoint(new Point(), root), window.RecordButton.RenderSize);
                fits &= VisualTreeHelper.GetDpi(window.ProcessTable).DpiScaleX == scale &&
                    rects.All(r => r.Width > 0 && r.Height > 0) &&
                    cells.All(c => c.TextWrapping == TextWrapping.Wrap && c.ActualHeight + 0.01 >= c.DesiredSize.Height) &&
                    !rects.Where((r, i) => rects.Skip(i + 1).Any(other => Rect.Intersect(r, other) is { Width: > 0.01, Height: > 0.01 })).Any() &&
                    tables.All(t => Cells(t).Where((_, i) => i % 2 == 1).All(c => c.TextAlignment == TextAlignment.Right)) &&
                    Grid.GetRow(Cells(window.ProcessTable)[2]) == (width == 474 ? 1 : 0) &&
                    window.Details.ViewportHeight > 86 && window.Details.ScrollableWidth == 0 &&
                    window.FileDetails.ScrollableHeight > 0 && window.FileDetails.ScrollableWidth == 0 &&
                    export.Width > 0 && record.Width > 0 && !export.IntersectsWith(record) &&
                    new Rect(root.RenderSize).Contains(export) && new Rect(root.RenderSize).Contains(record);
            }
            Check(fits, $"비표시 DPI {scale:P0} 기본·최소·확대·복귀 표 배치와 긴 경로 스크롤");
        }
        window.ShowSample(data with { CpuPercent = 0, ThreadCount = 0, HandleCount = null, GcHeapSizeBytes = null,
            WorkingSetBytes = 0, LastDatabaseCheck = null, Vms = new(LivePlayers: 0) });
        process = Values(window.ProcessTable);
        Check(cells.SequenceEqual(tables.SelectMany(Cells)) && process["CPU 사용률"] == $"{0:N2}%" &&
            process["스레드 수"] == "0" && process["핸들 수"] == "UNKNOWN" && process["RAM 사용량 (Working Set)"] == $"{0:N1} MiB" &&
            process["마지막 GC 힙 크기"] == "UNKNOWN" && process["소유 FFmpeg RAM 사용량 (Working Set)"] == "UNKNOWN" &&
            Values(window.VideoTable)["관제 플레이어"] == "0" && Values(window.ServiceTable)["PostgreSQL 마지막 확인 시각"] == "UNKNOWN",
            "셀 재사용 및 0과 UNKNOWN 구분");
        window.DrawTrend([data, data with { MissingSamples = 1 }]);
        Check(window.CpuLine.Data == null && window.MemoryLine.Data == null && window.TrendStatus.Text.Contains("CPU와 RAM") &&
            window.TrendInfo.Text == TrendCount(2) && window.MemoryLegend.Text == $"초록선: RAM 사용량 (0–{101:N1} MiB)",
            "두 계열 연속값 부족 안내·측정 건수·본체 Working Set 범위 유지");
        window.Close();
    }

    private static async Task TestHeaderAsync()
    {
        // Show를 호출하지 않아 Loaded의 DB 초기화와 영상 연결을 실행하지 않는다.
        var main = new MainWindow();
        var root = (Grid)main.Content;
        var header = root.Children.OfType<Grid>().Single(g => Grid.GetRow(g) == 0);
        var title = header.Children.OfType<StackPanel>().Single();
        var buttons = header.Children.OfType<WrapPanel>().Single();
        Check(title.Children.OfType<TextBlock>().Select(t => t.Text).SequenceEqual(["VIDEOMONITOR", "영상관제 시스템"]) &&
            buttons.Children.OfType<Button>().Count() == 12, "메인 제목·부제목과 버튼 12개 유지");
        var original = (main.WindowState, main.WindowStyle, main.ResizeMode);
        main.FullScreenButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(main.WindowState == WindowState.Maximized && main.WindowStyle == WindowStyle.None &&
            main.FullScreenButton.Content is "창 모드 복귀", "비표시 전체 화면 버튼 전환");
        main.FullScreenButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(original == (main.WindowState, main.WindowStyle, main.ResizeMode) &&
            main.FullScreenButton.Content is "전체 화면", "비표시 창 모드 상태 복원");

        // 기본·최소 크기는 창 테두리와 제목 표시줄 공간을 뺀 콘텐츠 기준이다.
        foreach (var (width, height) in new[] { (1424, 861), (1084, 661), (1920, 1080) })
        {
            bool fits = true;
            foreach (var state in new[] { "DB CONNECTED", "DB CONFIG ERROR" })
            foreach (var mode in new[] { "전체 화면", "창 모드 복귀" })
            {
                main.ConnectionStateText.Text = state;
                main.FullScreenButton.Content = mode;
                Layout(main, width, height);
                var bounds = new Rect(header.RenderSize);
                bounds.Inflate(0.01, 0.01);
                var items = buttons.Children.Cast<FrameworkElement>().Prepend(title)
                    .Select(e => new Rect(e.TranslatePoint(new Point(), header), e.RenderSize)).ToArray();
                fits &= items.All(r => r.Width > 0 && r.Height > 0 && bounds.Contains(r)) &&
                    !items.Where((r, i) => items.Skip(i + 1).Any(r.IntersectsWith)).Any() &&
                    title.Children.OfType<TextBlock>().All(t => t.ActualWidth >= t.DesiredSize.Width) &&
                    main.CameraTree.ActualHeight > 0 && main.Cam01VideoView.ActualHeight > 0 &&
                    main.CameraSummaryText.ActualHeight > 0 && main.DiskStatusText.ActualHeight > 0;
            }
            Check(fits && !main.IsLoaded, $"콘텐츠 {width}×{height} 상태·모드 4조합 헤더와 본문 배치");
        }
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        main.Closed += (_, _) => closed.TrySetResult();
        main.Close();
        await closed.Task.WaitAsync(Limit);
    }
}
