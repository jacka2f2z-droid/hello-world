# Synthetic Windows CI capability probe. No desktop-wide capture or input hooks.
# This file may be published only after the user approves the test repository.
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_TEMP) { $probeRoot = Join-Path $env:RUNNER_TEMP 'amber-synthetic-capability' }
else { $probeRoot = Join-Path $env:TEMP ('amber-probe-' + [guid]::NewGuid().ToString('N')) }
New-Item -ItemType Directory -Force -Path $probeRoot | Out-Null
$source = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;

public static class Probe {
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [STAThread] public static int Main(string[] args) {
        if (args.Length == 2 && args[0] == "--fixture") { Fixture(args[1]); return 0; }
        string session = Guid.NewGuid().ToString("N");
        Process child = null;
        var output = new Dictionary<string,object>();
        output["source"] = "synthetic_cloud_capability_probe";
        output["session"] = session;
        output["user_interactive_flag"] = Environment.UserInteractive;
        output["process_session_id"] = Process.GetCurrentProcess().SessionId;
        output["scope"] = "Only one freshly launched synthetic child window; no global hooks or desktop capture";
        try {
            child = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
                "--fixture " + session) { UseShellExecute = false });
            IntPtr hwnd = IntPtr.Zero;
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 10000) {
                child.Refresh();
                if (child.HasExited) throw new Exception("synthetic_fixture_exited");
                hwnd = child.MainWindowHandle;
                if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd)) break;
                Thread.Sleep(100);
            }
            uint owner;
            GetWindowThreadProcessId(hwnd, out owner);
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || owner != (uint)child.Id || child.MainWindowTitle != "Amber synthetic probe [" + session + "]")
                throw new Exception("synthetic_window_identity_failed");
            output["owned_window_visible"] = true;
            Exception failure = null;
            var finished = new ManualResetEvent(false);
            var measurements = new Dictionary<string,object>();
            var worker = new Thread(delegate() {
                try {
                    var root = AutomationElement.FromHandle(hwnd);
                    var matches = root.FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.NameProperty, "SIM-CAPTURE-123"));
                    measurements["uia_expected_token_found"] = matches.Count > 0;
                    measurements["uia_token_match_count"] = matches.Count;
                    RECT rect;
                    if (!GetWindowRect(hwnd, out rect)) throw new Exception("window_bounds_failed");
                    int w = rect.Right - rect.Left, h = rect.Bottom - rect.Top;
                    if (w < 100 || h < 100 || w > 2000 || h > 2000) throw new Exception("window_bounds_out_of_range");
                    using (var bitmap = new Bitmap(w,h)) {
                        bool ok;
                        using (var g = Graphics.FromImage(bitmap)) {
                            g.Clear(Color.Magenta);
                            var dc = g.GetHdc();
                            try { ok = PrintWindow(hwnd,dc,0); } finally { g.ReleaseHdc(dc); }
                        }
                        var colors = new HashSet<int>();
                        for (int y=15; y<h; y+=23) for(int x=15; x<w; x+=23) colors.Add(bitmap.GetPixel(x,y).ToArgb());
                        measurements["printwindow_returned_success"] = ok;
                        measurements["sampled_unique_colors"] = colors.Count;
                        measurements["nonuniform_frame"] = colors.Count > 3;
                        using (var memory = new MemoryStream()) {
                            bitmap.Save(memory,ImageFormat.Png);
                            if (memory.Length > 150000) throw new Exception("probe_png_size_exceeds_log_limit");
                            // This is only the synthetic child window; log storage, not paid artifact storage.
                            Console.WriteLine("AMBER_SYNTHETIC_PNG_BASE64=" + Convert.ToBase64String(memory.ToArray()));
                        }
                    }
                } catch(Exception ex) { failure=ex; }
                finally { finished.Set(); }
            });
            worker.IsBackground=true;
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            if (!finished.WaitOne(15000)) throw new Exception("uia_or_printwindow_timeout");
            if (failure != null) throw failure;
            foreach(var entry in measurements) output[entry.Key] = entry.Value;
            output["status"] = ((bool)output["uia_expected_token_found"] && (bool)output["printwindow_returned_success"] && (bool)output["nonuniform_frame"]) ? "capabilities_observed" : "capability_incomplete";
        } catch(Exception ex) {
            output["status"]="failed";
            output["error_type"]=ex.GetType().Name;
            output["error_message"]=ex.Message;
        } finally {
            if(child != null) {
                try { if(!child.HasExited) { child.CloseMainWindow(); if(!child.WaitForExit(1000)) child.Kill(); } }
                catch { }
                child.Dispose();
            }
        }
        Console.WriteLine("AMBER_RESULT_JSON=" + new JavaScriptSerializer().Serialize(output));
        return (string)output["status"] == "capabilities_observed" ? 0 : 2;
    }
    static void Fixture(string session) {
        Application.EnableVisualStyles();
        var form=new Form();
        form.Text="Amber synthetic probe [" + session + "]";
        form.Size=new Size(640,320);
        form.BackColor=Color.FromArgb(244,238,224);
        form.StartPosition=FormStartPosition.CenterScreen;
        var token=new Label(); token.Text="SIM-CAPTURE-123"; token.AccessibleName="SIM-CAPTURE-123";
        token.Location=new Point(30,35); token.Size=new Size(560,55); token.Font=new Font("Segoe UI",22);
        form.Controls.Add(token);
        var detail=new Label(); detail.Text="Synthetic order SIM-1001 | Amount 128.50 | Draft only";
        detail.Location=new Point(30,105); detail.Size=new Size(560,35); form.Controls.Add(detail);
        var button=new Button(); button.Text="Synthetic draft"; button.Location=new Point(30,165);
        button.Size=new Size(210,45); form.Controls.Add(button);
        var timer=new System.Windows.Forms.Timer(); timer.Interval=45000;
        timer.Tick += delegate { timer.Stop(); form.Close(); }; timer.Start();
        Application.Run(form); timer.Dispose(); form.Dispose();
    }
}
'@
$cs = Join-Path $probeRoot 'Probe.cs'
$exe = Join-Path $probeRoot 'Probe.exe'
[IO.File]::WriteAllText($cs,$source,[Text.UTF8Encoding]::new($false))
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$refs = @('System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Web.Extensions.dll')
$argsForCompiler = @('/nologo','/target:exe',('/out:' + $exe))
foreach ($ref in $refs) { $argsForCompiler += '/reference:' + (Join-Path $framework $ref) }
foreach ($ref in @('UIAutomationClient.dll','UIAutomationTypes.dll','WindowsBase.dll')) {
    $argsForCompiler += '/reference:' + (Join-Path (Join-Path $framework 'WPF') $ref)
}
$argsForCompiler += $cs
& (Join-Path $framework 'csc.exe') @argsForCompiler
if ($LASTEXITCODE -ne 0) { throw 'Probe compilation failed' }
$os = Get-CimInstance Win32_OperatingSystem
Write-Output ('AMBER_OS=' + $os.Caption + '; version=' + $os.Version)
& $exe
exit $LASTEXITCODE
