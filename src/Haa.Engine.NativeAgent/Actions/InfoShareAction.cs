using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

/// <summary>
/// Wave 1 native parity for Python InfoShareAction (src/agent/utils/info_share.py).
/// Updates strictly typed SessionState fields from custom_action_param JSON and returns true.
/// </summary>
public sealed class InfoShareAction : IMaaCustomAction
{
    public const string HandlerName = "InfoShareAction";
    public string Name => HandlerName;

    private readonly NativeSessionStore _sessions;

    public InfoShareAction(NativeSessionStore sessions)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
    }

    public bool Run(IMaaActionContext context, MaaActionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        var raw = (param.CustomActionParam ?? "").Trim();
        if (string.IsNullOrEmpty(raw) ||
            string.Equals(raw, "\"\"", StringComparison.Ordinal) ||
            string.Equals(raw, "null", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "none", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        JsonObject? obj;
        try
        {
            obj = JsonNode.Parse(raw) as JsonObject;
        }
        catch
        {
            return true;
        }

        if (obj is null)
            return true;

        _sessions.Update(context.SessionKey, session =>
        {
            foreach (var (key, node) in obj)
            {
                if (node is null && !string.Equals(key, "remaining_ap", StringComparison.Ordinal))
                    continue;
                ApplyTypedField(session, key, node);
            }
        });
        return true;
    }

    private static void ApplyTypedField(NativeSessionState session, string key, JsonNode? node)
    {
        if (string.Equals(key, "remaining_ap", StringComparison.Ordinal))
        {
            if (node is null || (node is JsonValue jvNull && jvNull.GetValueKind() == JsonValueKind.Null))
                session.RemainingAp = null;
            else if (TryGetStrictInt(node, out var iRem))
                session.RemainingAp = iRem;
            return;
        }

        if (node is null)
            return;

        switch (key)
        {
            case "is_first_run":
                if (TryGetBool(node, out var b1)) session.IsFirstRun = b1;
                break;
            case "combat_set":
                if (TryGetBool(node, out var b2)) session.CombatSet = b2;
                break;
            case "select_support_fast":
                if (TryGetBool(node, out var b3)) session.SelectSupportFast = b3;
                break;
            case "auto_combat_mode":
                if (TryGetBool(node, out var b4)) session.AutoCombatMode = b4;
                break;
            case "show_support":
                if (TryGetBool(node, out var b5)) session.ShowSupport = b5;
                break;
            case "current_lang":
                if (TryGetString(node, out var s1)) session.CurrentLang = s1;
                break;
            case "current_quest_name":
                if (TryGetString(node, out var s2)) session.CurrentQuestName = s2;
                break;
            case "last_loot_summary":
                if (TryGetString(node, out var s3)) session.LastLootSummary = s3;
                break;
            case "challenge_goal_mode":
                if (TryGetString(node, out var s4)) session.ChallengeGoalMode = s4;
                break;
            case "counter":
                if (TryGetStrictInt(node, out var i1)) session.Counter = i1;
                break;
            case "completed_runs":
                if (TryGetStrictInt(node, out var i2)) session.CompletedRuns = i2;
                break;
            case "stage_ap_cost":
                if (TryGetStrictInt(node, out var i3)) session.StageApCost = i3;
                break;
            case "consumed_ap":
                if (TryGetStrictInt(node, out var i4)) session.ConsumedAp = i4;
                break;
            case "ap_upper_limit":
                if (TryGetStrictInt(node, out var i5)) session.ApUpperLimit = i5;
                break;
            case "last_loot_run_index":
                if (TryGetStrictInt(node, out var i6)) session.LastLootRunIndex = i6;
                break;
            case "challenge_goal_value":
                if (TryGetStrictInt(node, out var i7)) session.ChallengeGoalValue = i7;
                break;
            case "leader_pos":
                if (node is JsonArray arr)
                {
                    var coords = new List<int>(arr.Count);
                    foreach (var el in arr)
                    {
                        if (el is not null && TryGetStrictInt(el, out var c))
                            coords.Add(c);
                    }
                    session.LeaderPos = coords;
                }
                break;
            case "drink_times":
                if (node is JsonObject dictObj)
                {
                    var copy = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var (dk, dv) in dictObj)
                    {
                        if (dv is not null && TryGetStrictInt(dv, out var cnt))
                            copy[dk] = cnt;
                    }
                    session.DrinkTimes = copy;
                }
                break;
        }
    }

    private static bool TryGetBool(JsonNode node, out bool value)
    {
        if (node is JsonValue jv && jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
        {
            value = jv.GetValue<bool>();
            return true;
        }
        value = false;
        return false;
    }

    private static bool TryGetString(JsonNode node, out string value)
    {
        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
        {
            value = jv.GetValue<string>();
            return true;
        }
        value = "";
        return false;
    }

    private static bool TryGetStrictInt(JsonNode node, out int value)
    {
        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.Number && jv.TryGetValue<int>(out value))
            return true;
        value = 0;
        return false;
    }
}
