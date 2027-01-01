using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using WowPacketParser.Enums;
using WowPacketParser.Misc;
using WowPacketParser.SQL;

namespace WowPacketParser.Store.Objects.Data
{
    /// <summary>
    /// Writes creature_template updates that only use sniffed values and the base values of creature_template_classlevelstats.
    /// Values that do not fit are written as comment to the end of the file.
    /// </summary>
    public partial class CreatureStatsDump
    {
        // levels with a bigger gap are most likely normal and heroic difficulty, both share one entry
        private const int MaxLevelGap = 4;

        // health of creatures in heroic dungeons is multiplied with this value
        private const double HeroicHealthMultiplier = 1.35;

        // melee and ranged damage is reduced by 5% for every level below this one
        private const int FullDamageLevel = 14;

        private sealed class SqlFile
        {
            private readonly List<string> _updates = new();
            private readonly List<string> _checks = new();

            public void Add(string comment, string values, uint entry, string problem)
            {
                var update = $"UPDATE creature_template SET {values} WHERE Entry={entry};";
                if (problem == null)
                    _updates.Add($"-- {comment}{Environment.NewLine}{update}");
                else
                    _checks.Add($"-- {comment} - {problem}" + (values == null ? "" : $"{Environment.NewLine}-- {update}"));
            }

            public void Write(string fileName, string header)
            {
                using var file = new StreamWriter(fileName);
                file.WriteLine($"-- {header}");
                file.WriteLine();
                _updates.ForEach(file.WriteLine);
                file.WriteLine();
                file.WriteLine("-- Not used, has to be checked");
                _checks.ForEach(file.WriteLine);
            }
        }

        private sealed record DamageResult(int Expansion, double Multiplier, double Variance, bool IsValid);

        private void WriteSql(string directory)
        {
            WriteAttackTimeSql(Path.Combine(directory, "creatureAttackTime.sql"));
            WriteResistanceSql(Path.Combine(directory, "creatureResistance.sql"));

            var baseStats = LoadBaseStats();
            if (baseStats == null)
                return;

            // class and expansion have to be right before a multiplier can be used
            WriteLevelSql(Path.Combine(directory, "creatureLevel.sql"), baseStats);
            WriteHealthSql(Path.Combine(directory, "creatureHealth.sql"), baseStats);
            WriteManaSql(Path.Combine(directory, "creatureMana.sql"), baseStats);
            WriteArmorSql(Path.Combine(directory, "creatureArmor.sql"), baseStats);
            WriteDamageSql(Path.Combine(directory, "creatureDamage.sql"), baseStats);
        }

        private static Dictionary<(int UnitClass, int Level), CreatureTemplateClassLevelStatsCmangosTbc> LoadBaseStats()
        {
            if (Settings.TargetedProject != TargetedProject.Cmangos || Settings.TargetedDatabase != TargetedDatabase.TheBurningCrusade)
            {
                Trace.WriteLine("Creature SQL with multipliers is only written with TargetedProject 1 (Cmangos) and TargetedDatabase 1 (The Burning Crusade).");
                return null;
            }

            var baseStats = SQLDatabase.Get<CreatureTemplateClassLevelStatsCmangosTbc>();
            if (baseStats == null || baseStats.Count == 0)
            {
                Trace.WriteLine("creature_template_classlevelstats could not be loaded, only the SQL for attack times and resistances is written. Is DBEnabled set?");
                return null;
            }

            return baseStats.ToDictionary(p => ((int)p.Data.Class, (int)p.Data.Level), p => p.Data);
        }

        /// <summary>
        /// Returns the multiplier with the fewest decimals that gives the sniffed value of every level, at most two decimals
        /// </summary>
        private static double? GetMultiplier(List<(double Value, double Base)> levels)
        {
            if (levels.Count == 0 || levels.Any(p => p.Base <= 0))
                return null;

            var highest = levels.MaxBy(p => p.Base);
            for (var decimals = 0; decimals <= 2; ++decimals)
            {
                var multiplier = Math.Round(highest.Value / highest.Base, decimals);
                if (multiplier > 0 && levels.All(p => Math.Abs(p.Value - p.Base * multiplier) <= 1.01))
                    return multiplier;
            }

            return null;
        }

        private static double GetBaseHealth(Dictionary<(int UnitClass, int Level), CreatureTemplateClassLevelStatsCmangosTbc> baseStats, PowerKey key, int expansion)
        {
            if (!baseStats.TryGetValue((key.UnitClass, key.Level), out var stats))
                return 0;

            return expansion == 0 ? stats.BaseHealthExp0 : stats.BaseHealthExp1;
        }

        /// <summary>
        /// Expansion and health multiplier are both sent in SMSG_QUERY_CREATURE_RESPONSE. Without it only the expansion
        /// with an even multiplier is right. The expansion stays null if both have the same base health.
        /// </summary>
        private Dictionary<uint, (int? Expansion, double? Multiplier, bool IsSniffed)> GetExpansions(Dictionary<(int UnitClass, int Level), CreatureTemplateClassLevelStatsCmangosTbc> baseStats)
        {
            var expansions = new Dictionary<uint, (int? Expansion, double? Multiplier, bool IsSniffed)>();
            foreach (var creature in _health.GroupBy(p => p.Key.Entry))
            {
                if (_templates.GetValueOrDefault(creature.Key) is { HealthScalingExpansion: not null } template)
                {
                    expansions[creature.Key] = ((int)template.HealthScalingExpansion, template.HealthModifier is { } value ? Math.Round(value, 4) : null, true);
                    continue;
                }

                // several values for one level are caused by auras, use the one seen most
                var levels = creature.GroupBy(p => p.Key.Level).Select(p => p.MaxBy(q => q.Value.Guids.Count).Key).ToList();
                var multipliers = new[] { 0, 1 }.Select(expansion => GetMultiplier(levels.Select(p => ((double)p.MaxValue, GetBaseHealth(baseStats, p, expansion))).ToList())).ToList();

                if (levels.All(p => GetBaseHealth(baseStats, p, 0) == GetBaseHealth(baseStats, p, 1)))
                    expansions[creature.Key] = (null, multipliers[0], false);
                else if (multipliers[0] == null != (multipliers[1] == null))
                    expansions[creature.Key] = (multipliers[0] != null ? 0 : 1, multipliers[0] ?? multipliers[1], false);
            }

            return expansions;
        }

        private string GetComment(uint entry, string text)
        {
            return string.Join(", ", new[] { entry.ToString(), _templates.GetValueOrDefault(entry)?.Name, text }.Where(p => !string.IsNullOrEmpty(p)));
        }

        private static string GetSniffs(params Sightings[] sightings)
        {
            return string.Join(", ", sightings.Select(p => Path.GetFileName(p.First.FileName)).Distinct());
        }

        private static string GetLevelProblem(CreatureInfo info)
        {
            var levels = info.Levels.Keys.ToList();
            if (levels.Zip(levels.Skip(1), (a, b) => b - a).Any(p => p > MaxLevelGap))
                return "levels too far apart, normal and heroic?";

            return info.UnitClasses.Count > 1 ? "several classes" : null;
        }

        private void WriteLevelSql(string fileName, Dictionary<(int UnitClass, int Level), CreatureTemplateClassLevelStatsCmangosTbc> baseStats)
        {
            var expansions = GetExpansions(baseStats);
            var file = new SqlFile();
            foreach (var (entry, info) in _creatures)
            {
                var (expansion, _, isSniffed) = expansions.GetValueOrDefault(entry);
                var values = $"MinLevel={info.Levels.Keys.First()}, MaxLevel={info.Levels.Keys.Last()}, UnitClass={info.UnitClasses.First()}";
                if (expansion != null)
                    values += $", Expansion={expansion}";

                var source = isSniffed ? "" : expansion != null ? ", Expansion calculated from health" : ", Expansion unknown";
                file.Add(GetComment(entry, $"Levels (spawns): {string.Join(", ", info.Levels.Select(p => $"{p.Key} ({p.Value.Guids.Count})"))}{source} ({GetSniffs(info.Levels.Values.First(), info.Levels.Values.Last())})"), values, entry, GetLevelProblem(info));
            }

            file.Write(fileName, "Creature level, class and expansion from sniffs, a level that was not seen can be missing");
        }

        private void WriteAttackTimeSql(string fileName)
        {
            var file = new SqlFile();
            foreach (var (entry, info) in _creatures)
            {
                var values = new List<string>();
                var texts = new List<string>();
                string problem = null;

                void Add(string name, SortedDictionary<uint, Sightings> attackTimes)
                {
                    if (attackTimes.Count == 0)
                        return;

                    values.Add($"{name}BaseAttackTime={GetMostSeen(attackTimes)}");
                    texts.Add($"{name}: {string.Join(", ", attackTimes.Select(p => $"{p.Key} ({p.Value.Guids.Count})"))}");
                    if (attackTimes.Count > 1)
                        problem = "several attack times, aura?";
                }

                Add("Melee", info.MeleeAttackTimes);
                Add("Ranged", info.RangedAttackTimes);

                if (values.Count == 0)
                    file.Add(GetComment(entry, null), null, entry, "only seen with haste or slow");
                else
                    file.Add(GetComment(entry, $"{string.Join(", ", texts)} ({GetSniffs(info.MeleeAttackTimes.Concat(info.RangedAttackTimes).Select(p => p.Value).ToArray())})"),
                        string.Join(", ", values), entry, problem);
            }

            file.Write(fileName, "Creature attack times (spawns) from sniffs, only sightings without haste or slow (ModHaste 1)");
        }

        private void WriteResistanceSql(string fileName)
        {
            string GetResistances(Row row) => string.Join(", ", ResistanceNames.Skip(1)
                .Select(p => $"Resistance{p}={GetNumber(_armor, row, p) - GetNumber(_armor, row, p + "Pos") - GetNumber(_armor, row, p + "Neg")}"));

            var file = new SqlFile();
            foreach (var creature in _armor.Rows.GroupBy(p => p.Guid.GetEntry()).OrderBy(p => p.Key))
            {
                var resistances = creature.GroupBy(p => GetResistances(p)).OrderByDescending(p => p.Count()).ToList();
                var row = resistances[0].First();
                file.Add(GetComment(creature.Key, $"Level {GetNumber(_armor, row, "Level")} ({Path.GetFileName(row.FileName)})"), resistances[0].Key, creature.Key,
                    resistances.Count > 1 ? "several resistances, aura?" : null);
            }

            file.Write(fileName, "Creature resistances from sniffs without the part of auras");
        }

        private void WriteHealthSql(string fileName, Dictionary<(int UnitClass, int Level), CreatureTemplateClassLevelStatsCmangosTbc> baseStats)
        {
            var expansions = GetExpansions(baseStats);
            WritePowerSql(fileName, "Health", "HealthMultiplier", _health, creature => expansions.GetValueOrDefault(creature.Key).Multiplier,
                key => GetBaseHealth(baseStats, key, expansions.GetValueOrDefault(key.Entry).Expansion ?? 0));
        }

        private void WriteManaSql(string fileName, Dictionary<(int UnitClass, int Level), CreatureTemplateClassLevelStatsCmangosTbc> baseStats)
        {
            double GetBaseMana(PowerKey key) => baseStats.TryGetValue((key.UnitClass, key.Level), out var stats) ? stats.BaseMana : 0;

            WritePowerSql(fileName, "Mana", "PowerMultiplier", _mana, creature =>
            {
                if (_templates.GetValueOrDefault(creature.Key)?.ManaModifier is { } value)
                    return Math.Round(value, 4);

                return GetMultiplier(creature.GroupBy(p => p.Key.Level).Select(p => p.MaxBy(q => q.Value.Guids.Count).Key).Select(p => ((double)p.MaxValue, GetBaseMana(p))).ToList());
            }, GetBaseMana);
        }

        private void WritePowerSql(string fileName, string name, string multiplierName, Dictionary<PowerKey, Sightings> powers,
            Func<IGrouping<uint, KeyValuePair<PowerKey, Sightings>>, double?> getMultiplier, Func<PowerKey, double> getBase)
        {
            var file = new SqlFile();
            foreach (var creature in powers.GroupBy(p => p.Key.Entry).OrderBy(p => p.Key))
            {
                var isSniffed = _templates.ContainsKey(creature.Key);
                var multiplier = getMultiplier(creature);
                var problem = GetLevelProblem(_creatures[creature.Key]);

                bool IsExpected(PowerKey key)
                {
                    // the base value is rounded, so allow the difference it can make
                    return Math.Abs(key.MaxValue - getBase(key) * multiplier.Value) <= Math.Max(1.01, 0.51 * multiplier.Value);
                }

                // several values for one level are caused by auras, use the one that fits or the one seen most
                var levels = creature.GroupBy(p => p.Key.Level).OrderBy(p => p.Key)
                    .Select(p => p.OrderByDescending(q => multiplier != null && IsExpected(q.Key)).ThenByDescending(q => q.Value.Guids.Count).First().Key).ToList();

                if (multiplier == null)
                    problem ??= "multiplier is not sniffed and can not be calculated";
                else if (levels.FirstOrDefault(p => !IsExpected(p)) is { } wrong)
                    problem ??= $"level {wrong.Level} does not fit the multiplier";

                // there is no way to see the difficulty, a calculated multiplier could contain the one of heroic
                if (!isSniffed && name == "Health" && levels[^1].Level >= 70 && multiplier != null)
                {
                    var normal = multiplier.Value / HeroicHealthMultiplier;
                    if (Math.Abs(normal - Math.Round(normal, 1)) < 0.001)
                        problem ??= "calculated multiplier could be from heroic difficulty";
                }

                // values have to belong to the lowest and highest level
                var info = _creatures[creature.Key];
                if (levels[0].Level != info.Levels.Keys.First() || levels[^1].Level != info.Levels.Keys.Last())
                    problem ??= "not seen for every level";

                var values = $"MinLevel{name}={levels[0].MaxValue}, MaxLevel{name}={levels[^1].MaxValue}";
                if (multiplier != null)
                    values = string.Create(CultureInfo.InvariantCulture, $"{multiplierName}={multiplier}, {values}");

                file.Add(GetComment(creature.Key, $"{name}: {string.Join(", ", levels.Select(p => $"{p.MaxValue} (level {p.Level})"))}{(isSniffed ? "" : $", {multiplierName} calculated")} ({GetSniffs(powers[levels[0]], powers[levels[^1]])})"), values, creature.Key, problem);
            }

            file.Write(fileName, $"Creature {name.ToLowerInvariant()} from sniffs, {multiplierName} is from SMSG_QUERY_CREATURE_RESPONSE if it is not marked as calculated");
        }

        private static double GetNumber(ValueFile values, Row row, string name)
        {
            return Convert.ToDouble(row.Values[values.Columns.FindIndex(p => p.Name == name)] ?? 0);
        }

        private void WriteArmorSql(string fileName, Dictionary<(int UnitClass, int Level), CreatureTemplateClassLevelStatsCmangosTbc> baseStats)
        {
            double Get(Row row, string name) => GetNumber(_armor, row, name);
            (int UnitClass, int Level) GetKey(Row row) => ((int)Get(row, "UnitClass"), (int)Get(row, "Level"));

            // ArmorPos contains the agility, which is not multiplied: armor = base armor * multiplier + agility
            double GetArmor(Row row) => Get(row, "Armor") - Get(row, "ArmorPos") - Get(row, "ArmorNeg");

            // BaseArmor already contains the agility
            double GetBaseArmor(Row row) => baseStats.TryGetValue(GetKey(row), out var stats) ? (double)stats.BaseArmor - stats.Agility : 0;

            var file = new SqlFile();
            foreach (var creature in _armor.Rows.GroupBy(p => p.Guid.GetEntry()).OrderBy(p => p.Key))
            {
                var multipliers = creature.GroupBy(p => Math.Round(GetArmor(p) / GetBaseArmor(p), 2)).OrderByDescending(p => p.Count()).ToList();
                var row = multipliers[0].OrderByDescending(p => Get(p, "Level")).First();
                var armor = GetBaseArmor(row);

                string problem = null;
                if (armor <= 0)
                    problem = "no base armor, the multiplier can not be calculated";
                else if (multipliers.Count > 1)
                    problem = string.Create(CultureInfo.InvariantCulture, $"several multipliers: {string.Join(" / ", multipliers.Select(p => p.Key))}");
                else if (Math.Abs(GetArmor(row) - armor * multipliers[0].Key) > 1.01)
                    problem = "multiplier has more than two decimals";

                var text = string.Create(CultureInfo.InvariantCulture, $"Level {Get(row, "Level")}, Armor: {Get(row, "Armor")}, ArmorPos: {Get(row, "ArmorPos")}, base armor: {armor}");
                var values = armor <= 0 ? "ArmorMultiplier=1" : string.Create(CultureInfo.InvariantCulture, $"ArmorMultiplier={multipliers[0].Key}");

                // creature_template.Armor is the value of the highest level
                if ((int)Get(row, "Level") == _creatures[creature.Key].Levels.Keys.Last())
                    values += string.Create(CultureInfo.InvariantCulture, $", Armor={Get(row, "Armor")}");

                file.Add(GetComment(creature.Key, $"{text} ({Path.GetFileName(row.FileName)})"), values, creature.Key, problem);
            }

            file.Write(fileName, "Creature armor from sniffs, Armor = base armor * ArmorMultiplier + agility");
        }

        private void WriteDamageSql(string fileName, Dictionary<(int UnitClass, int Level), CreatureTemplateClassLevelStatsCmangosTbc> baseStats)
        {
            double Get(Row row, string name) => GetNumber(_damage, row, name);
            (int UnitClass, int Level) GetKey(Row row) => ((int)Get(row, "UnitClass"), (int)Get(row, "Level"));
            var expansions = GetExpansions(baseStats);

            // haste and slows change the attack time but not the damage
            double GetAttackTime(Row row) => Get(row, "ModHaste") > 0 ? Get(row, "MeleeAttackTime") / 1000 / Get(row, "ModHaste") : 0;

            double GetLevelFactor(Row row) => Math.Min(1, 1 - 0.05 * (FullDamageLevel - Get(row, "Level")));

            DamageResult Calculate(Row row, int expansion)
            {
                if (!baseStats.TryGetValue(GetKey(row), out var stats) || GetAttackTime(row) <= 0)
                    return null;

                double damage = expansion == 0 ? stats.BaseDamageExp0 : stats.BaseDamageExp1;

                // Beast Lore does not show the attack power
                var power = Get(row, "AttackPower") > 0 ? Get(row, "AttackPower") : stats.BaseMeleeAttackPower;
                if (damage <= 0 || power <= 0)
                    return null;

                power = (power + Get(row, "AttackPowerModPos") + Get(row, "AttackPowerModNeg")) * (1 + Get(row, "AttackPowerMultiplier"));

                // damage = multiplier * level factor * time * (base * (1 -/+ variance / 2) + attack power / 14)
                var time = GetAttackTime(row) * GetLevelFactor(row);
                var multiplier = (Get(row, "MinDamage") + Get(row, "MaxDamage")) / 2 / time / (damage + power / 14);
                var variance = (Get(row, "MaxDamage") - Get(row, "MinDamage")) / time / multiplier / damage;

                // a wrong base damage, attack power or a damage aura gives an uneven variance
                var isValid = variance > 0.05 && Math.Abs(variance - Math.Round(variance, 1)) < 0.004;
                return new DamageResult(expansion, multiplier, Math.Round(variance, isValid ? 1 : 3), isValid);
            }

            var file = new SqlFile();
            foreach (var creature in _damage.Rows.GroupBy(p => p.Guid.GetEntry()).OrderBy(p => p.Key))
            {
                var (expansion, _, isSniffed) = expansions.GetValueOrDefault(creature.Key);
                var usedExpansions = expansion != null ? new[] { expansion.Value } : new[] { 0, 1 };
                var results = creature.SelectMany(row => usedExpansions.Select(p => (Row: row, Result: Calculate(row, p))))
                    .Where(p => p.Result != null).ToList();

                var valid = results.Where(p => p.Result.IsValid).ToList();
                var source = valid.Count != 0 ? valid[0] : results.Count != 0 ? results[0] : (Row: creature.First(), Result: null);
                var multipliers = valid.Select(p => Math.Round(p.Result.Multiplier, 2)).Distinct().Order().ToList();

                string problem = null;
                if (source.Result == null)
                    problem = "attack time or base values are missing";
                else if (valid.Count == 0)
                    problem = "does not fit the formula, aura?";
                else if (expansion == null && valid.Select(p => p.Result.Expansion).Distinct().Count() < 2)
                    problem = "expansion is unknown and changes the multiplier";
                else if (multipliers[^1] - multipliers[0] > 0.011)
                    problem = string.Create(CultureInfo.InvariantCulture, $"several multipliers: {string.Join(" / ", multipliers)}");
                else if (Math.Abs(source.Result.Multiplier - Math.Round(source.Result.Multiplier, 1)) > 0.0005 * source.Result.Multiplier)
                    problem = "multiplier is not round";

                var multiplier = source.Result == null ? 0 : Math.Round(source.Result.Multiplier, problem == null ? 1 : 3);
                var text = string.Create(CultureInfo.InvariantCulture, $"Level {Get(source.Row, "Level")}, Damage: {Get(source.Row, "MinDamage"):0.##} - {Get(source.Row, "MaxDamage"):0.##}");
                text += Get(source.Row, "AttackPower") > 0 ? $", AttackPower: {Get(source.Row, "AttackPower")}" : ", AttackPower not sniffed";
                if (!isSniffed)
                    text += expansion != null ? ", Expansion calculated from health" : ", Expansion unknown";

                var values = source.Result == null ? null : string.Create(CultureInfo.InvariantCulture, $"DamageMultiplier={multiplier}, DamageVariance={source.Result.Variance}");
                file.Add(GetComment(creature.Key, $"{text} ({Path.GetFileName(source.Row.FileName)})"), values, creature.Key, problem);
            }

            file.Write(fileName, $"Creature damage from sniffs, Damage = DamageMultiplier * attack time in seconds * (BaseDamage * (1 -/+ DamageVariance / 2) + AttackPower / 14), 5% less per level below {FullDamageLevel}");
        }
    }
}
