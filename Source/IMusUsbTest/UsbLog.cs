using System.Text;
using System.Threading.Channels;

namespace IMusUsbTest;

internal sealed record UsbLogEntry(DateTimeOffset Time, string? Channel, string Kind, string Message, string Details)
{
    public string Summary => $"{Time:HH:mm:ss.fff}   {Channel ?? "전체",-7}   {Kind,-8}   {Message}";
    public override string ToString() => Summary;
}

internal sealed class UsbLog : IDisposable
{
    public const int HistoryLimit = 500;
    readonly object gate = new();
    readonly Queue<UsbLogEntry> history = new(HistoryLimit);
    readonly Channel<UsbLogEntry> pending = Channel.CreateBounded<UsbLogEntry>(new BoundedChannelOptions(2048)
    {
        SingleReader = true
    });
    readonly Task writer;
    volatile string? fileError;
    volatile bool detailed;
    int skipped;

    public UsbLog(string directory)
    {
        string name = $"usb-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        FilePath = Path.Combine(directory, name + ".log");
        writer = Task.Run(SaveAsync);
    }

    public string FilePath { get; }
    public string? FileError => fileError;
    public int Skipped => Volatile.Read(ref skipped);
    public bool Detailed { get => detailed; set => detailed = value; }

    public void Add(string? channel, string kind, string message, string details = "")
    {
        var entry = new UsbLogEntry(DateTimeOffset.Now, channel, kind, message.ReplaceLineEndings(" "), details);
        lock (gate)
        {
            if (history.Count == HistoryLimit) history.Dequeue();
            history.Enqueue(entry);
            if (fileError == null && !pending.Writer.TryWrite(entry)) Interlocked.Increment(ref skipped);
        }
    }

    public UsbLogEntry[] Snapshot()
    {
        lock (gate) return history.ToArray();
    }

    async Task SaveAsync()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            using var file = new StreamWriter(FilePath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            while (await pending.Reader.WaitToReadAsync())
            {
                while (pending.Reader.TryRead(out var entry))
                {
                    await file.WriteLineAsync($"{entry.Time:yyyy-MM-dd HH:mm:ss.fff zzz}\t{entry.Channel ?? "전체"}\t{entry.Kind}\t{entry.Message}");
                    if (entry.Details.Length > 0) await file.WriteLineAsync(entry.Details);
                }
                await file.FlushAsync();
            }
            if (Skipped > 0) await file.WriteLineAsync($"파일 기록 누락 {Skipped}건 · 로그 대기열 초과");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            fileError = error.Message;
            pending.Writer.TryComplete();
            while (pending.Reader.TryRead(out _)) { }
        }
    }

    public void Dispose()
    {
        pending.Writer.TryComplete();
        writer.GetAwaiter().GetResult();
    }
}
