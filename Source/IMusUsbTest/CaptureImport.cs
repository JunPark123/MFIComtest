using System.Text.Json;
using System.Text.RegularExpressions;

namespace IMusUsbTest;

internal static partial class CaptureImport
{
    public static SavedCapture Read(string selection)
    {
        string path = Path.GetFullPath(selection);
        string folder = Path.GetDirectoryName(path) ?? throw new InvalidDataException("측정 폴더를 찾을 수 없습니다.");
        string file = Path.GetFileName(path);
        string manifest = Path.Combine(folder, CaptureStore.ManifestName);
        bool isManifest = file.Equals(CaptureStore.ManifestName, StringComparison.OrdinalIgnoreCase);

        if (!isManifest)
        {
            if (!Path.GetExtension(file).Equals(".csv", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("채널 CSV 또는 capture.json을 선택하세요.");
            using var reader = new StreamReader(path);
            if (reader.ReadLine() != CaptureStore.SamplesHeader)
                throw new InvalidDataException("수집 원본 채널 CSV가 필요합니다. 예: S1_X.csv");
        }

        if (!isManifest && !File.Exists(manifest))
            return Standalone(folder, file);

        SavedCapture capture;
        try
        {
            using var stream = File.OpenRead(manifest);
            capture = JsonSerializer.Deserialize<SavedCapture>(stream)
                ?? throw new InvalidDataException("capture.json에 수집 정보가 없습니다.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("capture.json의 수집 정보 형식이 올바르지 않습니다.", error);
        }

        if (!(capture.SamplePeriodSeconds > 0) || !double.IsFinite(1.0 / capture.SamplePeriodSeconds) ||
            0.5 / capture.SamplePeriodSeconds < 100)
            throw new InvalidDataException("capture.json의 샘플 간격을 확인하세요. 100 Hz까지 분석할 수 있는 기록이 필요합니다.");
        if (capture.Channels == null || capture.Channels.Any(channel => channel == null || string.IsNullOrWhiteSpace(channel.Label)))
            throw new InvalidDataException("capture.json의 채널 목록이 올바르지 않습니다.");
        if (capture.Channels.Select(channel => channel.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != capture.Channels.Length)
            throw new InvalidDataException("capture.json에 중복 채널이 있습니다.");
        if (!isManifest && !capture.Channels.Any(channel => NoiseAnalysis.IsMagneticAxis(channel.Label) &&
            file.Equals(channel.File, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("선택한 CSV가 이 capture.json에 등록된 자기장 채널이 아닙니다.");

        var channels = capture.Channels.Select(channel => CheckFile(folder, channel)).ToArray();
        var relocated = capture with { Folder = folder, Channels = channels };
        if (!relocated.HasMagneticFiles) throw new InvalidDataException("측정 폴더에 분석할 자기장 CSV가 없습니다.");
        return relocated;
    }

    static SavedChannel CheckFile(string folder, SavedChannel channel)
    {
        if (channel.File is not { } file) return channel;
        if (!file.Equals(Path.GetFileName(file), StringComparison.Ordinal) ||
            file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !Path.GetExtension(file).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"capture.json의 채널 파일 이름을 확인하세요 · {channel.Label}");
        return File.Exists(Path.Combine(folder, file)) ? channel : channel with { File = null, Status = "CSV 파일 없음" };
    }

    static SavedCapture Standalone(string folder, string file)
    {
        string label = Path.GetFileNameWithoutExtension(file).ToUpperInvariant();
        if (!ChannelName().IsMatch(label))
            throw new InvalidDataException("측정 정보가 없을 때는 S1_X.csv처럼 채널 이름으로 저장된 원본을 선택하세요.");
        return new SavedCapture(folder, null, default, default, CaptureStore.SamplePeriod, null,
            [new SavedChannel("", label, file, null, 0, "CSV")]);
    }

    [GeneratedRegex(@"\AS[0-9]+_[XYZ]\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelName();
}
