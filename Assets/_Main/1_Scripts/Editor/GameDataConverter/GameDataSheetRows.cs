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

        internal static string Cell(JObject item, string header)
        {
            if (string.IsNullOrEmpty(header) || header == "m_assetKey" || header.StartsWith("#", StringComparison.Ordinal)) return "";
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
            => string.Join("\t", headers.Select(h => Quote(h == "m_assetKey" || item.Value<string>("type") == "ItemData_Fish" && h is "m_star" or "m_size" ? "" : Cell(item, h))));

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
                        if (header != "m_upgradeSteps") cells[header] = Cell(change.After, header);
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
