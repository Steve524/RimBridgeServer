using System;
using System.Collections.Generic;

namespace RimBridgeServer.Core;

public sealed class BridgeLogEntry
{
    public long Sequence { get; set; }

    public string EntryId { get; set; } = string.Empty;

    public string Level { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;

    public string StackTrace { get; set; } = string.Empty;

    public string Source { get; set; } = string.Empty;

    public string OperationId { get; set; } = string.Empty;

    public string CapabilityId { get; set; } = string.Empty;

    public string ParentOperationId { get; set; } = string.Empty;

    public string RootOperationId { get; set; } = string.Empty;

    public string ScriptStatementId { get; set; } = string.Empty;

    public string ScriptStepId { get; set; } = string.Empty;

    public string ScriptCall { get; set; } = string.Empty;

    public DateTimeOffset FirstSeenAtUtc { get; set; }

    public DateTimeOffset TimestampUtc { get; set; }

    public int RepeatCount { get; set; } = 1;
}

public sealed class LogJournal
{
    private static readonly Dictionary<string, int> LevelPriority = new(StringComparer.OrdinalIgnoreCase)
    {
        ["trace"] = 0,
        ["debug"] = 1,
        ["info"] = 2,
        ["warning"] = 3,
        ["error"] = 4,
        ["fatal"] = 5
    };

    private static readonly string ProcessSalt = Guid.NewGuid().ToString("N").Substring(0, 6);
    private static long _nextGlobalEntryId;
    private readonly object _gate = new();
    private readonly BridgeLogEntry[] _entriesRing;
    private int _entriesHead;
    private int _entriesCount;
    private readonly int _maxEntries;
    private readonly int _collapseWindowMs;
    private long _nextSequence = 1;

    public LogJournal(int maxEntries = 2000, int collapseWindowMs = 2000)
    {
        if (maxEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEntries));
        if (collapseWindowMs < 0)
            throw new ArgumentOutOfRangeException(nameof(collapseWindowMs));

        _maxEntries = maxEntries;
        _entriesRing = new BridgeLogEntry[maxEntries];
        _collapseWindowMs = collapseWindowMs;
    }

    public event Action<BridgeLogEntry> EntryRecorded;

    public int MaxEntries => _maxEntries;

    public int EntryCount
    {
        get
        {
            lock (_gate)
            {
                return _entriesCount;
            }
        }
    }

    public long LatestSequence
    {
        get
        {
            lock (_gate)
            {
                return _nextSequence - 1;
            }
        }
    }

    public BridgeLogEntry Record(
        string level,
        string message,
        string stackTrace = null,
        string source = null,
        DateTimeOffset? timestampUtc = null,
        OperationContextSnapshot operationContext = null)
    {
        var recordedAtUtc = timestampUtc ?? DateTimeOffset.UtcNow;
        var context = operationContext ?? OperationContext.Capture();
        var entry = new BridgeLogEntry
        {
            Sequence = 0,
            EntryId = string.Empty,
            Level = NormalizeLevel(level),
            Message = message ?? string.Empty,
            StackTrace = stackTrace ?? string.Empty,
            Source = source ?? string.Empty,
            OperationId = context?.OperationId ?? string.Empty,
            CapabilityId = context?.CapabilityId ?? string.Empty,
            ParentOperationId = context?.ParentOperationId ?? string.Empty,
            RootOperationId = context?.RootOperationId ?? string.Empty,
            ScriptStatementId = context?.ScriptStatementId ?? string.Empty,
            ScriptStepId = context?.ScriptStepId ?? string.Empty,
            ScriptCall = context?.ScriptCall ?? string.Empty,
            FirstSeenAtUtc = recordedAtUtc,
            TimestampUtc = recordedAtUtc
        };

        Action<BridgeLogEntry> handler;
        BridgeLogEntry snapshot;
        lock (_gate)
        {
            if (_entriesCount > 0 && ShouldCollapse(_entriesRing[_entriesHead], entry))
            {
                var head = _entriesRing[_entriesHead];
                head.TimestampUtc = entry.TimestampUtc;
                head.RepeatCount++;
                head.Sequence = _nextSequence++;
                snapshot = Clone(head);
            }
            else
            {
                entry.EntryId = "log_" + ProcessSalt + "_" + System.Threading.Interlocked.Increment(ref _nextGlobalEntryId).ToString(System.Globalization.CultureInfo.InvariantCulture);
                entry.Sequence = _nextSequence++;
                if (_entriesCount == 0)
                {
                    _entriesHead = 0;
                    _entriesRing[0] = entry;
                    _entriesCount = 1;
                }
                else
                {
                    _entriesHead++;
                    if (_entriesHead == _maxEntries)
                        _entriesHead = 0;
                    _entriesRing[_entriesHead] = entry;
                    if (_entriesCount < _maxEntries)
                        _entriesCount++;
                }

                snapshot = Clone(entry);
            }

            handler = EntryRecorded;
        }

        if (handler != null)
            handler.Invoke(Clone(snapshot));
        return snapshot;
    }

    public IReadOnlyList<BridgeLogEntry> GetEntries(
        int limit = 50,
        string minimumLevel = null,
        long afterSequence = 0,
        string operationId = null,
        string rootOperationId = null,
        string capabilityId = null,
        bool oldestFirst = false)
    {
        if (limit <= 0)
            return [];

        var hasMinLevel = !string.IsNullOrWhiteSpace(minimumLevel);
        var threshold = hasMinLevel ? GetPriority(minimumLevel) : 0;
        var hasOperationId = !string.IsNullOrWhiteSpace(operationId);
        var hasRootOperationId = !string.IsNullOrWhiteSpace(rootOperationId);
        var hasCapabilityId = !string.IsNullOrWhiteSpace(capabilityId);

        lock (_gate)
        {
            var result = new List<BridgeLogEntry>(Math.Min(limit, _entriesCount));
            if (oldestFirst)
            {
                var oldestIdx = _entriesHead - (_entriesCount - 1);
                if (oldestIdx < 0)
                    oldestIdx += _maxEntries;

                for (var i = 0; i < _entriesCount && result.Count < limit; i++)
                {
                    var idx = oldestIdx + i;
                    if (idx >= _maxEntries)
                        idx -= _maxEntries;
                    var entry = _entriesRing[idx];

                    if (afterSequence > 0 && entry.Sequence <= afterSequence)
                        continue;
                    if (hasMinLevel && GetPriority(entry.Level) < threshold)
                        continue;
                    if (hasOperationId && !string.Equals(entry.OperationId, operationId, StringComparison.Ordinal))
                        continue;
                    if (hasRootOperationId && !string.Equals(entry.RootOperationId, rootOperationId, StringComparison.Ordinal))
                        continue;
                    if (hasCapabilityId && !string.Equals(entry.CapabilityId, capabilityId, StringComparison.Ordinal))
                        continue;

                    result.Add(Clone(entry));
                }

                return result;
            }

            for (var i = 0; i < _entriesCount && result.Count < limit; i++)
            {
                var idx = _entriesHead - i;
                if (idx < 0)
                    idx += _maxEntries;
                var entry = _entriesRing[idx];

                if (afterSequence > 0 && entry.Sequence <= afterSequence)
                    break;
                if (hasMinLevel && GetPriority(entry.Level) < threshold)
                    continue;
                if (hasOperationId && !string.Equals(entry.OperationId, operationId, StringComparison.Ordinal))
                    continue;
                if (hasRootOperationId && !string.Equals(entry.RootOperationId, rootOperationId, StringComparison.Ordinal))
                    continue;
                if (hasCapabilityId && !string.Equals(entry.CapabilityId, capabilityId, StringComparison.Ordinal))
                    continue;

                result.Add(Clone(entry));
            }

            return result;
        }
    }

    private static string NormalizeLevel(string level)
    {
        if (string.IsNullOrWhiteSpace(level))
            return "info";

        return level switch
        {
            "trace" => "trace",
            "debug" => "debug",
            "info" => "info",
            "warning" => "warning",
            "error" => "error",
            "fatal" => "fatal",
            _ => level.Trim().ToLowerInvariant()
        };
    }

    private static int GetPriority(string level)
    {
        if (string.IsNullOrWhiteSpace(level))
            return 2;

        return LevelPriority.TryGetValue(level, out var priority)
            ? priority
            : LevelPriority.TryGetValue(level.Trim(), out priority)
                ? priority
                : 2;
    }

    private bool ShouldCollapse(BridgeLogEntry existing, BridgeLogEntry candidate)
    {
        return string.Equals(existing.Level, candidate.Level, StringComparison.Ordinal)
            && string.Equals(existing.Message, candidate.Message, StringComparison.Ordinal)
            && string.Equals(existing.StackTrace, candidate.StackTrace, StringComparison.Ordinal)
            && string.Equals(existing.Source, candidate.Source, StringComparison.Ordinal)
            && string.Equals(existing.OperationId, candidate.OperationId, StringComparison.Ordinal)
            && string.Equals(existing.CapabilityId, candidate.CapabilityId, StringComparison.Ordinal)
            && string.Equals(existing.ParentOperationId, candidate.ParentOperationId, StringComparison.Ordinal)
            && string.Equals(existing.RootOperationId, candidate.RootOperationId, StringComparison.Ordinal)
            && string.Equals(existing.ScriptStatementId, candidate.ScriptStatementId, StringComparison.Ordinal)
            && string.Equals(existing.ScriptStepId, candidate.ScriptStepId, StringComparison.Ordinal)
            && string.Equals(existing.ScriptCall, candidate.ScriptCall, StringComparison.Ordinal)
            && (candidate.TimestampUtc - existing.TimestampUtc).TotalMilliseconds <= _collapseWindowMs;
    }

    private static BridgeLogEntry Clone(BridgeLogEntry entry)
    {
        return new BridgeLogEntry
        {
            Sequence = entry.Sequence,
            EntryId = entry.EntryId,
            Level = entry.Level,
            Message = entry.Message,
            StackTrace = entry.StackTrace,
            Source = entry.Source,
            OperationId = entry.OperationId,
            CapabilityId = entry.CapabilityId,
            ParentOperationId = entry.ParentOperationId,
            RootOperationId = entry.RootOperationId,
            ScriptStatementId = entry.ScriptStatementId,
            ScriptStepId = entry.ScriptStepId,
            ScriptCall = entry.ScriptCall,
            FirstSeenAtUtc = entry.FirstSeenAtUtc,
            TimestampUtc = entry.TimestampUtc,
            RepeatCount = entry.RepeatCount
        };
    }
}
