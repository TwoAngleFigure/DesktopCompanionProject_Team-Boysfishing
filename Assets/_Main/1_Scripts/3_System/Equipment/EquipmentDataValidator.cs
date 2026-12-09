using System;
using System.Collections.Generic;
using System.Linq;
using DesktopCompanion.Core;
using DesktopCompanion.Data;

namespace DesktopCompanion.Systems
{
    internal static class EquipmentDataValidator
    {
        internal static IReadOnlyList<EquipmentDataIssue> Validate(IEnumerable<GameData> source, EquipmentCommonSettings settings)
        {
            var issues = new List<EquipmentDataIssue>();
            if (source == null) { issues.Add(new EquipmentDataIssue("Equipment", 0, "data", "데이터가 없습니다.")); return issues; }
            var rows = source.Where(x => x != null).ToList();
            foreach (var duplicate in rows.GroupBy(x => (x.GetType(), x.ID)).Where(x => x.Count() > 1))
                Add(issues, duplicate.First(), "m_id", "중복 ID입니다.");
            var data = new DataManager(); data.Load(rows.GroupBy(x => (x.GetType(), x.ID)).Select(x => x.First()));
            foreach (var option in data.GetAll<EquipmentOptionPool>()) ValidateOption(option, issues);
            foreach (var definition in data.GetAll<ItemData_Equipment_New>()) issues.AddRange(ValidateRandom(data, definition, settings));
            foreach (var row in data.GetAll<EquipmentFixedOption>())
                if (row.ID <= 0 || data.GetData<EquipmentFixedProfile>(row.ProfileId) == null || row.Index < 0
                    || !EquipmentRule.Finite(row.Value) || !EquipmentRule.SupportedOption(row.Stat, row.Operation))
                    Add(issues, row, "m_profileId/m_index/m_stat/m_operation/m_value", "고정 프로필·순번·효과를 확인하세요.");
            foreach (var profile in data.GetAll<EquipmentFixedProfile>())
                if (!EquipmentRule.TryGetFixedProfile(data, profile.EquipmentId, profile.ID, out _, out var error))
                    Add(issues, profile, "m_equipmentId/m_rarity/m_mainValue", $"고정 사양이 유효하지 않습니다: {error}");
            foreach (var product in data.GetAll<ShopProducts_New>().Where(x => x.EquipmentProfileId != 0))
            {
                var profile = data.GetData<EquipmentFixedProfile>(product.EquipmentProfileId);
                if (product.ItemType != ItemType.Equipment || profile == null || profile.EquipmentId != product.BaseId)
                    Add(issues, product, "m_equipmentProfileId", "상품과 같은 장비의 고정 프로필이 필요합니다.");
            }
            return issues.AsReadOnly();
        }
        internal static List<EquipmentDataIssue> ValidateRandom(DataManager data, ItemData_Equipment_New definition, EquipmentCommonSettings settings)
        {
            var issues = new List<EquipmentDataIssue>();
            if (!EquipmentRule.ValidDefinition(definition))
            { Add(issues, definition, "m_tier/m_mountingArea/m_mainStat", "부위에 맞는 주스탯과 양의 티어가 필요합니다."); return issues; }
            if (EquipmentRule.Rarities.Any(r => EquipmentCommonSettings.WeightOrDefault(settings,r) < 0)
                || !EquipmentRule.Rarities.Any(r => EquipmentCommonSettings.WeightOrDefault(settings,r) > 0))
            { Add(issues, definition, "CommonSettings", "공통 가중치는 0 이상이며 양수 가중치가 하나 이상 필요합니다."); return issues; }
            if (EquipmentRule.HasMain(definition.MountingArea))
            {
                if (!EquipmentRule.TryGetMainDomain(definition, out var domain))
                    Add(issues, definition, "m_mainMin/m_mainMax", "유한한 min/max와 간격 1로 표현되는 범위가 필요합니다.");
                else foreach (var rarity in EquipmentRule.Rarities.Where(r => EquipmentCommonSettings.WeightOrDefault(settings,r)>0))
                    if (!domain.Range(rarity, out _, out _)) Add(issues, definition, "m_mainMin/m_mainMax", $"{rarity}의 20% 구간에 후보 수치가 없습니다.");
            }
            else if (definition.MainMin != 0 || definition.MainMax != 0)
                Add(issues, definition, "m_mainMin/m_mainMax", "주스탯 없는 부위의 범위는 0이어야 합니다.");
            if (EquipmentRule.Rarities.Any(r => EquipmentCommonSettings.WeightOrDefault(settings,r)>0 && EquipmentRule.OptionCount(r)>0))
            {
                var options = data.GetAll<EquipmentOptionPool>().Where(x=>x.MountingAreas.Contains(definition.MountingArea)).ToList();
                if (!options.Any(x=>x.Weight>0)) Add(issues, definition, "m_mountingArea", "이 부위에 붙을 양수 가중치 보조옵션이 없습니다.");
                foreach (var option in options) ValidateOption(option, issues);
            }
            return issues;
        }
        private static void ValidateOption(EquipmentOptionPool option, List<EquipmentDataIssue> issues)
        {
            if (option.ID<=0 || string.IsNullOrWhiteSpace(option.Name)) Add(issues,option,"m_id/m_name","양의 ID와 표시 이름이 필요합니다.");
            if (!EquipmentRule.SupportedOption(option.Stat,option.Operation)) Add(issues,option,"m_stat/m_operation","유효한 효과 대상과 Add/Multiply가 필요합니다.");
            if (!EquipmentRule.Finite(option.Min)||!EquipmentRule.Finite(option.Max)||option.Min>option.Max)
                Add(issues,option,"m_min/m_max","유한한 최소≤최대 범위가 필요합니다.");
            if (option.Weight<0) Add(issues,option,"m_weight","0 이상 정수 가중치가 필요합니다.");
            if (option.MountingAreas.Length==0 || option.MountingAreas.Any(x=>!Enum.IsDefined(typeof(EquipmentMountingArea),x))
                || option.MountingAreas.Distinct().Count()!=option.MountingAreas.Length)
                Add(issues,option,"m_mountingAreas","중복 없는 유효한 부위 목록이 필요합니다.");
        }
        private static void Add(List<EquipmentDataIssue> issues, GameData row,string column,string message)
            =>issues.Add(new EquipmentDataIssue(row.GetType().Name,row.ID,column,message));
    }
}
