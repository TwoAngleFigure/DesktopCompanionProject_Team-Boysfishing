using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DesktopCompanion.Core;
using Newtonsoft.Json.Linq;

namespace DesktopCompanion.EditorTools
{
    /// <summary>시트 셀 표현을 클립보드와 원격 변경 요청에서 공유한다.</summary>
    internal static class GameDataSheetRows
    {
        internal static string SheetName(string type) => type == "ItemData_Equipment_New" ? "ItemData_Equipment" : type;

        // 아이템 정의 시트에는 인벤토리/추첨 결과를 저장하지 않는다. 타입별 고정 설정과 구분한다.
        internal static bool IsLocalOnlyColumn(string type, string header)
        {
            if (header == "m_assetKey") return true;
            if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(header)) return false;
            string field = (header.StartsWith("m_", StringComparison.Ordinal) ? header.Substring(2) : header).ToLowerInvariant();
            if (type.StartsWith("ItemData_", StringComparison.Ordinal))
            {
                if (field is "handle" or "dataid" or "slotindex" or "quantity" or "size" or "star" or "quality"
                    or "upgradelevel" or "equipmentstate" or "state") return true;
                if (type is "ItemData_Equipment" or "ItemData_Equipment_New")
                    return field is "rarity" or "main" or "mainvalue" or "options";
            }
            return type == "BattleFishData" && field is "size" or "star" or "quality" or "currenthp";
        }

        internal static string Cell(JObject item, string header)
        {
            if (string.IsNullOrEmpty(header) || IsLocalOnlyColumn(item.Value<string>("type"), header) || header.StartsWith("#", StringComparison.Ordinal)) return "";
            if (GameDataAuthoringSession.RetiredEquipmentColumns.Contains(header) &&
                item.Value<string>("type") is "ItemData_Equipment" or "ItemData_Equipment_New") return "";
            if (header.EndsWith("_id", StringComparison.Ordinal) && item[header] == null)
                return item[header.Substring(0, header.Length - 3)]?["id"]?.ToString() ?? "";
            JToken value = item[header];
            if (value == null || value.Type == JTokenType.Null) return "";
            if (value is JArray array) return string.Join(header == "m_mountingAreas" ? "," : ";", array.Select(x => header switch
            {
                "m_qualityThresholds" => x.ToString(),
                "m_mountingAreas" => x.ToString(),
                "m_materialCosts" => $"{x["m_material"]?["id"]}:{x["m_count"]}",
                "m_drops" => $"{x["m_item"]?["type"]}:{x["m_item"]?["id"]}:{x["m_count"]}:{x["m_probability"]}",
                _ => throw new InvalidOperationException($"시트 셀로 변환할 수 없는 배열: {header}")
            }));
            if (value is JObject) throw new InvalidOperationException($"시트 참조 열을 확인하세요: {header}_id");
            return Convert.ToString(((JValue)value).Value, CultureInfo.InvariantCulture);
        }

        internal static string ClipboardRow(JObject item, IEnumerable<string> headers)
            => string.Join("\t", headers.Select(h => Quote(Cell(item, h))));

        private static string Quote(string text)
        {
            // 스프레드시트 붙여넣기에서 이름/설명이 수식으로 실행되지 않게 한다.
            if (text.Length > 0 && "=+@".Contains(text[0])) text = "'" + text;
            return text.IndexOfAny(new[] { '\t', '\r', '\n', '"' }) >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
        }

        internal static JObject External(JObject snapshot)
        {
            var sheets = new Dictionary<string, SortedDictionary<int, Dictionary<int, object>>>();
            foreach (JProperty tab in ((JObject)snapshot["tabs"]).Properties())
            {
                var rows = new SortedDictionary<int, Dictionary<int, object>>();
                int r = 1;
                foreach (JArray row in (JArray)tab.Value)
                {
                    var cells = new Dictionary<int, object>();
                    for (int c = 0; c < row.Count; c++)
                        if (row[c].Type != JTokenType.Null) cells[c + 1] = (row[c] as JValue)?.Value;
                    rows[r++] = cells;
                }
                sheets[tab.Name] = rows;
            }
            var issues = EquipmentSheetValidator.ValidateRows(sheets);
            if (issues.Count > 0) throw new InvalidOperationException(string.Join("\n", issues));
            return GameDataConverter.BuildExternalShape(sheets);
        }

        internal static JArray Patch(GameDataAuthoringSession session, JObject snapshot)
        {
            var result = new JArray();
            foreach (var change in session.Changes())
            {
                string tab = SheetName(change.Type);
                JArray headers = (JArray)snapshot["tabs"]?[tab]?[0] ?? throw new InvalidOperationException($"원본 탭이 없습니다: {tab}");
                var cells = new JObject();
                if (change.After != null)
                    foreach (string header in headers.Values<string>().Where(x => !string.IsNullOrEmpty(x) && !x.StartsWith("#")))
                        if (header != "m_upgradeSteps" && !IsLocalOnlyColumn(change.Type, header)) cells[header] = Cell(change.After, header);
                result.Add(new JObject { ["tab"] = tab, ["id"] = change.Id,
                    ["remove"] = change.After == null, ["cells"] = cells });
                if (change.Type is "ItemData_Equipment" or "ItemData_Equipment_New")
                {
                    var steps = new JArray();
                    int level = 0;
                    foreach (JObject step in change.After?["m_upgradeSteps"] as JArray ?? new JArray())
                        steps.Add(new JObject { ["equipment_id"] = change.Id, ["level"] = ++level,
                            ["m_goldCost"] = step["m_goldCost"] ?? new JValue(0),
                            ["m_materialCosts"] = Cell(step, "m_materialCosts") });
                    result.Add(new JObject { ["tab"] = "EquipmentUpgrades", ["id"] = change.Id, ["steps"] = steps });
                }
            }
            return result;
        }
    }
}
