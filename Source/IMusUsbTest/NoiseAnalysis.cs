using System.Globalization;
using System.Numerics;
using System.Text;
using MotorNoise;

namespace IMusUsbTest;

internal sealed record ChannelNoise(string Label, long Samples, long LongestSpan, double Mean, double Rms,
    int FftLength, double BinHz, long Windows, double[] Psd, string Status)
{
    public bool Available => Psd.Length > 0;
    public int Bin(double frequency) => Math.Clamp((int)Math.Round(frequency / BinHz), 1, Psd.Length - 1);
    public double Asd(int bin) => Math.Sqrt(Psd[bin]) * 1000;
}

internal static class NoiseAnalysis
{
    public static ChannelNoise[] Run(SavedCapture capture, bool writeReports = true)
    {
        double fs = 1 / capture.SamplePeriodSeconds;
        var results = capture.Channels.Where(channel => IsMagneticAxis(channel.Label))
            .Select(channel => AnalyzeChannel(capture.Folder, channel, fs)).ToArray();
        if (writeReports) WriteReports(capture.Folder, results);
        return results;
    }

    public static bool IsMagneticAxis(string label) => label.EndsWith("_X", StringComparison.OrdinalIgnoreCase) ||
        label.EndsWith("_Y", StringComparison.OrdinalIgnoreCase) || label.EndsWith("_Z", StringComparison.OrdinalIgnoreCase);

    static ChannelNoise AnalyzeChannel(string folder, SavedChannel channel, double fs)
    {
        if (channel.File == null) return NoSpectrum(0, 0, 0, 0,
            channel.Status == "CSV 파일 없음" ? channel.Status : "수신 데이터 없음");
        var path = Path.Combine(folder, channel.File);
        long count = 0, span = 0, longest = 0;
        double mean = 0, sumSquares = 0;
        uint? last = null;
        foreach (var sample in Read(path))
        {
            if (last == sample.Index) continue;
            span = last is uint index && unchecked(sample.Index - index) == 1 ? span + 1 : 1;
            last = sample.Index;
            longest = Math.Max(longest, span);
            count++;
            double delta = sample.Microtesla - mean;
            mean += delta / count;
            sumSquares += delta * (sample.Microtesla - mean);
        }
        double rms = count > 0 ? Math.Sqrt(Math.Max(0, sumSquares / count)) * 1000 : 0;
        if (longest < Spectrum.MinSamples)
            return NoSpectrum(count, longest, mean, rms, $"연속 샘플 {Spectrum.MinSamples:N0}개 필요");

        int preferred = (int)Math.Min(Spectrum.MaxSegment, Math.Max(Spectrum.MinSamples, longest / 2));
        int size = 1 << BitOperations.Log2((uint)preferred);
        var average = new Spectrum.WelchAverage(fs, size);
        var window = new double[size];
        int used = 0;
        last = null;
        foreach (var sample in Read(path))
        {
            if (last == sample.Index) continue;
            if (last is uint index && unchecked(sample.Index - index) != 1) used = 0;
            last = sample.Index;
            window[used++] = sample.Microtesla;
            if (used < size) continue;
            average.Add(window);
            Array.Copy(window, size / 2, window, 0, size / 2);
            used = size / 2;
        }

        string status = count == longest && (channel.Samples == null || count == channel.Samples) && channel.Status is "정지" or "CSV"
            ? "완료" : "연속 구간만 사용 · 수집 상태 확인";
        return new(channel.Label, count, longest, mean, rms, size, fs / size, average.Count, average.Psd(), status);

        ChannelNoise NoSpectrum(long total, long continuous, double avg, double acRms, string message) =>
            new(channel.Label, total, continuous, avg, acRms, 0, 0, 0, [], message);
    }

    static IEnumerable<Reading> Read(string path)
    {
        using var reader = new StreamReader(path);
        if (reader.ReadLine() != CaptureStore.SamplesHeader) throw new InvalidDataException($"샘플 헤더 오류 · {Path.GetFileName(path)}");
        int lineNumber = 1;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            int comma = line.IndexOf(',');
            int finalComma = line.LastIndexOf(',');
            if (comma < 1 || finalComma <= comma ||
                !uint.TryParse(line.AsSpan(0, comma), NumberStyles.None, CultureInfo.InvariantCulture, out uint index) ||
                !double.TryParse(line.AsSpan(finalComma + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
                throw new InvalidDataException($"샘플 형식 오류 · {Path.GetFileName(path)} · {lineNumber}행");
            yield return new Reading(index, value);
        }
    }

    static void WriteReports(string folder, ChannelNoise[] results)
    {
        WriteReport("noise-summary.csv", writer =>
        {
            writer.WriteLine("channel,samples,longest_contiguous_span,mean_uT,ac_rms_nT,fft_length,bin_Hz,welch_windows,actual_Hz_near_1,asd_nT_sqrtHz_near_1,actual_Hz_near_100,asd_nT_sqrtHz_near_100,status");
            foreach (var result in results)
            {
                string row = FormattableString.Invariant($"{result.Label},{result.Samples},{result.LongestSpan},{result.Mean:G17},{result.Rms:G17},{result.FftLength},{result.BinHz:G17},{result.Windows}");
                string values = result.Available ? FormattableString.Invariant($"{result.Bin(1) * result.BinHz:G17},{result.Asd(result.Bin(1)):G17},{result.Bin(100) * result.BinHz:G17},{result.Asd(result.Bin(100)):G17}") : ",,,";
                writer.WriteLine($"{row},{values},{result.Status}");
            }
        });
        WriteReport("noise-spectrum.csv", writer =>
        {
            writer.WriteLine("channel,frequency_Hz,psd_uT2_per_Hz,asd_nT_sqrtHz");
            foreach (var result in results)
            for (int bin = 0; bin < result.Psd.Length; bin++)
                writer.WriteLine(FormattableString.Invariant($"{result.Label},{bin * result.BinHz:G17},{result.Psd[bin]:G17},{result.Asd(bin):G17}"));
        });

        void WriteReport(string name, Action<StreamWriter> write)
        {
            string path = Path.Combine(folder, name);
            string temporary = path + ".tmp";
            using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(true))) write(writer);
            File.Move(temporary, path, overwrite: true);
        }
    }
}
