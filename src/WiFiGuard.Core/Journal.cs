using System.Text;
using System.Text.Json;

namespace WiFiGuard.Core;

public sealed class Journal(string directory, IClock clock, long maxBytes=5*1024*1024, int files=5)
{
    private readonly object gate=new();
    public void Write(string kind, object data)
    {
        // Callers supply privacy-filtered records; raw snapshots, URLs, names, and IPs are never serialized here.
        var bytes=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { utc=clock.Utc, kind, data })+"\n");
        if (bytes.LongLength>maxBytes) throw new InvalidDataException("单条日志超过文件上限。");
        lock(gate)
        {
            Directory.CreateDirectory(directory);
            string current=Path.Combine(directory,"wifi-guard.jsonl");
            if (File.Exists(current) && new FileInfo(current).Length+bytes.Length>maxBytes)
            {
                for (int i=files-1;i>=1;i--)
                {
                    string previous=i==1 ? current : Path.Combine(directory,$"wifi-guard.{i-1}.jsonl");
                    string next=Path.Combine(directory,$"wifi-guard.{i}.jsonl");
                    if (i==files-1 && File.Exists(next)) File.Delete(next);
                    if (File.Exists(previous)) File.Move(previous,next,true);
                }
            }
            using var stream=new FileStream(current,FileMode.Append,FileAccess.Write,FileShare.Read);
            stream.Write(bytes);
        }
    }
}
