using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

// Main-thread observer of an already computed decision. The foreign assembly is optional.
internal static class AdvisorPriorBridge
{
    private static bool initialized;
    private static FieldInfo? loopField;
    private static object? observedLoop;
    private static FieldInfo? serialField;
    private static long observedSerial;
    private static CombatState? observedCombat;
    private static string? observedStamp;

    internal static void Initialize()
    {
        if (initialized) return;
        initialized = true;
        var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "SpireAdvisor");
        ObserveScans(assembly?.GetType("SpireAdvisor.Entry"));
    }

    internal static void ObserveScans(Type? entry)
    {
        loopField = entry?.GetField("Loop", BindingFlags.Public | BindingFlags.Static);
        var type = loopField?.FieldType;
        var step = type?.GetMethod("Step", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(double)]);
        serialField = type?.GetField("_serial", BindingFlags.Instance | BindingFlags.NonPublic);
        if (serialField?.FieldType != typeof(long) || step?.ReturnType != typeof(void) || type?.GetProperty("AskReply")?.PropertyType != typeof(JsonObject)
            || type.GetProperty("DecisionHash")?.PropertyType != typeof(ulong)) return;
        new Harmony("CombatSolver.ReadOnlyAdvisorPrior").Patch(step,
            prefix: new HarmonyMethod(typeof(AdvisorPriorBridge), nameof(BeforeScan)),
            postfix: new HarmonyMethod(typeof(AdvisorPriorBridge), nameof(AfterScan)));
    }

    private static object? Field(object? value, string name) =>
        value?.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(value);

    private static object? Property(object? value, string name) => value?.GetType().GetProperty(name)?.GetValue(value);

    private static void BeforeScan(object __instance, out long __state)
        => __state = (long)serialField!.GetValue(__instance)!;

    private static void AfterScan(object __instance, long __state)
    {
        var decision = Property(__instance, "AskDecision");
        var combat = CombatManager.Instance.DebugOnlyGetState();
        if (Field(decision, "Kind")?.ToString() != "Combat" || combat?.Players.Count != 1)
        {
            observedCombat = null;
            observedStamp = null;
            return;
        }
        // A reply belongs to the frame that created this request, even if a later
        // scan encodes the same visible actions after hidden combat state changes.
        long serial = (long)serialField!.GetValue(__instance)!;
        if (serial == __state) return;
        observedLoop = __instance;
        observedSerial = serial;
        observedCombat = combat;
        observedStamp = null;
        try { observedStamp = LiveCombatStamp.Capture(combat).StateText; }
        catch (CombatSolver.Engine.Common.PredictionUnsupportedException error)
        {
            Entry.Logger.Debug($"[CombatSolver/Prior] unsupported_root={error.Message}");
        }
    }

    internal static ExternalActionPriorSnapshot? Capture(CombatState state, CombatRootSnapshot root)
    {
        if (observedStamp == null || !ReferenceEquals(state, observedCombat) || root.ContinuationStamp.StateText != observedStamp
            || loopField?.GetValue(null) is not { } loop || !ReferenceEquals(loop, observedLoop)
            || !Equals(serialField!.GetValue(loop), observedSerial)) return null;
        return ReadRecommendation(loop, state, root.StartTurnNumber);
    }

    internal static ExternalActionPriorSnapshot? ReadRecommendation(object loop, CombatState state, int turn)
    {
        if (Field(Field(loop, "_client"), "Connected") is not true
            || Property(loop, "AskReply") is not JsonObject reply || reply["actions"] is not JsonArray rows
            || Property(loop, "AskDecision") is not { } decision || Field(decision, "Actions") is not IList actions) return null;

        ExternalActionPriorSnapshot? best = null;
        double bestProbability = -1;
        foreach (var entry in rows)
        {
            if (entry is not JsonObject row || row["banned"] is JsonValue banned && banned.TryGetValue<bool>(out var skip) && skip
                || row["row"] is not JsonValue index || !index.TryGetValue<int>(out int i) || (uint)i >= (uint)actions.Count
                || row["prob"] is not JsonValue prob || !prob.TryGetValue<double>(out double p) || !double.IsFinite(p)
                || p <= bestProbability || p < 0 || p > 1) continue;
            var action = actions[i];
            var source = Field(action, "Source");
            var target = Field(Field(action, "Target"), "Object");
            if (target != null && target is not Creature || Field(action, "Seat") is not 0) continue;
            uint? targetId = (target as Creature)?.CombatId;
            var player = state.Players[0];
            int slot = Field(source, "Index") is int ordinal ? ordinal : -1;
            ExternalActionPriorSnapshot? candidate = null;
            switch (Field(action, "Verb")?.ToString())
            {
                case "PlayCard" when Field(source, "Object") is CardModel card:
                    var hand = player.PlayerCombatState!.Hand.Cards;
                    if ((uint)slot < (uint)hand.Count && ReferenceEquals(card, hand[slot]))
                        candidate = new(turn, PlanActionKind.PlayCard, card.Id.Entry,
                            hand.Take(slot).Count(c => c.Id == card.Id), card.CurrentUpgradeLevel, targetId, -1);
                    break;
                case "UsePotion" when ReferenceEquals(Field(source, "Object"), player)
                    && (uint)slot < (uint)player.PotionSlots.Count && player.PotionSlots[slot] is { } potion:
                    candidate = new(turn, PlanActionKind.UsePotion, potion.Id.Entry, 0, 0,
                        ReferenceEquals(target, player.Creature) ? null : targetId, slot);
                    break;
                case "EndTurn":
                    candidate = new(turn, PlanActionKind.EndTurn, "", 0, 0, null, -1);
                    break;
            }
            if (candidate == null) continue;
            best = candidate;
            bestProbability = p;
        }
        return best;
    }
}
