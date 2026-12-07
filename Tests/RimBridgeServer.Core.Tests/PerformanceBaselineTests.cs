using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using RimBridgeServer.Contracts;
using RimBridgeServer.Core;
using RimBridgeServer.Extensions.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace RimBridgeServer.Core.Tests;

/// <summary>
/// Repeatable microbenchmarks for RimBridgeServer.Core hot paths.
/// </summary>
public sealed class PerformanceBaselineTests
{
    private readonly ITestOutputHelper _output;

    public PerformanceBaselineTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(Skip = "Manual microbenchmark; remove Skip to run locally.")]
    [Trait("Category", "Benchmark")]
    public void Benchmark_CoreHotPaths()
    {
        Measure("OperationJournal_RecordStartedAndCompleted_SmallResult", iterations: 2000, () =>
        {
            var journal = new OperationJournal(maxOperations: 1000, maxEvents: 5000, maxRetainedResults: 50);
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 2000; i++)
            {
                var id = $"op_{i}";
                journal.RecordStarted(id, "rimbridge.core/view/get_ui_layout", new Dictionary<string, object> { ["offset"] = 0 }, now);
                journal.RecordCompleted(OperationEnvelope.Completed(id, "rimbridge.core/view/get_ui_layout", now, new
                {
                    success = true,
                    captureId = i,
                    surfaceCount = 3,
                    items = Enumerable.Range(0, 20).Select(j => new { targetId = $"ui-element:{i}:1:{j}", label = $"Button {j}", actionable = true }).ToList()
                }));
            }
        });

        Measure("LogJournal_Record_2000Entries", iterations: 4000, () =>
        {
            var journal = new LogJournal(maxEntries: 2000, collapseWindowMs: 2000);
            var t0 = DateTimeOffset.UtcNow;
            for (var i = 0; i < 4000; i++)
                journal.Record(i % 10 == 0 ? "warning" : "info", $"RimWorld log line #{i}", timestampUtc: t0.AddMilliseconds(i * 5));
        });

        Measure("CapabilityRegistry_Invoke_WithJournal_1000Calls", iterations: 1000, () =>
        {
            var journal = new OperationJournal(maxOperations: 1000, maxEvents: 5000, maxRetainedResults: 50);
            var registry = new CapabilityRegistry(journal);
            registry.RegisterProvider(new BenchProvider());
            var args = new Dictionary<string, object> { ["surfaceId"] = "window:1", ["offset"] = 0 };
            for (var i = 0; i < 1000; i++)
                registry.Invoke("rimworld/bench_tool", args);
        });

        Measure("UiLabelInference_200Elements_200Runs", iterations: 200, () =>
        {
            var items = new List<UiLabelInferenceItem>(200);
            for (var i = 0; i < 100; i++)
            {
                items.Add(new UiLabelInferenceItem { X = (i % 10) * 60f, Y = (i / 10) * 30f, Width = 55f, Height = 26f, NeedsLabel = true });
                items.Add(new UiLabelInferenceItem { X = (i % 10) * 60f + 2f, Y = (i / 10) * 30f + 2f, Width = 50f, Height = 20f, LabelText = $"Cell {i}" });
            }

            for (var r = 0; r < 200; r++)
            {
                var labels = UiLabelInference.InferLabels(items);
                UiLabelInference.InferTableContext(items, labels);
            }
        });
    }

    private void Measure(string name, int iterations, Action body)
    {
        // Warmup
        body();

        const int runs = 5;
        var timesMs = new double[runs];
        var allocBytes = new long[runs];
        for (var r = 0; r < runs; r++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            body();
            sw.Stop();
            var afterAlloc = GC.GetAllocatedBytesForCurrentThread();
            timesMs[r] = sw.Elapsed.TotalMilliseconds;
            allocBytes[r] = afterAlloc - beforeAlloc;
        }

        Array.Sort(timesMs);
        Array.Sort(allocBytes);
        var medianMs = timesMs[runs / 2];
        var minMs = timesMs[0];
        var maxMs = timesMs[runs - 1];
        var medianAllocKb = allocBytes[runs / 2] / 1024.0;
        var usPerOp = (medianMs * 1000.0) / iterations;

        _output.WriteLine($"BENCH {name}: median={medianMs:F2}ms (min={minMs:F2}ms max={maxMs:F2}ms) | {usPerOp:F2} us/op | alloc={medianAllocKb:F1} KB ({allocBytes[runs / 2] / iterations} B/op)");
    }

    private sealed class BenchProvider : IRimBridgeCapabilityProvider
    {
        private readonly RimBridgeCapabilityRegistration _reg;

        public BenchProvider()
        {
            _reg = new RimBridgeCapabilityRegistration(
                new CapabilityDescriptor
                {
                    Id = "bench/tool",
                    ProviderId = "bench",
                    Category = "bench",
                    Aliases = ["rimworld/bench_tool"],
                    Parameters =
                    [
                        new CapabilityParameterDescriptor { Name = "surfaceId", ParameterType = typeof(string).FullName },
                        new CapabilityParameterDescriptor { Name = "offset", ParameterType = typeof(int).FullName }
                    ]
                },
                (inv, _) => Task.FromResult(OperationEnvelope.Completed(inv.OperationId, "bench/tool", inv.RequestedAtUtc, new
                {
                    success = true,
                    count = 20,
                    items = Enumerable.Range(0, 20).Select(j => new { id = j, name = $"item_{j}" }).ToList()
                })));
        }

        public string ProviderId => "bench";

        public IEnumerable<RimBridgeCapabilityRegistration> GetCapabilities() => [_reg];
    }
}
