using FujiIndexTest;

namespace IMusUsbTest;

internal readonly record struct Reading(uint Index, double Microtesla);
internal readonly record struct CapturedSample(uint Index, int Adc1, int Adc2, double Microtesla);
internal readonly record struct BoardStatus(string Text, uint? Index, long Samples, long Missing);

internal sealed class BoardTrace(Channel channel)
{
    const int Limit = 5000;
    readonly Queue<Reading> history = new(Limit);
    readonly object gate = new();
    BoardStatus status = new("대기", null, 0, 0);

    public Channel Channel { get; } = channel;

    public void Mark(string text)
    {
        lock (gate) status = status with { Text = text };
    }

    public void Clear()
    {
        lock (gate)
        {
            history.Clear();
            status = new("대기", null, 0, 0);
        }
    }

    public CapturedSample[] Add(Packet packet)
    {
        if (packet.Samples.Count == 0) return [];
        var batch = new CapturedSample[packet.Samples.Count];
        for (int i = 0; i < batch.Length; i++)
        {
            var sample = packet.Samples[i];
            double value = Channel.Mag(sample.Adc1, sample.Adc2);
            if (!double.IsFinite(value)) throw new InvalidDataException("자기장 환산값 오류");
            batch[i] = new(sample.Index, unchecked((int)sample.Adc1), unchecked((int)sample.Adc2), value);
        }
        lock (gate)
        {
            foreach (var sample in batch)
            {
                long missing = status.Missing;
                if (status.Index is uint previous)
                {
                    uint delta = unchecked(sample.Index - previous);
                    if (delta == 0) continue;
                    if (delta >= 0x80000000) history.Clear();
                    else missing += delta - 1;
                }
                if (history.Count == Limit) history.Dequeue();
                history.Enqueue(new(sample.Index, sample.Microtesla));
                status = new("수집 중", sample.Index, status.Samples + 1, missing);
            }
        }
        return batch;
    }

    public BoardStatus Status()
    {
        lock (gate) return status;
    }

    public Reading[] Readings()
    {
        lock (gate) return history.ToArray();
    }
}
