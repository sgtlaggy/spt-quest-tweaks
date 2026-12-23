using System.Reflection;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Collections;
using SPTarkov.Server.Core.Utils.Json;
using Path = System.IO.Path;


namespace sgtlaggyQuestTweaks;

public static class Constants
{
    public static readonly HashSet<string> KeyClasses = [
        BaseClasses.KEY,
        BaseClasses.KEY_MECHANICAL,
        BaseClasses.KEYCARD
    ];
    public static readonly HashSet<string> HandoverCountItemBlacklist = [
        ItemTpl.RADIOTRANSMITTER_DIGITAL_SECURE_DSP_RADIO_TRANSMITTER,
        ItemTpl.BARTER_KOSA_UAV_ELECTRONIC_JAMMING_DEVICE,
    ];
}

public record LocationInfo(string Name, string Id, string MongoId);

[Injectable(TypePriority = OnLoadOrder.PostLoad + 999)]
public class Mod(
    JsonUtil json,
    Config config,
    QuestConfig questConfig,
    TemplateTable templates,
    LocaleTable locales,
    LocationTable locationsTable,
    ISptLogger<Mod> logger
) : IOnLoad
{
    private readonly string _modDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        var allQuests = templates.Quests;

        if (config.Debug)
        {
            File.WriteAllText(Path.Join(_modDir, "quests_before.json"), json.Serialize(allQuests, true));
            File.WriteAllText(Path.Join(_modDir, "repeatables_before.json"), json.Serialize(questConfig.RepeatableQuests, true));
        }

        try
        {
            ModifySpecialCaseQuests(allQuests);
            ModifyQuestsNonExemptSettings(allQuests);
            ModifyQuestConditions(allQuests);
        }
        catch (Exception e)
        {
            logger.Error($"[QuestTweaks] Error modifying quests.", e);
        }

        if (config.Debug)
        {
            File.WriteAllText(Path.Join(_modDir, "quests_after.json"), json.Serialize(allQuests, true));
            File.WriteAllText(Path.Join(_modDir, "repeatables_after.json"), json.Serialize(questConfig.RepeatableQuests, true));
        }

        return Task.CompletedTask;
    }

    private void ModifySpecialCaseQuests(Dictionary<MongoId, Quest> quests)
    {
        if (config.SpecialCases.LightkeeperOnlyRequireLevel > 0)
        {
            var conditions = quests[QuestTpl.NETWORK_PROVIDER_PART_1].Conditions.AvailableForStart!;
            var reuseId = conditions[0].Id;
            conditions.Clear();
            conditions.Add(new QuestCondition
            {
                Id = reuseId,
                ConditionType = "Level",
                CompareMethod = ">=",
                Value = config.SpecialCases.LightkeeperOnlyRequireLevel,
                DynamicLocale = false,
                // Index = 0,
                // GlobalQuestCounterId = "",
                // ParentId = "",
                // VisibilityConditions = []
            });
        }
    }

    private void ModifyQuestsNonExemptSettings(Dictionary<MongoId, Quest> quests)
    {
        if (!(config.QualityOfLife.RevealAllQuestObjectives
              || config.QualityOfLife.RevealUnknownRewards
              || config.QualityOfLife.RemoveTimeGates))
        {
            return;
        }

        foreach (var quest in quests.Values)
        {
            var objectives = quest.Conditions.AvailableForFinish!;

            if (config.QualityOfLife.RevealAllQuestObjectives)
            {
                foreach (var objective in objectives)
                {
                    objective.VisibilityConditions?.Clear();
                }
            }

            if (config.QualityOfLife.RevealUnknownRewards)
            {
                if (quest.Rewards is not null)
                {
                    foreach (var reward in quest.Rewards["Success"])
                    {
                        reward.Unknown = false;
                    }
                }
            }

            if (config.QualityOfLife.RemoveTimeGates)
            {
                foreach (var prereq in quest.Conditions.AvailableForStart!)
                {
                    if (prereq.AvailableAfter is not null)
                    {
                        prereq.AvailableAfter = 0;
                    }
                }
            }
        }
    }

    private bool CounterConditionIsOnlyTransit(QuestConditionCounterCondition condition)
    {
        return (condition.ConditionType == "ExitStatus")
               && (condition.Status!.Count == 1)
               && condition.Status.Contains("Transit");
    }

    private bool ObjectiveIsSingleSurvive(QuestCondition objective)
    {
        return (objective.ConditionType == "CounterCreator")
               && (objective.Value == 1)
               && objective.Counter!.Conditions!.Any(
                   (cond) => ((cond.ConditionType == "ExitStatus")
                              && cond.Status!.Contains("Survived")));
    }

    private void ModifyQuestConditions(Dictionary<MongoId, Quest> quests)
    {
        var shouldModifyConditions = config.GlobalConditions.AnyChanged
                                     || (config.QuestOverrides.Count > 0);
        if (!shouldModifyConditions)
        {
            return;
        }

        var items = templates.Items;
        var enLocale = locales.Global["en"].Value!;

        var locations = locationsTable.GetDictionary().Values
            .Where(loc => loc.Base?.Enabled ?? false)
            .Select(
                (loc) =>
                {
                    string? name;
                    if (!enLocale.TryGetValue(loc.Base.Id, out name))
                    {
                        if (!enLocale.TryGetValue($"{loc.Base.IdField} Name", out name))
                        {
                            return null;
                        }
                    }
                    return new LocationInfo(
                        // Terminal/Lab are undefined using ‘.Id’, need to get "proper" name
                        name,
                        loc.Base.Id,
                        loc.Base.IdField
                    );
                }
            )
            .Where(info => (info is not null))
            .ToList();
        // special-case factory night because it’s not enabled and name in locale is "Night Factory"
        var factoryNight = locationsTable.GetLocation(nameof(ELocationName.factory4_night))!.Base;
        locations.Add(new LocationInfo(
            "Factory",
            factoryNight.Id,
            factoryNight.IdField
        ));

        foreach (var (questId, quest) in quests)
        {
            var objectives = quest.Conditions.AvailableForFinish!;
            var conditions = config.GetConditionsWithOverrides(questId);

            if (conditions.RemoveTransit!.Value && !conditions.RemoveInOneRaid!.Value)
            {
                conditions.RemoveInOneRaid = (
                    (quest.Location == "marathon") // explicitly marked as transit task
                    || (objectives.Any(
                        (obj) => (
                            (obj.ConditionType == "CounterCreator")
                            && (obj.Counter!.Conditions!.Any(CounterConditionIsOnlyTransit))
                        )
                    ))
                );
            }

            HashSet<MongoId> objectivesToRemove = [];

            foreach (var objective in objectives)
            {
                if ((objective.OneSessionOnly ?? false) && conditions.RemoveInOneRaid!.Value)
                {
                    objective.OneSessionOnly = false;
                }

                if (objective.ConditionType == "HandoverItem" || objective.ConditionType == "FindItem")
                {
                    if (conditions.RemoveFindInRaid!.Value)
                    {
                        objective.OnlyFoundInRaid = false;
                    }

                    if (!ObjectiveTargetItemIsQuestOrSpecial(objective))
                    {
                        objective.Value = config.GetNewObjectiveValue(conditions, "HandoverItem", objective.Value);
                        if (objective.Value == 0)
                        {
                            objectivesToRemove.Add(objective.Id);
                        }
                    }
                }

                if (objective.ConditionType == "LeaveItemAtLocation")
                {
                    if (conditions.PlantItemTime >= 0)
                    {
                        objective.PlantTime = conditions.PlantItemTime;
                    }

                    if (!ObjectiveTargetItemIsQuestOrSpecial(objective))
                    {
                        objective.Value = config.GetNewObjectiveValue(conditions, "PlantItem", objective.Value);
                        if (objective.Value == 0)
                        {
                            objectivesToRemove.Add(objective.Id);
                        }
                    }
                }

                if (objective.ConditionType == "PlaceBeacon")
                {
                    if (conditions.PlaceProtectTime >= 0)
                    {
                        objective.PlantTime = conditions.PlaceProtectTime;
                    }

                    if (!ObjectiveTargetItemIsQuestOrSpecial(objective))
                    {
                        objective.Value = config.GetNewObjectiveValue(conditions, "PlaceProtect", objective.Value);
                        if (objective.Value == 0)
                        {
                            objectivesToRemove.Add(objective.Id);
                        }
                    }
                }

                if (objective.ConditionType != "CounterCreator")
                {
                    continue;
                }

                if (conditions.RemoveTransit!.Value
                    && objective.Counter!.Conditions!.Any(CounterConditionIsOnlyTransit)
                )
                {
                    objectivesToRemove.Add(objective.Id);
                }

                if (conditions.RemoveZone!.Value && !conditions.RemoveMap!.Value)
                {
                    var zoneCond = objective.Counter!.Conditions!.Find(
                        cond => cond.ConditionType == "InZone");
                    var mapCond = objective.Counter.Conditions.Find(
                        cond => cond.ConditionType == "Location");

                    if ((zoneCond is not null) && (mapCond is null))
                    {
                        foreach (var loc in locations)
                        {
                            if (quest.Location == loc!.MongoId
                                || GetQuestText(quest, objective.Id).Contains(loc.Name))
                            {
                                if (zoneCond.ConditionType == "InZone")
                                {
                                    zoneCond.Zones = null;
                                    zoneCond.ConditionType = "Location";
                                    zoneCond.Target = new ListOrT<string>([loc.Id], null);
                                }
                                // already replaced, support Factory and Ground Zero variants
                                else
                                {
                                    zoneCond.Target!.List!.Add(loc.Id);
                                }
                            }
                        }
                    }
                }

                objective.Counter!.Conditions!.RemoveAll(cond =>
                    (conditions.RemoveSelfHealthEffect!.Value && (cond.ConditionType == "HealthEffect"))
                    || (conditions.RemoveSelfGear!.Value && (cond.ConditionType == "Equipment"))
                    || (conditions.RemoveMap!.Value && (cond.ConditionType == "Location"))
                    || (conditions.RemoveZone!.Value && (cond.ConditionType == "InZone"))
                );

                // auto-complete counters that no longer have an "action" condition
                if (objective.Counter.Conditions.TrueForAll(cond =>
                    cond.ConditionType == "Equipment"
                    || cond.ConditionType == "Location"
                    || cond.ConditionType == "InZone"))
                {
                    objectivesToRemove.Add(objective.Id);
                    continue;
                }

                foreach (var condition in objective.Counter.Conditions)
                {
                    if (condition.ConditionType != "Shots" && condition.ConditionType != "Kills")
                    {
                        continue;
                    }

                    if (condition.ConditionType == "Kills")
                    {
                        objective.Value = config.GetNewObjectiveValue(conditions, "Elimination", objective.Value);
                        if (objective.Value == 0)
                        {
                            objectivesToRemove.Add(objective.Id);
                        }
                    }

                    if (conditions.RemoveTarget!.Value)
                    {
                        condition.SavageRole?.Clear();
                        condition.Target = new ListOrT<string>(null, "Any");
                    }

                    if (conditions.RemoveWeapon!.Value)
                    {
                        condition.Weapon?.Clear();
                        condition.WeaponCaliber?.Clear();
                    }

                    if (conditions.RemoveWeaponMods!.Value)
                    {
                        condition.WeaponModsExclusive = [];
                        condition.WeaponModsInclusive = [];
                    }

                    if (conditions.RemoveEnemyHealthEffect!.Value)
                    {
                        condition.EnemyHealthEffects?.Clear();
                    }

                    if (conditions.RemoveEnemyGear!.Value)
                    {
                        condition.EnemyEquipmentExclusive = [];
                        condition.EnemyEquipmentInclusive = [];
                    }

                    if (conditions.RemoveBodyPart!.Value)
                    {
                        condition.BodyPart?.Clear();
                    }

                    if (conditions.RemoveDistance!.Value)
                    {
                        condition.Distance = new CounterConditionDistance
                        {
                            CompareMethod = ">=",
                            Value = 0
                        };
                    }

                    if (conditions.RemoveTime!.Value && (condition.Daytime is not null))
                    {
                        condition.Daytime = new DaytimeCounter
                        {
                            From = 0,
                            To = 0
                        };
                    }
                }
            }

            if (objectivesToRemove.Count > 0)
            {
                objectives.RemoveAll((objective) => objectivesToRemove.Contains(objective.Id));

                foreach (var objective in objectives)
                {
                    objective.VisibilityConditions?.RemoveAll(
                        (cond) => (
                            (cond.ConditionType == "CompleteCondition")
                            && objectivesToRemove.Contains(cond.Target!)
                        )
                    );
                }
            }

            if (conditions.RemoveSurviveAfter!.Value
                && objectives.Any((obj) => (!ObjectiveIsSingleSurvive(obj)))
            )
            {
                QuestCondition? survive;
                try
                {
                    survive = objectives.SingleOrDefault(ObjectiveIsSingleSurvive);
                }
                catch (InvalidOperationException)
                {
                    survive = null;
                }

                if (survive is not null)
                {
                    objectives.Remove(survive);
                }
            }
        }

        if (!config.GlobalConditions.AffectRepeatables)
        {
            return;
        }

        foreach (var quest in questConfig.RepeatableQuests)
        {
            var conditions = config.GetConditionsWithOverrides(quest.Id);

            foreach (var completion in quest.QuestConfig.CompletionConfig)
            {
                if (conditions.RemoveFindInRaid!.Value)
                {
                    completion.RequiredItemsAreFiR = false;
                }

                var itemCount = completion.RequestedItemCount;
                itemCount.Min = (int)config.GetNewObjectiveValue(conditions, "HandoverItem", itemCount.Min)!;
                itemCount.Max = (int)config.GetNewObjectiveValue(conditions, "HandoverItem", itemCount.Max)!;
                var bulletCount = completion.RequestedBulletCount;
                bulletCount.Min = (int)config.GetNewObjectiveValue(conditions, "HandoverItem", bulletCount.Min)!;
                bulletCount.Max = (int)config.GetNewObjectiveValue(conditions, "HandoverItem", bulletCount.Max)!;
            }

            foreach (var elim in quest.QuestConfig.Elimination)
            {
                if (conditions.RemoveTarget!.Value)
                {
                    elim.Targets = [new ProbabilityObject<string, BossInfo> {
                        Key = "Any",
                        RelativeProbability = 1,
                        Data = new BossInfo{
                            IsBoss = false,
                            IsPmc = false
                        }
                    }];
                }

                if (conditions.RemoveWeapon!.Value)
                {
                    elim.WeaponCategoryRequirementChance = 0;
                    elim.WeaponRequirementChance = 0;
                }

                if (conditions.RemoveBodyPart!.Value)
                {
                    elim.BodyPartChance = 0;
                }

                if (conditions.RemoveDistance!.Value)
                {
                    elim.DistanceProbability = 0;
                }

                elim.MaxKills = (int)config.GetNewObjectiveValue(conditions, "Elimination", elim.MaxKills)!;
                elim.MinKills = (int)config.GetNewObjectiveValue(conditions, "Elimination", elim.MinKills)!;
                elim.MaxBossKills = (int)config.GetNewObjectiveValue(conditions, "Elimination", elim.MaxBossKills)!;
                elim.MinBossKills = (int)config.GetNewObjectiveValue(conditions, "Elimination", elim.MinBossKills)!;
                elim.MaxPmcKills = (int)config.GetNewObjectiveValue(conditions, "Elimination", elim.MaxPmcKills)!;
                elim.MinPmcKills = (int)config.GetNewObjectiveValue(conditions, "Elimination", elim.MinPmcKills)!;
            }
        }
    }

    private string GetQuestText(Quest quest, string key)
    {
        var lang = "en";
        var questLoc = quest.Localization;
        string? text;
        if ((questLoc is not null) && questLoc.TryGetValue(lang, out var loc))
        {
            if (loc.TryGetValue(key, out text))
            {
                return text;
            }
        }

        var globalLoc = locales.Global[lang].Value;
        if ((globalLoc is not null) && globalLoc.TryGetValue(key, out text))
        {
            return text;
        }

        return "";
    }

    private bool ObjectiveTargetItemIsQuestOrSpecial(QuestCondition objective)
    {
        TemplateItem? item;
        if (objective.Target!.IsList)
        {
            templates.Items.TryGetValue(objective.Target.List![0], out item);
        }
        else
        {
            templates.Items.TryGetValue(objective.Target.Item!, out item);
        }

        if (item is null)
        {
            return false;
        }

        return (item.Properties!.QuestItem == true)
               || Constants.KeyClasses.Contains(item.Parent)
               || Constants.HandoverCountItemBlacklist.Contains(item.Id);
    }
}
