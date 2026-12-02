using System.Globalization;

namespace WiFiGuard.Core;

public sealed record SimpleArguments
{
    public int IntervalSeconds { get; init; } = 60;
    public Guid? Adapter { get; init; }
    public bool CheckOnly { get; init; }
    public string? Handoff { get; init; }

    public static bool Handles(string[] args) => args.Length == 0 || args[0] == "start" ||
        args[0] is "--interval" or "--check" or "--adapter" or "--handoff";

    public static SimpleArguments Parse(string[] args)
    {
        var result = new SimpleArguments();
        var seen = new HashSet<string>();
        for (int i = args.Length > 0 && args[0] == "start" ? 1 : 0; i < args.Length; i++)
        {
            string key = args[i];
            if (!seen.Add(key)) throw new ArgumentException($"参数重复：{key}");
            string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"{key} 缺少值。");
            result = key switch
            {
                "--interval" => result with
                {
                    IntervalSeconds = int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                        && seconds is >= 10 and <= 3600 ? seconds : throw new ArgumentException("检测间隔必须为 10～3600 秒。")
                },
                "--adapter" => result with
                {
                    Adapter = Guid.TryParse(Value(), out var id) && id != Guid.Empty ? id :
                        throw new ArgumentException("网卡 GUID 无效。")
                },
                "--check" => result with { CheckOnly = true },
                "--handoff" => result with { Handoff = Value() },
                _ => throw new ArgumentException($"未知参数：{key}")
            };
        }
        return result;
    }

    public string[] ElevatedArguments(Guid target) =>
        ["start", "--adapter", target.ToString("D"), "--interval", IntervalSeconds.ToString(CultureInfo.InvariantCulture)];
}
