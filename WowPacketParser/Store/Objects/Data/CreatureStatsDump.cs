using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using WowPacketParser.Enums;
using WowPacketParser.Misc;
using WowPacketParser.Proto;
using WowPacketParser.Store.Objects.UpdateFields;

namespace WowPacketParser.Store.Objects.Data
{
    /// <summary>
    /// Collects raw creature values to calculate creature_template multipliers.
    /// Not cleared between sniffs, so the files always contain all sniffs of one run.
    /// </summary>
    public partial class CreatureStatsDump
    {
        private sealed class CreatureInfo
        {
            public HashSet<WowGuid> Guids { get; } = new();
            public SortedSet<uint> Maps { get; } = new();
            public SortedSet<byte> UnitClasses { get; } = new();
            public SortedDictionary<int, Sightings> Levels { get; } = new();
            public SortedDictionary<uint, Sightings> MeleeAttackTimes { get; } = new();
            public SortedDictionary<uint, Sightings> RangedAttackTimes { get; } = new();
        }

        private sealed record Sighting(WowGuid Guid, DateTime Time, string FileName, int PacketNumber);

        /// <summary>
        /// All spawns with the same value and the first sighting as source
        /// </summary>
        private sealed class Sightings
        {
            public Sighting First { get; }
            public HashSet<WowGuid> Guids { get; } = new();

            public Sightings(Sighting first)
            {
                First = first;
            }
        }

        private sealed record PowerKey(uint Entry, int Level, byte UnitClass, long MaxValue, int BaseValue);
        private sealed record Row(WowGuid Guid, DateTime Time, string FileName, int PacketNumber, object[] Values);
        private sealed record AuraChange(DateTime Time, bool IsFullUpdate, List<(uint Slot, uint SpellId)> Auras);
        private sealed record Column(string Name, Func<IUnitData, object> Get);

        // the aura packet can arrive shortly after the values
        private static readonly TimeSpan AuraDelay = TimeSpan.FromMilliseconds(200);

        private static readonly string[] StatNames = { "Strength", "Agility", "Stamina", "Intellect", "Spirit" };
        private static readonly string[] ResistanceNames = { "Armor", "Holy", "Fire", "Nature", "Frost", "Shadow", "Arcane" };

        private static readonly List<Column> CommonColumns = new()
        {
            new("Level", d => d.Level),
            new("UnitClass", d => d.ClassId)
        };

        private static readonly List<Column> StatColumns = StatNames.SelectMany((name, i) => new Column[]
        {
            new(name, d => d.Stats?[i]),
            new(name + "Pos", d => d.StatPosBuff?[i]),
            new(name + "Neg", d => d.StatNegBuff?[i])
        }).ToList();

        private static readonly List<Column> ResistanceColumns = ResistanceNames.SelectMany((name, i) => new Column[]
        {
            new(name, d => d.Resistances?[i]),
            new(name + "Pos", d => d.ResistanceBuffModsPositive?[i]),
            new(name + "Neg", d => d.ResistanceBuffModsNegative?[i])
        }).ToList();

        private static readonly List<Column> DamageColumns = new()
        {
            new("MinDamage", d => d.MinDamage),
            new("MaxDamage", d => d.MaxDamage),
            new("MinOffHandDamage", d => d.MinOffHandDamage),
            new("MaxOffHandDamage", d => d.MaxOffHandDamage),
            new("MinRangedDamage", d => d.MinRangedDamage),
            new("MaxRangedDamage", d => d.MaxRangedDamage),
            new("AttackPower", d => d.AttackPower),
            new("AttackPowerModPos", d => d.AttackPowerModPos),
            new("AttackPowerModNeg", d => d.AttackPowerModNeg),
            new("AttackPowerMultiplier", d => d.AttackPowerMultiplier),
            new("RangedAttackPower", d => d.RangedAttackPower),
            new("RangedAttackPowerModPos", d => d.RangedAttackPowerModPos),
            new("RangedAttackPowerModNeg", d => d.RangedAttackPowerModNeg),
            new("RangedAttackPowerMultiplier", d => d.RangedAttackPowerMultiplier)
        };

        private static readonly List<Column> AttackTimeColumns = new()
        {
            new("MeleeAttackTime", d => d.AttackRoundBaseTime[0]),
            new("OffHandAttackTime", d => d.AttackRoundBaseTime[1]),
            new("RangedAttackTime", d => d.AttackRoundBaseTime[2]),
            new("ModHaste", d => d.ModHaste)
        };

        private readonly ValueFile _armor = new(ResistanceColumns, StatColumns);
        private readonly ValueFile _damage = new(DamageColumns, AttackTimeColumns.Concat(StatColumns).ToList());

        private readonly SortedDictionary<uint, CreatureInfo> _creatures = new();
        private readonly Dictionary<PowerKey, Sightings> _health = new();
        private readonly Dictionary<PowerKey, Sightings> _mana = new();
        private readonly Dictionary<WowGuid, List<AuraChange>> _auras = new();
        private readonly Dictionary<uint, CreatureTemplate> _templates = new();

        /// <summary>
        /// One row for every packet that changes one of the trigger columns. A row holds all values of the creature
        /// at that time, so values with and without buffs are never mixed.
        /// </summary>
        private sealed class ValueFile
        {
            private readonly int _triggerCount;
            private readonly Dictionary<WowGuid, object[]> _current = new();

            public List<Column> Columns { get; }
            public List<Row> Rows { get; } = new();

            public ValueFile(List<Column> triggerColumns, List<Column> otherColumns)
            {
                _triggerCount = triggerColumns.Count;
                Columns = triggerColumns.Concat(CommonColumns).Concat(otherColumns).ToList();
            }

            public void Reset(WowGuid guid)
            {
                _current[guid] = new object[Columns.Count];
            }

            public void Update(WowGuid guid, IUnitData data, Packet packet)
            {
                if (!_current.TryGetValue(guid, out var values))
                    return;

                var changed = false;
                for (var i = 0; i < Columns.Count; ++i)
                {
                    var value = Columns[i].Get(data);
                    if (value == null)
                        continue;

                    values[i] = value;
                    changed |= i < _triggerCount;
                }

                // the first column is only visible with Mind Control or Beast Lore
                if (changed && values[0] != null && Convert.ToSingle(values[0]) > 0.0f)
                    Rows.Add(new Row(guid, packet.Time, packet.FileName, packet.Number, (object[])values.Clone()));
            }
        }

        public void AddCreate(WoWObject obj, IUnitData data, Packet packet)
        {
            if (obj.Guid.GetHighType() != HighGuidType.Creature && obj.Guid.GetHighType() != HighGuidType.Vehicle)
                return;

            // values of player summons depend on the player
            if (data.SummonedBy?.GetHighType() == HighGuidType.Player || data.CreatedBy?.GetHighType() == HighGuidType.Player)
                return;

            if (data.Level == null || data.ClassId == null)
                return;

            AddInfo(obj, data, packet);
            AddPower(_health, obj.Guid, data, packet, data.MaxHealth, data.BaseHealth);
            AddPower(_mana, obj.Guid, data, packet, data.MaxPower[0], data.BaseMana);

            _armor.Reset(obj.Guid);
            _damage.Reset(obj.Guid);
            AddUpdate(obj.Guid, data, packet);
        }

        public void AddUpdate(WowGuid guid, IUnitData data, Packet packet)
        {
            _armor.Update(guid, data, packet);
            _damage.Update(guid, data, packet);
        }

        public void AddAuras(WowGuid guid, PacketAuraUpdate update, bool isFullUpdate, DateTime time)
        {
            if (!guid.HasEntry())
                return;

            if (!_auras.TryGetValue(guid, out var changes))
                _auras.Add(guid, changes = new List<AuraChange>());

            changes.Add(new AuraChange(time, isFullUpdate, update.Updates.Select(p => ((uint)p.Slot, p.Remove ? 0u : (uint)p.Spell)).ToList()));
        }

        public void AddTemplate(CreatureTemplate template)
        {
            _templates[template.Entry.Value] = template;
        }

        public void Write(string directory)
        {
            if (_creatures.Count == 0)
                return;

            WriteLevels(Path.Combine(directory, "creatureLevel.txt"));
            WritePower(Path.Combine(directory, "creatureHealth.txt"), "Health", _health);
            WritePower(Path.Combine(directory, "creatureMana.txt"), "Mana", _mana);
            WriteValues(Path.Combine(directory, "creatureArmor.txt"), _armor);
            WriteValues(Path.Combine(directory, "creatureDamage.txt"), _damage);
            WriteSql(directory);
        }

        private void AddInfo(WoWObject obj, IUnitData data, Packet packet)
        {
            var entry = obj.Guid.GetEntry();
            if (!_creatures.TryGetValue(entry, out var info))
                _creatures.Add(entry, info = new CreatureInfo());

            info.Maps.Add(obj.Map);
            info.UnitClasses.Add(data.ClassId.Value);

            info.Guids.Add(obj.Guid);
            AddSighting(info.Levels, data.Level.Value, obj.Guid, packet);

            // attack times contain haste and slows, only use them without any
            if (data.ModHaste == 1.0f)
            {
                AddAttackTime(info.MeleeAttackTimes, data.AttackRoundBaseTime[0], obj.Guid, packet);
                AddAttackTime(info.RangedAttackTimes, data.AttackRoundBaseTime[2], obj.Guid, packet);
            }
        }

        private static void AddSighting<T>(IDictionary<T, Sightings> values, T value, WowGuid guid, Packet packet)
        {
            if (!values.TryGetValue(value, out var sightings))
                values.Add(value, sightings = new Sightings(new Sighting(guid, packet.Time, packet.FileName, packet.Number)));

            sightings.Guids.Add(guid);
        }

        private static void AddAttackTime(SortedDictionary<uint, Sightings> attackTimes, uint? attackTime, WowGuid guid, Packet packet)
        {
            if (attackTime is > 0)
                AddSighting(attackTimes, attackTime.Value, guid, packet);
        }

        private static void AddPower(Dictionary<PowerKey, Sightings> powers, WowGuid guid, IUnitData data, Packet packet, long? maxValue, int? baseValue)
        {
            if (maxValue is > 0)
                AddSighting(powers, new PowerKey(guid.GetEntry(), data.Level.Value, data.ClassId.Value, maxValue.Value, baseValue ?? 0), guid, packet);
        }

        private void WriteLevels(string fileName)
        {
            using var file = new StreamWriter(fileName);
            WriteLine(file, "Entry", "MinLevel", "MaxLevel", "UnitClass", "HealthScalingExpansion", "Classification", "HpMulti", "EnergyMulti",
                "MeleeAttackTime", "RangedAttackTime", "Maps", "Spawns", "Levels", "MeleeAttackTimes", "RangedAttackTimes", "LevelSources", "AttackTimeSources");

            foreach (var (entry, info) in _creatures)
            {
                var template = _templates.GetValueOrDefault(entry);
                WriteLine(file, entry, info.Levels.Keys.First(), info.Levels.Keys.Last(), string.Join(",", info.UnitClasses),
                    (int?)template?.HealthScalingExpansion, (int?)template?.Rank, template?.HealthModifier, template?.ManaModifier,
                    GetMostSeen(info.MeleeAttackTimes), GetMostSeen(info.RangedAttackTimes), string.Join(",", info.Maps), info.Guids.Count,
                    GetCounts(info.Levels), GetCounts(info.MeleeAttackTimes), GetCounts(info.RangedAttackTimes),
                    GetSources(info.Levels), GetSources(info.MeleeAttackTimes));
            }
        }

        private void WritePower(string fileName, string name, Dictionary<PowerKey, Sightings> powers)
        {
            using var file = new StreamWriter(fileName);
            WriteLine(file, "Entry", "Level", "UnitClass", "Max" + name, "Base" + name, "Spawns", "Guid", "Time", "PacketNumber", "Sniff");

            foreach (var (key, sightings) in powers.OrderBy(p => p.Key.Entry).ThenBy(p => p.Key.Level).ThenByDescending(p => p.Value.Guids.Count))
                WriteLine(file, key.Entry, key.Level, key.UnitClass, key.MaxValue, key.BaseValue, sightings.Guids.Count, GetSource(sightings.First));
        }

        private void WriteValues(string fileName, ValueFile values)
        {
            using var file = new StreamWriter(fileName);
            WriteLine(file, new object[] { "Entry" }.Concat(values.Columns.Select(p => p.Name))
                .Concat(new[] { "Auras", "Count", "Guid", "Time", "PacketNumber", "Sniff" }).ToArray());

            // identical values are written once, with the first sighting as source
            foreach (var group in values.Rows.GroupBy(GetRowText).OrderBy(p => p.First().Guid.GetEntry()))
            {
                var row = group.First();
                WriteLine(file, group.Key, group.Count(), GetSource(new Sighting(row.Guid, row.Time, row.FileName, row.PacketNumber)));
            }
        }

        private string GetRowText(Row row)
        {
            return GetLine(new object[] { row.Guid.GetEntry() }.Concat(row.Values)
                .Append(string.Join(" ", GetAuras(row.Guid, row.Time + AuraDelay))));
        }

        private IEnumerable<uint> GetAuras(WowGuid guid, DateTime time)
        {
            var auras = new Dictionary<uint, uint>();
            foreach (var change in _auras.GetValueOrDefault(guid, new List<AuraChange>()).TakeWhile(p => p.Time <= time))
            {
                if (change.IsFullUpdate)
                    auras.Clear();

                foreach (var (slot, spellId) in change.Auras)
                {
                    if (spellId == 0)
                        auras.Remove(slot);
                    else
                        auras[slot] = spellId;
                }
            }

            return auras.Values.OrderBy(p => p);
        }

        private static uint GetMostSeen(SortedDictionary<uint, Sightings> values)
        {
            return values.Count == 0 ? 0 : values.MaxBy(p => p.Value.Guids.Count).Key;
        }

        private static string GetCounts<T>(SortedDictionary<T, Sightings> values)
        {
            return string.Join(", ", values.Select(p => $"{p.Key}x{p.Value.Guids.Count}"));
        }

        private static string GetSources<T>(SortedDictionary<T, Sightings> values)
        {
            return string.Join(", ", values.Select(p => $"{p.Key}: {GetSource(p.Value.First).Replace('\t', ' ')}"));
        }

        private static string GetSource(Sighting sighting)
        {
            return GetLine(new object[] { $"0x{sighting.Guid.High:X16}{sighting.Guid.Low:X16}", sighting.Time.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                sighting.PacketNumber, Path.GetFileName(sighting.FileName) });
        }

        private static string GetLine(IEnumerable<object> values)
        {
            return string.Join("\t", values.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture)));
        }

        private static void WriteLine(StreamWriter file, params object[] values)
        {
            file.WriteLine(GetLine(values));
        }
    }
}
