using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using DesktopCompanion.Core;
using DesktopCompanion.Data;
using DesktopCompanion.Systems;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DesktopCompanion.EditorTools
{
    public static class EquipmentSheetValidator
    {
        private static readonly HashSet<string> Tables = new() { "ItemData_Equipment_New", "EquipmentOptionPool", "EquipmentFixedProfile", "EquipmentFixedOption", "ShopProducts_New" };
        private static readonly HashSet<string> Obsolete = new() { "EquipmentRules", "EquipmentRarityRange", "EquipmentRarityWeight", "EquipmentValueRule", "EquipmentValueWeight" };
        public static IReadOnlyList<string> ValidateRows(Dictionary<string,SortedDictionary<int,Dictionary<int,object>>> sheets)
        {
            var issues=new List<string>();
            foreach (var sheet in sheets)
            {
                if (Obsolete.Contains(sheet.Key)) { issues.Add($"{sheet.Key}: 폐기된 규칙 시트입니다. 레어도는 장비 공통 규칙, 보조옵션은 새 EquipmentOptionPool 규격으로 옮기세요."); continue; }
                if (!Tables.Contains(sheet.Key) && sheet.Key!="ItemData_Equipment") continue;
                if (!sheet.Value.TryGetValue(1,out var headers)) continue;
                var columns=headers.Where(x=>x.Value is string name && name.StartsWith("m_")).ToList();
                int idCol=columns.FirstOrDefault(x=>Equals(x.Value,"m_id")).Key;
                var ids=new HashSet<int>();
                foreach (var row in sheet.Value.Where(x=>x.Key>=3))
                {
                    if (!columns.Any(x=>row.Value.TryGetValue(x.Key,out var v)&&!string.IsNullOrWhiteSpace(v?.ToString()))) continue;
                    if (!row.Value.TryGetValue(idCol,out var raw)||!int.TryParse(raw?.ToString(),out int id)||id<=0)
                        issues.Add($"{sheet.Key} 행={row.Key}: 양의 정수 ID가 필요합니다.");
                    else if (!ids.Add(id)) issues.Add($"{sheet.Key} 행={row.Key} ID={id}: 중복 ID입니다.");
                }
            }
            return issues;
        }
        internal static HashSet<int> MigrationCandidates(JArray items)
        {
            bool EmptyOrZero(JToken value) => value == null || string.IsNullOrWhiteSpace(value.ToString())
                || double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && number == 0;
            return items.OfType<JObject>().Where(x => x.Value<string>("type") is "ItemData_Equipment" or "ItemData_Equipment_New")
                .Where(x => string.IsNullOrWhiteSpace(x.Value<string>("m_mainStat")) || x.Value<string>("m_mainStat") == "None")
                .Where(x => EmptyOrZero(x["m_mainMin"]) && EmptyOrZero(x["m_mainMax"]))
                .Select(x => x.Value<int>("m_id")).ToHashSet();
        }

        public static IReadOnlyList<string> ValidateItems(JArray items, IEnumerable<int> migrationIds = null)
        {
            var issues=new List<string>(); var instances=new List<GameData>(); var types=GameDataTypes.BuildTypeMap();
            var migrating = MigrationCandidates(items); migrating.IntersectWith(migrationIds ?? Array.Empty<int>());
            var settings=new JsonSerializerSettings { ContractResolver=new SerializeFieldContractResolver(),
                Converters={new StringEnumConverter { AllowIntegerValues=false }} };
            try
            {
                foreach (var item in items.OfType<JObject>())
                {
                    string name=item.Value<string>("type");
                    if (Obsolete.Contains(name??"")) { issues.Add($"{name}: 폐기된 규칙 데이터입니다."); continue; }
                    if (!Tables.Contains(name??"")) continue;
                    var instance=(GameData)ScriptableObject.CreateInstance(types[name]); instances.Add(instance);
                    var fields=name=="ItemData_Equipment_New" ? new[] {"m_id","m_name","m_tier","m_mountingArea","m_mainStat","m_mainMin","m_mainMax"}
                        : name=="ShopProducts_New" ? new[] {"m_id","m_baseId","m_itemType","m_equipmentProfileId"}
                        : types[name].GetFields(BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.DeclaredOnly).Select(x=>x.Name).Concat(new[]{"m_id"}).ToArray();
                    foreach (string field in fields)
                    {
                        if (field=="m_mainValue") continue;
                        if (item[field]==null||item[field].Type==JTokenType.Null||item[field].ToString()=="") issues.Add($"{name} ID={item["m_id"]} {field}: 필수 값이 없습니다.");
                        var info=FindField(types[name],field);
                        if (info?.FieldType==typeof(int)&&item[field]!=null&&!int.TryParse(item[field].ToString(),out _))
                            issues.Add($"{name} ID={item["m_id"]} {field}: 정수가 필요합니다.");
                    }
                    try { JsonConvert.PopulateObject(item.ToString(),instance,settings); }
                    catch(Exception e) { issues.Add($"{name} ID={item["m_id"]}: {e.Message}"); }
                    if (instance is ItemData_Equipment_New equipment && migrating.Contains(equipment.ID)
                        && (equipment.Tier <= 0 || !Enum.IsDefined(typeof(EquipmentMountingArea), equipment.MountingArea)))
                        issues.Add($"{name} ID={equipment.ID}: 이관 중에도 양의 티어와 유효한 부위가 필요합니다.");
                }
                issues.AddRange(EquipmentRule.ValidateData(instances)
                    .Where(x => !(x.Sheet == "ItemData_Equipment_New" && migrating.Contains(x.RowId)
                        && x.Column is "m_tier/m_mountingArea/m_mainStat" or "m_mainMin/m_mainMax" or "m_mountingArea"))
                    .Select(x=>x.ToString()));
            }
            finally { foreach(var instance in instances) UnityEngine.Object.DestroyImmediate(instance); }
            return issues;
        }
        private static FieldInfo FindField(Type type,string name)
        {
            for(;type!=null;type=type.BaseType)
            { var field=type.GetField(name,BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Instance|BindingFlags.DeclaredOnly); if(field!=null)return field; }
            return null;
        }
    }
}
