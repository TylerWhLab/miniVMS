using System.IO;
using LibVLCSharp.Shared;
using VideoMonitor.Models;
using VideoMonitor.Services;

internal static class PlaybackTests
{
    private sealed class ManualTime : TimeProvider
    {
        internal long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    // 미디어 열기 전 검증 단계에 지연과 실패를 주입한다. 영상 파일이나 DB가 필요 없다.
    internal static async Task TestWorkersAsync()
    {
        Core.Initialize(Path.GetFullPath("bin/Debug/net10.0-windows/libvlc/win-x64"));
        using var engine = new LibVLC("--quiet", "--no-audio", "--no-video");
        using var first = new MediaPlayer(engine);
        using var second = new MediaPlayer(engine);
        var folder = Directory.CreateTempSubdirectory("VM-Guard-").FullName;
        Recording Make(int id)
        {
            var path = Path.Combine(folder, Guid.NewGuid() + ".tmp");
            File.WriteAllText(path, "test");
            return new Recording { CameraId = "A", FilePath = path, RecordingId = id };
        }
        void Check(bool ok, string title)
        {
            if (!ok) throw new Exception(title);
            Console.WriteLine("채널 PASS " + title);
        }
        async Task Until(Func<bool> test)
        {
            for (int i = 0; i < 500; i++)
            {
                if (test()) return;
                await Task.Delay(10);
            }
            throw new TimeoutException();
        }
        var old = Make(1);
        var latest = Make(2);
        var other = Make(3);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        await using var a = new PlaybackChannel(engine, first, async (file, token) =>
        {
            Interlocked.Increment(ref attempts);
            if (file != old) return false;
            entered.TrySetResult();
            return await release.Task;
        }, (_, _) => { });
        await using var b = new PlaybackChannel(engine, second, (_, _) => throw new IOException(), (_, _) => { });
        a.Update(old, 0, default, false, 1, true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        b.Update(other, 0, default, false, 1, true);
        await Until(() => b.State.Status == PlaybackChannelStatus.ERROR);
        Check(a.ProtectedPath == old.FilePath && b.ProtectedPath == null, "한 채널 검증 실패와 다른 채널 로딩 격리");
        long previous = a.State.PlaybackSessionId;
        for (int i = 0; i < 40; i++) a.Update(latest, 1, TimeSpan.FromSeconds(i), true, 1, true, true);
        release.SetResult(true);
        await Until(() => a.State.Status == PlaybackChannelStatus.ERROR);
        Check(a.State.PlaybackSessionId > previous && a.State.CurrentRecording == latest &&
            a.State.ExpectedOffset == TimeSpan.FromSeconds(39) && attempts == 2, "이전 탐색 폐기와 마지막 요청만 처리");
        for (int i = 0; i < 20; i++) a.Update(latest, 1, default, true, 1, true);
        await Task.Delay(100);
        Check(attempts == 2 && a.ProtectedPath == null, "실패 파일 자동 재시도 금지와 핸들 해제");
        a.Stop();
        Check(a.State.Status == PlaybackChannelStatus.STOPPED, "채널 정지 시 요청 무효화");
    }

    internal static Task RunAsync()
    {
        int count = 0;
        void Check(bool success, string label)
        {
            if (!success) throw new Exception(label);
            Console.WriteLine($"재생 PASS {++count} {label}");
        }

        var time = new ManualTime();
        var clock = new MasterPlaybackClock(time);
        var start = DateTimeOffset.UnixEpoch;
        clock.Reset(start, start.AddDays(1));
        clock.Play();
        time.Seconds += 12;
        Check(clock.Current == start.AddSeconds(12), "Tick 누락과 경과 시간");
        clock.Pause();
        time.Seconds += 25;
        Check(clock.Current == start.AddSeconds(12), "일시정지 고정");
        clock.Play();
        time.Seconds += 3;
        clock.SetRate(.5);
        Check(clock.Current == start.AddSeconds(15), "재개 및 배속 전환 연속성");
        time.Seconds += 4;
        Check(clock.Current == start.AddSeconds(17), "0.5배");
        clock.SetRate(4);
        time.Seconds += 2;
        Check(clock.Current == start.AddSeconds(25), "4배");
        clock.Seek(start.AddSeconds(40));
        clock.SetRate(2);
        time.Seconds += 2;
        Check(clock.Current == start.AddSeconds(44), "탐색 후 2배");
        clock.Stop();
        time.Seconds++;
        Check(clock.Current == start.AddSeconds(44), "정지");
        clock.Play();
        time.Seconds += 86400;
        Check(clock.Current == clock.End, "검색 종료 경계");
        clock.Seek(start.AddSeconds(-1));
        Check(clock.Current == start, "검색 이전 시각 제한");

        var camera = new Camera { CameraId = "A" };
        Recording FileAt(int id, int from, int to) => new()
        {
            RecordingId = id, CameraId = "A", StartedAt = start.AddSeconds(from),
            EndedAt = start.AddSeconds(to)
        };
        var track = new PlaybackTimeline(camera, [FileAt(2, 5, 7), FileAt(1, -5, 10), FileAt(3, 5, 6),
            FileAt(4, 10, 20), FileAt(5, 22, 23), FileAt(6, 24, 24), new Recording { CameraId = "B" }]);
        Recording? At(int s) => track.Files.ElementAtOrDefault(track.Find(start.AddSeconds(s)));
        Check(track.Files.Length == 5 && track.Overlaps == 2, "잘못된 구간 제외 및 중복 진단");
        Check(At(0)?.RecordingId == 1 && start - At(0)!.StartedAt == TimeSpan.FromSeconds(5), "자정 중첩 및 파일 내부 위치");
        Check(At(5)?.RecordingId == 3 && At(6)?.RecordingId == 2 && At(7)?.RecordingId == 1, "겹치는 파일의 우선순위와 복귀");
        Check(At(10)?.RecordingId == 4 && At(20) == null, "시작 포함 종료 제외");
        Check(At(21) == null && At(22)?.RecordingId == 5, "공백과 다음 구간");
        var state = new PlaybackChannelState(1, PlaybackChannelStatus.PLAYING, At(0), 0,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(4.4));
        Check(state.SynchronizationOffset == TimeSpan.FromMilliseconds(-600) &&
            state.ActualPlaybackTime == start.AddMilliseconds(-600), "실제 위치와 부호 있는 오차");
        Check((state with { ActualOffset = null }).SynchronizationOffset == null, "측정 불가와 0ms 구분");
        bool Correct(int ms, int elapsed) => PlaybackSynchronization.ShouldCorrect(
            TimeSpan.FromMilliseconds(ms), TimeSpan.FromMilliseconds(elapsed));
        Check(!Correct(1000, 4000) && !Correct(501, 5000) && Correct(-1001, 3000), "1초 초과 보정");
        Check(!Correct(2000, 2999) && Correct(2000, 3000), "보정 간격");
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        TimeSpan Span(DateTime day) => MasterPlaybackClock.DayBoundary(day.AddDays(1), zone)
            - MasterPlaybackClock.DayBoundary(day, zone);
        Check(Span(new(2026, 3, 8)).TotalHours == 23 && Span(new(2026, 11, 1)).TotalHours == 25,
            "일광 절약 시간 경계");
        bool Allowed(int n)
        {
            try
            {
                MultiChannelPlaybackService.ValidateSelection(Enumerable.Range(1, n).Select(i => new Camera { CameraId = i.ToString() }));
                return true;
            }
            catch (ArgumentException) { return false; }
        }
        Check(!Allowed(0) && Allowed(4) && !Allowed(5), "채널 수 제한");

        var folder = Directory.CreateTempSubdirectory("VM-Playback-").FullName;
        var path = Path.Combine(folder, Guid.NewGuid() + ".mp4");
        File.WriteAllText(path, "test");
        Check(RecordingService.ReserveDeletion(path), "테스트 파일 삭제 예약");
        try { Check(RecordingService.OpenPlayback(path) == null, "삭제 중 재생 차단"); }
        finally { RecordingService.ReleaseDeletion(path); }
        using (var handle = RecordingService.OpenPlayback(path))
        {
            bool blocked = false;
            try { using var exclusive = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { blocked = true; }
            Check(handle != null && blocked, "재생 핸들과 독점 접근 충돌");
        }
        using var released = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Check(!released.IsInvalid, "보호 해제");
        return Task.CompletedTask;
    }
}
