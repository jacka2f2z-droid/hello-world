using System;
using System.Collections.Generic;
using System.Linq;

namespace Amber.Collector;

// Pure policy/queue shared with the portable tests. Nothing here reads UIA,
// files, screenshots, input hooks, or fixture truth. Provider origin time and
// origin epoch are unavailable; the observed epoch is only a validation epoch.
internal sealed record NoticeBinding(ControlSnapshot Control, string RuntimeId,
    string AutomationId = "notice_text", string ControlType = "ControlType.Text");
internal sealed record NoticeIdentity(int ProcessId, string RuntimeId, string AutomationId,
    string ControlType, bool IsPassword, bool IsOffscreen, bool InOwnedSubtree);
internal enum EventDrop
{
    Closed, CallbackBusy, WrongProperty, SenderUnavailable, ScopeUnavailable,
    BindingMismatch, SensitiveOrHidden, UnsupportedType, ValueTooLong,
    InvalidTiming, ValidationTooSlow, ControlRejected, EpochChanged,
    QueueFull, ExpiredBeforeCommit, ClosedBeforeCommit, DiscardedOnClose,
    JournalWriteFailed
}
internal sealed record NoticeEvidence(long ReceiptId, long SubscriptionGeneration,
    long CallbackArrivalTicks, string CallbackArrivalUtc, long ValidationStartTicks,
    long ValidationEndTicks, long EnqueuedTicks, long MonoFrequency,
    ControlSnapshot ValidatedControl, string RuntimeId, string AutomationId,
    string Property, string Value);

internal sealed class EventEvidenceChannel
{
    public const string AllowedProperty = "AutomationElementIdentifiers.NameProperty";
    public const int MaxValueChars = 512;
    public const int DefaultCapacity = 128;
    public const int MaxValidationMs = 250;
    public const int MaxAgeMs = 1000;
    private readonly object gate = new();
    private readonly Queue<NoticeEvidence> queue = new();
    private readonly Dictionary<EventDrop, long> drops = Enum.GetValues<EventDrop>().ToDictionary(x => x, _ => 0L);
    private readonly NoticeBinding binding;
    private readonly long frequency;
    private readonly int capacity;
    private readonly long generation;
    private bool accepting = true;
    private long received, accepted, reserved, written;

    public EventEvidenceChannel(NoticeBinding binding, long frequency, int capacity = DefaultCapacity,
        long generation = 1)
    {
        if (frequency <= 0 || capacity < 1 || capacity > DefaultCapacity || generation < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        if (!CapturePolicy.Evaluate(binding.Control, binding.Control, binding.Control, false).Allowed
            || binding.RuntimeId.Length is < 1 or > 256 || binding.AutomationId != "notice_text"
            || binding.ControlType != "ControlType.Text") throw new ArgumentException("Invalid notice binding");
        this.binding = binding; this.frequency = frequency; this.capacity = capacity; this.generation = generation;
    }

    public bool IsAccepting { get { lock (gate) return accepting; } }
    public void Reject(EventDrop reason) { lock (gate) drops[reason]++; }

    public bool Offer(ControlSnapshot before, ControlSnapshot after, NoticeIdentity sender,
        string property, object? rawValue, long callbackTicks, string callbackUtc,
        long validationStart, long validationEnd, long now, long subscriptionGeneration)
    {
        lock (gate)
        {
            received++;
            bool Deny(EventDrop reason) { drops[reason]++; return false; }
            if (!accepting) return Deny(EventDrop.Closed);
            if (subscriptionGeneration != generation) return Deny(EventDrop.BindingMismatch);
            if (property != AllowedProperty) return Deny(EventDrop.WrongProperty);
            if (!SameOwnedIdentity(binding.Control, before) || !SameOwnedIdentity(binding.Control, after)
                || sender.ProcessId != before.ProcessId || sender.RuntimeId != binding.RuntimeId
                || sender.AutomationId != binding.AutomationId || sender.ControlType != binding.ControlType
                || !sender.InOwnedSubtree) return Deny(EventDrop.BindingMismatch);
            if (sender.IsPassword || sender.IsOffscreen) return Deny(EventDrop.SensitiveOrHidden);
            if (before.ControlEpoch != after.ControlEpoch) return Deny(EventDrop.EpochChanged);
            if (!CapturePolicy.Evaluate(before, after, after, false).Allowed) return Deny(EventDrop.ControlRejected);
            if (callbackTicks <= 0 || callbackTicks > validationStart || validationStart > validationEnd
                || validationEnd > now || string.IsNullOrEmpty(callbackUtc)) return Deny(EventDrop.InvalidTiming);
            if ((now - callbackTicks) / (double)frequency > MaxValidationMs / 1000.0)
                return Deny(EventDrop.ValidationTooSlow);
            // Never call ToString on arbitrary provider objects. Reject oversized
            // values instead of truncating a possibly meaningful state boundary.
            if (rawValue is not string value) return Deny(EventDrop.UnsupportedType);
            if (value.Length > MaxValueChars) return Deny(EventDrop.ValueTooLong);
            if (queue.Count == capacity) return Deny(EventDrop.QueueFull);
            var evidence = new NoticeEvidence(++accepted, generation, callbackTicks, callbackUtc,
                validationStart, validationEnd, now, frequency, after, sender.RuntimeId,
                sender.AutomationId, property, value);
            queue.Enqueue(evidence);
            return true;
        }
    }

    public bool TryTake(out NoticeEvidence? evidence)
    {
        lock (gate)
        {
            if (!accepting || queue.Count == 0) { evidence = null; return false; }
            evidence = queue.Dequeue(); return true;
        }
    }

    // This is a commit reservation, not disk IO. Close never waits on a file or
    // UIA call. A reservation made before Close may finish its existing journal
    // write afterwards; the owner joins the worker before writing run_end.
    public bool TryReserveCommit(NoticeEvidence evidence, ControlSnapshot current, long now, bool stopping)
    {
        lock (gate)
        {
            bool Deny(EventDrop reason) { drops[reason]++; return false; }
            if (!accepting || stopping) return Deny(EventDrop.ClosedBeforeCommit);
            if (evidence.SubscriptionGeneration != generation || !SameOwnedIdentity(binding.Control, current))
                return Deny(EventDrop.BindingMismatch);
            if (now < evidence.EnqueuedTicks || now < evidence.CallbackArrivalTicks)
                return Deny(EventDrop.InvalidTiming);
            if ((now - evidence.CallbackArrivalTicks) / (double)frequency > MaxAgeMs / 1000.0)
                return Deny(EventDrop.ExpiredBeforeCommit);
            if (current.ControlEpoch != evidence.ValidatedControl.ControlEpoch) return Deny(EventDrop.EpochChanged);
            if (!CapturePolicy.Evaluate(evidence.ValidatedControl, current, current, false).Allowed)
                return Deny(EventDrop.ControlRejected);
            reserved++; return true;
        }
    }

    public void MarkJournalResult(bool success)
    {
        lock (gate) { if (success) written++; else drops[EventDrop.JournalWriteFailed]++; }
    }
    public void Close()
    {
        lock (gate)
        {
            if (!accepting) return;
            accepting = false;
            drops[EventDrop.DiscardedOnClose] += queue.Count;
            queue.Clear();
        }
    }
    public object Statistics()
    {
        lock (gate) return new {
            scope = "single_owned_synthetic_notice_name_only", subscription_generation = generation,
            queue_capacity = capacity, pending = queue.Count, accepting,
            max_value_chars = MaxValueChars, max_validation_ms = MaxValidationMs, max_age_ms = MaxAgeMs,
            offer_attempts = received, accepted, commit_reservations = reserved, journaled = written,
            drops = drops.ToDictionary(x => x.Key.ToString(), x => x.Value),
            provider_origin_time_known = false, provider_origin_epoch_known = false,
            event_delivery_completeness_established = false
        };
    }
    private static bool SameOwnedIdentity(ControlSnapshot left, ControlSnapshot right) =>
        left.Session == right.Session && left.ProcessId == right.ProcessId
        && left.WindowHandle == right.WindowHandle && left.Title == right.Title;
}
