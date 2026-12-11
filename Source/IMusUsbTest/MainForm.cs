using System.Diagnostics;
using System.Globalization;
using FujiIndexTest;

namespace IMusUsbTest;

public partial class MainForm : Form
{
    BoardTrace[] traces = [];
    Waveform[] plots = [];
    readonly NoisePlot noisePlot = null!;
    ChannelNoise[] results = [];
    CancellationTokenSource? captureStop;
    Task? captureTask;
    SavedCapture? lastCapture;
    SavedCapture? selectedCapture;
    Stopwatch? captureClock;
    int captureDuration;
    bool maintaining;
    bool analyzing;
    bool closeWhenIdle;

    public MainForm()
    {
        InitializeComponent();
        boardGrid.Columns.Add("channel", "채널");
        boardGrid.Columns.Add("status", "상태");
        boardGrid.Columns.Add("missing", "누락");
        boardGrid.Columns[1].FillWeight = 153;
        boardGrid.Columns[2].FillWeight = 65;
        foreach (DataGridViewColumn column in boardGrid.Columns)
            column.SortMode = DataGridViewColumnSortMode.NotSortable;

        resultGrid.Columns.Add("channel", "채널");
        resultGrid.Columns.Add("mean", "평균 (µT)");
        resultGrid.Columns.Add("rms", "AC RMS (nT)");
        resultGrid.Columns.Add("asd1", "1 Hz 부근");
        resultGrid.Columns.Add("asd100", "100 Hz 부근");
        resultGrid.Columns.Add("fft", "FFT / 구간 수");
        resultGrid.Columns.Add("status", "분석 상태");
        resultGrid.Columns[6].FillWeight = 150;
        foreach (DataGridViewColumn column in resultGrid.Columns)
            column.SortMode = DataGridViewColumnSortMode.NotSortable;
        specificationText.Text = string.Join(Environment.NewLine, NoisePlot.Nominal.Select(point =>
            $"{point.Hz:g} Hz     {point.Asd:g} nT/√Hz"));
    }

    internal MainForm(List<Channel> channels, string? logDirectory = null) : this()
    {
        traces = channels.Select(channel => new BoardTrace(channel)).ToArray();
        // Custom plots are created at runtime so the designer only has to serialize standard controls.
        plots =
        [
            AddWaveform(s1xPreview, "S1_X"), AddWaveform(s1yPreview, "S1_Y"), AddWaveform(s1zPreview, "S1_Z"),
            AddWaveform(s2xPreview, "S2_X"), AddWaveform(s2yPreview, "S2_Y"), AddWaveform(s2zPreview, "S2_Z")
        ];
        noisePlot = new NoisePlot { Name = "noisePlot" };
        ReplacePreview(noiseCharts, noisePreview, noisePlot);
        foreach (var trace in traces)
        {
            scope.Items.Add($"{trace.Channel.Label} · {trace.Channel.Serial}");
            boardGrid.Rows.Add(trace.Channel.Label, "대기", 0);
        }
        foreach (var sensor in traces.Where(trace => NoiseAnalysis.IsMagneticAxis(trace.Channel.Label))
            .Select(trace => SensorOf(trace.Channel.Label)).Distinct(StringComparer.OrdinalIgnoreCase))
            analysisSensor.Items.Add(sensor);
        if (analysisSensor.Items.Count > 0) analysisSensor.SelectedIndex = 0;
        for (int mm = 0; mm <= 1000; mm += 50) distance.Items.Add(mm.ToString(CultureInfo.InvariantCulture));
        usbLog = new UsbLog(logDirectory ?? Path.Combine(CaptureStore.DefaultFolder, "Logs"));
        SetupUsbLog();

        scan.Click += async (_, _) => await InspectAsync();
        start.Click += (_, _) => StartCapture();
        stop.Click += (_, _) => RequestStop();
        analyze.Click += async (_, _) => await AnalyzeAsync();
        importCsv.Click += async (_, _) => await ImportCsvAsync();
        openFolder.Click += (_, _) => OpenResults(lastCapture);
        noiseOpenFolder.Click += (_, _) => OpenResults(selectedCapture ?? lastCapture);
        reset.Click += async (_, _) => await MaintainAsync(resetTransport: true);
        clear.Click += async (_, _) => await MaintainAsync(resetTransport: false);
        analysisSensor.SelectedIndexChanged += (_, _) => ShowSpectrum();
        boardGrid.SelectionChanged += (_, _) => ShowBoardDetail();
        resultGrid.CellClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.RowIndex < results.Length)
                analysisSensor.SelectedIndex = analysisSensor.FindStringExact(SensorOf(results[e.RowIndex].Label));
        };
        refresh.Tick += (_, _) =>
        {
            if (tabs.SelectedTab == logTab) UpdateUsbLog();
            if (captureStop != null || maintaining) RefreshDisplay();
            if (captureClock != null && captureStop is { IsCancellationRequested: false })
                status.Text = $"수집 중 · {Math.Min((int)captureClock.Elapsed.TotalSeconds, captureDuration)} / {captureDuration}초 · 정지 시 현재까지 저장";
        };
        refresh.Start();
        ShowSpectrum();
        ShowBoardDetail();
        UpdateButtons();
    }

    Waveform AddWaveform(Label preview, string channelLabel)
    {
        var plot = new Waveform { ChannelLabel = channelLabel };
        plot.Attach(traces.SingleOrDefault(trace => trace.Channel.Label.Equals(channelLabel, StringComparison.OrdinalIgnoreCase)));
        ReplacePreview(waves, preview, plot);
        return plot;
    }

    static void ReplacePreview(TableLayoutPanel layout, Label preview, Control plot)
    {
        var cell = layout.GetPositionFromControl(preview);
        plot.Dock = DockStyle.Fill;
        layout.Controls.Remove(preview);
        preview.Dispose();
        layout.Controls.Add(plot, cell.Column, cell.Row);
    }

    void StartCapture()
    {
        string subject = target.Text.Trim();
        string distanceText = distance.Text.Trim();
        if (subject.Length == 0)
        {
            status.Text = "평가 대상을 선택하거나 직접 입력하세요.";
            target.Focus();
            return;
        }
        if (!decimal.TryParse(distanceText, NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out decimal mm) || mm < 0 || mm > 1000)
        {
            status.Text = "센서 거리를 0~1,000 mm 범위로 입력하세요.";
            distance.Focus();
            return;
        }
        string name = testName.Text.Trim();
        if (name.Length == 0) name = "자기장영향평가";
        var conditions = new CaptureConditions(name, subject, mm, testState.Text, (int)seconds.Value);
        captureTask = CaptureAsync(conditions);
    }

    void RequestStop()
    {
        captureStop?.Cancel();
        usbLog.Add(null, "수집", "사용자 정지 요청");
        status.Text = "수집을 정지하고 파일을 저장하는 중…";
        UpdateButtons();
    }

    async Task CaptureAsync(CaptureConditions conditions)
    {
        foreach (var trace in traces) trace.Clear();
        lastCapture = null;
        selectedCapture = null;
        SetAnalysisResults([]);
        tabs.SelectedTab = liveTab;
        bool analyzeWhenSaved = autoAnalyze.Checked;
        using var source = new CancellationTokenSource();
        captureStop = source;
        captureDuration = conditions.DurationSeconds;
        usbLog.Add(null, "수집", $"시작 요청 · {conditions.Name} · {conditions.DurationSeconds}초");
        status.Text = "보드 연결 확인 및 이전 샘플 초기화 중…";
        UpdateButtons();
        var acquisitionStarted = new Progress<bool>(_ =>
        {
            if (captureStop == source && !source.IsCancellationRequested) captureClock = Stopwatch.StartNew();
        });
        try
        {
            lastCapture = await Task.Run(() => Record(conditions, acquisitionStarted, source.Token));
            var capture = lastCapture;
            ShowSavedConditions();
            string folder = Path.GetFileName(capture.Folder);
            usbLog.Add(null, "저장", $"수집 결과 · {folder}", capture.Folder);
            status.Text = capture.HasSamples ? $"저장 완료 · {folder}" : $"수신 샘플 없음 · {capture.CaptureError ?? "보드 연결을 확인하세요."}";
            if (capture.HasSamples && (capture.CaptureError != null || capture.FailedChannels > 0))
                status.Text += " · 보드별 상태 확인";
        }
        catch (Exception error)
        {
            status.Text = "저장 실패 · " + error.Message;
            usbLog.Add(null, "저장 오류", error.Message);
        }
        finally
        {
            captureStop = null;
            captureClock = null;
            RefreshDisplay();
            UpdateButtons();
        }
        if (closeWhenIdle && !maintaining) Close();
        else if (analyzeWhenSaved && !maintaining && !closeWhenIdle && lastCapture is { HasSamples: true })
            await AnalyzeAsync();
    }

    SavedCapture Record(CaptureConditions conditions, IProgress<bool> acquisitionStarted, CancellationToken cancellation)
    {
        using var store = new CaptureStore(CaptureStore.DefaultFolder, conditions);
        string? error = null;
        try { BoardService.Capture(traces, store, acquisitionStarted, cancellation, usbLog); }
        catch (Exception failure)
        {
            error = failure.Message;
            usbLog.Add(null, "수집 오류", error);
        }
        try { return store.Complete(traces, error); }
        catch (Exception failure) { throw new IOException($"{failure.Message} · {store.Folder}", failure); }
    }

    async Task ImportCsvAsync()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "채널 CSV 또는 capture.json 선택",
            Filter = "iMus 수집 기록 (*.csv;capture.json)|*.csv;capture.json|채널 CSV (*.csv)|*.csv|측정 정보 (capture.json)|capture.json",
            InitialDirectory = (selectedCapture ?? lastCapture)?.Folder ?? CaptureStore.DefaultFolder,
            RestoreDirectory = true
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) await AnalyzeAsync(dialog.FileName);
    }

    async Task AnalyzeAsync(string? path = null)
    {
        var current = selectedCapture ?? lastCapture;
        if (analyzing || maintaining || captureStop != null || (path == null && current is not { HasMagneticFiles: true })) return;
        bool writeReports = path == null && ReferenceEquals(current, lastCapture);
        analyzing = true;
        UpdateButtons();
        status.Text = path == null ? "저장된 데이터의 노이즈 밀도를 분석하는 중…" : "저장된 수집 기록을 불러와 분석하는 중…";
        try
        {
            var (capture, noise) = await Task.Run(() =>
            {
                var source = path == null ? current! : CaptureImport.Read(path);
                return (source, NoiseAnalysis.Run(source, writeReports));
            });
            selectedCapture = capture;
            SetAnalysisResults(noise);
            tabs.SelectedTab = noiseTab;
            int count = noise.Count(result => result.Available);
            string sourceName = capture.Conditions == null && capture.Channels.Length == 1 && capture.Channels[0].File is { } file
                ? file : Path.GetFileName(capture.Folder);
            status.Text = $"{(path == null ? "분석 완료" : "불러오기 완료")} · {noise.Length}개 축 중 {count}개 ASD 계산 · {sourceName}";
        }
        catch (Exception error) { status.Text = (path == null ? "분석 실패 · " : "불러오기 실패 · ") + error.Message; }
        finally
        {
            analyzing = false;
            UpdateButtons();
            if (closeWhenIdle) Close();
        }
    }

    void SetAnalysisResults(ChannelNoise[] noise)
    {
        results = noise;
        resultGrid.Rows.Clear();
        foreach (var result in noise)
        {
            int row = resultGrid.Rows.Add(result.Label,
                result.Samples > 0 ? $"{result.Mean:G6}" : "—",
                result.Samples > 0 ? $"{result.Rms:G6}" : "—",
                AsdCell(result, 1), AsdCell(result, 100),
                result.Available ? $"{result.FftLength:N0} / {result.Windows}" : "—", result.Status);
            if (result.Available)
            {
                resultGrid.Rows[row].Cells[3].ToolTipText = ActualBin(result, 1);
                resultGrid.Rows[row].Cells[4].ToolTipText = ActualBin(result, 100);
            }
        }
        foreach (string sensor in noise.Select(item => SensorOf(item.Label)).Distinct(StringComparer.OrdinalIgnoreCase))
            if (analysisSensor.FindStringExact(sensor) == -1) analysisSensor.Items.Add(sensor);
        var currentSensor = analysisSensor.SelectedItem as string;
        if (!noise.Any(item => item.Available && string.Equals(SensorOf(item.Label), currentSensor, StringComparison.OrdinalIgnoreCase)) &&
            (noise.FirstOrDefault(item => item.Available) ?? noise.FirstOrDefault()) is { } available)
            analysisSensor.SelectedIndex = analysisSensor.FindStringExact(SensorOf(available.Label));
        ShowSavedConditions();
        ShowSpectrum();
    }

    static string AsdCell(ChannelNoise value, double frequency)
    {
        if (!value.Available) return "—";
        return $"{value.Asd(value.Bin(frequency)):G5}";
    }

    static string ActualBin(ChannelNoise value, double frequency) =>
        $"실제 FFT 주파수 {value.Bin(frequency) * value.BinHz:0.###} Hz";

    static string SensorOf(string label) => label[..^2];

    void ShowSpectrum()
    {
        var sensor = analysisSensor.SelectedItem as string;
        var selected = results.Where(item => string.Equals(SensorOf(item.Label), sensor, StringComparison.OrdinalIgnoreCase)).ToArray();
        noisePlot.ShowSensor(sensor, selected);
        var measured = selected.Where(item => item.Available).ToArray();
        const string method = "Welch · Hann · 50% 중첩";
        if (measured.Length == 0)
            analysisDetail.Text = method;
        else if (measured.Select(item => (item.FftLength, item.BinHz, item.Windows)).Distinct().Count() == 1)
        {
            var setting = measured[0];
            analysisDetail.Text = $"{method}\nFFT {setting.FftLength:N0}점 · {setting.Windows}구간\n주파수 간격 {setting.BinHz:0.####} Hz";
        }
        else
            analysisDetail.Text = method + Environment.NewLine + string.Join(Environment.NewLine, measured.Select(item =>
                $"{item.Label[^1]}축  {item.FftLength:N0}점 · {item.Windows}구간 · {item.BinHz:0.####} Hz"));

        for (int i = 0; i < resultGrid.Rows.Count; i++)
        {
            var row = resultGrid.Rows[i];
            bool matches = string.Equals(SensorOf(results[i].Label), sensor, StringComparison.OrdinalIgnoreCase);
            row.DefaultCellStyle.BackColor = matches ? Color.FromArgb(233, 243, 254) : Color.White;
            row.Cells[0].Style.ForeColor = matches ? NoisePlot.AxisColor(results[i].Label[^1]) : Color.FromArgb(21, 44, 66);
        }
        resultGrid.ClearSelection();
    }

    void ShowSavedConditions()
    {
        var capture = selectedCapture ?? lastCapture;
        savedConditionsText.Text = capture switch
        {
            { Conditions: { } conditions } => $"{conditions.Name}\n대상  {conditions.Target}\n거리  {conditions.DistanceMm:0.###} mm\n상태 / 시간  {conditions.State} / {conditions.DurationSeconds}초",
            not null => $"측정 조건 정보 없음\n샘플 간격  {capture.SamplePeriodSeconds * 1000:0.###} ms",
            _ => "저장한 측정 조건이 표시됩니다."
        };
    }

    void OpenResults(SavedCapture? capture)
    {
        if (capture == null) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { capture.Folder } }); }
        catch (Exception error) { status.Text = "결과 폴더 열기 실패 · " + error.Message; }
    }

    async Task InspectAsync()
    {
        maintaining = true;
        UpdateButtons();
        try
        {
            usbLog.Add(null, "장치 확인", "장치 확인 요청");
            await Task.Run(() => BoardService.Inspect(traces, usbLog));
            status.Text = "장치 확인 완료 · 보드별 상태를 확인하세요.";
        }
        catch (Exception error)
        {
            status.Text = "장치 확인 실패 · " + error.Message;
            usbLog.Add(null, "장치 확인 오류", error.Message);
        }
        finally { FinishMaintenance(); }
    }

    async Task MaintainAsync(bool resetTransport)
    {
        BoardTrace[] targets = scope.SelectedIndex == 0 ? traces : [traces[scope.SelectedIndex - 1]];
        string operation = resetTransport ? "USB 통신 리셋" : "센서 버퍼 초기화";
        maintaining = true;
        UpdateButtons();
        try
        {
            status.Text = operation + " 중 · 수집 중이면 먼저 정지 및 저장합니다.";
            usbLog.Add(null, operation, $"요청 · {string.Join(", ", targets.Select(trace => trace.Channel.Label))}");
            captureStop?.Cancel();
            if (captureTask != null) await captureTask;
            if (closeWhenIdle) return;
            int count = await Task.Run(() => BoardService.Maintain(targets, resetTransport, usbLog));
            status.Text = $"{operation} · {targets.Length}대 중 {count}대 응답 확인";
            usbLog.Add(null, operation, $"{targets.Length}대 중 {count}대 응답 확인");
        }
        catch (Exception error)
        {
            status.Text = operation + " 실패 · " + error.Message;
            usbLog.Add(null, operation + " 오류", error.Message);
        }
        finally { FinishMaintenance(); }
    }

    void FinishMaintenance()
    {
        maintaining = false;
        RefreshDisplay();
        UpdateButtons();
        if (closeWhenIdle) Close();
    }

    void UpdateButtons()
    {
        bool idle = !maintaining && !analyzing && captureStop == null;
        conditionsBox.Enabled = scan.Enabled = start.Enabled = idle;
        stop.Enabled = !maintaining && captureStop is { IsCancellationRequested: false };
        importCsv.Enabled = idle;
        analyze.Enabled = idle && (selectedCapture ?? lastCapture) is { HasMagneticFiles: true };
        openFolder.Enabled = lastCapture != null;
        noiseOpenFolder.Enabled = (selectedCapture ?? lastCapture) != null;
        noiseOpenFolder.Text = selectedCapture != null && !ReferenceEquals(selectedCapture, lastCapture)
            ? "원본 폴더 열기" : "결과 폴더 열기";
        scope.Enabled = reset.Enabled = clear.Enabled = !maintaining && !analyzing;
        logScope.Enabled = usbTestStop == null;
        usbTestCount.Enabled = idle && logScope.SelectedIndex > 0;
        runUsbTest.Text = usbTestStop == null ? "통신 테스트" : "테스트 정지";
        runUsbTest.Enabled = usbTestStop is { IsCancellationRequested: false } || (idle && logScope.SelectedIndex > 0);
    }

    void RefreshDisplay()
    {
        foreach (var plot in plots) plot.Invalidate();
        for (int i = 0; i < traces.Length; i++)
        {
            var current = traces[i].Status();
            var cells = boardGrid.Rows[i].Cells;
            cells[1].Value = cells[1].ToolTipText = current.Text;
            cells[2].Value = current.Missing;
        }
        ShowBoardDetail();
    }

    void ShowBoardDetail()
    {
        if (boardGrid.CurrentRow is not { } row || row.Index >= traces.Length) return;
        var trace = traces[row.Index];
        var board = trace.Status();
        boardDetail.Text = $"{trace.Channel.Serial}\nIndex {board.Index?.ToString() ?? "—"} · 수신 {board.Samples:N0}개";
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (captureStop == null && !maintaining && !analyzing) return;
        e.Cancel = true;
        closeWhenIdle = true;
        captureStop?.Cancel();
        usbTestStop?.Cancel();
    }
}
