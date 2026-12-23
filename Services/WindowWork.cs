namespace VideoMonitor.Services;

// Dispatcher에서 시작한 작업은 창이 먼저 닫혀도 DB 소유자가 추적한다.
internal sealed class WindowWork
{
    private readonly List<Task> _pending = [];
    private Task? _shutdown;

    internal Task Run(Func<Task> work)
    {
        if (_shutdown != null) return Task.CompletedTask;
        _pending.RemoveAll(t => t.IsCompleted);
        // 확인 대화상자의 중첩 Dispatcher가 종료를 먼저 처리할 수도 있다.
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Add(completed.Task);
        return RunAsync();

        async Task RunAsync()
        {
            try { await work(); }
            finally { completed.TrySetResult(); }
        }
    }

    internal Task StopAsync() => _shutdown ??= Task.WhenAll(_pending);
}
