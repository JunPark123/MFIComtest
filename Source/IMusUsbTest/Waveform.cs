using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace IMusUsbTest;

public sealed class Waveform : Control
{
    const double SpanSeconds = 5;
    BoardTrace? trace;

    public Waveform()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Color.White;
        Margin = new Padding(5);
    }

    [DefaultValue("")]
    public string ChannelLabel { get; set; } = "";

    internal void Attach(BoardTrace? channel)
    {
        trace = channel;
        AccessibleName = ChannelLabel + " 파형";
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        const TextFormatFlags left = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
        Color lineColor = NoisePlot.AxisColor(ChannelLabel.LastOrDefault());
        TextRenderer.DrawText(g, ChannelLabel + "  (µT)", Font, new Point(10, 8), lineColor, left);
        var area = new Rectangle(66, 33, Width - 80, Height - 61);
        if (area.Width < 30 || area.Height < 25) return;
        using var grid = new Pen(Color.FromArgb(222, 230, 237));
        g.DrawRectangle(grid, area);
        g.DrawLine(grid, area.Left, area.Top + area.Height / 2, area.Right, area.Top + area.Height / 2);
        TextRenderer.DrawText(g, "−5초", Font, new Point(area.Left, area.Bottom + 5), Color.DimGray, left);
        TextRenderer.DrawText(g, "현재", Font, new Point(area.Right - 26, area.Bottom + 5), Color.DimGray, left);

        var data = trace?.Readings() ?? [];
        if (data.Length == 0)
        {
            TextRenderer.DrawText(g, "수신 데이터 없음", Font, area, Color.DimGray,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        var latest = data[^1];
        data = data.Where(reading => unchecked(latest.Index - reading.Index) * CaptureStore.SamplePeriod <= SpanSeconds).ToArray();
        double min = data.Min(reading => reading.Microtesla);
        double max = data.Max(reading => reading.Microtesla);
        double padding = Math.Max((max - min) * 0.1, 0.0001);
        min -= padding;
        max += padding;
        TextRenderer.DrawText(g, $"{latest.Microtesla:G6} µT", Font,
            new Rectangle(110, 6, Width - 122, 22), ForeColor, left | TextFormatFlags.Right);
        TextRenderer.DrawText(g, $"{max:G5}", Font, new Point(7, area.Top - 5), ForeColor, left);
        TextRenderer.DrawText(g, $"{min:G5}", Font, new Point(7, area.Bottom - 10), ForeColor, left);

        PointF Map(Reading reading) => new(
            area.Right - (float)(unchecked(latest.Index - reading.Index) * CaptureStore.SamplePeriod / SpanSeconds * area.Width),
            area.Bottom - (float)((reading.Microtesla - min) / (max - min) * area.Height));

        var state = g.Save();
        g.SetClip(area);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var signal = new Pen(lineColor, 1.35f);
        using var dot = new SolidBrush(lineColor);
        var previous = Map(data[0]);
        for (int i = 1; i < data.Length; i++)
        {
            var current = Map(data[i]);
            if (unchecked(data[i].Index - data[i - 1].Index) == 1) g.DrawLine(signal, previous, current);
            previous = current;
        }
        g.FillEllipse(dot, previous.X - 2, previous.Y - 2, 4, 4);
        g.Restore(state);
    }
}
