using System.Drawing.Drawing2D;
using System.Globalization;

namespace IMusUsbTest;

public sealed class NoisePlot : Control
{
    // iMus System Specification and Deliverables (2026-07-30), nominal ASD values.
    internal static IReadOnlyList<(double Hz, double Asd)> Nominal { get; } = [(1, 14.5), (100, 7.4)];
    static readonly Color NominalColor = Color.FromArgb(167, 66, 15);
    static readonly Color GridColor = Color.FromArgb(221, 229, 237);
    const string Axes = "XYZ";
    string? sensor;
    SpectrumTrace[] traces = [];

    public NoisePlot()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Color.White;
        AccessibleName = "XYZ 자기장 노이즈 밀도 그래프";
    }

    internal static Color AxisColor(char axis) => char.ToUpperInvariant(axis) switch
    {
        'X' => Color.FromArgb(24, 102, 209),
        'Y' => Color.FromArgb(4, 132, 100),
        _ => Color.FromArgb(141, 62, 172)
    };

    internal void ShowSensor(string? name, IReadOnlyList<ChannelNoise> channels)
    {
        sensor = name;
        traces = channels.Where(item => item.Available)
            .Select(item => new SpectrumTrace(char.ToUpperInvariant(item.Label[^1]), item.BinHz,
                item.Psd.Select((_, bin) => item.Asd(bin)).ToArray()))
            .Where(trace => trace.Asd.Skip(1).Any(value => value > 0 && double.IsFinite(value)))
            .ToArray();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var drawing = e.Graphics;
        string title = sensor == null ? "XYZ 노이즈 밀도" : $"{sensor} XYZ 노이즈 밀도";
        using var titleFont = new Font(Font, FontStyle.Bold);
        TextRenderer.DrawText(drawing, title, titleFont, new Point(12, 10), ForeColor);
        DrawLegend(drawing);

        int left = 72;
        var plot = new Rectangle(left, 57, Width - left - 23, Height - 136);
        if (plot.Width < 100 || plot.Height < 54) return;
        using var grid = new Pen(GridColor);
        TextRenderer.DrawText(drawing, "ASD (nT/√Hz, 로그)", Font, new Point(12, 36), ForeColor);
        TextRenderer.DrawText(drawing, "주파수 (Hz, 로그)", Font,
            new Rectangle(plot.Left, plot.Bottom + 24, plot.Width, 18), ForeColor, TextFormatFlags.HorizontalCenter);

        double minFrequency = traces.Length == 0 ? .1 : Math.Min(1, traces.Min(trace => trace.BinHz));
        double maxFrequency = traces.Length == 0 ? 500 : Math.Max(100, traces.Max(trace => (trace.Asd.Length - 1) * trace.BinHz));
        var measured = traces.SelectMany(trace => trace.Asd.Skip(1)).Where(value => value > 0 && double.IsFinite(value));
        var domain = measured.Concat(Nominal.Select(value => value.Asd)).ToArray();
        double minX = Math.Log10(minFrequency);
        double maxX = Math.Log10(maxFrequency);
        double minY = Math.Log10(domain.Min()) - .08;
        double maxY = Math.Log10(domain.Max()) + .08;
        if (maxY - minY < 1)
        {
            double midpoint = (minY + maxY) / 2;
            minY = midpoint - .5;
            maxY = midpoint + .5;
        }

        float X(double hz) => plot.Left + (float)((Math.Log10(hz) - minX) / (maxX - minX) * plot.Width);
        float Y(double asd) => plot.Bottom - (float)((Math.Log10(asd) - minY) / (maxY - minY) * plot.Height);

        drawing.DrawRectangle(grid, plot);
        double decades = maxY - minY;
        int stride = Math.Max(1, (int)Math.Ceiling(decades / (plot.Height / 25.0)));
        int[] ratios = decades <= 2.5 && plot.Height >= 160 ? [1, 2, 5] : [1];
        for (int exponent = (int)Math.Floor(minY); exponent <= Math.Ceiling(maxY); exponent += stride)
        foreach (int ratio in ratios)
        {
            double value = ratio * Math.Pow(10, exponent);
            if (Math.Log10(value) < minY || Math.Log10(value) > maxY) continue;
            int y = (int)Y(value);
            drawing.DrawLine(grid, plot.Left, y, plot.Right, y);
            TextRenderer.DrawText(drawing, value.ToString("G3", CultureInfo.InvariantCulture), Font,
                new Rectangle(3, y - 8, plot.Left - 9, 18), ForeColor, TextFormatFlags.Right);
        }

        using var reference = new Pen(Color.FromArgb(209, 153, 115)) { DashStyle = DashStyle.Dash };
        foreach (double hz in new[] { .1, 1, 10, 100, 400 })
        {
            if (hz < minFrequency || hz > maxFrequency) continue;
            int x = (int)X(hz);
            drawing.DrawLine(hz is 1 or 100 ? reference : grid, x, plot.Top, x, plot.Bottom);
            TextRenderer.DrawText(drawing, hz.ToString(CultureInfo.InvariantCulture), Font,
                new Rectangle(x - 22, plot.Bottom + 5, 44, 18), ForeColor, TextFormatFlags.HorizontalCenter);
        }

        var saved = drawing.Save();
        drawing.SetClip(plot);
        drawing.SmoothingMode = SmoothingMode.AntiAlias;
        foreach (var trace in traces)
        {
            using var line = new Pen(AxisColor(trace.Axis), 1.45f);
            PointF? previous = null;
            for (int bin = 1; bin < trace.Asd.Length; bin++)
            {
                double value = trace.Asd[bin];
                if (!(value > 0 && double.IsFinite(value)))
                {
                    previous = null;
                    continue;
                }
                var point = new PointF(X(bin * trace.BinHz), Y(value));
                if (previous is PointF preceding) drawing.DrawLine(line, preceding, point);
                previous = point;
            }
        }
        drawing.Restore(saved);

        foreach (var nominal in Nominal)
        {
            int x = (int)X(nominal.Hz), y = (int)Y(nominal.Asd);
            DrawDiamond(drawing, x, y);
            string label = $"{nominal.Hz:g} Hz · {nominal.Asd:g}";
            int width = TextRenderer.MeasureText(drawing, label, Font).Width;
            int labelX = Math.Clamp(x + 9, plot.Left, Math.Max(plot.Left, plot.Right - width));
            int labelY = Math.Clamp(y - 26, plot.Top, plot.Bottom - 21);
            var tag = new Rectangle(labelX, labelY, width, 20);
            using var tagFill = new SolidBrush(Color.FromArgb(255, 245, 235));
            drawing.FillRectangle(tagFill, tag);
            TextRenderer.DrawText(drawing, label, Font, tag, NominalColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }

        string missing = string.Join(" · ", Axes.Where(axis => !traces.Any(trace => trace.Axis == axis)));
        string hint = traces.Length == 0 ? "수집을 저장하고 분석하면 XYZ 곡선이 표시됩니다."
            : missing.Length == 0 ? "" : $"양수 ASD 표시 데이터 없음 · {missing}";
        TextRenderer.DrawText(drawing, hint, Font, new Point(12, Height - 23), Color.DimGray);
    }

    void DrawLegend(Graphics drawing)
    {
        int x = Width - 240;
        if (x < 160) return;
        foreach (char axis in Axes)
        {
            using var key = new Pen(AxisColor(axis), 2.5f);
            drawing.DrawLine(key, x, 20, x + 17, 20);
            TextRenderer.DrawText(drawing, axis.ToString(), Font, new Point(x + 20, 11), ForeColor);
            x += 41;
        }
        DrawDiamond(drawing, x + 6, 20);
        TextRenderer.DrawText(drawing, "공칭 사양치", Font, new Point(x + 14, 11), ForeColor);
    }

    static void DrawDiamond(Graphics drawing, int x, int y)
    {
        Point[] marker = [new(x, y - 6), new(x + 6, y), new(x, y + 6), new(x - 6, y)];
        using var fill = new SolidBrush(NominalColor);
        drawing.FillPolygon(fill, marker);
        drawing.DrawPolygon(Pens.White, marker);
    }

    sealed record SpectrumTrace(char Axis, double BinHz, double[] Asd);
}
