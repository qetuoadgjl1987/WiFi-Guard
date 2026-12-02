namespace WiFiGuard.Windows;

// A dedicated thread owns the Win32 mutex across async coordinator continuations.
// Windows releases it automatically if the process crashes.
public sealed class MachineLease : IDisposable
{
    private readonly ManualResetEventSlim release=new(false);
    private readonly Thread owner;
    public bool Acquired { get; }
    public MachineLease(Guid adapter,string? testName=null)
    {
        var ready=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner=new Thread(()=>
        {
            try
            {
                using var mutex=new Mutex(false,testName ?? @"Global\WiFiGuard.Recovery."+adapter.ToString("N"));
                bool held;
                try { held=mutex.WaitOne(0); } catch (AbandonedMutexException) { held=true; }
                ready.TrySetResult(held);
                if (held) { release.Wait(); mutex.ReleaseMutex(); }
            }
            catch (UnauthorizedAccessException) { ready.TrySetResult(false); }
            catch (IOException) { ready.TrySetResult(false); }
        }) { IsBackground=true, Name="WiFiGuard recovery lease" };
        owner.Start(); Acquired=ready.Task.GetAwaiter().GetResult();
    }
    public void Dispose() { release.Set(); if (owner.Join(2000)) release.Dispose(); }
}
