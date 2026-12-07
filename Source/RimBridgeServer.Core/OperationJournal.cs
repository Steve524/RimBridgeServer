using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using RimBridgeServer.Contracts;

namespace RimBridgeServer.Core;

public sealed class OperationEventRecord
{
    public long Sequence { get; set; }

    public string EventId { get; set; } = string.Empty;

    public string EventType { get; set; } = string.Empty;

    public string OperationId { get; set; } = string.Empty;

    public string CapabilityId { get; set; } = string.Empty;

    public OperationStatus Status { get; set; }

    public bool Success { get; set; }

    public DateTimeOffset TimestampUtc { get; set; }

    public string ErrorCode { get; set; } = string.Empty;

    public string ErrorMessage { get; set; } = string.Empty;

    public bool HasResult { get; set; }

    public bool ResultWasTruncated { get; set; }

    public int WarningCount { get; set; }

    public Dictionary<string, object> Metadata { get; set; } = [];
}

public sealed class OperationJournal
{
    private sealed class OperationRecord
    {
        public OperationEnvelope Summary { get; set; }

        public object RetainedResult { get; set; }

        public bool ResultWasTruncated { get; set; }

        public DateTimeOffset? RetainedAtUtc { get; set; }

        public LinkedListNode<string> OperationOrderNode { get; set; }

        public LinkedListNode<string> RetainedResultOrderNode { get; set; }
    }

    private sealed class SnapshotContext
    {
        public SnapshotContext(int maxDepth, int maxCollectionItems, int maxStringLength)
        {
            MaxDepth = maxDepth;
            MaxCollectionItems = maxCollectionItems;
            MaxStringLength = maxStringLength;
        }

        public int MaxDepth { get; }

        public int MaxCollectionItems { get; }

        public int MaxStringLength { get; }

        public bool Truncated { get; set; }

        private HashSet<object> _path;

        public HashSet<object> Path => _path ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
    }

    private readonly struct PropertyGetter
    {
        public readonly string Name;
        public readonly Func<object, object> Get;

        public PropertyGetter(string name, Func<object, object> get)
        {
            Name = name;
            Get = get;
        }
    }

    private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceEqualityComparer Instance = new();

        public new bool Equals(object x, object y)
        {
            return ReferenceEquals(x, y);
        }

        public int GetHashCode(object obj)
        {
            return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }
    }

    private static readonly ConcurrentDictionary<Type, PropertyGetter[]> ReadablePropertiesCache = new();
    private static readonly string ProcessSalt = Guid.NewGuid().ToString("N").Substring(0, 6);
    private static long _nextGlobalEventId;

    private readonly object _gate = new();
    private readonly Dictionary<string, OperationRecord> _operationsById = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _operationOrder = new();
    private readonly LinkedList<string> _retainedResultOrder = new();
    private readonly OperationEventRecord[] _eventsRing;
    private int _eventsHead;
    private int _eventsCount;
    private readonly int _maxOperations;
    private readonly int _maxEvents;
    private readonly int _maxRetainedResults;
    private readonly int _maxSnapshotDepth;
    private readonly int _maxSnapshotCollectionItems;
    private readonly int _maxSnapshotStringLength;
    private long _nextEventSequence = 1;

    public OperationJournal(
        int maxOperations = 1000,
        int maxEvents = 5000,
        int maxRetainedResults = 50,
        int maxSnapshotDepth = 6,
        int maxSnapshotCollectionItems = 64,
        int maxSnapshotStringLength = 1024)
    {
        if (maxOperations <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxOperations));
        if (maxEvents <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEvents));
        if (maxRetainedResults <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRetainedResults));
        if (maxSnapshotDepth <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxSnapshotDepth));
        if (maxSnapshotCollectionItems <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxSnapshotCollectionItems));
        if (maxSnapshotStringLength <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxSnapshotStringLength));

        _maxOperations = maxOperations;
        _maxEvents = maxEvents;
        _eventsRing = new OperationEventRecord[maxEvents];
        _maxRetainedResults = maxRetainedResults;
        _maxSnapshotDepth = maxSnapshotDepth;
        _maxSnapshotCollectionItems = maxSnapshotCollectionItems;
        _maxSnapshotStringLength = maxSnapshotStringLength;
    }

    public event Action<OperationEventRecord> EventPublished;

    public int MaxOperations => _maxOperations;

    public int MaxEvents => _maxEvents;

    public int MaxRetainedResults => _maxRetainedResults;

    public int OperationCount
    {
        get
        {
            lock (_gate)
            {
                return _operationOrder.Count;
            }
        }
    }

    public int EventCount
    {
        get
        {
            lock (_gate)
            {
                return _eventsCount;
            }
        }
    }

    public int RetainedResultCount
    {
        get
        {
            lock (_gate)
            {
                return _retainedResultOrder.Count;
            }
        }
    }

    public long LatestEventSequence
    {
        get
        {
            lock (_gate)
            {
                return _nextEventSequence - 1;
            }
        }
    }

    public OperationEnvelope RecordStarted(string operationId, string capabilityId, IDictionary<string, object> metadata = null, DateTimeOffset? startedAtUtc = null)
    {
        return RecordStartedCore(operationId, capabilityId, metadata, startedAtUtc, returnEnvelope: true);
    }

    internal void RecordStartedNoReturn(string operationId, string capabilityId, IDictionary<string, object> metadata = null, DateTimeOffset? startedAtUtc = null)
    {
        RecordStartedCore(operationId, capabilityId, metadata, startedAtUtc, returnEnvelope: false);
    }

    private OperationEnvelope RecordStartedCore(string operationId, string capabilityId, IDictionary<string, object> metadata, DateTimeOffset? startedAtUtc, bool returnEnvelope)
    {
        if (string.IsNullOrWhiteSpace(operationId))
            throw new ArgumentException("An operation id is required.", nameof(operationId));
        if (string.IsNullOrWhiteSpace(capabilityId))
            throw new ArgumentException("A capability id is required.", nameof(capabilityId));

        var summary = new OperationEnvelope
        {
            OperationId = operationId,
            CapabilityId = capabilityId,
            Status = OperationStatus.Running,
            Success = false,
            StartedAtUtc = startedAtUtc ?? DateTimeOffset.UtcNow,
            Metadata = metadata != null
                ? new Dictionary<string, object>(metadata, StringComparer.Ordinal)
                : []
        };

        OperationEventRecord eventRecord;
        Action<OperationEventRecord> handler;
        OperationEnvelope stored = null;
        lock (_gate)
        {
            var record = MergeWithExisting(summary, precomputedSnapshot: null, snapshotTruncated: false, hasSnapshot: false);
            _operationsById[summary.OperationId] = record;
            PromoteOperation(summary.OperationId, record);
            TrimOperations();
            var seq = _nextEventSequence++;
            eventRecord = CreateEvent("operation.started", record.Summary, seq);
            AppendEventLocked(eventRecord);
            handler = EventPublished;
            if (returnEnvelope)
                stored = HydrateEnvelope(record, includeResult: false);
        }

        if (handler != null)
            handler.Invoke(CloneEvent(eventRecord));
        return stored;
    }

    public OperationEnvelope RecordCompleted(OperationEnvelope envelope)
    {
        return RecordCompletedCore(envelope, returnEnvelope: true);
    }

    internal void RecordCompletedNoReturn(OperationEnvelope envelope)
    {
        RecordCompletedCore(envelope, returnEnvelope: false);
    }

    private OperationEnvelope RecordCompletedCore(OperationEnvelope envelope, bool returnEnvelope)
    {
        if (envelope == null)
            throw new ArgumentNullException(nameof(envelope));

        object precomputedSnapshot = null;
        var snapshotTruncated = false;
        var hasSnapshot = envelope.Result != null;
        if (hasSnapshot)
        {
            // Snapshot outside _gate so reflection/traversal never stalls concurrent readers or writers.
            var snapshotContext = new SnapshotContext(_maxSnapshotDepth, _maxSnapshotCollectionItems, _maxSnapshotStringLength);
            precomputedSnapshot = SnapshotValue(envelope.Result, depth: 0, snapshotContext);
            snapshotTruncated = snapshotContext.Truncated;
        }

        OperationEventRecord eventRecord;
        Action<OperationEventRecord> handler;
        OperationEnvelope stored = null;
        lock (_gate)
        {
            var record = MergeWithExisting(envelope, precomputedSnapshot, snapshotTruncated, hasSnapshot);
            _operationsById[envelope.OperationId] = record;
            PromoteOperation(envelope.OperationId, record);
            TrimOperations();
            var seq = _nextEventSequence++;
            eventRecord = CreateEvent(GetEventType(record.Summary), record.Summary, seq);
            AppendEventLocked(eventRecord);
            handler = EventPublished;
            if (returnEnvelope)
                stored = HydrateEnvelope(record, includeResult: true);
        }

        if (handler != null)
            handler.Invoke(CloneEvent(eventRecord));
        return stored;
    }

    public OperationEnvelope GetOperation(string operationId, bool includeResult = true)
    {
        if (string.IsNullOrWhiteSpace(operationId))
            throw new ArgumentException("An operation id is required.", nameof(operationId));

        lock (_gate)
        {
            return _operationsById.TryGetValue(operationId, out var record)
                ? HydrateEnvelope(record, includeResult)
                : null;
        }
    }

    public IReadOnlyList<OperationEnvelope> GetRecentOperations(int limit = 20, bool includeResults = false)
    {
        if (limit <= 0)
            return [];

        lock (_gate)
        {
            return _operationOrder
                .Take(limit)
                .Select(id => HydrateEnvelope(_operationsById[id], includeResults))
                .ToList();
        }
    }

    public IReadOnlyList<OperationEventRecord> GetRecentEvents(int limit = 50, string eventType = null, long afterSequence = 0, string operationId = null)
    {
        if (limit <= 0)
            return [];

        lock (_gate)
        {
            var result = new List<OperationEventRecord>(Math.Min(limit, _eventsCount));
            var hasEventType = !string.IsNullOrWhiteSpace(eventType);
            var hasOperationId = !string.IsNullOrWhiteSpace(operationId);

            for (var i = 0; i < _eventsCount && result.Count < limit; i++)
            {
                var idx = _eventsHead - i;
                if (idx < 0)
                    idx += _maxEvents;
                var entry = _eventsRing[idx];
                if (afterSequence > 0 && entry.Sequence <= afterSequence)
                    break;
                if (hasEventType && !string.Equals(entry.EventType, eventType, StringComparison.Ordinal))
                    continue;
                if (hasOperationId && !string.Equals(entry.OperationId, operationId, StringComparison.Ordinal))
                    continue;

                result.Add(CloneEvent(entry));
            }

            return result;
        }
    }

    private OperationRecord MergeWithExisting(OperationEnvelope envelope, object precomputedSnapshot, bool snapshotTruncated, bool hasSnapshot)
    {
        var previous = _operationsById.TryGetValue(envelope.OperationId, out var existing)
            ? existing
            : null;

        var summary = envelope.Clone(includeResult: false);
        if (previous?.Summary != null)
        {
            foreach (var pair in previous.Summary.Metadata)
            {
                if (!summary.Metadata.ContainsKey(pair.Key))
                    summary.Metadata[pair.Key] = pair.Value;
            }
        }

        var record = previous ?? new OperationRecord();
        record.Summary = summary;
        UpdateRetainedResult(envelope.OperationId, record, precomputedSnapshot, snapshotTruncated, hasSnapshot);
        record.Summary.HasResult = record.RetainedResult != null;
        record.Summary.ResultWasTruncated = record.ResultWasTruncated;
        return record;
    }

    private void UpdateRetainedResult(string operationId, OperationRecord record, object precomputedSnapshot, bool snapshotTruncated, bool hasSnapshot)
    {
        if (!hasSnapshot)
        {
            ClearRetainedResult(operationId, record);
            return;
        }

        record.RetainedResult = precomputedSnapshot;
        record.ResultWasTruncated = snapshotTruncated;
        record.RetainedAtUtc = DateTimeOffset.UtcNow;
        PromoteRetainedResult(operationId, record);
        TrimRetainedResults();
    }

    private void ClearRetainedResult(string operationId, OperationRecord record)
    {
        record.RetainedResult = null;
        record.ResultWasTruncated = false;
        record.RetainedAtUtc = null;
        if (record.RetainedResultOrderNode != null)
        {
            _retainedResultOrder.Remove(record.RetainedResultOrderNode);
            record.RetainedResultOrderNode = null;
        }
    }

    private void PromoteOperation(string operationId, OperationRecord record)
    {
        if (record.OperationOrderNode != null)
        {
            if (ReferenceEquals(_operationOrder.First, record.OperationOrderNode))
                return;
            _operationOrder.Remove(record.OperationOrderNode);
            _operationOrder.AddFirst(record.OperationOrderNode);
            return;
        }

        record.OperationOrderNode = _operationOrder.AddFirst(operationId);
    }

    private void PromoteRetainedResult(string operationId, OperationRecord record)
    {
        if (record.RetainedResultOrderNode != null)
        {
            if (ReferenceEquals(_retainedResultOrder.First, record.RetainedResultOrderNode))
                return;
            _retainedResultOrder.Remove(record.RetainedResultOrderNode);
            _retainedResultOrder.AddFirst(record.RetainedResultOrderNode);
            return;
        }

        record.RetainedResultOrderNode = _retainedResultOrder.AddFirst(operationId);
    }

    private void TrimOperations()
    {
        while (_operationOrder.Count > _maxOperations)
        {
            var last = _operationOrder.Last;
            var removeId = last.Value;
            _operationOrder.RemoveLast();
            if (_operationsById.TryGetValue(removeId, out var removed))
            {
                removed.OperationOrderNode = null;
                if (removed.RetainedResultOrderNode != null)
                {
                    _retainedResultOrder.Remove(removed.RetainedResultOrderNode);
                    removed.RetainedResultOrderNode = null;
                }
                _operationsById.Remove(removeId);
            }
        }
    }

    private void TrimRetainedResults()
    {
        while (_retainedResultOrder.Count > _maxRetainedResults)
        {
            var last = _retainedResultOrder.Last;
            var removeId = last.Value;
            _retainedResultOrder.RemoveLast();
            if (_operationsById.TryGetValue(removeId, out var record))
            {
                record.RetainedResultOrderNode = null;
                record.RetainedResult = null;
                record.ResultWasTruncated = false;
                record.RetainedAtUtc = null;
                record.Summary.HasResult = false;
                record.Summary.ResultWasTruncated = false;
            }
        }
    }

    private void AppendEventLocked(OperationEventRecord eventRecord)
    {
        if (_eventsCount == 0)
        {
            _eventsHead = 0;
            _eventsRing[0] = eventRecord;
            _eventsCount = 1;
        }
        else
        {
            _eventsHead++;
            if (_eventsHead == _maxEvents)
                _eventsHead = 0;
            _eventsRing[_eventsHead] = eventRecord;
            if (_eventsCount < _maxEvents)
                _eventsCount++;
        }
    }

    private OperationEnvelope HydrateEnvelope(OperationRecord record, bool includeResult)
    {
        var hydrated = record.Summary.Clone(includeResult: false);
        hydrated.HasResult = record.RetainedResult != null;
        hydrated.ResultWasTruncated = record.ResultWasTruncated;
        if (includeResult && record.RetainedResult != null)
            hydrated.Result = CloneSnapshotValue(record.RetainedResult);

        return hydrated;
    }

    private static string GetEventType(OperationEnvelope envelope)
    {
        return envelope.Status switch
        {
            OperationStatus.Completed => "operation.completed",
            OperationStatus.Failed => "operation.failed",
            OperationStatus.Cancelled => "operation.cancelled",
            OperationStatus.TimedOut => "operation.timed_out",
            _ => "operation.updated"
        };
    }

    private static OperationEventRecord CreateEvent(string eventType, OperationEnvelope envelope, long sequence)
    {
        return new OperationEventRecord
        {
            Sequence = sequence,
            EventId = "evt_" + ProcessSalt + "_" + System.Threading.Interlocked.Increment(ref _nextGlobalEventId).ToString(CultureInfo.InvariantCulture),
            EventType = eventType,
            OperationId = envelope.OperationId,
            CapabilityId = envelope.CapabilityId,
            Status = envelope.Status,
            Success = envelope.Success,
            TimestampUtc = envelope.CompletedAtUtc ?? envelope.StartedAtUtc,
            ErrorCode = envelope.Error?.Code ?? string.Empty,
            ErrorMessage = envelope.Error?.Message ?? string.Empty,
            HasResult = envelope.HasResult,
            ResultWasTruncated = envelope.ResultWasTruncated,
            WarningCount = envelope.Warnings.Count,
            Metadata = new Dictionary<string, object>(envelope.Metadata, StringComparer.Ordinal)
        };
    }

    private static OperationEventRecord CloneEvent(OperationEventRecord eventRecord)
    {
        return new OperationEventRecord
        {
            Sequence = eventRecord.Sequence,
            EventId = eventRecord.EventId,
            EventType = eventRecord.EventType,
            OperationId = eventRecord.OperationId,
            CapabilityId = eventRecord.CapabilityId,
            Status = eventRecord.Status,
            Success = eventRecord.Success,
            TimestampUtc = eventRecord.TimestampUtc,
            ErrorCode = eventRecord.ErrorCode,
            ErrorMessage = eventRecord.ErrorMessage,
            HasResult = eventRecord.HasResult,
            ResultWasTruncated = eventRecord.ResultWasTruncated,
            WarningCount = eventRecord.WarningCount,
            Metadata = new Dictionary<string, object>(eventRecord.Metadata, StringComparer.Ordinal)
        };
    }

    private static object CloneSnapshotValue(object value)
    {
        switch (value)
        {
            case null:
                return null;
            case string:
            case char:
            case bool:
            case byte:
            case sbyte:
            case short:
            case ushort:
            case int:
            case uint:
            case long:
            case ulong:
            case float:
            case double:
            case decimal:
            case DateTime:
            case DateTimeOffset:
            case TimeSpan:
            case Guid:
                return value;
        }

        if (value.GetType().IsEnum)
            return value;

        if (value is IDictionary<string, object> dictionary)
        {
            return dictionary.ToDictionary(
                pair => pair.Key,
                pair => CloneSnapshotValue(pair.Value),
                StringComparer.Ordinal);
        }

        if (value is IEnumerable<object> sequence)
            return sequence.Select(CloneSnapshotValue).ToList();

        return value;
    }

    private static object SnapshotValue(object value, int depth, SnapshotContext context)
    {
        if (value == null)
            return null;

        if (TrySnapshotScalar(value, context, out var scalar))
            return scalar;

        var type = value.GetType();
        if (depth >= context.MaxDepth)
        {
            context.Truncated = true;
            return CreateTruncationMarker("max_depth", type);
        }

        var requiresReferenceTracking = !type.IsValueType;
        if (requiresReferenceTracking && !context.Path.Add(value))
        {
            context.Truncated = true;
            return CreateTruncationMarker("cycle", type);
        }

        try
        {
            if (value is IDictionary dictionary)
                return SnapshotDictionary(dictionary, depth + 1, context);
            if (value is IEnumerable enumerable && value is not string)
                return SnapshotEnumerable(enumerable, depth + 1, context);

            return SnapshotObject(value, depth + 1, context);
        }
        finally
        {
            if (requiresReferenceTracking)
                context.Path.Remove(value);
        }
    }

    private static bool TrySnapshotScalar(object value, SnapshotContext context, out object scalar)
    {
        switch (value)
        {
            case null:
                scalar = null;
                return true;
            case string text:
                if (text.Length > context.MaxStringLength)
                {
                    context.Truncated = true;
                    scalar = text.Substring(0, context.MaxStringLength) + "...";
                    return true;
                }

                scalar = text;
                return true;
            case char:
            case bool:
            case byte:
            case sbyte:
            case short:
            case ushort:
            case int:
            case uint:
            case long:
            case ulong:
            case float:
            case double:
            case decimal:
            case DateTime:
            case DateTimeOffset:
            case TimeSpan:
            case Guid:
                scalar = value;
                return true;
        }

        if (value.GetType().IsEnum)
        {
            scalar = value.ToString();
            return true;
        }

        scalar = null;
        return false;
    }

    private static Dictionary<string, object> SnapshotDictionary(IDictionary dictionary, int depth, SnapshotContext context)
    {
        var snapshot = new Dictionary<string, object>(StringComparer.Ordinal);
        var count = 0;
        foreach (DictionaryEntry entry in dictionary)
        {
            if (count >= context.MaxCollectionItems)
            {
                context.Truncated = true;
                snapshot["$truncated"] = CreateTruncationMarker("item_limit", dictionary.GetType());
                break;
            }

            var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
            snapshot[key] = SnapshotValue(entry.Value, depth, context);
            count++;
        }

        return snapshot;
    }

    private static List<object> SnapshotEnumerable(IEnumerable enumerable, int depth, SnapshotContext context)
    {
        var snapshot = new List<object>();
        var count = 0;
        foreach (var item in enumerable)
        {
            if (count >= context.MaxCollectionItems)
            {
                context.Truncated = true;
                snapshot.Add(CreateTruncationMarker("item_limit", enumerable.GetType()));
                break;
            }

            snapshot.Add(SnapshotValue(item, depth, context));
            count++;
        }

        return snapshot;
    }

    private static PropertyGetter[] CompilePropertyGetters(Type type)
    {
        var props = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(property => property.CanRead && property.GetIndexParameters().Length == 0)
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .ToArray();

        var getters = new PropertyGetter[props.Length];
        for (var i = 0; i < props.Length; i++)
        {
            var prop = props[i];
            Func<object, object> getter;
            try
            {
                var param = Expression.Parameter(typeof(object), "target");
                var cast = Expression.Convert(param, type);
                var access = Expression.Property(cast, prop);
                var box = Expression.Convert(access, typeof(object));
                getter = Expression.Lambda<Func<object, object>>(box, param).Compile();
            }
            catch
            {
                var captured = prop;
                getter = target => captured.GetValue(target);
            }

            getters[i] = new PropertyGetter(prop.Name, getter);
        }

        return getters;
    }

    private static Dictionary<string, object> SnapshotObject(object value, int depth, SnapshotContext context)
    {
        var type = value.GetType();
        var properties = ReadablePropertiesCache.GetOrAdd(type, CompilePropertyGetters);

        var snapshot = new Dictionary<string, object>(Math.Min(properties.Length, context.MaxCollectionItems), StringComparer.Ordinal);
        var count = 0;
        for (var i = 0; i < properties.Length; i++)
        {
            var property = properties[i];
            if (count >= context.MaxCollectionItems)
            {
                context.Truncated = true;
                snapshot["$truncated"] = CreateTruncationMarker("property_limit", type);
                break;
            }

            object propertyValue;
            try
            {
                propertyValue = property.Get(value);
            }
            catch (Exception ex)
            {
                context.Truncated = true;
                propertyValue = CreateTruncationMarker("property_error", ex.GetType());
            }

            snapshot[property.Name] = SnapshotValue(propertyValue, depth, context);
            count++;
        }

        return snapshot;
    }

    private static Dictionary<string, object> CreateTruncationMarker(string reason, Type type)
    {
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["reason"] = reason,
            ["type"] = type?.FullName ?? type?.Name ?? string.Empty
        };
    }
}
