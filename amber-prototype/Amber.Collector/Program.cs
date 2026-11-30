using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Automation;

namespace Amber.Collector;

internal sealed record Options(string Fixture, string Sha256, string Output, int Seconds, string Mode, bool Auto, bool NoticeEvents)
{
    public static Options Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        bool auto = false, noticeEvents = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--auto")
            {
                if (auto) throw new ArgumentException("Duplicate --auto");
                auto = true;
                continue;
            }
            if (args[i] == "--notice-events")
            {
                if (noticeEvents) throw new ArgumentException("Duplicate --notice-events");
                noticeEvents = true;
                continue;
            }
            if (!new[] { "--fixture-path", "--expected-sha256", "--output", "--seconds", "--mode" }.Contains(args[i]))
                throw new ArgumentException("Unknown argument: " + args[i]);
            if (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Missing value: " + args[i]);
            if (!values.TryAdd(args[i], args[++i])) throw new ArgumentException("Duplicate argument");
        }
        string Required(string key) => values.TryGetValue(key, out var value) ? value : throw new ArgumentException("Required: " + key);
        string fixture = Required("--fixture-path");
        string output = Required("--output");
        string hash = Required("--expected-sha256").ToLowerInvariant();
        if (!Path.IsPathFullyQualified(fixture) || !Path.IsPathFullyQualified(output))
            throw new ArgumentException("Fixture and output paths must be absolute");
        fixture = Path.GetFullPath(fixture);
        output = Path.GetFullPath(output);
        if (fixture.StartsWith(@"\\", StringComparison.Ordinal) || output.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Only local drive paths are supported; UNC/network paths are refused");
        if (!string.Equals(Path.GetFileName(fixture), "Amber.SyntheticDesk.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only Amber.SyntheticDesk.exe can be launched");
        if (hash.Length != 64 || hash.Any(c => !Uri.IsHexDigit(c)))
            throw new ArgumentException("Expected SHA256 must be 64 hexadecimal characters");
        int seconds = values.TryGetValue("--seconds", out var raw) ? int.Parse(raw, CultureInfo.InvariantCulture) : 60;
        if (seconds < 1 || seconds > 600) throw new ArgumentException("Seconds must be 1..600");
        string mode = values.GetValueOrDefault("--mode", "hybrid");
        if (!new[] { "heartbeat", "event", "hybrid" }.Contains(mode))
            throw new ArgumentException("Mode must be heartbeat, event or hybrid");
        if (noticeEvents && mode == "heartbeat") throw new ArgumentException("Notice events require event or hybrid mode");
        if (!File.Exists(fixture)) throw new FileNotFoundException("Fixture executable missing", fixture);
        using (var input = File.OpenRead(fixture))
            if (!Convert.ToHexString(SHA256.HashData(input)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Fixture SHA256 does not match; nothing launched");
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
            throw new ArgumentException("Output directory must be new or empty");
        return new Options(fixture, hash, output, seconds, mode, auto, noticeEvents);
    }
}

internal sealed class JsonLog : IDisposable
{
    private readonly object gate = new();
    private readonly StreamWriter writer;
    private readonly string session;
    private readonly string source;
    private int sequence;
    private bool disposed;
    private string? lastFailure;
    public string? LastFailure => Volatile.Read(ref lastFailure);
    public int FixturePid { get; set; }
    public nint Window { get; set; }
    public JsonLog(string path, string session, string source = "windows_uia_printwindow")
    {
        this.session = session; this.source = source;
        writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
    }
    public bool Write(string kind, string trigger, object payload)
    {
        lock (gate)
        {
            if (disposed || lastFailure != null) return false;
            var row = new { schema_version = 1, source, session,
                seq = ++sequence, kind, utc = DateTimeOffset.UtcNow.ToString("O"),
                mono_ticks = Stopwatch.GetTimestamp(), mono_frequency = Stopwatch.Frequency,
                trigger, fixture_pid = FixturePid, window_handle = Window.ToInt64().ToString(CultureInfo.InvariantCulture), payload };
            try { writer.WriteLine(JsonSerializer.Serialize(row)); return true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ObjectDisposedException)
            { Volatile.Write(ref lastFailure, "log_write_failed:" + error.GetType().Name); return false; }
        }
    }
    public void Dispose()
    {
        lock (gate) { if (disposed) return; disposed = true; writer.Dispose(); }
    }
}

internal sealed record Ready(string Session, int ProcessId, nint Window, string Title, string Status, bool Paused, long ControlEpoch)
{
    public ControlSnapshot Control() => new(Session, ProcessId, Window.ToInt64(), Title, Status, Paused, ControlEpoch);
}
internal sealed class Gap : Exception
{
    public string Code { get; }
    public bool EndRun { get; }
    public Gap(string code, bool endRun = false) : base(code) { Code = code; EndRun = endRun; }
}

internal sealed class Target
{
    private readonly Process process;
    private readonly string readyPath;
    private readonly string session;
    private nint expectedWindow;
    public Target(Process process, string readyPath, string session) { this.process = process; this.readyPath = readyPath; this.session = session; }
    public Ready Read(bool bind = false)
    {
        try
        {
            bool exited = process.HasExited;
            var info = new FileInfo(readyPath);
            if (!info.Exists || info.Length > 32768) throw new Gap("ready_contract_invalid");
            using var file = new FileStream(readyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(file);
            var j = document.RootElement;
            if (j.GetProperty("schema_version").GetInt32() != 1 || j.GetProperty("source").GetString() != "synthetic_fixture")
                throw new Gap("ready_contract_invalid", true);
            string readySession = j.GetProperty("session").GetString() ?? "";
            int pid = j.GetProperty("process_id").GetInt32();
            string title = j.GetProperty("title").GetString() ?? "";
            string status = j.GetProperty("status").GetString() ?? "";
            bool paused = j.GetProperty("paused").GetBoolean();
            long epoch = j.GetProperty("control_epoch").GetInt64();
            if (epoch < 0 || !new[] { "ready", "running", "paused", "done", "stopped" }.Contains(status))
                throw new Gap("ready_contract_invalid", true);
            var hwnd = new nint(long.Parse(j.GetProperty("window_handle").GetString() ?? "", CultureInfo.InvariantCulture));
            string expectedTitle = "Amber Synthetic Desk [" + session + "]";
            if (readySession != session || pid != process.Id || title != expectedTitle || hwnd == 0)
                throw new Gap("fixture_identity_mismatch", true);
            if (bind) expectedWindow = hwnd;
            if (expectedWindow != hwnd) throw new Gap("fixture_window_changed", true);
            // A final control file can outlive its window. It is never permission
            // to capture, but it distinguishes a normal owned-fixture exit from
            // a crash/kill that leaves the last contract at ready/running.
            if (status is "done" or "stopped")
            {
                if (!paused) throw new Gap("ready_contract_invalid", true);
                if (exited || process.HasExited)
                    throw new Gap(process.ExitCode == 0 ? "fixture_exited_after_" + status : "fixture_exited_nonzero", true);
                return new Ready(readySession, pid, hwnd, title, status, paused, epoch);
            }
            if (exited || process.HasExited) throw new Gap("fixture_exited", true);
            if (!Native.IsWindow(hwnd)) throw new Gap("fixture_window_changed", true);
            Native.GetWindowThreadProcessId(hwnd, out uint owner);
            if (owner != process.Id || Native.Title(hwnd) != expectedTitle) throw new Gap("fixture_identity_mismatch", true);
            return new Ready(readySession, pid, hwnd, title, status, paused, epoch);
        }
        catch (Gap) { throw; }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        { throw new Gap("ready_contract_invalid"); }
    }
    public Ready ValidateCapture(bool bind = false)
    {
        Ready r = Read(bind);
        if (r.Status is "done" or "stopped") throw new Gap("fixture_finished", true);
        if (r.Paused || r.Status == "paused") throw new Gap("fixture_paused");
        if (!Native.IsWindowVisible(r.Window) || Native.IsIconic(r.Window)) throw new Gap("fixture_not_visible");
        nint foreground = Native.GetForegroundWindow();
        Native.GetWindowThreadProcessId(foreground, out uint foregroundOwner);
        if (foreground == 0 || foregroundOwner != r.ProcessId) throw new Gap("fixture_not_foreground");
        return r;
    }
}

internal sealed record Trigger(string Reason, long CallbackTicks);

internal sealed class Observer
{
    private readonly Target target;
    private readonly JsonLog log;
    private readonly Options options;
    private readonly BlockingCollection<Trigger> queue = new(8);
    private readonly CancellationTokenSource cancel = new();
    private readonly Thread thread;
    private readonly string frames;
    private int accepting = 1;
    private long activeSince;
    private long callbackActiveSince;
    private int callbackBusy;
    private EventEvidenceChannel? eventEvidence;
    private JsonLog? eventLog;
    private long eventBindingFailures;
    private long noticeCallbacksReceived;
    private long noticeCallbackScopeRejected;
    private long noticeCommitScopeRejected;
    private long lastEventEnqueued;
    private long coalesced;
    private long dropped;
    private long callbackCount;
    private long frameCount;
    private long uiaCount;
    private long gapCount;
    private string? terminationCode;
    private string? fatal;
    public long ActiveSince
    {
        get
        {
            long worker = Interlocked.Read(ref activeSince), callback = Interlocked.Read(ref callbackActiveSince);
            return worker == 0 ? callback : callback == 0 ? worker : Math.Min(worker, callback);
        }
    }
    public string? TerminationCode => Volatile.Read(ref terminationCode);
    public string? Fatal => Volatile.Read(ref fatal);
    public long Frames => Interlocked.Read(ref frameCount);
    public Observer(Target target, JsonLog log, Options options)
    {
        this.target = target; this.log = log; this.options = options;
        frames = Path.Combine(options.Output, "frames");
        Directory.CreateDirectory(frames);
        thread = new Thread(Work) { IsBackground = true, Name = "Amber scoped UIA MTA worker" };
        thread.SetApartmentState(ApartmentState.MTA);
    }
    public void Start() => thread.Start();
    public void Enqueue(string reason, bool isEvent = false)
    {
        if (Volatile.Read(ref accepting) == 0) return;
        long now = Stopwatch.GetTimestamp();
        if (isEvent)
        {
            Interlocked.Increment(ref callbackCount);
            while (true)
            {
                long previous = Interlocked.Read(ref lastEventEnqueued);
                if (previous != 0 && (now - previous) / (double)Stopwatch.Frequency < .05)
                { Interlocked.Increment(ref coalesced); return; }
                if (Interlocked.CompareExchange(ref lastEventEnqueued, now, previous) == previous) break;
            }
        }
        try { if (!queue.TryAdd(new Trigger(reason, now))) Interlocked.Increment(ref dropped); }
        catch (InvalidOperationException) { Interlocked.Increment(ref dropped); /* Shutdown raced; no content read. */ }
    }
    public void RequestStop()
    {
        Interlocked.Exchange(ref accepting, 0);
        Volatile.Read(ref eventEvidence)?.Close();
        cancel.Cancel();
        queue.CompleteAdding();
    }
    public bool Join(int milliseconds) => thread.Join(milliseconds);
    public object Statistics() => new { frames_saved = Frames, uia_snapshots = Interlocked.Read(ref uiaCount),
        worker_gap_records = Interlocked.Read(ref gapCount), uia_callbacks = Interlocked.Read(ref callbackCount),
        event_callbacks_coalesced = Interlocked.Read(ref coalesced), queue_requests_dropped = Interlocked.Read(ref dropped),
        queue_capacity = 8, event_coalesce_ms = 50, uia_element_limit = 250, worker_fatal = Fatal,
        event_evidence = Volatile.Read(ref eventEvidence)?.Statistics(),
        notice_callbacks_received = Interlocked.Read(ref noticeCallbacksReceived),
        notice_callback_scope_rejected = Interlocked.Read(ref noticeCallbackScopeRejected),
        notice_commit_scope_rejected = Interlocked.Read(ref noticeCommitScopeRejected),
        notice_callback_inflight_at_statistics = Volatile.Read(ref callbackBusy) != 0,
        event_binding_failures = Interlocked.Read(ref eventBindingFailures) };
    private void Busy() => Interlocked.Exchange(ref activeSince, Stopwatch.GetTimestamp());
    private void Idle() => Interlocked.Exchange(ref activeSince, 0);

    private void Work()
    {
        AutomationElement? root = null;
        AutomationElement? notice = null;
        AutomationPropertyChangedEventHandler? noticeProperty = null;
        bool noticePropertyAdded = false;
        AutomationPropertyChangedEventHandler property = (_, e) => Enqueue("uia_property:" + e.Property.ProgrammaticName, true);
        StructureChangedEventHandler structure = (_, _) => Enqueue("uia_structure", true);
        AutomationEventHandler invoked = (_, _) => Enqueue("uia_invoke", true);
        bool propertyAdded = false, structureAdded = false, invokeAdded = false;
        try
        {
            Busy();
            var ready = target.Read();
            root = AutomationElement.FromHandle(ready.Window);
            if (root.Current.ProcessId != ready.ProcessId) throw new Gap("uia_root_identity_mismatch", true);
            if (options.Mode != "heartbeat")
            {
                Automation.AddAutomationPropertyChangedEventHandler(root, TreeScope.Subtree, property,
                    AutomationElement.NameProperty, ValuePattern.ValueProperty, AutomationElement.IsOffscreenProperty,
                    AutomationElement.BoundingRectangleProperty);
                propertyAdded = true;
                Automation.AddStructureChangedEventHandler(root, TreeScope.Subtree, structure);
                structureAdded = true;
                Automation.AddAutomationEventHandler(InvokePattern.InvokedEvent, root, TreeScope.Subtree, invoked);
                invokeAdded = true;
                // Separate subscription and evidence queue: Name payloads are not
                // discarded when expensive whole-tree/PNG requests coalesce.
                // Only one explicitly named synthetic label is allowed.
                if (options.NoticeEvents)
                {
                    try { notice = BindNotice(root, ready); }
                    catch { Interlocked.Increment(ref eventBindingFailures); throw; }
                    var binding = new NoticeBinding(ready.Control(), RuntimeId(notice));
                    var channel = new EventEvidenceChannel(binding, Stopwatch.Frequency);
                    eventLog = new JsonLog(Path.Combine(options.Output, "property-events.jsonl"), ready.Session,
                        "windows_uia_property_event") { FixturePid = ready.ProcessId, Window = ready.Window };
                    Volatile.Write(ref eventEvidence, channel);
                    noticeProperty = (sender, e) => ObserveNoticeProperty(root, channel, sender, e);
                    Automation.AddAutomationPropertyChangedEventHandler(notice, TreeScope.Element, noticeProperty,
                        AutomationElement.NameProperty);
                    noticePropertyAdded = true;
                }
            }
            log.Write("observer_ready", "startup", new { mode = options.Mode, backend = "uia_plus_printwindow_client", global_input_hook = false,
                truth_read = false, fixture_input_read = false, subscriptions = options.Mode != "heartbeat",
                property_event_journal = options.NoticeEvents ? "property-events.jsonl" : null,
                property_event_scope = "owned_notice_text_NameProperty_only" });
            Idle();
            Enqueue("initial");
            while (!cancel.IsCancellationRequested)
            {
                Busy();
                try { DrainPropertyEvents(); }
                finally { Idle(); }
                Trigger? trigger;
                try { if (!queue.TryTake(out trigger, 200, cancel.Token)) continue; }
                catch (OperationCanceledException) { break; }
                Busy();
                try { Capture(root, trigger!); }
                catch (Gap gap)
                {
                    Interlocked.Increment(ref gapCount);
                    log.Write("gap", trigger!.Reason, new { reason = gap.Code, content_committed = false });
                    if (gap.EndRun) { Volatile.Write(ref terminationCode, gap.Code); break; }
                }
                catch (Exception error)
                {
                    Interlocked.Increment(ref gapCount);
                    log.Write("gap", trigger!.Reason, new { reason = "capture_api_error", error_type = error.GetType().Name, content_committed = false });
                }
                finally { Idle(); }
            }
        }
        catch (Exception error)
        {
            Volatile.Write(ref fatal, error is Gap gap ? gap.Code : "uia_worker_error:" + error.GetType().Name);
            log.Write("worker_error", "worker", new { reason = Fatal });
        }
        finally
        {
            Interlocked.Exchange(ref accepting, 0);
            Volatile.Read(ref eventEvidence)?.Close();
            Busy();
            // Register and remove on the same long-lived MTA thread.
            // A stuck provider may also block removal; the main watchdog never waits indefinitely.
            if (notice != null && noticeProperty != null)
                try { if (noticePropertyAdded) Automation.RemoveAutomationPropertyChangedEventHandler(notice, noticeProperty); } catch (Exception) { }
            if (root != null)
            {
                try { if (invokeAdded) Automation.RemoveAutomationEventHandler(InvokePattern.InvokedEvent, root, invoked); } catch (Exception) { }
                try { if (structureAdded) Automation.RemoveStructureChangedEventHandler(root, structure); } catch (Exception) { }
                try { if (propertyAdded) Automation.RemoveAutomationPropertyChangedEventHandler(root, property); } catch (Exception) { }
            }
            try { eventLog?.Dispose(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
            { Volatile.Write(ref fatal, "property_event_journal_close_failed:" + error.GetType().Name); }
            Idle();
        }
    }

    private static string RuntimeId(AutomationElement element)
    {
        int[] ids = element.GetRuntimeId();
        if (ids.Length is < 1 or > 64) throw new Gap("notice_runtime_id_invalid");
        return string.Join(".", ids.Select(x => x.ToString(CultureInfo.InvariantCulture)));
    }

    private AutomationElement BindNotice(AutomationElement root, Ready expected)
    {
        Ready before = target.ValidateCapture();
        var traversal = new Queue<(AutomationElement Node, int Depth)>();
        traversal.Enqueue((root, 0));
        AutomationElement? found = null;
        int seen = 0;
        while (traversal.Count > 0)
        {
            if (++seen > 250 || cancel.IsCancellationRequested) throw new Gap("notice_binding_incomplete");
            var item = traversal.Dequeue();
            var current = item.Node.Current;
            if (current.ProcessId != before.ProcessId) continue;
            // No Name or Value is read during binding. Explicit fixture-owned ID,
            // type, runtime identity and bounded ancestry form the allowlist.
            if (current.AutomationId == "notice_text")
            {
                if (found != null || current.ControlType != ControlType.Text || current.IsPassword || current.IsOffscreen)
                    throw new Gap("notice_binding_ambiguous_or_denied");
                found = item.Node;
            }
            var child = TreeWalker.ControlViewWalker.GetFirstChild(item.Node);
            if (child != null && item.Depth >= 16) throw new Gap("notice_binding_incomplete");
            while (child != null)
            {
                if (seen + traversal.Count >= 250) throw new Gap("notice_binding_incomplete");
                traversal.Enqueue((child, item.Depth + 1));
                child = TreeWalker.ControlViewWalker.GetNextSibling(child);
            }
        }
        Ready after = target.ValidateCapture();
        if (found == null || !CapturePolicy.Evaluate(expected.Control(), before.Control(), after.Control(),
            cancel.IsCancellationRequested).Allowed)
            throw new Gap("notice_binding_unavailable");
        return found;
    }

    private static bool InOwnedSubtree(AutomationElement sender, AutomationElement root, int processId)
    {
        string rootId = RuntimeId(root);
        AutomationElement? node = sender;
        for (int depth = 0; depth <= 16 && node != null; depth++)
        {
            if (node.Current.ProcessId != processId) return false;
            if (RuntimeId(node) == rootId) return true;
            node = TreeWalker.ControlViewWalker.GetParent(node);
        }
        return false;
    }

    private void ObserveNoticeProperty(AutomationElement root, EventEvidenceChannel channel,
        object sender, AutomationPropertyChangedEventArgs args)
    {
        Interlocked.Increment(ref noticeCallbacksReceived);
        long arrived = Stopwatch.GetTimestamp();
        string arrivalUtc = DateTimeOffset.UtcNow.ToString("O");
        if (!channel.IsAccepting) { channel.Reject(EventDrop.Closed); return; }
        if (args.Property != AutomationElement.NameProperty) { channel.Reject(EventDrop.WrongProperty); return; }
        // Bound concurrency without waiting or retaining a rejected payload. A
        // blocked provider call can still block this one callback; ActiveSince
        // includes it so the existing watchdog can request owned-process stop.
        if (Interlocked.CompareExchange(ref callbackBusy, 1, 0) != 0)
        { channel.Reject(EventDrop.CallbackBusy); return; }
        Interlocked.Exchange(ref callbackActiveSince, arrived);
        try
        {
            if (!channel.IsAccepting) { channel.Reject(EventDrop.Closed); return; }
            if (sender is not AutomationElement element) { channel.Reject(EventDrop.SenderUnavailable); return; }
            long validationStart = Stopwatch.GetTimestamp();
            Ready before = target.ValidateCapture();
            var current = element.Current;
            var identity = new NoticeIdentity(current.ProcessId, RuntimeId(element), current.AutomationId,
                current.ControlType.ProgrammaticName, current.IsPassword, current.IsOffscreen,
                InOwnedSubtree(element, root, before.ProcessId));
            Ready after = target.ValidateCapture();
            long validationEnd = Stopwatch.GetTimestamp();
            // The core checks the complete allowlist before copying the provider
            // string into its bounded queue. Unknown objects never use ToString.
            channel.Offer(before.Control(), after.Control(), identity, EventEvidenceChannel.AllowedProperty,
                args.NewValue, arrived, arrivalUtc, validationStart, validationEnd,
                Stopwatch.GetTimestamp(), subscriptionGeneration: 1);
        }
        catch (Exception)
        {
            // Do not log exception messages or sender data from an unvalidated scope.
            Interlocked.Increment(ref noticeCallbackScopeRejected);
            channel.Reject(EventDrop.ScopeUnavailable);
        }
        finally
        {
            Interlocked.Exchange(ref callbackActiveSince, 0);
            Interlocked.Exchange(ref callbackBusy, 0);
        }
    }

    private void DrainPropertyEvents()
    {
        var channel = Volatile.Read(ref eventEvidence);
        if (channel == null || eventLog == null) return;
        // Cap batch item count before returning to the snapshot path. Each
        // ValidateCapture can still block: this is not a wall-time fairness bound.
        for (int i = 0; i < 16 && channel.TryTake(out var evidence); i++)
        {
            Ready current;
            try { current = target.ValidateCapture(); }
            catch (Gap)
            {
                Interlocked.Increment(ref noticeCommitScopeRejected);
                channel.Reject(EventDrop.ScopeUnavailable); continue;
            }
            long commitStart = Stopwatch.GetTimestamp();
            if (!channel.TryReserveCommit(evidence!, current.Control(), commitStart, cancel.IsCancellationRequested)) continue;
            bool success = eventLog.Write("property_change", "uia_notice_name", new {
                event_receipt_id = evidence!.ReceiptId, subscription_generation = evidence.SubscriptionGeneration,
                callback_arrival_ticks = evidence.CallbackArrivalTicks, callback_arrival_utc = evidence.CallbackArrivalUtc,
                validation_start_ticks = evidence.ValidationStartTicks, validation_end_ticks = evidence.ValidationEndTicks,
                enqueued_ticks = evidence.EnqueuedTicks, commit_reservation_ticks = commitStart,
                mono_frequency = evidence.MonoFrequency, validated_control_epoch = evidence.ValidatedControl.ControlEpoch,
                automation_id = evidence.AutomationId, runtime_id = evidence.RuntimeId,
                property = evidence.Property, new_value = evidence.Value,
                evidence_type = "provider_reported_property_value",
                provider_change_ticks = (long?)null, provider_origin_epoch = (long?)null,
                pixel_visibility_verified = false, business_completion_verified = false,
                timestamp_semantics = "callback_arrival_and_validation_only_not_provider_change_time",
                commit_semantics = "reservation_before_stop_may_finish_existing_write_after_stop_request"
            });
            channel.MarkJournalResult(success);
            if (!success) throw new Gap("property_event_journal_failed", true);
        }
    }

    private void Capture(AutomationElement root, Trigger trigger)
    {
        Ready before = target.ValidateCapture();
        long uiaStart = Stopwatch.GetTimestamp();
        var nodes = new List<object>();
        var traversal = new Queue<(AutomationElement Node, int Depth)>();
        traversal.Enqueue((root, 0));
        int seen = 0;
        bool truncated = false;
        while (traversal.Count != 0 && seen < 250)
        {
            if (cancel.IsCancellationRequested) throw new Gap("collector_stopping");
            var item = traversal.Dequeue();
            seen++;
            var current = item.Node.Current;
            if (current.ProcessId != before.ProcessId) continue;
            string? value = null;
            if (!current.IsPassword && item.Node.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
                value = Limit(((ValuePattern)pattern).Current.Value, 512);
            var bounds = current.BoundingRectangle;
            object? rectangle = bounds.IsEmpty || !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y)
                || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height)
                ? null : new { x = bounds.X, y = bounds.Y, width = bounds.Width, height = bounds.Height };
            nodes.Add(new { automation_id = Limit(current.AutomationId, 160), name = Limit(current.Name, 512),
                control_type = current.ControlType.ProgrammaticName, value, depth = item.Depth,
                is_offscreen = current.IsOffscreen, is_enabled = current.IsEnabled,
                is_password = current.IsPassword, bounding_rect_screen = rectangle });
            if (item.Depth >= 16) { truncated = true; continue; }
            var child = TreeWalker.ControlViewWalker.GetFirstChild(item.Node);
            while (child != null)
            {
                if (seen + traversal.Count >= 250) { truncated = true; break; }
                traversal.Enqueue((child, item.Depth + 1));
                child = TreeWalker.ControlViewWalker.GetNextSibling(child);
            }
        }
        if (traversal.Count != 0) truncated = true;
        long uiaEnd = Stopwatch.GetTimestamp();
        if (cancel.IsCancellationRequested) throw new Gap("collector_stopping");
        target.ValidateCapture();
        long frameStart = Stopwatch.GetTimestamp();
        string frameUtc = DateTimeOffset.UtcNow.ToString("O");
        using Bitmap bitmap = Native.CaptureClient(before.Window);
        long frameEnd = Stopwatch.GetTimestamp();
        if (cancel.IsCancellationRequested) throw new Gap("collector_stopping");
        if (Native.LooksUniform(bitmap)) throw new Gap("frame_blank_or_uniform");
        Ready after = target.ValidateCapture();
        var postDecision = CapturePolicy.Evaluate(before.Control(), after.Control(), after.Control(), cancel.IsCancellationRequested);
        if (!postDecision.Allowed) throw new Gap(postDecision.Reason, postDecision.StopRun);
        // No screenshot/UIA body is committed until the after-check accepts the same control epoch.
        long frameNumber = Interlocked.Read(ref frameCount) + 1;
        string relative = "frames/frame-" + frameNumber.ToString("D6", CultureInfo.InvariantCulture) + ".png";
        string full = Path.Combine(options.Output, relative.Replace('/', Path.DirectorySeparatorChar));
        using var bytes = new MemoryStream();
        bitmap.Save(bytes, ImageFormat.Png);
        var png = bytes.ToArray();
        // Recheck immediately before disk commit, including time spent encoding.
        if (cancel.IsCancellationRequested) throw new Gap("collector_stopping");
        Ready commit = target.ValidateCapture();
        var commitDecision = CapturePolicy.Evaluate(before.Control(), after.Control(), commit.Control(), cancel.IsCancellationRequested);
        if (!commitDecision.Allowed) throw new Gap(commitDecision.Reason, commitDecision.StopRun);
        string partial = full + ".partial";
        bool committed = false;
        try
        {
        File.WriteAllBytes(partial, png);
        File.Move(partial, full);
        bool logged = log.Write("snapshot", trigger.Reason, new { relative_frame_path = relative,
            capture_start_ticks = frameStart, capture_end_ticks = frameEnd, capture_start_utc = frameUtc,
            uia_start_ticks = uiaStart, uia_end_ticks = uiaEnd, trigger_callback_ticks = trigger.CallbackTicks,
            control_epoch = before.ControlEpoch, sha256 = Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant(),
            width = bitmap.Width, height = bitmap.Height, backend = "PrintWindow_PW_CLIENTONLY",
            elements = nodes, uia_truncated = truncated, uia_and_frame_atomic = false,
            event_callbacks_coalesced_total = Interlocked.Read(ref coalesced), queue_requests_dropped_total = Interlocked.Read(ref dropped) });
        if (!logged) throw new Gap("snapshot_journal_write_failed", true);
        committed = true;
        Interlocked.Increment(ref frameCount);
        Interlocked.Increment(ref uiaCount);
        }
        finally
        {
            // Recover ordinary write failures; a crash can still leave an orphan to be audited offline.
            if (!committed)
            {
                try { if (File.Exists(partial)) File.Delete(partial); } catch (IOException) { }
                try { if (File.Exists(full)) File.Delete(full); } catch (IOException) { }
            }
        }
    }
    private static string Limit(string value, int length) => value.Length > length ? value[..length] : value;
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int count);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PrintWindow(nint hwnd, nint hdc, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetProcessDpiAwarenessContext(nint value);
    internal static string Title(nint hwnd) { var b = new StringBuilder(256); GetWindowText(hwnd, b, b.Capacity); return b.ToString(); }
    internal static Bitmap CaptureClient(nint hwnd)
    {
        if (!GetClientRect(hwnd, out var r)) throw new Gap("window_dimensions_unavailable");
        int width = r.Right - r.Left, height = r.Bottom - r.Top;
        if (width <= 0 || height <= 0 || width > 4096 || height > 4096) throw new Gap("window_dimensions_out_of_range");
        // GDI rendering does not promise meaningful alpha; RGB avoids transparent PNG output.
        var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(Color.Magenta);
            nint hdc = graphics.GetHdc();
            bool success;
            try { success = PrintWindow(hwnd, hdc, 1); }
            finally { graphics.ReleaseHdc(hdc); }
            if (!success) throw new Gap("printwindow_failed");
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }
    internal static bool LooksUniform(Bitmap bitmap)
    {
        // Conservative diagnostic only: sampled uniform frames are rejected, not treated as proof of redaction.
        var colors = new HashSet<int>();
        for (int y = 0; y < 12; y++)
            for (int x = 0; x < 12; x++)
            {
                colors.Add(bitmap.GetPixel((bitmap.Width - 1) * x / 11, (bitmap.Height - 1) * y / 11).ToArgb());
                if (colors.Count > 1) return false;
            }
        return true;
    }
}

internal static class Program
{
    private static int interrupted;
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help"))
        {
            Console.WriteLine("Amber.Collector --fixture-path <absolute Amber.SyntheticDesk.exe> --expected-sha256 <64hex> --output <new absolute directory> [--seconds 60] [--mode hybrid|heartbeat|event] [--auto] [--notice-events]");
            return args.Length == 0 ? 2 : 0;
        }
        if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("Windows only; no capture performed."); return 2; }
        try { return Run(Options.Parse(args)); }
        catch (Exception error) { Console.Error.WriteLine(error.GetType().Name + ": " + error.Message); return 2; }
    }
    private static int Run(Options options)
    {
        Directory.CreateDirectory(options.Output);
        string fixtureDir = Path.Combine(options.Output, "fixture");
        Directory.CreateDirectory(fixtureDir);
        string session = Guid.NewGuid().ToString("N");
        using var log = new JsonLog(Path.Combine(options.Output, "observations.jsonl"), session);
        Process? fixture = null;
        Observer? observer = null;
        string result = "startup_failed";
        string? endDetail = null;
        string? failure = null;
        bool workerStopped = true;
        long start = Stopwatch.GetTimestamp();
        ConsoleCancelEventHandler cancelHandler = (_, e) => { e.Cancel = true; Interlocked.Exchange(ref interrupted, 1); };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            Native.SetProcessDpiAwarenessContext(new nint(-4));
            var launch = new ProcessStartInfo(options.Fixture) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(options.Fixture)! };
            foreach (string part in new[] { "--session", session, "--output", fixtureDir, "--duration", Math.Min(600, options.Seconds + 5).ToString(CultureInfo.InvariantCulture) })
                launch.ArgumentList.Add(part);
            if (options.Auto) launch.ArgumentList.Add("--auto");
            fixture = Process.Start(launch) ?? throw new InvalidOperationException("Could not start fixture");
            log.FixturePid = fixture.Id;
            log.Write("run_start", "startup", new { requested_seconds = options.Seconds, mode = options.Mode,
                fixture_sha256 = options.Sha256, scope = "newly_launched_synthetic_fixture_only",
                auto_scenario = options.Auto, notice_events_enabled = options.NoticeEvents, heartbeat_ms = 1000, watchdog_ms = 5000,
                input_hook = "none", reads_truth = false, reads_instrumented_input = false,
                limitations = new[] { "PrintWindow is cooperative window rendering, not Windows.Graphics.Capture", "UIA and PNG acquisition are sequential, not atomic", "No OCR or desktop-wide input capture" } });
            var target = new Target(fixture, Path.Combine(fixtureDir, "fixture-ready.json"), session);
            Ready? ready = null;
            long readyDeadline = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
            while (Stopwatch.GetTimestamp() < readyDeadline && Volatile.Read(ref interrupted) == 0)
            {
                try { ready = target.Read(bind: true); break; }
                catch (Gap gap) when (!gap.EndRun) { Thread.Sleep(50); }
            }
            if (ready == null) throw new InvalidOperationException("Fixture ready handshake timed out or interrupted");
            log.Window = ready.Window;
            observer = new Observer(target, log, options);
            observer.Start();
            start = Stopwatch.GetTimestamp();
            long nextHeartbeat = start + Stopwatch.Frequency;
            result = "duration_reached";
            while ((Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency < options.Seconds)
            {
                if (Volatile.Read(ref interrupted) != 0) { result = "interrupted"; break; }
                if (log.LastFailure != null) { failure = log.LastFailure; result = "journal_failed"; break; }
                if (observer.TerminationCode is string workerEnd)
                {
                    var termination = RunOutcomePolicy.FromEndRunGap(workerEnd);
                    result = termination.EndReason; endDetail = termination.Detail; failure = termination.Failure;
                    break;
                }
                if (observer.Fatal != null) { failure = observer.Fatal; result = "worker_failed"; break; }
                if (fixture.HasExited)
                {
                    // Read the final contract: exit code zero alone does not
                    // establish an expected fixture shutdown.
                    target.Read();
                    throw new Gap("fixture_exited", true);
                }
                long now = Stopwatch.GetTimestamp();
                long busy = observer.ActiveSince;
                if (busy != 0 && (now - busy) / (double)Stopwatch.Frequency > 5)
                {
                    failure = "native_or_uia_watchdog_timeout"; result = "watchdog_stopped";
                    log.Write("gap", "watchdog", new { reason = failure, content_committed = false, action = "stop_owned_fixture_and_bounded_worker_shutdown" });
                    break;
                }
                if (now >= nextHeartbeat)
                {
                    Ready control = target.Read();
                    if (control.Status is "done" or "stopped")
                    { result = "fixture_finished"; endDetail = "observed_control_" + control.Status; break; }
                    // Missed heartbeat slots are not replayed in a burst.
                    long skipped = Math.Max(0, (now - nextHeartbeat) / Stopwatch.Frequency);
                    if (skipped > 0) log.Write("gap", "heartbeat", new { reason = "heartbeat_slots_missed", count = skipped });
                    nextHeartbeat = now + Stopwatch.Frequency;
                    if (options.Mode != "event") observer.Enqueue("heartbeat");
                }
                Thread.Sleep(25);
            }
        }
        catch (Gap gap) when (gap.EndRun && observer != null)
        {
            var termination = RunOutcomePolicy.FromEndRunGap(gap.Code);
            result = termination.EndReason; endDetail = termination.Detail; failure = termination.Failure;
            log.Write(failure == null ? "fixture_end" : "run_error", "exception", new { reason = endDetail });
        }
        catch (Exception error)
        {
            failure = error is Gap gap ? gap.Code : error.GetType().Name;
            result = observer == null ? "startup_failed" : "run_failed";
            log.Write("run_error", "exception", new { reason = failure });
        }
        finally
        {
            observer?.RequestStop();
            if (observer != null) workerStopped = observer.Join(500);
            if (fixture != null)
            {
                try
                {
                    if (!fixture.HasExited)
                    {
                        fixture.CloseMainWindow();
                        if (!fixture.WaitForExit(1500)) { fixture.Kill(entireProcessTree: true); fixture.WaitForExit(1500); }
                    }
                }
                catch (Exception error) { log.Write("cleanup_error", "shutdown", new { error_type = error.GetType().Name }); }
                fixture.Dispose();
            }
            if (!workerStopped && observer != null) workerStopped = observer.Join(1000);
            if (!workerStopped) { failure ??= "worker_shutdown_timeout"; log.Write("gap", "shutdown", new { reason = "worker_shutdown_timeout", background_thread_abandoned_on_process_exit = true }); }
            Console.CancelKeyPress -= cancelHandler;
        }
        // The deadline or Ctrl+C can win the main-loop race after the worker
        // has detected a terminal fault. Reconcile after bounded join as well.
        if (observer?.TerminationCode is string finalWorkerEnd && finalWorkerEnd != "collector_stopping")
        {
            var termination = RunOutcomePolicy.FromEndRunGap(finalWorkerEnd);
            if (termination.Failure != null)
            {
                failure ??= termination.Failure;
                result = termination.EndReason; endDetail = termination.Detail;
            }
        }
        if (observer?.Fatal is string finalWorkerFatal)
        { failure ??= finalWorkerFatal; if (endDetail == null) { result = "worker_failed"; endDetail = finalWorkerFatal; } }
        failure = RunOutcomePolicy.FailureForRun(observer?.Frames ?? 0, failure, log.LastFailure);
        var summary = new { schema_version = 1, source = "windows_uia_printwindow", session,
            run_end_reason = result, run_end_detail = endDetail, qualified_success = false, failure, worker_stopped = workerStopped,
            elapsed_seconds = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency,
            statistics = observer?.Statistics(), scope = "synthetic_fixture_only",
            not_established = new[] { "General desktop capture completeness", "Windows Graphics Capture compatibility", "RPA or business success", "Production privacy isolation" } };
        log.Write("run_end", "shutdown", summary);
        string summaryPath = Path.Combine(options.Output, "run-summary.json");
        File.WriteAllText(summaryPath, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Console.WriteLine(JsonSerializer.Serialize(summary));
        return RunOutcomePolicy.ExitCode(observer?.Frames ?? 0, failure, log.LastFailure);
    }
}
