using System;
using System.Collections.Generic;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using RimBridgeServer.Contracts;
using RimBridgeServer.Core;
using Xunit;

namespace RimBridgeServer.Core.Tests;

/// <summary>
/// Property-based and targeted invariant tests covering modified Core structures and fixes.
/// </summary>
public sealed class PropertyInvariantsTests
{
    [Property(MaxTest = 100)]
    public Property OperationJournal_BoundsAndSequenceMonotonicity(PositiveInt opsSeed, PositiveInt capSeed)
    {
        var maxOps = (capSeed.Get % 25) + 1;
        var maxEvents = Math.Max(1, maxOps * 2);
        var maxRetained = Math.Max(1, maxOps / 2);
        var totalOps = (opsSeed.Get % 80) + 1;

        var journal = new OperationJournal(
            maxOperations: maxOps,
            maxEvents: maxEvents,
            maxRetainedResults: maxRetained);

        var seenSequences = new List<long>();
        journal.EventPublished += evt => seenSequences.Add(evt.Sequence);

        for (var i = 0; i < totalOps; i++)
        {
            var opId = $"op_{i}";
            var started = DateTimeOffset.UtcNow;
            journal.RecordStarted(opId, "cap/test", new Dictionary<string, object> { ["i"] = i }, started);
            var completed = OperationEnvelope.Completed(opId, "cap/test", started, new Dictionary<string, object> { ["v"] = i });
            journal.RecordCompleted(completed);
        }

        var boundsOk = journal.OperationCount <= maxOps
            && journal.EventCount <= maxEvents
            && journal.RetainedResultCount <= maxRetained;

        var monotonic = true;
        for (var i = 1; i < seenSequences.Count; i++)
        {
            if (seenSequences[i] <= seenSequences[i - 1])
            {
                monotonic = false;
                break;
            }
        }

        var recent = journal.GetRecentOperations(limit: maxOps + 10);
        var uniqueIds = recent.Select(o => o.OperationId).Distinct(StringComparer.Ordinal).Count() == recent.Count;
        var newestFirst = recent.Count == 0 || recent[0].OperationId == $"op_{totalOps - 1}";

        var cursor = journal.LatestEventSequence > 3 ? journal.LatestEventSequence - 3 : 0;
        var afterEvents = journal.GetRecentEvents(limit: 50, afterSequence: cursor);
        var afterOk = afterEvents.All(e => e.Sequence > cursor);

        return (boundsOk && monotonic && uniqueIds && newestFirst && afterOk).ToProperty();
    }

    [Fact]
    public void OperationJournal_CapacityOneAndPublicRecordCompletedContract()
    {
        var journal = new OperationJournal(maxOperations: 1, maxEvents: 1, maxRetainedResults: 1);
        var now = DateTimeOffset.UtcNow;

        journal.RecordStarted("op_a", "cap/test", null, now);
        var returned = journal.RecordCompleted(OperationEnvelope.Completed("op_a", "cap/test", now, new { value = 42 }));

        Assert.True(returned.HasResult);
        Assert.NotNull(returned.Result);
        Assert.Equal(1, journal.OperationCount);
        Assert.Equal(1, journal.EventCount);

        journal.RecordStarted("op_b", "cap/test", null, now);
        journal.RecordCompleted(OperationEnvelope.Completed("op_b", "cap/test", now, new { value = 99 }));

        Assert.Equal(1, journal.OperationCount);
        Assert.Equal(1, journal.EventCount);
        Assert.Null(journal.GetOperation("op_a"));
        Assert.NotNull(journal.GetOperation("op_b"));
    }

    [Property(MaxTest = 100)]
    public Property LogJournal_BoundsMonotonicityAndLevelFiltering(PositiveInt countSeed, PositiveInt capSeed)
    {
        var maxEntries = (capSeed.Get % 30) + 1;
        var total = (countSeed.Get % 90) + 1;
        var levels = new[] { "debug", "info", "warning", "error", "fatal" };

        var journal = new LogJournal(maxEntries: maxEntries, collapseWindowMs: 0);
        var sequences = new List<long>();
        var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        for (var i = 0; i < total; i++)
        {
            var entry = journal.Record(
                levels[i % levels.Length],
                $"msg_{i}",
                timestampUtc: baseTime.AddMilliseconds(i * 10));
            sequences.Add(entry.Sequence);
        }

        var bounded = journal.EntryCount <= maxEntries;
        var monotonic = true;
        for (var i = 1; i < sequences.Count; i++)
        {
            if (sequences[i] <= sequences[i - 1])
            {
                monotonic = false;
                break;
            }
        }

        var warningsAndUp = journal.GetEntries(limit: maxEntries + 5, minimumLevel: "warning");
        var levelOk = warningsAndUp.All(e => e.Level is "warning" or "error" or "fatal");

        var cursor = journal.LatestSequence > 2 ? journal.LatestSequence - 2 : 0;
        var after = journal.GetEntries(limit: maxEntries, afterSequence: cursor);
        var afterOk = after.All(e => e.Sequence > cursor);

        return (bounded && monotonic && levelOk && afterOk).ToProperty();
    }

    [Property(MaxTest = 100)]
    public Property LogJournal_CollapsePreservesEntryIdAndIncrementsRepeat(PositiveInt repeatSeed)
    {
        var repeats = (repeatSeed.Get % 25) + 1;
        var journal = new LogJournal(maxEntries: 50, collapseWindowMs: 5000);
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        BridgeLogEntry first = null;
        BridgeLogEntry last = null;
        for (var i = 0; i < repeats; i++)
        {
            var entry = journal.Record("error", "repeated boom", timestampUtc: t0.AddMilliseconds(i * 10));
            first ??= entry;
            last = entry;
        }

        return (journal.EntryCount == 1
            && first.EntryId == last.EntryId
            && last.RepeatCount == repeats
            && last.Sequence == repeats).ToProperty();
    }

    [Property(MaxTest = 100)]
    public Property UiLabelInference_InvariantsHold(PositiveInt buttonCountSeed, PositiveInt labelCountSeed)
    {
        var buttonCount = (buttonCountSeed.Get % 20) + 1;
        var labelCount = (labelCountSeed.Get % 20) + 1;
        var items = new List<UiLabelInferenceItem>();

        for (var i = 0; i < buttonCount; i++)
        {
            items.Add(new UiLabelInferenceItem
            {
                X = i * 50f,
                Y = 10f,
                Width = 40f,
                Height = 24f,
                NeedsLabel = i % 2 == 0
            });
        }

        for (var j = 0; j < labelCount; j++)
        {
            items.Add(new UiLabelInferenceItem
            {
                X = (j % buttonCount) * 50f + 2f,
                Y = 12f,
                Width = 30f,
                Height = 16f,
                NeedsLabel = false,
                LabelText = $"Lbl_{j}"
            });
        }

        var labels = UiLabelInference.InferLabels(items);
        var (rows, cols) = UiLabelInference.InferTableContext(items, labels);

        var lengthsOk = labels.Length == items.Count && rows.Length == items.Count && cols.Length == items.Count;
        var onlyNeedsLabel = true;
        for (var i = 0; i < items.Count; i++)
        {
            if (!items[i].NeedsLabel && (labels[i] != null || rows[i] != null || cols[i] != null))
                onlyNeedsLabel = false;
        }

        return (lengthsOk && onlyNeedsLabel).ToProperty();
    }

    [Fact]
    public void AttentionPolicy_CallerAndLookupErrorsNeverBlock_GameFailuresAlwaysBlock()
    {
        var policy = new RimBridgeAttentionPolicy();
        var nonBlockingCodes = new[]
        {
            TargetLookupException.ErrorCode,
            TargetLookupException.NoCurrentMapCode,
            "arguments.invalid"
        };

        foreach (var code in nonBlockingCodes)
        {
            Assert.False(policy.ShouldTrackOperationEvent(new OperationEventRecord
            {
                EventType = "operation.failed",
                OperationId = "op_test",
                ErrorCode = code
            }));
        }

        Assert.True(policy.ShouldTrackOperationEvent(new OperationEventRecord
        {
            EventType = "operation.failed",
            OperationId = "op_test",
            ErrorCode = "capability.failed"
        }));
    }

    private sealed class StaticSettingsFixture
    {
        public static bool UseCustomSpot = true;
        public static int Radius = 5;
        public const int ConstantIgnored = 42;
        public bool InstanceFlag = false;
        public int radius = 99;
    }

    [Fact]
    public void StaticModSettingsFields_AreDescribedReadAndUpdatedAccurately()
    {
        var previousSpot = StaticSettingsFixture.UseCustomSpot;
        var previousRadius = StaticSettingsFixture.Radius;
        try
        {
            StaticSettingsFixture.UseCustomSpot = true;
            StaticSettingsFixture.Radius = 5;
            var instance = new StaticSettingsFixture();

            var graph = SemanticValueGraph.Describe(instance, new SemanticValueGraphOptions
            {
                MaxDepth = 2,
                MaxCollectionEntries = 16,
                IncludeStaticFields = true
            });

            var names = graph.Children.Select(c => c.Name).ToList();
            Assert.Contains("UseCustomSpot", names);
            Assert.Contains("Radius", names);
            Assert.Contains("InstanceFlag", names);
            Assert.DoesNotContain("ConstantIgnored", names);

            // Re-assigning the same static value must report Changed = false and exact PreviousValue,
            // and exact static "Radius" must NOT overwrite case-different instance field "radius".
            var noop = ObjectPathUpdater.Apply(instance, new Dictionary<string, object> { ["Radius"] = 5 });
            Assert.Single(noop);
            Assert.False(noop[0].Changed);
            Assert.Equal(5, noop[0].PreviousValue);
            Assert.Equal(5, noop[0].CurrentValue);
            Assert.Equal(99, instance.radius);

            var updates = ObjectPathUpdater.Apply(instance, new Dictionary<string, object>
            {
                ["UseCustomSpot"] = false,
                ["Radius"] = 12,
                ["InstanceFlag"] = true
            });

            Assert.Equal(3, updates.Count);
            Assert.All(updates, u => Assert.True(u.Changed));
            Assert.False(StaticSettingsFixture.UseCustomSpot);
            Assert.Equal(12, StaticSettingsFixture.Radius);
            Assert.Equal(99, instance.radius);
            Assert.True(instance.InstanceFlag);
        }
        finally
        {
            StaticSettingsFixture.UseCustomSpot = previousSpot;
            StaticSettingsFixture.Radius = previousRadius;
        }
    }
}
