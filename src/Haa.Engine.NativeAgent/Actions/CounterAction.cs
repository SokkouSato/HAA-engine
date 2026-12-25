using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

/// <summary>
/// Wave 1 native parity for Python Counter (src/agent/custom/action/counter.py).
/// Supports bounded challenge counts, CountClear/reset, and consume_ap budget goal stopping.
/// </summary>
public sealed class CounterAction : IMaaCustomAction
{
    public const string HandlerName = "Counter";
    public const string GoalModeConsumeAp = "consume_ap";
    public const string GoalModeChallengeCount = "challenge_count";

    public string Name => HandlerName;

    private readonly NativeSessionStore _sessions;

    public CounterAction(NativeSessionStore sessions)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
    }

    public bool Run(IMaaActionContext context, MaaActionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        var (target, shouldReset) = ParseArgs(param);
        var session = _sessions.GetOrCreate(context.SessionKey);

        if (shouldReset)
        {
            session.Counter = 1;
            _sessions.Save(context.SessionKey);
            return true;
        }

        var (goalMode, goalValue) = ResolveChallengeGoal(context, session, param.CustomActionParam);
        if (string.Equals(goalMode, GoalModeConsumeAp, StringComparison.OrdinalIgnoreCase))
        {
            var consumedAp = Math.Max(0, session.ConsumedAp);
            var completedRuns = Math.Max(0, session.CompletedRuns);
            var stageApCost = Math.Max(0, session.StageApCost);
            var effectiveConsumed = Math.Max(consumedAp, completedRuns * stageApCost);

            if (ShouldStopConsumeAp(goalValue, effectiveConsumed, stageApCost))
            {
                session.ResetBattleState();
                _sessions.Save(context.SessionKey);
                return false;
            }
        }

        var currentCount = session.Counter;
        if (currentCount < target)
        {
            session.Counter = currentCount + 1;
            _sessions.Save(context.SessionKey);
            return true;
        }

        session.ResetBattleState();
        _sessions.Save(context.SessionKey);
        return false;
    }

    public static bool ShouldStopConsumeAp(int targetAp, int consumedAp, int stageApCost)
    {
        var target = Math.Max(0, targetAp);
        var consumed = Math.Max(0, consumedAp);
        var cost = Math.Max(0, stageApCost);
        if (target <= 0)
            return true;
        if (consumed >= target)
            return true;
        if (cost > 0 && (consumed + cost) > target)
            return true;
        return false;
    }

    public static (int Target, bool ShouldReset) ParseArgs(MaaActionParam param)
    {
        var rawParam = param.CustomActionParam;
        if (string.IsNullOrWhiteSpace(rawParam))
            return (0, true);

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(rawParam);
        }
        catch
        {
            if (int.TryParse(rawParam.Trim(), out var intVal))
            {
                var resetFlag = string.Equals(param.NodeName, "Global.AutoCombat.CountClear", StringComparison.Ordinal) || intVal == 0;
                return (intVal, resetFlag);
            }
            return (0, true);
        }

        if (parsed is JsonObject obj)
        {
            var mode = ReadString(obj["challenge_goal_mode"]).ToLowerInvariant();
            int target;
            if (obj.ContainsKey("target"))
                target = ReadNonNegInt(obj["target"]);
            else if (mode == GoalModeConsumeAp)
                target = 999;
            else if (mode == GoalModeChallengeCount)
                target = ReadNonNegInt(obj["challenge_goal_value"]);
            else
                target = 0;

            var explicitReset = obj["reset"] is JsonValue rv && rv.GetValueKind() == JsonValueKind.True;
            var reset = explicitReset || (target == 0 && mode != GoalModeConsumeAp);
            return (target, reset);
        }

        if (parsed is JsonValue jv && TryReadInt(jv, out var num))
        {
            var resetFlag = string.Equals(param.NodeName, "Global.AutoCombat.CountClear", StringComparison.Ordinal) || num == 0;
            return (num, resetFlag);
        }

        return (0, true);
    }

    private static (string Mode, int Value) ResolveChallengeGoal(
        IMaaActionContext context,
        NativeSessionState session,
        string rawParam)
    {
        var explicitGoal = ExtractGoalFromJson(rawParam, requireExplicitValue: true);
        if (explicitGoal.HasValue)
            return explicitGoal.Value;

        foreach (var nodeName in new[] { "Global.AutoCombat.Drink1", "Global.AutoCombat.PreDrink" })
        {
            var nodeJson = context.GetNodeDataJson(nodeName);
            if (string.IsNullOrWhiteSpace(nodeJson))
                continue;
            try
            {
                if (JsonNode.Parse(nodeJson) is JsonObject nodeObj &&
                    nodeObj["action"] is JsonObject actionObj &&
                    actionObj["param"] is JsonObject paramObj)
                {
                    var customParamNode = paramObj["custom_action_param"];
                    if (customParamNode is JsonObject cpObj)
                    {
                        var g = ExtractGoalFromObject(cpObj, requireExplicitValue: false);
                        if (g.HasValue) return g.Value;
                    }
                    else if (customParamNode is JsonValue cpVal && cpVal.GetValueKind() == JsonValueKind.String)
                    {
                        var g = ExtractGoalFromJson(cpVal.GetValue<string>(), requireExplicitValue: false);
                        if (g.HasValue) return g.Value;
                    }
                }
            }
            catch
            {
                // Ignore malformed node data.
            }
        }

        var sessMode = (session.ChallengeGoalMode ?? "").Trim().ToLowerInvariant();
        if (sessMode == GoalModeConsumeAp)
            return (GoalModeConsumeAp, Math.Max(0, session.ChallengeGoalValue));
        if (sessMode == GoalModeChallengeCount)
            return (GoalModeChallengeCount, Math.Max(0, session.ChallengeGoalValue));

        var fallbackExplicit = ExtractGoalFromJson(rawParam, requireExplicitValue: false);
        if (fallbackExplicit.HasValue)
            return fallbackExplicit.Value;

        return ("", 0);
    }

    private static (string Mode, int Value)? ExtractGoalFromJson(string? raw, bool requireExplicitValue)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        try
        {
            return JsonNode.Parse(raw) is JsonObject obj ? ExtractGoalFromObject(obj, requireExplicitValue) : null;
        }
        catch
        {
            return null;
        }
    }

    private static (string Mode, int Value)? ExtractGoalFromObject(JsonObject obj, bool requireExplicitValue)
    {
        var mode = ReadString(obj["challenge_goal_mode"]).ToLowerInvariant();
        if (mode == GoalModeConsumeAp)
        {
            var hasVal = obj.ContainsKey("challenge_goal_value") || obj.ContainsKey("target_ap");
            if (requireExplicitValue && !hasVal)
                return null;
            var rawVal = obj["challenge_goal_value"] ?? obj["target_ap"];
            return (GoalModeConsumeAp, ReadNonNegInt(rawVal));
        }
        if (mode == GoalModeChallengeCount)
        {
            if (requireExplicitValue && !obj.ContainsKey("challenge_goal_value"))
                return null;
            return (GoalModeChallengeCount, ReadNonNegInt(obj["challenge_goal_value"]));
        }
        if (obj.ContainsKey("target_ap"))
        {
            return (GoalModeConsumeAp, ReadNonNegInt(obj["target_ap"]));
        }
        return null;
    }

    private static string ReadString(JsonNode? node)
        => node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String ? jv.GetValue<string>().Trim() : "";

    private static int ReadNonNegInt(JsonNode? node)
    {
        if (node is not JsonValue jv)
            return 0;
        if (jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            return 0;
        if (TryReadInt(jv, out var val))
            return val >= 0 ? val : 0;
        return 0;
    }

    private static bool TryReadInt(JsonValue jv, out int value)
    {
        if (jv.TryGetValue<int>(out value)) return true;
        if (jv.TryGetValue<double>(out var d)) { value = (int)d; return true; }
        if (jv.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), out value)) return true;
        value = 0;
        return false;
    }
}
