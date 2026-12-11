using System.Globalization;
using System.Text;
using System.Text.Json;

namespace IMusUsbTest;

internal sealed record CaptureConditions(string Name, string Target, decimal DistanceMm, string State, int DurationSeconds);
internal sealed record SavedChannel(string Serial, string Label, string? File, long? Samples, long MissingIndices, string Status);
internal sealed record SavedCapture(string Folder, CaptureConditions? Conditions, DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt, double SamplePeriodSeconds, string? CaptureError, SavedChannel[] Channels)
{
    public bool HasSamples => Channels.Any(channel => channel.Samples is > 0);
    public bool HasMagneticFiles => Channels.Any(channel => channel.File != null && NoiseAnalysis.IsMagneticAxis(channel.Label));
    public int FailedChannels => Channels.Count(channel => channel.File == null || channel.Status != "정지" || channel.MissingIndices > 0);
}

internal sealed class CaptureStore : IDisposable
{
    public const double SamplePeriod = 0.001024;
    public const string SamplesHeader = "sample_index,adc1,adc2,mag_uT";
    public const string ManifestName = "capture.json";
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "iMusTests");
    static readonly UTF8Encoding CsvEncoding = new(encoderShouldEmitUTF8Identifier: true);
    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    readonly Dictionary<string, StreamWriter> writers = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> files = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> counts = new(StringComparer.Ordinal);
    readonly DateTimeOffset startedAt = DateTimeOffset.Now;

    public CaptureStore(string root, CaptureConditions conditions)
    {
        string tag = Guid.NewGuid().ToString("N")[..6];
        string distance = conditions.DistanceMm.ToString("0.###", CultureInfo.InvariantCulture);
        string name = $"{startedAt:yyyyMMdd_HHmmss}_{PathPart(conditions.Name)}_{PathPart(conditions.Target)}_{distance}mm_{PathPart(conditions.State)}_{tag}";
        Folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        Conditions = conditions;
    }

    public string Folder { get; }
    public CaptureConditions Conditions { get; }

    public void Append(string label, CapturedSample[] samples)
    {
        if (samples.Length == 0) return;
        if (!writers.TryGetValue(label, out var writer))
        {
            string file = PathPart(label) + ".csv";
            writer = new StreamWriter(new FileStream(Path.Combine(Folder, file), FileMode.CreateNew, FileAccess.Write), CsvEncoding);
            writers.Add(label, writer);
            writer.WriteLine(SamplesHeader);
            files.Add(label, file);
        }
        foreach (var row in samples)
        {
            writer.WriteLine(FormattableString.Invariant($"{row.Index},{row.Adc1},{row.Adc2},{row.Microtesla:G17}"));
            counts[label] = counts.GetValueOrDefault(label) + 1;
        }
    }

    public SavedCapture Complete(BoardTrace[] traces, string? acquisitionError)
    {
        Dispose();
        var channels = traces.Select(trace =>
        {
            var status = trace.Status();
            var channel = trace.Channel;
            return new SavedChannel(channel.Serial, channel.Label, files.GetValueOrDefault(channel.Label),
                counts.GetValueOrDefault(channel.Label), status.Missing, status.Text);
        }).ToArray();
        var capture = new SavedCapture(Folder, Conditions, startedAt, DateTimeOffset.Now,
            SamplePeriod, acquisitionError, channels);
        File.WriteAllText(Path.Combine(Folder, ManifestName), JsonSerializer.Serialize(capture, JsonOptions));
        return capture;
    }

    public void Dispose()
    {
        Exception? failure = null;
        foreach (var writer in writers.Values)
        {
            try { writer.Dispose(); }
            catch (IOException error) { failure ??= error; }
        }
        writers.Clear();
        if (failure != null) throw new IOException($"측정 파일 쓰기 실패 · {Folder}", failure);
    }

    static string PathPart(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string safe = new string(value.Trim().Take(48).Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim(' ', '.');
        return string.IsNullOrEmpty(safe) ? "미지정" : safe;
    }
}
