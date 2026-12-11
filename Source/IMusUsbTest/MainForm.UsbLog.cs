using System.Diagnostics;

namespace IMusUsbTest;

public partial class MainForm
{
    readonly UsbLog usbLog = null!;
    UsbLogEntry? lastVisibleLog;
    bool refreshingLogEntries;
    CancellationTokenSource? usbTestStop;

    void SetupUsbLog()
    {
        logScope.Items.Add("전체 보드");
        foreach (var trace in traces) logScope.Items.Add(trace.Channel.Label);
        logScope.SelectedIndex = 0;
        logScope.SelectedIndexChanged += (_, _) =>
        {
            UpdateUsbLog(filterChanged: true);
            UpdateButtons();
        };
        runUsbTest.Click += async (_, _) => await TestSelectedChannelAsync();
        logEntries.SelectedIndexChanged += (_, _) =>
        {
            if (!refreshingLogEntries) ShowLogDetail();
        };
        packetDetail.CheckedChanged += (_, _) =>
        {
            usbLog.Detailed = packetDetail.Checked;
            usbLog.Add(null, "로그 설정", usbLog.Detailed ? "상세 패킷 기록 켜짐" : "상세 패킷 기록 꺼짐");
        };
        openLogFolder.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { Path.GetDirectoryName(usbLog.FilePath)! } }); }
            catch (Exception error) { status.Text = "로그 폴더 열기 실패 · " + error.Message; }
        };
        Disposed += (_, _) => usbLog.Dispose();
        usbLog.Add(null, "프로그램", $"iMus 테스트 시작 · 설정 채널 {traces.Length}개");
    }

    async Task TestSelectedChannelAsync()
    {
        if (usbTestStop != null)
        {
            usbTestStop.Cancel();
            status.Text = "진행 중인 USB 요청이 끝나면 테스트를 정지합니다.";
            UpdateButtons();
            return;
        }
        if (maintaining || analyzing || captureStop != null || logScope.SelectedIndex <= 0) return;

        var trace = traces[logScope.SelectedIndex - 1];
        string channel = trace.Channel.Label;
        int requests = (int)usbTestCount.Value;
        using var source = new CancellationTokenSource();
        usbTestStop = source;
        maintaining = true;
        UpdateButtons();
        status.Text = $"{channel} 통신 테스트 중 · Read {requests}회";
        usbLog.Add(channel, "통신 테스트", $"Read {requests}회 요청 · {trace.Channel.Serial}");
        UpdateUsbLog(filterChanged: true);
        try
        {
            var result = await Task.Run(() => BoardService.TestChannel(trace, requests, source.Token, usbLog));
            string outcome = result.TransferFailed ? "전송 오류로 중단" : source.IsCancellationRequested ? "사용자 정지" :
                result.Invalid > 0 ? "패킷 형식 오류 확인" : result.WithSamples > 0 ? "정상 응답" : "응답 정상 · 샘플 없음";
            string summary = $"{outcome} · 시도 {result.Attempted}/{requests}회 · 데이터 {result.WithSamples} · 빈 응답 {result.Empty} · 형식 오류 {result.Invalid}";
            trace.Mark(outcome);
            status.Text = $"{channel} · {summary}";
            usbLog.Add(channel, "테스트 결과", summary);
            UpdateUsbLog();
            if (result.Attempted > 0)
            {
                var packetLog = logEntries.Items.OfType<UsbLogEntry>().LastOrDefault(entry => entry.Kind is "테스트 TX/RX" or "테스트 오류");
                if (packetLog != null) logEntries.SelectedItem = packetLog;
            }
        }
        catch (Exception error)
        {
            status.Text = $"{channel} 통신 테스트 실패 · {error.Message}";
            usbLog.Add(channel, "테스트 실패", error.Message);
            UpdateUsbLog();
        }
        finally
        {
            usbTestStop = null;
            FinishMaintenance();
        }
    }

    void UpdateUsbLog(bool filterChanged = false)
    {
        logFileStatus.Text = usbLog.FileError is { } error ? $"파일 기록 오류 · {error}" :
            $"{usbLog.FilePath}" + (usbLog.Skipped > 0 ? $" · 파일 기록 누락 {usbLog.Skipped}건" : "");
        var entries = usbLog.Snapshot();
        if (logScope.SelectedIndex > 0)
            entries = entries.Where(entry => entry.Channel == (string?)logScope.SelectedItem).ToArray();
        var latest = entries.LastOrDefault();
        if (!filterChanged && ReferenceEquals(latest, lastVisibleLog)) return;
        lastVisibleLog = latest;

        var selected = logEntries.SelectedItem;
        bool follow = filterChanged || logEntries.SelectedIndex < 0 || logEntries.SelectedIndex == logEntries.Items.Count - 1;
        refreshingLogEntries = true;
        logEntries.BeginUpdate();
        try
        {
            logEntries.Items.Clear();
            logEntries.Items.AddRange(entries);
            if (follow) logEntries.SelectedIndex = logEntries.Items.Count - 1;
            else if (selected != null) logEntries.SelectedItem = selected;
        }
        finally
        {
            logEntries.EndUpdate();
            refreshingLogEntries = false;
        }
        ShowLogDetail();
    }

    void ShowLogDetail()
    {
        string text = logEntries.SelectedItem is UsbLogEntry entry ? $"{entry.Summary}{Environment.NewLine}{entry.Details}" : "로그를 선택하면 상세 정보와 패킷 HEX를 볼 수 있습니다.";
        if (logDetail.Text != text) logDetail.Text = text;
    }
}
