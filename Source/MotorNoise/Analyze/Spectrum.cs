using System.Numerics;

namespace MotorNoise;

static class Spectrum
{
    public const int MaxSegment = 16384;
    public const int MinSamples = 1024;

    public static double[] Welch(double[] signal, double fs, int n)
    {
        if (signal.Length < n) throw new ArgumentException("FFT 길이를 확인하세요.");
        var average = new WelchAverage(fs, n);
        for (int offset = 0; offset + n <= signal.Length; offset += n / 2)
            average.Add(signal.AsSpan(offset, n));
        return average.Psd();
    }

    internal sealed class WelchAverage
    {
        readonly double[] weights;
        readonly double scale;
        readonly Complex[] fft;
        readonly double[] powers;

        public WelchAverage(double fs, int length)
        {
            if (length < 2 || !BitOperations.IsPow2((uint)length)) throw new ArgumentException("FFT 길이를 확인하세요.");
            weights = Enumerable.Range(0, length).Select(i => .5 - .5 * Math.Cos(2 * Math.PI * i / length)).ToArray();
            scale = 1 / (fs * weights.Sum(weight => weight * weight));
            fft = new Complex[length];
            powers = new double[length / 2 + 1];
        }

        public long Count { get; private set; }

        public void Add(ReadOnlySpan<double> window)
        {
            if (window.Length != fft.Length) throw new ArgumentException("FFT 길이를 확인하세요.");
            double sum = 0;
            foreach (double value in window) sum += value;
            double mean = sum / window.Length;
            for (int i = 0; i < window.Length; i++) fft[i] = (window[i] - mean) * weights[i];
            Transform(fft);
            for (int k = 0; k < powers.Length; k++)
                powers[k] += (fft[k].Real * fft[k].Real + fft[k].Imaginary * fft[k].Imaginary) * scale *
                             (k == 0 || k == powers.Length - 1 ? 1 : 2);
            Count++;
        }

        public double[] Psd()
        {
            if (Count == 0) throw new InvalidOperationException("분석 가능한 구간이 없습니다.");
            return powers.Select(value => value / Count).ToArray();
        }
    }

    static void Transform(Complex[] x)
    {
        int n = x.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (x[i], x[j]) = (x[j], x[i]);
        }
        for (int size = 2; size <= n; size <<= 1)
        {
            int half = size / 2;
            Complex step = Complex.FromPolarCoordinates(1, -2 * Math.PI / size);
            for (int i = 0; i < n; i += size)
            {
                Complex w = Complex.One;
                for (int k = 0; k < half; k++)
                {
                    Complex a = x[i + k], b = w * x[i + k + half];
                    x[i + k] = a + b;
                    x[i + k + half] = a - b;
                    w *= step;
                }
            }
        }
    }
}
