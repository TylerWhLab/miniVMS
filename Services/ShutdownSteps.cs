using System.Diagnostics;

namespace VideoMonitor.Services;

// 각 단계는 소유자가 호출한 스레드에서 시작한다. 실패한 단계에 의존하는 해제는 건너뛴다.
internal static class ShutdownSteps
{
    internal static async Task<bool> RunAsync(string name, Func<Task> stop)
    {
        try
        {
            await stop();
            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"종료 실패 · {name} · {ex.GetType().Name}");
            return false;
        }
    }

    internal static bool Run(string name, Action release)
    {
        try
        {
            release();
            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"해제 실패 · {name} · {ex.GetType().Name}");
            return false;
        }
    }
}
