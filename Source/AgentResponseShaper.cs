using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using RimBridgeServer.Contracts;
using Verse;

namespace RimBridgeServer;

/// <summary>
/// Shapes the agent-facing tool response. Capability payloads stay unchanged for scripts and
/// companion tools; only the merged top-level response returned through GABP is compacted.
/// </summary>
internal static class AgentResponseShaper
{
    // State fields that agents, skills and harnesses read (for example state.automationReady); the rest of the
    // snapshot (fade alpha, map count, intermediate readiness flags) is dropped. Names are kept unchanged.
    private static readonly string[] KeptStateFields =
    [
        "programState", "inEntryScene", "hasCurrentGame", "currentMapId", "longEventPending",
        "paused", "timeSpeed", "playable", "visualReady", "automationReady"
    ];

    // Summary fields kept when compacting nested before/after UI state snapshots on UI action responses.
    // Full window lists stay on top-level rimworld/get_ui_state responses.
    private static readonly string[] KeptUiStateFields =
    [
        "programState", "activeDebugTool",
        "windowCount", "topWindowType", "topWindowTitle", "focusedWindowType", "focusedWindowTitle",
        "openMainTabId", "openMainTabLabel", "floatMenuOpen", "mainTabOpen", "worldViewOpen",
        "nonImmediateDialogWindowOpen", "anyWindowAbsorbingAllInput", "anySearchWidgetFocused"
    ];

    public static object Shape(Dictionary<string, object> values, OperationEnvelope envelope)
    {
        values["operation"] = DescribeOperation(envelope);
        JObject shaped;
        try
        {
            shaped = JObject.FromObject(values);
        }
        catch
        {
            return values;
        }

        if (shaped["state"] is JObject state && state["programState"] != null)
            shaped["state"] = CompactState(state, includeTick: true);
        else if (shaped["state"] == null)
            shaped["state"] = CurrentState();

        var unchangedAction = shaped["changed"] is JValue changedVal
            && changedVal.Type == JTokenType.Boolean
            && !(bool)changedVal.Value;

        CompactAndPrune(shaped, isRoot: true, dropUnchangedBefore: unchangedAction);
        return shaped;
    }

    // Original envelope field names are kept for existing consumers; timestamps, Result, Metadata, HasResult and
    // empty Warnings/Error are dropped.
    private static object DescribeOperation(OperationEnvelope envelope)
    {
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["OperationId"] = envelope.OperationId,
            ["Status"] = envelope.Status.ToString(),
            ["Success"] = envelope.Success,
            ["DurationMs"] = envelope.DurationMs,
            ["ResultWasTruncated"] = envelope.ResultWasTruncated ? true : null,
            ["Warnings"] = envelope.Warnings?.Count > 0 ? envelope.Warnings : null,
            ["Error"] = envelope.Error
        };
    }

    private static JObject CompactState(JObject state, bool includeTick)
    {
        var compact = new JObject();
        foreach (var field in KeptStateFields)
        {
            if (state[field] is { } value && value.Type != JTokenType.Null)
                compact[field] = value;
        }

        if (includeTick && TryReadTick(out var tick))
            compact["tick"] = tick;
        return compact;
    }

    // Plain field reads only: this runs on the bridge thread, not RimWorld's main thread.
    private static JObject CurrentState()
    {
        var compact = new JObject();
        try
        {
            compact["programState"] = Current.ProgramState.ToString();
            compact["hasCurrentGame"] = Current.Game != null;
            var tickManager = Current.Game?.tickManager;
            if (tickManager != null)
            {
                compact["paused"] = tickManager.Paused;
                compact["timeSpeed"] = tickManager.CurTimeSpeed.ToString();
                compact["tick"] = tickManager.TicksGame;
            }
        }
        catch
        {
        }

        return compact;
    }

    private static bool TryReadTick(out int tick)
    {
        tick = 0;
        try
        {
            var tickManager = Current.Game?.tickManager;
            if (tickManager == null)
                return false;
            tick = tickManager.TicksGame;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static JObject CompactUiState(JObject uiState)
    {
        var compact = new JObject();
        for (var i = 0; i < KeptUiStateFields.Length; i++)
        {
            var field = KeptUiStateFields[i];
            if (uiState[field] is { } value && !IsEmpty(value))
                compact[field] = value;
        }

        return compact;
    }

    private static bool IsFullUiStateObject(JObject obj)
    {
        return obj["windowCount"] != null && obj["windows"] is JArray;
    }

    // Single-pass in-place compaction and pruning without allocating intermediate property lists.
    private static void CompactAndPrune(JToken token, bool isRoot = false, bool dropUnchangedBefore = false)
    {
        if (token is JObject obj)
        {
            for (var node = obj.First; node != null;)
            {
                var next = node.Next;
                if (node is JProperty property)
                {
                    var name = property.Name;
                    var value = property.Value;

                    if (IsEmpty(value))
                    {
                        property.Remove();
                    }
                    else if (isRoot && dropUnchangedBefore && name == "before" && value is JObject beforeObj && IsFullUiStateObject(beforeObj))
                    {
                        property.Remove();
                    }
                    else if ((name == "before" || name == "after") && value is JObject uiObj && IsFullUiStateObject(uiObj))
                    {
                        property.Value = CompactUiState(uiObj);
                    }
                    else if (!isRoot && name == "state" && value is JObject nested && nested["programState"] != null)
                    {
                        var compacted = CompactState(nested, includeTick: false);
                        CompactAndPrune(compacted);
                        property.Value = compacted;
                    }
                    else
                    {
                        CompactAndPrune(value);
                    }
                }

                node = next;
            }
        }
        else if (token is JArray array)
        {
            for (var i = 0; i < array.Count; i++)
                CompactAndPrune(array[i]);
        }
    }

    private static bool IsEmpty(JToken value)
    {
        return value.Type == JTokenType.Null
            || value.Type == JTokenType.Undefined
            || (value.Type == JTokenType.String && value.Value<string>().Length == 0);
    }
}
