using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Amber.SyntheticDesk;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("The synthetic workbench requires Windows.");
            var options = Options.Parse(args);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using var form = new SyntheticDesk(options);
            Application.Run(form);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Synthetic workbench failed: {ex.GetType().Name}: {ex.Message}");
            return 2;
        }
    }
}

internal sealed record Options(string Session, string Output, bool Auto, int Duration)
{
    public static Options Parse(string[] args)
    {
        string? session = null, output = null;
        bool auto = false;
        int duration = 120;
        for (int i = 0; i < args.Length; i++)
        {
            string value() => ++i < args.Length ? args[i] : throw new ArgumentException("Missing option value.");
            switch (args[i])
            {
                case "--session": session = value(); break;
                case "--output": output = value(); break;
                case "--auto": auto = true; break;
                case "--duration": duration = int.Parse(value(), CultureInfo.InvariantCulture); break;
                default: throw new ArgumentException("Unknown option: " + args[i]);
            }
        }
        if (session is null || !Regex.IsMatch(session, "^[a-fA-F0-9]{32}$"))
            throw new ArgumentException("--session must contain exactly 32 hexadecimal characters.");
        if (output is null || !Path.IsPathFullyQualified(output))
            throw new ArgumentException("--output must be an absolute path.");
        if (duration is < 1 or > 600)
            throw new ArgumentException("--duration must be 1 through 600 seconds.");
        return new Options(session, Path.GetFullPath(output), auto, duration);
    }
}

internal sealed class JsonlLog : IDisposable
{
    private readonly StreamWriter writer;
    private readonly string session;
    private readonly string source;
    private long sequence;
    private bool disposed;
    public JsonlLog(string path, string session, string source)
    {
        this.session = session;
        this.source = source;
        writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
                                  new UTF8Encoding(false)) { AutoFlush = true };
    }
    public void Write(string kind, object data)
    {
        if (disposed) return;
        long ticks = Stopwatch.GetTimestamp();
        writer.WriteLine(JsonSerializer.Serialize(new
        {
            schema_version = 1, session, source, seq = ++sequence, kind,
            wall_utc = DateTimeOffset.UtcNow.ToString("O"), mono_ticks = ticks,
            mono_frequency = Stopwatch.Frequency,
            mono_ns = (long)(ticks * (1_000_000_000.0 / Stopwatch.Frequency)), data
        }));
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        writer.Dispose();
    }
}

internal sealed class SyntheticDesk : Form, IMessageFilter
{
    private readonly Options options;
    private readonly JsonlLog truth;
    private readonly JsonlLog input;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 20 };
    private readonly Stopwatch wallClock = new();
    private readonly Stopwatch activeClock = new();
    private DateTimeOffset startedUtc;
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill, Name = "v01" };
    private readonly Label runStatus = new() { AutoSize = true, Text = "等待开始" };
    private readonly Label flash = new() { Name = "notice_text", Dock = DockStyle.Bottom, Height = 58, Padding = new Padding(12),
        Text = "纯合成工作台：不会读取剪贴板、文件或网络。", BackColor = Color.FromArgb(250, 241, 217) };
    private readonly Button pause = new() { Text = "暂停", AutoSize = true, Name = "control_pause" };
    private readonly Button resume = new() { Text = "恢复", AutoSize = true, Enabled = false, Name = "control_resume" };
    private readonly Button stop = new() { Text = "停止", AutoSize = true, Name = "control_stop" };
    private readonly ComboBox orderId = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240, Name = "f01" };
    private readonly TextBox amount = ReadonlyBox("f02");
    private readonly TextBox copiedAmount = ReadonlyBox("f03");
    private readonly Label orderStatus = new() { AutoSize = true, Text = "未保存" };
    private readonly DataGridView stock = new() { ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AllowUserToOrderColumns = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        ClipboardCopyMode = DataGridViewClipboardCopyMode.Disable,
        RowHeadersVisible = false, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        Height = 170, Width = 870, Name = "f04" };
    private readonly TextBox stockPreview = ReadonlyBox("f05", true);
    private readonly ComboBox draftId = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240, Name = "f06" };
    private readonly TextBox draftPreview = ReadonlyBox("f07", true);
    private readonly Label draftStatus = new() { AutoSize = true, Text = "尚未生成回复" };
    private readonly Dictionary<string, Button> actionButtons = new();
    private string status = "ready";
    private bool paused, readyWritten, closing, scriptStarted;
    private long controlEpoch;
    private string origin = "manual_fixture_control";
    private string? token;
    private long tokenExpiryActiveMs;
    private int tokenCounter, scenarioIndex, cycle;
    private long cycleStartedMs;
    private bool stockHasSummary;
    private readonly Random random = new(47291);
    private List<(int AtMs, string Operation, Action Action)> scenario = new();

    public SyntheticDesk(Options options)
    {
        this.options = options;
        Directory.CreateDirectory(options.Output);
        // CreateNew prevents accidental reuse/overwrite of an older test session.
        truth = new JsonlLog(Path.Combine(options.Output, "truth.jsonl"), options.Session, "synthetic_fixture_truth");
        input = new JsonlLog(Path.Combine(options.Output, "fixture-input.jsonl"), options.Session,
                             "instrumented_fixture_not_global_hook");
        Text = $"Amber Synthetic Desk [{options.Session}]";
        Name = "AmberSyntheticDesk";
        Width = 1120;
        Height = 760;
        MinimumSize = new Size(850, 600);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 10);
        BackColor = Color.White;
        AccessibleName = Text;
        BuildUi();
        scenario = CreateScenario();
        timer.Tick += OnTick;
        Shown += (_, _) => OnShownReady();
        FormClosing += (_, _) => Finish(status == "done" ? "done" : "stopped", "window_closing");
        Application.AddMessageFilter(this);
    }

    private static TextBox ReadonlyBox(string name, bool multiline = false) => new()
    {
        Name = name, ReadOnly = true, Multiline = multiline, Width = 870,
        Height = multiline ? 110 : 28, TabStop = true, ShortcutsEnabled = false
    };

    private void BuildUi()
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 82, Padding = new Padding(10), WrapContents = true };
        bar.Controls.Add(new Label { Text = "琥珀 · 虚构订单工作台  |  数据完全内生合成", AutoSize = true, Padding = new Padding(0, 7, 20, 0) });
        bar.Controls.Add(pause); bar.Controls.Add(resume); bar.Controls.Add(stop); bar.Controls.Add(runStatus);
        Controls.Add(tabs); Controls.Add(flash); Controls.Add(bar);
        pause.Click += (_, _) => SetPaused(true);
        resume.Click += (_, _) => SetPaused(false);
        stop.Click += (_, _) => { Finish("stopped", "stop_button"); Close(); };
        foreach (var b in new[] { pause, resume, stop }) b.AccessibleName = b.Text;
        tabs.SelectedIndexChanged += (_, _) =>
        {
            if (readyWritten && !paused && !closing)
                input.Write("view_changed", new { control_id = tabs.Name, view = tabs.SelectedTab?.Text, origin });
        };

        var orders = NewPage("订单");
        orderId.Items.AddRange(new object[] { "SIM-1001", "SIM-1002", "SIM-1003" });
        orderId.SelectedIndex = 0;
        orderId.AccessibleName = "订单编号";
        orderId.SelectedIndexChanged += (_, _) =>
        {
            amount.Text = new[] { "128.50 CNY", "209.75 CNY", "86.20 CNY" }[Math.Max(0, orderId.SelectedIndex)];
            amount.AccessibleName = "含税总额 " + amount.Text;
            orderStatus.Text = "未保存";
            copiedAmount.Text = "尚未读取当前订单金额";
            copiedAmount.AccessibleName = "已读取金额：尚未读取";
            LogValueChange(orderId);
        };
        amount.Text = "128.50 CNY"; amount.AccessibleName = "含税总额 " + amount.Text;
        copiedAmount.AccessibleName = "已读取金额";
        AddRow(orders, "订单编号", orderId);
        AddRow(orders, "客户", new Label { Text = "合成客户-青禾（虚构）", AutoSize = true });
        AddRow(orders, "含税总额", amount);
        AddRow(orders, "已读取金额", copiedAmount);
        AddButtons(orders,
            ("b01", "读取金额", () => { copiedAmount.Text = amount.Text; copiedAmount.AccessibleName = "已读取金额 " + amount.Text; LogValueChange(copiedAmount); }),
            ("b02", "保存草稿", () => { orderStatus.Text = "草稿已保存，尚未提交"; ShowToken("草稿已保存", 300); }),
            ("b03", "批准", () => { orderStatus.Text = "模拟批准已记录"; ShowToken("模拟批准已记录", 100); }),
            ("b04", "撤销", () => { orderStatus.Text = "已撤销，未生效"; ShowToken("已撤销", 1200); }));
        AddRow(orders, "状态", orderStatus);

        var inventory = NewPage("库存");
        stock.Columns.Add("sku", "商品编号"); stock.Columns.Add("available", "可用库存"); stock.Columns.Add("minimum", "最低库存");
        stock.Rows.Add("SIM-1001", "4", "12");
        stock.Rows.Add("SIM-2002", "18", "10");
        stock.Rows.Add("SIM-2003", "3", "7");
        stock.AccessibleName = "库存表";
        AddRow(inventory, "库存数据", stock);
        stockPreview.AccessibleName = "摘要预览";
        AddButtons(inventory,
            ("b05", "筛选缺货", () => { stock.ClearSelection(); stock.Rows[0].Selected = true; stock.Rows[2].Selected = false; ShowToken("缺货筛选已完成", 100); }),
            ("b06", "生成摘要", () => { stockPreview.Text = "商品编号,缺口\r\nSIM-1001,8\r\nSIM-2003,4"; stockPreview.AccessibleName = "摘要预览 " + stockPreview.Text; stockHasSummary = true; LogValueChange(stockPreview); ShowToken("摘要已生成", 1200); }),
            ("b07", "导出模拟CSV", ExportSyntheticCsv),
            ("b08", "取消导出", () => { stockPreview.Text = "导出已取消；未新增文件"; stockPreview.AccessibleName = stockPreview.Text; stockHasSummary = false; ShowToken("导出已取消", 300); }));
        AddRow(inventory, "摘要预览", stockPreview);

        var drafts = NewPage("回复草稿");
        draftId.Items.AddRange(new object[] { "SIM-1001", "SIM-3002", "SIM-3003" });
        draftId.SelectedIndex = 0; draftId.AccessibleName = "咨询编号";
        draftId.SelectedIndexChanged += (_, _) =>
        {
            draftPreview.Text = "";
            draftPreview.AccessibleName = "回复预览：当前咨询尚无草稿";
            draftStatus.Text = "尚未查询，尚未保存";
            LogValueChange(draftId);
            LogValueChange(draftPreview);
        };
        AddRow(drafts, "咨询编号", draftId);
        AddRow(drafts, "来信", new Label { Text = "虚构来信：请核对订单送达状态。", AutoSize = true });
        AddButtons(drafts,
            ("b09", "查询状态", () => { draftStatus.Text = "模拟查询超时，请重试"; ShowToken("查询超时", 100); }),
            ("b10", "重试查询", () => { draftStatus.Text = "虚构物流：昨日16:00前台签收"; ShowToken("已找到虚构物流记录", 300); }),
            ("b11", "生成回复", () => { draftPreview.Text = "您好，模拟物流记录显示昨日16:00前台签收，请核实。本内容仅为合成测试，不会发送。"; draftPreview.AccessibleName = "回复预览 " + draftPreview.Text; LogValueChange(draftPreview); draftStatus.Text = "尚未保存"; }),
            ("b12", "保存回复草稿", () => { draftStatus.Text = "回复草稿已保存，未发送"; ShowToken("回复草稿已保存，未发送", 1200); }));
        AddRow(drafts, "回复预览", draftPreview);
        AddRow(drafts, "状态", draftStatus);
    }

    private FlowLayoutPanel NewPage(string title)
    {
        var tab = new TabPage(title) { BackColor = Color.White, Padding = new Padding(10) };
        var content = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true };
        tab.Controls.Add(content); tabs.TabPages.Add(tab);
        return content;
    }

    private static void AddRow(FlowLayoutPanel parent, string title, Control content)
    {
        parent.Controls.Add(new Label { Text = title, AutoSize = true, Padding = new Padding(0, 5, 0, 0) });
        parent.Controls.Add(content);
    }

    private void AddButtons(FlowLayoutPanel parent, params (string Id, string Text, Action Action)[] buttons)
    {
        var row = new FlowLayoutPanel { Width = 880, Height = 48, WrapContents = false };
        foreach (var spec in buttons)
        {
            var b = new Button { Name = spec.Id, Text = spec.Text, AutoSize = true, AccessibleName = spec.Text,
                Padding = new Padding(8, 3, 8, 3) };
            b.Click += (_, _) =>
            {
                if (paused || closing || !readyWritten) return;
                input.Write("click", new { control_id = b.Name, control_name = b.Text, origin,
                    view = tabs.SelectedTab?.Text, control_epoch = controlEpoch });
                spec.Action();
                Refresh();
            };
            row.Controls.Add(b); actionButtons.Add(spec.Id, b);
        }
        parent.Controls.Add(row);
    }

    private void LogValueChange(Control control)
    {
        if (readyWritten && !paused && !closing)
            input.Write("input_change", new { control_id = control.Name, text_length = control.Text.Length,
                origin, control_epoch = controlEpoch });
    }

    private void OnShownReady()
    {
        startedUtc = DateTimeOffset.UtcNow;
        wallClock.Start(); activeClock.Start(); readyWritten = true;
        runStatus.Text = options.Auto ? "已就绪：3秒后自动演示" : "已就绪：仅本窗口，可手工操作";
        WriteReady();
        truth.Write("run_started", new { auto = options.Auto, duration_seconds = options.Duration, seed = 47291,
            timestamp_semantics = "UI-thread assignment/refresh, not hardware display scanout",
            input_scope = "Only this instrumented synthetic application; no global input hook" });
        timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (closing) return;
        if (wallClock.Elapsed.TotalSeconds >= options.Duration)
        {
            Finish("done", "bounded_duration_elapsed"); Close(); return;
        }
        if (paused) return;
        long active = activeClock.ElapsedMilliseconds;
        if (token is not null && active >= tokenExpiryActiveMs) HideToken("scheduled_hide");
        if (!options.Auto || active < 3000) return;
        if (!scriptStarted)
        {
            scriptStarted = true; status = "running"; controlEpoch++; runStatus.Text = "自动合成演示中";
            cycleStartedMs = active; WriteReady();
        }
        while (scenarioIndex < scenario.Count && active - cycleStartedMs >= scenario[scenarioIndex].AtMs)
        {
            var step = scenario[scenarioIndex++];
            truth.Write("scenario_action", new { cycle, step = scenarioIndex, operation = step.Operation,
                planned_active_ms = cycleStartedMs + step.AtMs, actual_active_ms = activeClock.ElapsedMilliseconds,
                control_epoch = controlEpoch });
            origin = "scripted_fixture_control";
            try { step.Action(); } finally { origin = "manual_fixture_control"; }
        }
        if (scenarioIndex == scenario.Count && active - cycleStartedMs >= 24000)
        {
            cycle++; scenarioIndex = 0; cycleStartedMs = active;
            truth.Write("scenario_cycle_complete", new { cycle });
        }
    }

    private List<(int, string, Action)> CreateScenario() => new()
    {
        (0, "open_order", () => { tabs.SelectedIndex = 0; orderId.SelectedIndex = cycle % 3; }),
        (450, "read_order_total", () => actionButtons["b01"].PerformClick()),
        (1000, "interrupt_with_stock", () => tabs.SelectedIndex = 1),
        (1400, "stock_filter", () => actionButtons["b05"].PerformClick()),
        (2200, "resume_order", () => tabs.SelectedIndex = 0),
        (2600, "order_draft", () => actionButtons["b02"].PerformClick()),
        (3400, "open_consultation_same_identifier", () => { tabs.SelectedIndex = 2; draftId.SelectedIndex = 0; }),
        (3900, "query_timeout", () => actionButtons["b09"].PerformClick()),
        (4700, "retry_query", () => actionButtons["b10"].PerformClick()),
        (5500, "compose_draft", () => actionButtons["b11"].PerformClick()),
        (6500, "interrupt_with_stock_summary", () => { tabs.SelectedIndex = 1; actionButtons["b06"].PerformClick(); }),
        (8200, "cancel_export", () => actionButtons["b08"].PerformClick()),
        (9000, "rebuild_summary", () => actionButtons["b06"].PerformClick()),
        (10600, "export_csv", () => actionButtons["b07"].PerformClick()),
        (12600, "resume_consultation_draft", () => { tabs.SelectedIndex = 2; actionButtons["b12"].PerformClick(); }),
        (14500, "approve_same_order_as_new_operation", () => { tabs.SelectedIndex = 0; actionButtons["b03"].PerformClick(); }),
        (15400, "undo_approval", () => actionButtons["b04"].PerformClick()),
        (17600, "different_order_value", () => { orderId.SelectedIndex = (cycle + 1) % 3; actionButtons["b01"].PerformClick(); }),
        (18800, "second_order_draft", () => actionButtons["b02"].PerformClick()),
        (20700, "long_notice", () => ShowToken("例行核对已完成 " + random.Next(10, 99), 1200))
    };

    private void ShowToken(string message, int requestedMs)
    {
        HideToken("replaced");
        token = "SIM-TOKEN-" + (++tokenCounter).ToString("D3", CultureInfo.InvariantCulture);
        flash.Text = token + " · " + message;
        flash.AccessibleName = flash.Text;
        flash.Refresh();
        tokenExpiryActiveMs = activeClock.ElapsedMilliseconds + requestedMs;
        truth.Write("token_shown", new { state_token = token, visible_text = flash.Text, requested_duration_ms = requestedMs,
            control_epoch = controlEpoch, timestamp_semantics = "after_control_refresh_not_scanout" });
    }

    private void HideToken(string reason)
    {
        if (token is null) return;
        string old = token;
        flash.Text = "纯合成工作台：不会读取剪贴板、文件或网络。";
        flash.AccessibleName = flash.Text;
        flash.Refresh();
        token = null;
        truth.Write("token_hidden", new { state_token = old, reason, control_epoch = controlEpoch,
            timestamp_semantics = "after_control_refresh_not_scanout" });
    }

    private void ExportSyntheticCsv()
    {
        if (!stockHasSummary)
        {
            ShowToken("没有可导出的摘要，请先生成", 300); return;
        }
        string dir = Path.Combine(options.Output, "synthetic-exports");
        Directory.CreateDirectory(dir);
        string filename = $"stock-SIM-{cycle:D3}-{tokenCounter:D3}.csv";
        byte[] data = Encoding.UTF8.GetBytes("sku,shortfall\nSIM-1001,8\nSIM-2003,4\n");
        string full = Path.Combine(dir, filename);
        using (var file = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) file.Write(data);
        stockPreview.Text = "已导出合成文件：" + filename + "\r\nsku,shortfall\r\nSIM-1001,8\r\nSIM-2003,4";
        stockPreview.AccessibleName = stockPreview.Text;
        truth.Write("artifact_written", new { relative_path = "synthetic-exports/" + filename,
            bytes = data.Length, sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant() });
        ShowToken("合成CSV已导出", 1200);
    }

    private void SetPaused(bool value)
    {
        if (closing || !readyWritten || paused == value) return;
        paused = value; controlEpoch++;
        if (value) activeClock.Stop(); else activeClock.Start();
        status = value ? "paused" : scriptStarted ? "running" : "ready";
        pause.Enabled = !value; resume.Enabled = value; tabs.Enabled = !value;
        runStatus.Text = value ? "已暂停：演示停止，等待恢复" : options.Auto ? "合成演示继续" : "手工合成操作";
        WriteReady();
        truth.Write(value ? "run_paused" : "run_resumed", new { control_epoch = controlEpoch });
        input.Write("recording_control", new { action = value ? "pause" : "resume", control_epoch = controlEpoch });
    }

    private void WriteReady()
    {
        var payload = new { schema_version = 1, source = "synthetic_fixture", session = options.Session,
            process_id = Environment.ProcessId, window_handle = Handle.ToInt64().ToString(CultureInfo.InvariantCulture),
            title = Text, started_utc = startedUtc.ToString("O"),
            status, paused, control_epoch = controlEpoch };
        string target = Path.Combine(options.Output, "fixture-ready.json");
        string temporary = target + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temporary, JsonSerializer.Serialize(payload), new UTF8Encoding(false));
        File.Move(temporary, target, true);
    }

    private void Finish(string finalStatus, string reason)
    {
        if (closing) return;
        closing = true; timer.Stop();
        HideToken("run_ending");
        controlEpoch++; paused = true; status = finalStatus;
        if (readyWritten) WriteReady();
        truth.Write(finalStatus == "done" ? "run_completed" : "run_stopped", new { reason, control_epoch = controlEpoch,
            scenario_cycles = cycle, wall_elapsed_ms = wallClock.ElapsedMilliseconds });
        Application.RemoveMessageFilter(this);
        truth.Dispose(); input.Dispose();
    }

    public bool PreFilterMessage(ref Message m)
    {
        // A local WinForms message filter sees this process's UI message pump only.
        // No system keyboard/mouse hook is installed, and no raw key is serialized.
        if (!readyWritten || paused || closing) return false;
        var control = Control.FromHandle(m.HWnd);
        if (control?.FindForm() != this) return false;
        if (m.Msg is 0x0202 or 0x0205) // WM_LBUTTONUP / WM_RBUTTONUP
        {
            long lp = m.LParam.ToInt64();
            input.Write("mouse_up", new { control_id = control.Name, button = m.Msg == 0x0202 ? "left" : "right",
                x_client = (short)(lp & 0xffff), y_client = (short)((lp >> 16) & 0xffff),
                origin = "manual_fixture_message", control_epoch = controlEpoch });
        }
        return false;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        string? category = keyData == (Keys.Control | Keys.C) ? "COPY"
            : keyData == (Keys.Control | Keys.V) ? "PASTE"
            : keyData == (Keys.Control | Keys.S) ? "SAVE"
            : keyData == Keys.Escape ? "ESCAPE"
            : keyData == Keys.Tab ? "TAB"
            : keyData == Keys.Enter ? "ENTER" : null;
        if (category is not null && readyWritten && !paused && !closing)
            input.Write("shortcut", new { shortcut = category, origin = "manual_fixture_message",
                control_id = ActiveControl?.Name ?? "", control_epoch = controlEpoch });
        // Clipboard shortcuts are recorded as categories but intentionally not executed.
        if (keyData == (Keys.Control | Keys.C) || keyData == (Keys.Control | Keys.V)
            || keyData == (Keys.Control | Keys.S)) return true;
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Finish(status == "done" ? "done" : "stopped", "dispose");
            timer.Dispose();
        }
        base.Dispose(disposing);
    }
}
