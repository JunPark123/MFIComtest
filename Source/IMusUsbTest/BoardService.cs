using System.Diagnostics;
using CyUSB;
using FujiIndexTest;

namespace IMusUsbTest;

internal static class BoardService
{
    public const int MaxTestRequests = 50;
    internal readonly record struct ChannelTestResult(int Attempted, int WithSamples, int Empty, int Invalid, bool TransferFailed);

    sealed record Board(BoardTrace Trace, CyBulkEndPoint Out, CyBulkEndPoint In)
    {
        public int ClearCount;
        public int ReadCount;
        public long LastClearLog;
        public long LastReadLog;
    }

    public static void Inspect(BoardTrace[] traces, UsbLog log)
    {
        using var usb = new USBDeviceList(CyConst.DEVICES_CYUSB);
        foreach (var board in Connect(usb, traces, log)) board.Trace.Mark("연결됨");
    }

    public static ChannelTestResult TestChannel(BoardTrace trace, int requests, CancellationToken stop, UsbLog log)
    {
        using var usb = new USBDeviceList(CyConst.DEVICES_CYUSB);
        var boards = Connect(usb, [trace], log);
        if (boards.Count == 0) throw new IOException($"{trace.Channel.Serial} · {trace.Status().Text}");
        trace.Mark("통신 테스트 중");
        var board = boards[0];
        var buffer = new byte[UsbTransport.ResponseSize];
        return RunChannelTest(requests, stop, () => Exchange(board, buffer, clear: false, log, channelTest: true)!);
    }

    internal static ChannelTestResult RunChannelTest(int requests, CancellationToken stop, Func<Packet> read)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(requests, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(requests, MaxTestRequests);
        int attempted = 0, withSamples = 0, empty = 0, invalid = 0;
        while (attempted < requests && !stop.IsCancellationRequested)
        {
            attempted++;
            try
            {
                if (read().Samples.Count > 0) withSamples++;
                else empty++;
            }
            catch (InvalidDataException) { invalid++; }
            catch (IOException)
            {
                // After a transfer failure a late response can no longer be matched to a new request.
                return new(attempted, withSamples, empty, invalid, TransferFailed: true);
            }
            if (attempted < requests && stop.WaitHandle.WaitOne(50)) break;
        }
        return new(attempted, withSamples, empty, invalid, TransferFailed: false);
    }

    public static void Capture(BoardTrace[] traces, CaptureStore store, IProgress<bool> acquisitionStarted,
        CancellationToken stop, UsbLog log)
    {
        using var usb = new USBDeviceList(CyConst.DEVICES_CYUSB);
        var boards = Connect(usb, traces, log);
        if (boards.Count == 0) throw new IOException("수집 가능한 iMus 보드가 없습니다.");
        var buffer = new byte[UsbTransport.ResponseSize];
        ClearBuffers(boards, buffer, stop, log);
        if (stop.IsCancellationRequested) return;
        if (boards.Count == 0) throw new IOException("버퍼 초기화에 성공한 보드가 없습니다.");
        foreach (var board in boards) board.Trace.Mark("수신 대기");
        log.Add(null, "수집", $"수신 시작 · {boards.Count}대 · {store.Conditions.DurationSeconds}초");
        using var timed = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timed.CancelAfter(TimeSpan.FromSeconds(store.Conditions.DurationSeconds));
        acquisitionStarted.Report(true);
        var token = timed.Token;
        try
        {
            while (!token.IsCancellationRequested && boards.Count > 0)
            {
                for (int i = boards.Count - 1; i >= 0 && !token.IsCancellationRequested; --i)
                {
                    var board = boards[i];
                    CapturedSample[] samples;
                    try { samples = board.Trace.Add(Exchange(board, buffer, clear: false, log)!); }
                    catch (Exception error)
                    {
                        board.Trace.Mark(error.Message);
                        log.Add(board.Trace.Channel.Label, "수집 오류", error.Message);
                        boards.RemoveAt(i);
                        continue;
                    }
                    store.Append(board.Trace.Channel.Label, samples);
                }
                if (boards.Count > 0) token.WaitHandle.WaitOne(1);
            }
        }
        finally
        {
            foreach (var board in boards) board.Trace.Mark("정지");
            log.Add(null, "수집", stop.IsCancellationRequested ? "수동 정지" : token.IsCancellationRequested ? "설정 시간 도달" : "수집 중단");
            foreach (var trace in traces)
            {
                var final = trace.Status();
                log.Add(trace.Channel.Label, "보드 상태", $"{final.Text} · 샘플 {final.Samples:N0}개 · 누락 {final.Missing:N0}개 · 마지막 Index {final.Index?.ToString() ?? "—"}");
            }
        }
        if (!token.IsCancellationRequested) throw new IOException("모든 연결 채널에서 수집이 중단되었습니다.");
    }

    public static int Maintain(BoardTrace[] traces, bool resetTransport, UsbLog log)
    {
        using var usb = new USBDeviceList(CyConst.DEVICES_CYUSB);
        var boards = Connect(usb, traces, log);
        var buffer = new byte[UsbTransport.ResponseSize];
        int succeeded = 0;
        foreach (var board in boards)
        {
            try
            {
                board.Trace.Mark(resetTransport ? "USB 리셋 중" : "버퍼 초기화 중");
                if (resetTransport)
                {
                    board.In.Abort();
                    board.Out.Abort();
                    bool outOk = board.Out.Reset();
                    bool inOk = board.In.Reset();
                    log.Add(board.Trace.Channel.Label, "USB 리셋", $"EP 0x02 OUT {outOk} · EP 0x86 IN {inOk}",
                        $"OUT {EndpointStatus(board.Out)}{Environment.NewLine}IN  {EndpointStatus(board.In)}");
                    if (!outOk || !inOk)
                        throw new IOException($"USB 리셋 실패 (OUT {outOk}, IN {inOk})");
                    Exchange(board, buffer, clear: false, log);
                    board.Trace.Mark("USB 리셋 · 응답 확인");
                }
                else
                {
                    var pending = new List<Board> { board };
                    ClearBuffers(pending, buffer, CancellationToken.None, log);
                    if (pending.Count == 0) continue;
                    var clock = Stopwatch.StartNew();
                    Packet packet;
                    do
                    {
                        packet = Exchange(board, buffer, clear: false, log)!;
                        if (packet.Samples.Count > 0) break;
                        Thread.Sleep(10);
                    } while (clock.ElapsedMilliseconds < 1500);
                    if (packet.Samples.Count == 0) throw new IOException("Clear 후 샘플 응답 없음");
                    board.Trace.Clear();
                    board.Trace.Add(packet);
                    board.Trace.Mark("버퍼 초기화 · 샘플 확인");
                }
                log.Add(board.Trace.Channel.Label, "보드 상태", board.Trace.Status().Text);
                succeeded++;
            }
            catch (Exception error)
            {
                board.Trace.Mark(error.Message);
                log.Add(board.Trace.Channel.Label, "복구 오류", error.Message);
            }
        }
        return succeeded;
    }

    static void ClearBuffers(List<Board> boards, byte[] buffer, CancellationToken stop, UsbLog log)
    {
        foreach (var board in boards)
        {
            board.Trace.Mark("버퍼 초기화 중");
            log.Add(board.Trace.Channel.Label, "보드 상태", "센서 버퍼 초기화 시작");
        }
        var clock = Stopwatch.StartNew();
        while (boards.Count > 0 && !stop.IsCancellationRequested && clock.ElapsedMilliseconds < 2000)
        {
            for (int i = boards.Count - 1; i >= 0 && !stop.IsCancellationRequested; i--)
            {
                try { Exchange(boards[i], buffer, clear: true, log); }
                catch (IOException error)
                {
                    boards[i].Trace.Mark("초기화 · " + error.Message);
                    boards.RemoveAt(i);
                }
            }
            stop.WaitHandle.WaitOne(5);
        }
        stop.WaitHandle.WaitOne(20);
    }

    static List<Board> Connect(USBDeviceList usb, BoardTrace[] traces, UsbLog log)
    {
        var devices = new List<CyUSBDevice>();
        foreach (USBDevice item in usb)
            if (item is CyUSBDevice device && device.VendorID == 0x04B4 && device.ProductID == 0x00F0)
                devices.Add(device);
        log.Add(null, "장치 확인", $"iMus USB 장치 {devices.Count}대 발견 · 대상 {traces.Length}대",
            string.Join(Environment.NewLine, devices.Select(device => $"USB S/N {device.SerialNumber}")));

        var boards = new List<Board>();
        foreach (var trace in traces)
        {
            var serial = trace.Channel.Serial;
            var matches = devices.Where(device =>
                (device.SerialNumber ?? "").Trim().Replace("iMus 03", "iMus03") == serial).ToArray();
            if (matches.Length != 1)
            {
                trace.Mark(matches.Length == 0 ? "연결 안 됨" : "시리얼 중복");
                log.Add(trace.Channel.Label, "연결 오류", $"{serial} · {trace.Status().Text}");
                continue;
            }
            var output = matches[0].EndPointOf(0x02) as CyBulkEndPoint;
            var input = matches[0].EndPointOf(0x86) as CyBulkEndPoint;
            if (output == null || input == null || input.MaxPktSize != UsbTransport.ResponseSize)
            {
                trace.Mark("USB 3.x / EP2·EP6 확인");
                log.Add(trace.Channel.Label, "연결 오류", $"{serial} · EP 0x02 OUT {output?.MaxPktSize} B · EP 0x86 IN {input?.MaxPktSize} B",
                    $"EP 0x02와 EP 0x86은 Bulk 타입이어야 하며 IN MaxPacketSize는 {UsbTransport.ResponseSize} B여야 합니다.");
                continue;
            }
            output.TimeOut = input.TimeOut = 500;
            boards.Add(new(trace, output, input));
            log.Add(trace.Channel.Label, "연결", $"{serial} · EP 0x02 OUT / EP 0x86 IN · IN MaxPacketSize {input.MaxPktSize} B");
        }
        return boards;
    }

    static Packet? Exchange(Board board, byte[] buffer, bool clear, UsbLog log, bool channelTest = false)
    {
        byte[] command = UsbTransport.Command(clear);
        ref int count = ref (clear ? ref board.ClearCount : ref board.ReadCount);
        ref long lastLog = ref (clear ? ref board.LastClearLog : ref board.LastReadLog);
        int number = ++count;
        long start = Stopwatch.GetTimestamp();
        bool detailed = channelTest || (log.Detailed && number <= 100);
        int sent = command.Length;
        int received = 0;
        bool outReported = false, inReported = false, outOk = false, inOk = false;
        Packet? packet = null;
        try
        {
            outOk = board.Out.XferData(ref command, ref sent);
            outReported = true;
            if (!outOk || sent != UsbTransport.CommandSize)
                throw new IOException($"OUT 오류 · {sent} B · USBD 0x{board.Out.UsbdStatus:X8}");

            Array.Clear(buffer);
            received = buffer.Length;
            inOk = board.In.XferData(ref buffer, ref received);
            inReported = true;
            if (!inOk || received != UsbTransport.ResponseSize)
                throw new IOException($"IN 오류 · {received} B · USBD 0x{board.In.UsbdStatus:X8}");

            if (!clear) packet = Protocol.Decode(buffer, received);
        }
        catch (Exception error)
        {
            RecordExchange(error.Message, fullResponse: true);
            throw;
        }
        if (detailed || number == 1 || Stopwatch.GetElapsedTime(lastLog, start).TotalSeconds >= 1)
        {
            lastLog = start;
            RecordExchange(null, fullResponse: detailed);
        }
        return packet;

        void RecordExchange(string? error, bool fullResponse)
        {
            string action = clear ? "Clear" : "Read";
            string duration = $"{Stopwatch.GetElapsedTime(start).TotalMilliseconds:0.##} ms";
            string tx = $"TX EP 0x02 · 요청 {UsbTransport.CommandSize} B / {(outReported ? $"{sent} B · OK={outOk}" : "길이 미확인")} · {EndpointStatus(board.Out)}";
            string rx = inReported ? $"RX EP 0x86 · {received}/{UsbTransport.ResponseSize} B · OK={inOk} · {EndpointStatus(board.In)}" : "RX EP 0x86 · 수신 결과 없음";
            int capturedBytes = inReported && (inOk || received < UsbTransport.ResponseSize) ? Math.Clamp(received, 0, buffer.Length) : 0;
            int shownBytes = fullResponse ? capturedBytes : Math.Min(capturedBytes, 64);
            string txHex = BitConverter.ToString(command).Replace('-', ' ');
            string rxHex = shownBytes > 0 ? $"{Environment.NewLine}RX HEX ({shownBytes}/{capturedBytes} B)  {BitConverter.ToString(buffer, 0, shownBytes).Replace('-', ' ')}" : "";
            string parsed = packet == null ? "" : $" · Page 0x{packet.Page:X8} {packet.Endian} · 유효 {packet.Samples.Count} · 빈 슬롯 {packet.Empty} · 초기 슬롯 {packet.Initial}";
            if (packet is { Samples.Count: > 0 }) parsed += $" · Index {packet.Samples[0].Index}~{packet.Samples[^1].Index}";
            string kind = error == null ? "TX/RX" : "통신 오류";
            if (channelTest) kind = error == null ? "테스트 TX/RX" : "테스트 오류";
            log.Add(board.Trace.Channel.Label, kind,
                $"{action} #{number} · {duration}" + (error == null ? $" · {sent}/{received} B{parsed}" : $" · {error}"),
                $"{board.Trace.Channel.Serial}{Environment.NewLine}{tx}{Environment.NewLine}TX HEX  {txHex}{Environment.NewLine}{rx}{rxHex}");
        }
    }

    static string EndpointStatus(CyBulkEndPoint endpoint) =>
        $"LastError 0x{endpoint.LastError:X8} · NT 0x{endpoint.NtStatus:X8} · USBD 0x{endpoint.UsbdStatus:X8}";
}
