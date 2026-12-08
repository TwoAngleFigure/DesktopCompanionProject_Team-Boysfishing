using System;
using System.Collections.Generic;
using System.Linq;
using DesktopCompanion.Core;
using DesktopCompanion.Data;
using DesktopCompanion.Entities;

namespace DesktopCompanion.Systems
{
    public static class EquipmentRule
    {
        internal static readonly IReadOnlyList<ItemRarity> Rarities = Array.AsReadOnly(new[]
            { ItemRarity.Normal, ItemRarity.Uncommon, ItemRarity.Rare, ItemRarity.Epic, ItemRarity.Legendary });

        public static bool TryCreateState(DataManager data, EquipmentCreateRequest request, Random random,
            out EquipmentState state, out EquipmentError error, EquipmentCommonSettings settings = null)
        {
            state = null; error = EquipmentError.InvalidRequest;
            if (data == null || request.DataId <= 0 || !Enum.IsDefined(typeof(EquipmentSource), request.Source)) return false;
            if (request.Source == EquipmentSource.Shop)
                return TryGetFixedProfile(data, request.DataId, request.FixedProfileId, out state, out error);
            if (request.FixedProfileId != 0 || random == null) return false;
            var definition = data.GetData<ItemData_Equipment_New>(request.DataId);
            error = EquipmentError.InvalidDataId;
            if (definition == null) return false;
            settings ??= EquipmentCommonSettings.Load();
            error = EquipmentError.InvalidRule;
            if (EquipmentDataValidator.ValidateRandom(data, definition, settings).Count != 0) return false;
            ItemRarity rarity = Pick(Rarities, r => EquipmentCommonSettings.WeightOrDefault(settings, r), random);
            MainStatValue? main = null;
            if (HasMain(definition.MountingArea))
            {
                TryGetMainDomain(definition, out var domain);
                domain.Range(rarity, out int first, out int count);
                main = new MainStatValue(definition.MainStat, domain.At(first + random.Next(count)));
            }
            var candidates = data.GetAll<EquipmentOptionPool>()
                .Where(x => x.MountingAreas.Contains(definition.MountingArea)).OrderBy(x => x.ID).ToList();
            var options = new List<EquipmentOption>();
            for (int i = 0; i < OptionCount(rarity); i++)
            {
                // 기존처럼 복원 추출한다. 수치는 float 범위에서 균등 추첨한다.
                var option = Pick(candidates, x => x.Weight, random);
                float value = (float)((double)option.Min + ((double)option.Max - option.Min) * random.NextDouble());
                options.Add(new EquipmentOption(option.Stat, option.Operation, value, option.ID));
            }
            state = new EquipmentState(definition.ID, rarity, main, options);
            error = EquipmentError.None;
            return true;
        }

        public static bool TryCreateEntity(DataManager data, EntityManager entities, EquipmentCreateRequest request,
            Random random, out EntityHandle handle, out EquipmentError error)
        {
            handle = default;
            if (entities == null) { error = EquipmentError.InvalidRequest; return false; }
            if (!TryCreateState(data, request, random, out var state, out error)) return false;
            handle = entities.Create<ItemData_Equipment_New>(request.DataId);
            var equipment = entities.Get<Entity_Equipment_New>(handle);
            if (equipment != null && equipment.TryInitializeState(state)) return true;
            entities.Destroy(handle); handle = default; error = EquipmentError.InvalidRequest; return false;
        }

        /// <summary>상점 미리보기와 생산이 같은 고정값을 사용한다. 난수/핸들을 만들지 않는다.</summary>
        public static bool TryGetFixedProfile(DataManager data, int dataId, int profileId,
            out EquipmentState state, out EquipmentError error)
        {
            state = null;
            error = EquipmentError.InvalidRequest;
            if (data == null || dataId <= 0 || profileId <= 0)
                return false;
            var definition = data.GetData<ItemData_Equipment_New>(dataId);
            error = EquipmentError.InvalidDataId;
            if (definition == null)
                return false;
            error = EquipmentError.InvalidRule;
            var profile = data.GetData<EquipmentFixedProfile>(profileId);
            if (!ValidDefinition(definition) || profile == null || profile.EquipmentId != dataId
                || !ValidRarity(profile.Rarity) || profile.MainValue.HasValue != HasMain(definition.MountingArea)
                || (profile.MainValue.HasValue && !Finite(profile.MainValue.Value)))
                return false;
            var rows = data.GetAll<EquipmentFixedOption>().Where(x => x.ProfileId == profileId)
                .OrderBy(x => x.Index).ToList();
            if (rows.Count != OptionCount(profile.Rarity))
                return false;
            var options = new List<EquipmentOption>();
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.ID <= 0 || row.Index != i || !Finite(row.Value))
                    return false;
                if (!SupportedOption(row.Stat, row.Operation))
                {
                    error = EquipmentError.UnsupportedStat;
                    return false;
                }
                options.Add(new EquipmentOption(row.Stat, row.Operation, row.Value));
            }
            MainStatValue? main = profile.MainValue.HasValue
                ? new MainStatValue(definition.MainStat, profile.MainValue.Value) : null;
            state = new EquipmentState(dataId, profile.Rarity, main, options);
            error = EquipmentError.None;
            return true;
        }

        /// <summary>확정값만 저장 DTO로 복사한다. 반환값을 수정해도 원본 장비는 바뀌지 않는다.</summary>
        public static bool TryCaptureState(EquipmentState state, out EquipmentStateSave save, out EquipmentError error)
        {
            save = null;
            error = EquipmentError.InvalidRequest;
            if (state == null)
                return false;
            save = new EquipmentStateSave
            {
                Version = state.Version, DataId = state.DataId, Rarity = state.Rarity.ToString(),
                Main = state.Main.HasValue ? new MainStatValueSave
                { Kind = state.Main.Value.Kind.ToString(), Value = state.Main.Value.Value } : null,
                Options = state.Options.Select(x => new EquipmentOptionSave
                { OptionId = x.OptionId, Stat = x.Stat.ToString(), Operation = x.Operation.ToString(), Value = x.Value }).ToList()
            };
            error = EquipmentError.None;
            return true;
        }

        /// <summary>생산 표를 조회하지 않는다. 저장 당시의 수치·레어도·옵션 순서/중복을 유지한다.</summary>
        public static bool TryRestoreState(ItemData_Equipment_New definition, EquipmentStateSave save,
            out EquipmentState state, out EquipmentError error)
        {
            state = null;
            error = EquipmentError.InvalidSave;
            if (definition == null || save == null || (save.Version != 1 && save.Version != EquipmentState.CurrentVersion)
                || save.DataId <= 0 || save.DataId != definition.ID
                || !Enum.IsDefined(typeof(EquipmentMountingArea), definition.MountingArea)
                || !TryEnumName(save.Rarity, out ItemRarity rarity) || !ValidRarity(rarity)
                || save.Options == null || save.Options.Count != OptionCount(rarity)
                || (save.Main != null) != HasMain(definition.MountingArea))
                return false;
            MainStatValue? main = null;
            if (save.Main != null)
            {
                if (!TryEnumName(save.Main.Kind, out MainStatKind kind) || kind == MainStatKind.None
                    || !save.Main.Value.HasValue || !Finite(save.Main.Value.Value))
                    return false;
                main = new MainStatValue(kind, save.Main.Value.Value);
            }
            var options = new List<EquipmentOption>();
            foreach (var option in save.Options)
            {
                if (option == null || (save.Version >= 2 && !option.OptionId.HasValue) || option.OptionId < 0 || !option.Value.HasValue || !Finite(option.Value.Value)
                    || !TryEnumName(option.Stat, out PlayerStat_New stat)
                    || !TryEnumName(option.Operation, out ModifierOperation_New operation)
                    || !SupportedOption(stat, operation))
                    return false;
                options.Add(new EquipmentOption(stat, operation, option.Value.Value, option.OptionId ?? 0));
            }
            state = new EquipmentState(save.DataId, rarity, main, options);
            error = EquipmentError.None;
            return true;
        }

        public static bool TryGetEffects(EquipmentState state, out EquipmentEffects effects, out EquipmentError error)
        {
            effects = null;
            error = EquipmentError.InvalidRequest;
            if (state == null)
                return false;
            effects = new EquipmentEffects(state);
            error = EquipmentError.None;
            return true;
        }

        public static IReadOnlyList<EquipmentDataIssue> ValidateData(IEnumerable<GameData> source, EquipmentCommonSettings settings = null)
            => EquipmentDataValidator.Validate(source, settings ?? EquipmentCommonSettings.Load());


        internal static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        internal static bool ValidRarity(ItemRarity rarity) => OptionCount(rarity) >= 0;
        internal static int OptionCount(ItemRarity rarity) => rarity switch
        {
            ItemRarity.Normal => 0, ItemRarity.Uncommon => 1, ItemRarity.Rare => 2,
            ItemRarity.Epic => 3, ItemRarity.Legendary => 4, _ => -1
        };
        internal static bool SupportedOption(PlayerStat_New stat, ModifierOperation_New operation)
            => Enum.IsDefined(typeof(PlayerStat_New), stat) && Enum.IsDefined(typeof(ModifierOperation_New), operation);
        internal static bool HasMain(EquipmentMountingArea area) => area == EquipmentMountingArea.FishingRod
            || area == EquipmentMountingArea.FishingLine || area == EquipmentMountingArea.Reel || area == EquipmentMountingArea.Lure;
        internal static bool ValidDefinition(ItemData_Equipment_New definition) => definition.ID > 0 && definition.Tier > 0
            && Enum.IsDefined(typeof(EquipmentMountingArea), definition.MountingArea)
            && Enum.IsDefined(typeof(MainStatKind), definition.MainStat)
            && HasMain(definition.MountingArea) == (definition.MainStat != MainStatKind.None);
        private static bool TryEnumName<T>(string text, out T value) where T : struct, Enum
            => Enum.TryParse(text, false, out value) && Enum.IsDefined(typeof(T), value) && value.ToString() == text;
        internal static T Pick<T>(IReadOnlyList<T> rows, Func<T, int> weight, Random random)
        {
            long total = rows.Sum(x => (long)weight(x));
            double roll = random.NextDouble() * total;
            long cumulative = 0;
            foreach (var row in rows) { cumulative += weight(row); if (roll < cumulative) return row; }
            throw new InvalidOperationException("유효한 양수 가중치 후보가 없습니다.");
        }
        internal sealed class MainDomain
        {
            internal float Min;
            internal int Count;
            internal float At(int index) => (float)((double)Min + index);
            internal bool Range(ItemRarity rarity, out int first, out int count)
            {
                first = 0; count = 0;
                if (Count <= 1) return false;
                int band = rarity switch { ItemRarity.Normal => 0, ItemRarity.Uncommon => 1,
                    ItemRarity.Rare => 2, ItemRarity.Epic => 3, ItemRarity.Legendary => 4, _ => -1 };
                if (band < 0) return false;
                long intervals = Count - 1L;
                first = (int)((band * intervals + 4) / 5);
                int end = band == 4 ? Count : (int)(((band + 1) * intervals + 4) / 5);
                count = end - first; return count > 0;
            }
        }
        internal static bool TryGetMainDomain(ItemData_Equipment_New definition, out MainDomain domain)
        {
            domain = null;
            if (!Finite(definition.MainMin) || !Finite(definition.MainMax) || definition.MainMin > definition.MainMax) return false;
            double span = (double)definition.MainMax - definition.MainMin;
            double rounded = Math.Round(span);
            if (rounded < 0 || rounded >= int.MaxValue || Math.Abs(span - rounded) > 0.00001) return false;
            domain = new MainDomain { Min = definition.MainMin, Count = (int)rounded + 1 };
            if (domain.At(domain.Count - 1) != definition.MainMax) { domain = null; return false; }
            return true;
        }
    }
}
