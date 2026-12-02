namespace WiFiGuard.Core;

public sealed record CliArguments
{
    public string Command { get; init; }="help";
    public Guid? Adapter { get; init; }
    public string? Config { get; init; }
    public bool AutoRecover { get; init; }
    public bool RecoverOnce { get; init; }
    public bool Json { get; init; }
    public bool NoProbe { get; init; }
    public bool NoScan { get; init; }
    public int? Samples { get; init; }
    public string? Handoff { get; init; }

    public static CliArguments Parse(string[] args)
    {
        if (args.Length==0 || args is ["--help"] or ["-h"]) return new();
        if (args is ["--version"]) return new() { Command="version" };
        if (args[0] is not ("adapters" or "watch")) throw new ArgumentException("命令必须是 adapters 或 watch。");
        var result=new CliArguments { Command=args[0] };
        var seen=new HashSet<string>();
        for (int i=1;i<args.Length;i++)
        {
            string key=args[i];
            if (!seen.Add(key)) throw new ArgumentException($"参数重复：{key}");
            string Value()=>++i<args.Length ? args[i] : throw new ArgumentException($"{key} 缺少值。");
            result=key switch
            {
                "--adapter" => result with { Adapter=Guid.TryParse(Value(),out var id) && id!=Guid.Empty ? id : throw new ArgumentException("网卡 GUID 无效。") },
                "--config" => result with { Config=Path.GetFullPath(Value()) },
                "--samples" => result with { Samples=int.TryParse(Value(),out var n) && n is >=1 and <=10000 ? n : throw new ArgumentException("samples 必须是 1～10000。") },
                "--handoff" => result with { Handoff=Value() },
                "--auto-recover" => result with { AutoRecover=true },
                "--recover-once" => result with { RecoverOnce=true },
                "--no-probe" => result with { NoProbe=true },
                "--no-scan" => result with { NoScan=true },
                "--json" => result with { Json=true },
                _=>throw new ArgumentException($"未知参数：{key}")
            };
        }
        if (result.AutoRecover && result.RecoverOnce) throw new ArgumentException("--auto-recover 与 --recover-once 互斥。");
        if (result.Command=="adapters" && seen.Any(k=>k!="--json")) throw new ArgumentException("adapters 仅接受 --json。");
        if (result.Command=="watch" && result.Adapter is null && result.Config is null) throw new ArgumentException("watch 需要 --adapter 或 --config。");
        if (result.Samples.HasValue && (result.AutoRecover || result.RecoverOnce)) throw new ArgumentException("--samples 是只读验证参数，不能与恢复选项并用。");
        return result;
    }
    public IEnumerable<string> ElevatedArguments(bool automatic,string configPath)
    {
        yield return "watch"; yield return "--config"; yield return configPath;
        yield return automatic ? "--auto-recover" : "--recover-once";
        if (NoProbe) yield return "--no-probe";
        if (NoScan) yield return "--no-scan";
    }
}
