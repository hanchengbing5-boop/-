using System.Diagnostics;
using System.IO;

namespace TrayLink.Core.Config;

internal sealed class AppLog : TraceListener
{
    private readonly string file = Path.Combine(UserDeviceRuleStore.AppData, "traylink.log");
    private readonly Queue<string> lines = new();
    private readonly object sync = new();

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        string level = eventType switch
        {
            TraceEventType.Critical or TraceEventType.Error => "ERR",
            TraceEventType.Warning => "WARN",
            TraceEventType.Information => "INFO",
            _ => "DBG"
        };
        WriteEntry($"[{level}] {message}");
    }

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? format, params object?[]? args) =>
        TraceEvent(eventCache, source, eventType, id, args is { Length: > 0 } && format is not null ? string.Format(format, args) : format);

    public override void Write(string? message) => WriteLine(message);

    public override void WriteLine(string? message)
    {
        if (!string.IsNullOrWhiteSpace(message)) WriteEntry(message);
    }

    private void WriteEntry(string message)
    {
        string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}  {message}";
        lock (sync)
        {
            lines.Enqueue(line);
            while (lines.Count > 350) lines.Dequeue();
            try
            {
                Directory.CreateDirectory(UserDeviceRuleStore.AppData);
                if (File.Exists(file) && new FileInfo(file).Length > 1024 * 1024)
                    File.Move(file, file + ".1", overwrite: true);
                File.AppendAllText(file, line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public string Read()
    {
        lock (sync)
        {
            try { return File.Exists(file) ? File.ReadAllText(file) : string.Join(Environment.NewLine, lines); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return string.Join(Environment.NewLine, lines);
            }
        }
    }
}
