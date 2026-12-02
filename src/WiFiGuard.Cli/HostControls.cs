namespace WiFiGuard.Cli;

internal sealed class HostControls : IDisposable
{
    private readonly CancellationTokenSource cancellation=new();
    private readonly Task? input;
    private readonly ConsoleCancelEventHandler onCancel;
    private int paused,quit,manual,automatic,pauseRevision;
    public int PauseRevision=>Volatile.Read(ref pauseRevision);
    public bool Paused { get=>Volatile.Read(ref paused)!=0; set { Volatile.Write(ref paused,value?1:0); Interlocked.Increment(ref pauseRevision); } }
    public bool Quit=>Volatile.Read(ref quit)!=0;
    public CancellationToken Token=>cancellation.Token;
    public bool TakeManual()=>Interlocked.Exchange(ref manual,0)!=0;
    public bool TakeAuto()=>Interlocked.Exchange(ref automatic,0)!=0;
    public HostControls(bool administrator,bool readOnly)
    {
        onCancel=(_,e)=> { e.Cancel=true; Stop(); }; Console.CancelKeyPress+=onCancel;
        if (Console.IsInputRedirected) return;
        input=Task.Run(async ()=>
        {
            bool confirmation=false;
            try
            {
                while (!Quit)
                {
                    if (!Console.KeyAvailable) { await Task.Delay(100,Token); continue; }
                    var key=Console.ReadKey(intercept:true).Key;
                    if (key==ConsoleKey.Q) { Stop(); continue; }
                    if (confirmation)
                    {
                        if (key==ConsoleKey.Y) { Interlocked.Exchange(ref manual,1); confirmation=false; }
                        else if (key==ConsoleKey.N || key==ConsoleKey.Escape) { confirmation=false; Console.Error.WriteLine("已取消手动恢复。"); }
                        continue;
                    }
                    if (key==ConsoleKey.P) { Paused=!Paused; Console.Error.WriteLine(Paused?"已暂停恢复与诊断扫描。":"继续检测。"); }
                    if (key==ConsoleKey.A && !readOnly) Interlocked.Exchange(ref automatic,1);
                    if (key==ConsoleKey.R && !readOnly)
                    {
                        if (administrator) Interlocked.Exchange(ref manual,1);
                        else { confirmation=true; Console.Error.WriteLine("手动重启目标网卡会短暂断网，并需 UAC 授权。按 Y 继续，N 取消。"); }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (InvalidOperationException) { }
        });
    }
    private void Stop() { Interlocked.Exchange(ref quit,1); cancellation.Cancel(); }
    public void Dispose()
    {
        Stop(); Console.CancelKeyPress-=onCancel;
        if (input is not null) input.GetAwaiter().GetResult();
        cancellation.Dispose();
    }
}
