using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace DesktopCompanion.EditorTools
{
    /// <summary>OOXML의 대상 셀만 패치한다. 행 이동 없이 서식/수식/다른 ZIP 항목을 보존한다.</summary>
    internal sealed class GameDataWorkbook : IDisposable
    {
        private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private static readonly XNamespace PackageRel = "http://schemas.openxmlformats.org/package/2006/relationships";
        private static readonly XNamespace Content = "http://schemas.openxmlformats.org/package/2006/content-types";
        private readonly string m_path;
        private readonly Dictionary<string, byte[]> m_parts;
        private readonly Dictionary<string, string> m_sheetPaths = new();
        private readonly Dictionary<string, XDocument> m_sheets = new();
        private readonly HashSet<string> m_changedSheets = new();
        private readonly List<string> m_strings;
        private readonly XDocument m_workbook, m_rels, m_contentTypes;
        private bool m_addedSheet;

        public GameDataWorkbook(string path)
        {
            m_path = path;
            using var archive = ZipFile.OpenRead(path);
            m_parts = archive.Entries.ToDictionary(e => e.FullName, e =>
            {
                using Stream stream = e.Open(); using var bytes = new MemoryStream(); stream.CopyTo(bytes); return bytes.ToArray();
            });
            m_workbook = Xml("xl/workbook.xml");
            m_rels = Xml("xl/_rels/workbook.xml.rels");
            m_contentTypes = Xml("[Content_Types].xml");
            m_strings = m_parts.ContainsKey("xl/sharedStrings.xml")
                ? Xml("xl/sharedStrings.xml").Root.Elements(Ns + "si").Select(si => string.Concat(si.Descendants(Ns + "t").Select(t => t.Value))).ToList()
                : new List<string>();
            foreach (XElement sheet in m_workbook.Root.Element(Ns + "sheets").Elements(Ns + "sheet"))
            {
                string target = m_rels.Root.Elements().Single(x => (string)x.Attribute("Id") == (string)sheet.Attribute(Rel + "id")).Attribute("Target").Value;
                m_sheetPaths[sheet.Attribute("name").Value] = target.StartsWith("/") ? target.TrimStart('/') : "xl/" + target;
            }
        }

        private XDocument Xml(string name)
        {
            using var stream = new MemoryStream(m_parts[name]); return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        }

        private XDocument Sheet(string name)
        {
            if (m_sheets.TryGetValue(name, out XDocument sheet)) return sheet;
            if (!m_sheetPaths.TryGetValue(name, out string path)) return null;
            return m_sheets[name] = Xml(path);
        }

        private XDocument EnsureSheet(string name)
        {
            XDocument sheet = Sheet(name);
            if (sheet != null) return sheet;
            int number = 1;
            while (m_parts.ContainsKey($"xl/worksheets/sheet{number}.xml") || m_sheetPaths.Values.Contains($"xl/worksheets/sheet{number}.xml")) number++;
            string path = $"xl/worksheets/sheet{number}.xml";
            string relationship = "rIdDataEditor" + number;
            while (m_rels.Root.Elements().Any(x => (string)x.Attribute("Id") == relationship)) relationship += "x";
            uint sheetId = m_workbook.Root.Element(Ns + "sheets").Elements().Max(x => (uint?)x.Attribute("sheetId") ?? 0) + 1;
            m_workbook.Root.Element(Ns + "sheets").Add(new XElement(Ns + "sheet", new XAttribute("name", name),
                new XAttribute("sheetId", sheetId), new XAttribute(Rel + "id", relationship)));
            m_rels.Root.Add(new XElement(PackageRel + "Relationship", new XAttribute("Id", relationship),
                new XAttribute("Type", Rel.NamespaceName + "/worksheet"), new XAttribute("Target", "worksheets/sheet" + number + ".xml")));
            m_contentTypes.Root.Add(new XElement(Content + "Override", new XAttribute("PartName", "/" + path),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")));
            sheet = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), new XElement(Ns + "worksheet",
                new XElement(Ns + "dimension", new XAttribute("ref", "A1:A2")),
                new XElement(Ns + "sheetViews", new XElement(Ns + "sheetView", new XAttribute("workbookViewId", "0"),
                    new XElement(Ns + "pane", new XAttribute("ySplit", "2"), new XAttribute("topLeftCell", "A3"), new XAttribute("state", "frozen")))),
                new XElement(Ns + "sheetFormatPr", new XAttribute("defaultRowHeight", "15")),
                new XElement(Ns + "cols", new XElement(Ns + "col", new XAttribute("min", "1"), new XAttribute("max", "32"), new XAttribute("width", "26"), new XAttribute("customWidth", "1"))),
                new XElement(Ns + "sheetData")));
            m_sheetPaths[name] = path; m_sheets[name] = sheet; m_addedSheet = true;
            return sheet;
        }

        private string Text(XElement cell)
        {
            if (cell == null) return null;
            string value = cell.Element(Ns + "v")?.Value;
            return (string)cell.Attribute("t") switch
            {
                "s" => value == null ? null : m_strings[int.Parse(value, CultureInfo.InvariantCulture)],
                "inlineStr" => string.Concat(cell.Descendants(Ns + "t").Select(t => t.Value)),
                _ => value
            };
        }

        private static int Column(string reference)
        {
            int column = 0;
            foreach (char c in reference.TakeWhile(char.IsLetter)) column = column * 26 + char.ToUpperInvariant(c) - 'A' + 1;
            return column;
        }

        private static string Letters(int column)
        {
            string result = "";
            while (column > 0) { column--; result = (char)('A' + column % 26) + result; column /= 26; }
            return result;
        }

        private static IEnumerable<XElement> Rows(XDocument sheet) => sheet.Root.Element(Ns + "sheetData").Elements(Ns + "row");
        private static int RowNumber(XElement row) => (int)row.Attribute("r");
        private static XElement Cell(XElement row, int column) => row?.Elements(Ns + "c").FirstOrDefault(c => Column((string)c.Attribute("r")) == column);

        private bool TryInteger(XElement cell, out int value)
        {
            value = 0;
            if (!decimal.TryParse(Text(cell), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number)
                || number != decimal.Truncate(number) || number < int.MinValue || number > int.MaxValue) return false;
            value = (int)number;
            return true;
        }

        private Dictionary<string, int> Headers(XDocument sheet) => Rows(sheet).Where(r => RowNumber(r) == 1)
            .SelectMany(r => r.Elements(Ns + "c")).Where(c => !string.IsNullOrWhiteSpace(Text(c)))
            .ToDictionary(Text, c => Column((string)c.Attribute("r")));

        private static XElement Row(XDocument sheet, int number)
        {
            XElement data = sheet.Root.Element(Ns + "sheetData");
            XElement row = Rows(sheet).FirstOrDefault(r => RowNumber(r) == number);
            if (row != null) return row;
            row = new XElement(Ns + "row", new XAttribute("r", number));
            XElement next = Rows(sheet).FirstOrDefault(r => RowNumber(r) > number);
            if (next == null) data.Add(row); else next.AddBeforeSelf(row);
            return row;
        }

        private void Set(XElement row, int column, JToken value)
        {
            XElement cell = Cell(row, column);
            string text = value == null || value.Type == JTokenType.Null ? null : value.Type == JTokenType.String
                ? value.Value<string>() : value.Type == JTokenType.Boolean ? (value.Value<bool>() ? "1" : "0") : value.ToString(Newtonsoft.Json.Formatting.None);
            if (cell != null && Text(cell) == text) return; // 캐시가 같은 기존 수식은 유지한다.
            if (cell == null)
            {
                if (text == null) return;
                cell = new XElement(Ns + "c", new XAttribute("r", Letters(column) + RowNumber(row)));
                XElement next = row.Elements(Ns + "c").FirstOrDefault(c => Column((string)c.Attribute("r")) > column);
                if (next == null) row.Add(cell); else next.AddBeforeSelf(cell);
            }
            cell.Elements().Remove(); cell.Attribute("t")?.Remove();
            if (text == null) return;
            if (value.Type == JTokenType.String)
            {
                cell.SetAttributeValue("t", "inlineStr");
                cell.Add(new XElement(Ns + "is", new XElement(Ns + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text)));
            }
            else
            {
                if (value.Type == JTokenType.Boolean) cell.SetAttributeValue("t", "b");
                cell.Add(new XElement(Ns + "v", text));
            }
        }

        private void Put(XDocument sheet, XElement row, Dictionary<string, int> headers, string name, JToken value)
        {
            if (!headers.TryGetValue(name, out int column))
            {
                if (value == null || value.Type == JTokenType.Null) return;
                // 빈 헤더 아래에도 설명/메모가 있을 수 있다. 실제 내용이 있는 마지막 열 뒤에 추가한다.
                int lastContentColumn = Rows(sheet).SelectMany(r => r.Elements(Ns + "c"))
                    .Where(c => !string.IsNullOrEmpty(Text(c)) || c.Element(Ns + "f") != null)
                    .Select(c => Column((string)c.Attribute("r"))).DefaultIfEmpty(0).Max();
                column = Math.Max(headers.Values.DefaultIfEmpty(0).Max(), lastContentColumn) + 1; headers.Add(name, column);
                Set(Row(sheet, 1), column, name); Set(Row(sheet, 2), column, GameDataEditorWindow.Label(name));
                // 추가 헤더는 기존 시트의 헤더/설명 서식을 그대로 이어 쓴다.
                XDocument template = Headers(sheet).Count > 1 ? sheet : Sheet("ItemData_Materials");
                if (template != null)
                    foreach (int number in new[] { 1, 2 })
                    {
                        string style = (string)Rows(template).FirstOrDefault(r => RowNumber(r) == number)?.Elements(Ns + "c").FirstOrDefault()?.Attribute("s");
                        if (style != null) Cell(Row(sheet, number), column)?.SetAttributeValue("s", style);
                    }
            }
            Set(row, column, value);
        }

        public bool ContainsId(string type, int id)
        {
            XDocument sheet = Sheet(type == "ItemData_Equipment_New" ? "ItemData_Equipment" : type);
            return sheet != null && FindRow(sheet, "m_id", id) != null;
        }

        private XElement FindRow(XDocument sheet, string header, int id)
        {
            if (!Headers(sheet).TryGetValue(header, out int column)) return null;
            var matches = Rows(sheet).Where(r => RowNumber(r) >= 3 && decimal.TryParse(Text(Cell(r, column)), NumberStyles.Float,
                CultureInfo.InvariantCulture, out decimal value) && value == id).ToList();
            if (matches.Count > 1) throw new InvalidDataException($"시트에 {header}={id} 중복 행이 있습니다.");
            return matches.SingleOrDefault();
        }

        private XElement EmptyRow(XDocument sheet, string key)
        {
            var headers = Headers(sheet);
            int keyColumn = headers.GetValueOrDefault(key, 1);
            // 참조/조회 수식 범위 안에 있는 빈 행을 먼저 사용한다. 실제 행 번호는 이동하지 않는다.
            XElement empty = Rows(sheet).FirstOrDefault(r => RowNumber(r) >= 3 && string.IsNullOrEmpty(Text(Cell(r, keyColumn))) &&
                headers.Where(h => !h.Key.StartsWith("#")).All(h => string.IsNullOrEmpty(Text(Cell(r, h.Value)))));
            if (empty != null) return empty;
            int number = Rows(sheet).Select(RowNumber).DefaultIfEmpty(2).Max() + 1;
            return Row(sheet, number);
        }

        private void ClearRow(XDocument sheet, XElement row)
        {
            if (row == null) return;
            // 삭제 행의 표시용 수식/캐시도 비운다. 행 자체는 남겨 외부 참조의 좌표를 보존한다.
            foreach (XElement cell in row.Elements(Ns + "c")) { cell.Elements().Remove(); cell.Attribute("t")?.Remove(); }
        }

        public void Apply(IReadOnlyList<GameDataAuthoringSession.Change> changes)
        {
            foreach (var change in changes)
            {
                string sheetName = change.Type == "ItemData_Equipment_New" ? "ItemData_Equipment" : change.Type;
                XDocument sheet = change.After == null ? Sheet(sheetName) : EnsureSheet(sheetName);
                if (sheet != null)
                {
                    XElement row = FindRow(sheet, "m_id", change.Id);
                    if (change.After == null) ClearRow(sheet, row);
                    else WriteItem(sheet, row ?? EmptyRow(sheet, "m_id"), change.After);
                    m_changedSheets.Add(sheetName);
                }
                if (change.Type is "ItemData_Equipment" or "ItemData_Equipment_New") WriteUpgrades(change.Id, change.After?["m_upgradeSteps"] as JArray);
            }
        }

        private void WriteItem(XDocument sheet, XElement row, JObject item)
        {
            var headers = Headers(sheet);
            string type = item.Value<string>("type");
            foreach (var header in headers.Where(h => GameDataSheetRows.IsLocalOnlyColumn(type, h.Key)))
                Set(row, header.Value, null);
            if (item.Value<string>("type") is "ItemData_Equipment" or "ItemData_Equipment_New")
                ClearRetiredEquipmentCells(row, headers);
            // 변환기는 첫 유효 열을 키로 사용한다. 신규 시트도 m_id가 반드시 첫 열이다.
            Put(sheet, row, headers, "m_id", item["m_id"]);
            Put(sheet, row, headers, "m_name", item["m_name"]);
            foreach (JProperty property in item.Properties())
            {
                string name = property.Name; JToken value = property.Value;
                if (name is "type" or "m_id" or "m_name" or "m_upgradeSteps" || GameDataSheetRows.IsLocalOnlyColumn(type, name) || GameDataAuthoringSession.IsRetiredStatField(name)) continue;
                if (value is JObject reference && reference["id"] != null)
                    Put(sheet, row, headers, name + "_id", reference["id"]);
                else if (name is "m_aquariumMaterial" or "m_itemFish") Put(sheet, row, headers, name + "_id", null);
                else if (value is JArray array)
                    Put(sheet, row, headers, name, Compact(name, array));
                else Put(sheet, row, headers, name, value);
            }
        }

        // 과거 원본을 선택해도 편집한 행의 폐기 값이 다시 변환되지 않게 비운다.
        // 열 삭제/이동은 하지 않으며, 다른 행과 표시 수식의 참조 좌표는 유지한다.
        private void ClearRetiredEquipmentCells(XElement row, Dictionary<string, int> headers)
        {
            // 표시 전용 # 열의 수식은 데이터 폐기와 관계없이 보존한다.
            foreach (string name in GameDataAuthoringSession.RetiredEquipmentColumns)
                if (!name.StartsWith("#", StringComparison.Ordinal) && headers.TryGetValue(name, out int column))
                {
                    XElement cell = Cell(row, column);
                    if (cell == null) continue;
                    cell.Elements().Remove();
                    cell.Attribute("t")?.Remove();
                }
        }

        private void WriteUpgrades(int equipmentId, JArray steps)
        {
            XDocument sheet = Sheet("EquipmentUpgrades");
            if (sheet == null && (steps == null || steps.Count == 0)) return;
            sheet ??= EnsureSheet("EquipmentUpgrades");
            var headers = Headers(sheet);
            var old = headers.TryGetValue("equipment_id", out int parentColumn)
                ? Rows(sheet).Where(r => RowNumber(r) >= 3 && TryInteger(Cell(r, parentColumn), out int parentId) && parentId == equipmentId).ToList()
                : new List<XElement>();
            var byLevel = new Dictionary<int, XElement>();
            foreach (XElement row in old)
            {
                int level = headers.TryGetValue("level", out int column) && TryInteger(Cell(row, column), out int parsed) ? parsed : 0;
                if (!byLevel.TryAdd(level, row)) throw new InvalidDataException($"EquipmentUpgrades: {equipmentId}의 {level}강 행이 중복입니다.");
            }
            int count = steps?.Count ?? 0;
            foreach (var pair in byLevel.Where(x => x.Key < 1 || x.Key > count)) ClearRow(sheet, pair.Value);
            for (int i = 0; i < count; i++)
            {
                JObject step = steps[i] as JObject ?? throw new InvalidDataException("강화 단계가 비어 있습니다.");
                XElement row = byLevel.GetValueOrDefault(i + 1) ?? EmptyRow(sheet, "row_key");
                Put(sheet, row, headers, "row_key", $"{equipmentId}_{i + 1}");
                Put(sheet, row, headers, "equipment_id", equipmentId); Put(sheet, row, headers, "level", i + 1);
                Put(sheet, row, headers, "m_goldCost", step["m_goldCost"] ?? new JValue(0));
                ClearRetiredEquipmentCells(row, headers);
                Put(sheet, row, headers, "m_materialCosts", Compact("m_materialCosts", step["m_materialCosts"] as JArray));
            }
            m_changedSheets.Add("EquipmentUpgrades");
        }

        private static string Number(JToken value) => value == null ? "0" : Convert.ToString(((JValue)value).Value, CultureInfo.InvariantCulture);

        private static string Compact(string name, JArray array)
        {
            if (array == null) return "";
            if (name == "m_mountingAreas") return string.Join(",",array.Values<string>());
            return string.Join(";", array.Select(value => name switch
            {
                "m_qualityThresholds" => Number(value),
                "m_materialCosts" => $"{value["m_material"]?.Value<int>("id")}:{value.Value<int>("m_count")}",
                "m_drops" => $"{value["m_item"]?.Value<string>("type")}:{value["m_item"]?.Value<int>("id")}:{value.Value<int>("m_count")}:{Number(value["m_probability"])}",
                _ => throw new InvalidDataException($"시트 역변환을 지원하지 않는 배열: {name}")
            }));
        }

        public void Write()
        {
            using var archive = ZipFile.Open(m_path, ZipArchiveMode.Update);
            void SavePart(string path, XDocument doc)
            {
                archive.GetEntry(path)?.Delete();
                using Stream stream = archive.CreateEntry(path, CompressionLevel.Optimal).Open();
                doc.Save(stream, SaveOptions.DisableFormatting);
            }
            foreach (string name in m_changedSheets)
            {
                XDocument sheet = m_sheets[name];
                int maxRow = Rows(sheet).Select(RowNumber).DefaultIfEmpty(2).Max();
                int maxColumn = Rows(sheet).SelectMany(r => r.Elements(Ns + "c")).Select(c => Column((string)c.Attribute("r"))).DefaultIfEmpty(1).Max();
                sheet.Root.Element(Ns + "dimension")?.SetAttributeValue("ref", $"A1:{Letters(maxColumn)}{maxRow}");
                SavePart(m_sheetPaths[name], sheet);
            }
            XElement calc = m_workbook.Root.Element(Ns + "calcPr");
            if (calc == null) { calc = new XElement(Ns + "calcPr"); m_workbook.Root.Add(calc); }
            calc.SetAttributeValue("fullCalcOnLoad", "1"); calc.SetAttributeValue("forceFullCalc", "1");
            // 변경/삭제된 수식의 오래된 계산 순서를 Excel이 다시 만든다.
            var chains = m_rels.Root.Elements().Where(x => ((string)x.Attribute("Type"))?.EndsWith("/calcChain", StringComparison.Ordinal) == true).ToList();
            foreach (XElement chain in chains)
            {
                string target = (string)chain.Attribute("Target"); string part = target.StartsWith("/") ? target.TrimStart('/') : "xl/" + target;
                archive.GetEntry(part)?.Delete(); chain.Remove();
                m_contentTypes.Root.Elements().Where(x => (string)x.Attribute("PartName") == "/" + part).Remove();
            }
            SavePart("xl/workbook.xml", m_workbook);
            if (m_addedSheet || chains.Count > 0) { SavePart("xl/_rels/workbook.xml.rels", m_rels); SavePart("[Content_Types].xml", m_contentTypes); }
        }

        public void Verify(IReadOnlyList<GameDataAuthoringSession.Change> changes)
        {
            foreach (var change in changes)
                if (ContainsId(change.Type, change.Id) != (change.After != null)) throw new InvalidDataException($"시트 저장 검증 실패: {change.Type}#{change.Id}");
        }

        public void Dispose() { }
    }
}
