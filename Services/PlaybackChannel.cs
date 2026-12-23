using System.IO;
using System.Threading;
using System.Threading.Channels;
using LibVLCSharp.Shared;
using Microsoft.Win32.SafeHandles;
using VideoMonitor.Models;
using static VideoMonitor.Models.PlaybackChannelStatus;

namespace VideoMonitor.Services;

// 플레이어 생성, VideoView 연결과 최종 Dispose는 창이 담당한다.
// 이 작업 하나만 플레이어를 조작한다. 대기열에는 가장 최근의 목표 시각만 남긴다.
internal sealed class PlaybackChannel(LibVLC engine, MediaPlayer player,
    Func<Recording, CancellationToken, Task<bool>> validate, Action<string, string> log) : IAsyncDisposable
{
    private sealed record Request(long Session, long FileVersion, Recording? File, int Index,
        TimeSpan Offset, bool Paused, float Speed, bool Multi, PlaybackChannelStatus Empty);

    private readonly Channel<Request> _queue = Channel.CreateBounded<Request>(new BoundedChannelOptions(1)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly object _sync = new();
    private Task? _worker;
    private bool _closed;
    private Request? _latest;
    private PlaybackChannelState _state = new(0, IDLE);
    private CancellationTokenSource? _loading;
    private Task? _cancelling;
    private volatile string? _protectedPath;

    internal PlaybackChannelState State { get { lock (_sync) return _state; } }
    internal string? ProtectedPath => _protectedPath;

    internal void Update(Recording? file, int index, TimeSpan offset, bool paused, float speed,
        bool multi, bool seek = false, PlaybackChannelStatus empty = NO_RECORDING)
    {
        lock (_sync)
        {
            if (_closed) return;
            bool change = _latest?.File != file || _latest?.Multi != multi;
            if (!change && file == null && _latest?.Empty == empty) return;
            long session = (_latest?.Session ?? 0) + (change || seek ? 1 : 0);
            long fileVersion = (_latest?.FileVersion ?? 0) + (change ? 1 : 0);
            if (change) _cancelling ??= _loading?.CancelAsync();
            _latest = new(session, fileVersion, file, index, offset, paused, speed, multi, empty);
            if (file == null) _state = new(session, empty);
            else if (change || seek)
                _state = new(session, change ? LOADING : SEEKING, file, index, multi ? offset : null,
                    Length: change ? null : _state.Length);
            _worker ??= Task.Run(RunAsync);
            _queue.Writer.TryWrite(_latest);
        }
    }

    internal void Stop() => Update(null, -1, default, false, 1, false, empty: STOPPED);

    private bool Current(Request request)
    {
        lock (_sync) return !_closed && request.Session == _latest?.Session;
    }

    private void Publish(Request request, PlaybackChannelStatus status, TimeSpan? actual = null,
        TimeSpan? length = null, string? error = null)
    {
        lock (_sync)
        {
            if (_closed || _latest?.Session != request.Session) return;
            // 같은 파일이 끝나거나 실패한 사실은 동시에 도착한 배속 변경으로 사라지면 안 된다.
            if (status is not (ENDED or ERROR or NO_RECORDING) &&
                (request.Paused != _latest.Paused || request.Speed != _latest.Speed)) return;
            _state = new(request.Session, status, request.File, request.Index,
                request.Multi ? request.Offset : null, actual, length, error);
        }
    }

    // 콜백은 해당 파일에 종속된 플래그만 변경한다.
    private sealed class Signals
    {
        internal volatile bool Ended, Failed;
        internal void End(object? sender, EventArgs e) => Ended = true;
        internal void Error(object? sender, EventArgs e) => Failed = true;
    }

    private Signals? _signals;
    private SafeFileHandle? _handle;
    private long _openVersion = -1, _positioned = -1, _terminal = -1;
    private long _lastCheck, _lastSeek, _lastErrorAt;
    private long? _waitingSince;
    private string? _lastError;
    private float _speed;
    private int _corrections;
    private string _stage = "";
    private static readonly TimeProvider Time = TimeProvider.System;

    private async Task RunAsync()
    {
        try
        {
            await foreach (var request in _queue.Reader.ReadAllAsync())
            {
                if (!Current(request) || request.Session == _terminal && request.File != null) continue;
                try
                {
                    // 파일 끝과 같은 파일 안의 새 탐색이 겹치면 종료된 입력을 다시 연다.
                    bool restart = _positioned >= 0 && _positioned != request.Session &&
                        (_signals?.Ended == true || player.State == VLCState.Ended);
                    if (_openVersion != request.FileVersion || restart)
                    {
                        bool transition = _signals != null;
                        _stage = "이전 파일 종료 실패";
                        CloseFile();
                        if (request.File == null || !Current(request)) continue;
                        await OpenAsync(request, transition);
                    }
                    if (request.File != null && Current(request)) Sample(request);
                }
                catch (Exception ex)
                {
                    CloseFile();
                    if (!Current(request) || request.File == null) continue;
                    _terminal = request.Session;
                    string reason = ex switch
                    {
                        FileNotFoundException or DirectoryNotFoundException => "녹화 파일 없음",
                        UnauthorizedAccessException => "녹화 파일 접근 권한 없음",
                        TimeoutException => "재생 준비 시간 초과",
                        _ => _stage
                    };
                    Publish(request, ERROR, error: reason);
                    string message = $"{request.File.CameraId} · 녹화 #{request.File.RecordingId} · {reason}";
                    if (message != _lastError || Time.GetElapsedTime(_lastErrorAt) >= TimeSpan.FromSeconds(30))
                    {
                        _lastError = message;
                        _lastErrorAt = Time.GetTimestamp();
                        log("ERROR", message);
                    }
                }
            }
        }
        finally { CloseFile(); }
    }

    private async Task OpenAsync(Request request, bool transition)
    {
        var file = request.File!;
        _stage = "재생 파일 보호 획득 실패";
        _handle = RecordingService.OpenPlayback(file.FilePath) ?? throw new IOException();
        _protectedPath = file.FilePath;
        using var limit = new CancellationTokenSource(PlaybackSynchronization.LoadingTimeout);
        lock (_sync)
        {
            if (_closed || _latest?.FileVersion != request.FileVersion) return;
            _loading = limit;
        }
        try
        {
            _stage = "재생 파일 DB 검증 실패 또는 삭제 중";
            if (!await validate(file, limit.Token)) throw new InvalidDataException();
            if (!File.Exists(file.FilePath)) throw new FileNotFoundException();
        }
        finally
        {
            Task? cancelling;
            lock (_sync)
            {
                _loading = null;
                cancelling = _cancelling;
                _cancelling = null;
            }
            if (cancelling != null) await cancelling;
        }
        if (!Current(request))
        {
            CloseFile();
            return;
        }
        _stage = transition ? "녹화 파일 전환 실패" : "녹화 파일 로딩 실패";
        _signals = new();
        player.EndReached += _signals.End;
        player.EncounteredError += _signals.Error;
        using var media = new Media(engine, file.FilePath, FromType.FromPath);
        if (request.Multi) media.AddOption(":no-audio");
        if (!Current(request)) { CloseFile(); return; }
        if (!player.Play(media)) throw new InvalidDataException();
        _openVersion = request.FileVersion;
        _waitingSince = Time.GetTimestamp();
        _speed = 0;
    }

    private void Sample(Request request)
    {
        _stage = "영상 재생 또는 디코딩 오류";
        var state = player.State;
        if (_signals!.Failed || state == VLCState.Error) throw new InvalidDataException();
        if (state == VLCState.Ended || (_signals.Ended && state == VLCState.Stopped))
        {
            Finish(request);
            return;
        }

        long lengthMs = player.Length;
        if (state is not (VLCState.Playing or VLCState.Paused) || lengthMs <= 0 ||
            (_positioned != request.Session && !player.IsSeekable))
        {
            _waitingSince ??= Time.GetTimestamp();
            if (Time.GetElapsedTime(_waitingSince.Value) >= PlaybackSynchronization.LoadingTimeout)
                throw new TimeoutException();
            Publish(request, state == VLCState.Buffering ? BUFFERING : LOADING);
            return;
        }
        _waitingSince = null;
        var length = TimeSpan.FromMilliseconds(lengthMs);
        if (request.Multi && request.Offset >= length)
        {
            Finish(request);
            return;
        }
        if (_speed != request.Speed)
        {
            _stage = "요청 배속 적용 실패";
            if (player.SetRate(request.Speed) != 0 || Math.Abs(player.Rate - request.Speed) > 0.01)
                throw new InvalidOperationException();
            _speed = request.Speed;
        }
        if (request.Paused != (state == VLCState.Paused))
        {
            _stage = "일시정지 또는 재개 실패";
            if (request.Paused && !player.CanPause) throw new InvalidOperationException();
            player.SetPause(request.Paused);
        }
        if (_positioned != request.Session)
        {
            _stage = "재생 위치 이동 실패";
            if (!Current(request)) return;
            player.Time = Math.Clamp((long)request.Offset.TotalMilliseconds, 0, lengthMs - 1);
            _positioned = request.Session;
            _lastCheck = _lastSeek = Time.GetTimestamp();
            _corrections = 0;
            Publish(request, SEEKING, length: length);
            return;
        }

        long actualMs = player.Time;
        TimeSpan? actual = actualMs < 0 ? null : TimeSpan.FromMilliseconds(actualMs);
        var status = state == VLCState.Paused ? PAUSED : PLAYING;
        if (request.Multi && actual is { } position &&
            Time.GetElapsedTime(_lastCheck) >= PlaybackSynchronization.Interval)
        {
            _lastCheck = Time.GetTimestamp();
            var drift = position - request.Offset;
            if (drift.Duration() <= PlaybackSynchronization.Target) _corrections = 0;
            if (PlaybackSynchronization.ShouldCorrect(drift, Time.GetElapsedTime(_lastSeek)))
            {
                _stage = "시간 동기화 보정 실패";
                if (!player.IsSeekable || _corrections >= 2) throw new InvalidOperationException();
                if (!Current(request)) return;
                player.Time = (long)request.Offset.TotalMilliseconds;
                _lastSeek = Time.GetTimestamp();
                _corrections++;
                status = SYNCING;
                actual = null;
            }
        }
        Publish(request, status, actual, length);
    }

    private void Finish(Request request)
    {
        CloseFile();
        _terminal = request.Session;
        Publish(request, request.Multi ? NO_RECORDING : ENDED,
            error: request.Multi ? "파일 종료 · 다음 구간 대기" : null);
    }

    private void CloseFile()
    {
        if (_signals != null)
        {
            player.EndReached -= _signals.End;
            player.EncounteredError -= _signals.Error;
            player.Stop();
            _signals = null;
        }
        _handle?.Dispose();
        _handle = null;
        _protectedPath = null;
        _openVersion = _positioned = -1;
    }

    public async ValueTask DisposeAsync()
    {
        Task? worker;
        lock (_sync)
        {
            _closed = true;
            _cancelling ??= _loading?.CancelAsync();
            _queue.Writer.TryComplete();
            worker = _worker;
        }
        if (worker != null) await worker.ConfigureAwait(false);
    }
}
