using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using DesktopCompanion.Core;
using DesktopCompanion.Data;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityEngine;

namespace DesktopCompanion.EditorTools
{
    /// <summary>편집 사본과 파일 버전을 관리한다. 변경한 레코드만 xlsx/JSON에 반영한다.</summary>
    internal sealed class GameDataAuthoringSession
    {
        internal static readonly string[] EditableTypes =
        {
            "ItemData_Fish", "BattleFishData", "ItemData_Equipment", "ItemData_Materials", "ShopProducts",
            "ItemData_Equipment_New", "EquipmentOptionPool"
        };

        // 구 시트의 폐기 열을 무시/정리하는 이름 목록이다. 런타임 구 스탯 enum에는 의존하지 않는다.
        internal static readonly string[] RetiredEquipmentColumns =
        {
            "m_baseModifiers", "m_modifiers", "m_attackMainStat", "#modifiers",
            "m_mainValueRuleId", "m_optionGroupId", "m_rarityGroupId", "m_mainStep", "m_mainDistribution", "m_mainWeightGroupId",
            "DamagePerClick", "ManualDamagePerHitMultiply", "BattleTimeVariable", "CriticalChance",
            "CriticalMultiply", "AutoBattleCooltime", "AutoSpeedPerTime", "AutoDamagePerHitMultiply",
            "MapMovementSpeedPerTime", "InventorySize", "ProbabilityAtFishSize", "ProbabilityAtFishRarity",
            "GoldGettingMultiply"
        };

        internal sealed class Change
        {
            public string Type;
            public int Id;
            public JObject Before;
            public JObject After;
        }

        public JObject RemoteSnapshot { get; private set; }
        public string WorkbookPath { get; private set; }
        public string JsonPath { get; private set; }
        public string WorkbookHash { get; private set; }
        public string JsonHash { get; private set; }
        public JArray Baseline { get; private set; }
        public JArray Items { get; private set; }

        public static GameDataAuthoringSession Open(string workbookPath, string jsonPath)
        {
            if (!File.Exists(workbookPath)) throw new FileNotFoundException("원본 xlsx를 선택하세요.", workbookPath);
            // ZIP 구조도 열 때 검사한다. 런타임 JSON이 있으면 최신 값을 우선한다.
            using (var workbook = new GameDataWorkbook(workbookPath)) { }
            var workbookRows = XlsxSheetReader.Read(workbookPath);
            var workbookIssues = EquipmentSheetValidator.ValidateRows(workbookRows);
            if (workbookIssues.Count > 0) throw new InvalidDataException(string.Join("\n", workbookIssues));
            JToken source = File.Exists(jsonPath) ? JToken.Parse(File.ReadAllText(jsonPath)) : null;
            JArray items = source as JArray;
            if (source is JObject external) items = NormalizeSheets(external);
            if (source != null && items == null) throw new InvalidDataException("GameData.json의 루트는 배열 또는 시트맵이어야 합니다.");
            if (items == null)
            {
                var sheets = XlsxSheetReader.Read(workbookPath);
                if (XlsxSheetReader.StaleFormulaCells.Any(x => sheets.TryGetValue(x.sheet, out var rows) &&
                    rows.TryGetValue(1, out var headers) && headers.TryGetValue(x.column, out var h) &&
                    h is string header && !header.StartsWith("#") && !IsRetiredEquipmentColumn(x.sheet, header)
                    && GameDataTypes.BuildTypeMap().ContainsKey(x.sheet)))
                    throw new InvalidDataException("변환 대상 수식의 캐시가 없습니다. Excel에서 저장한 뒤 다시 여세요.");
                items = NormalizeSheets(GameDataConverter.BuildExternalShape(sheets));
            }
            MigrateEquipment(items);
            JArray baseline = (JArray)items.DeepClone();
            // 기존 JSON과 미편집 데이터는 보존하면서 새 규격 시트에만 있는 정의를 초안으로 가져온다.
            if (source != null)
            {
                var imported = NormalizeSheets(GameDataConverter.BuildExternalShape(XlsxSheetReader.Read(workbookPath)));
                foreach (var item in imported.OfType<JObject>().Where(x => IsNewEquipmentType(x.Value<string>("type"))))
                    if (!items.OfType<JObject>().Any(x => Key(x) == Key(item))) items.Add(item.DeepClone());
            }
            Index(items); // 중복 데이터는 조용히 덮어쓰지 않는다.
            return new GameDataAuthoringSession
            {
                WorkbookPath = Path.GetFullPath(workbookPath), JsonPath = Path.GetFullPath(jsonPath),
                WorkbookHash = Hash(workbookPath), JsonHash = Hash(jsonPath),
                Baseline = baseline, Items = (JArray)items.DeepClone()
            };
        }

        public static GameDataAuthoringSession OpenRemote(JObject snapshot, string jsonPath)
        {
            var items = NormalizeSheets(GameDataSheetRows.External(snapshot));
            Index(items);
            var session = new GameDataAuthoringSession
            {
                WorkbookPath = "", JsonPath = Path.GetFullPath(jsonPath), JsonHash = Hash(jsonPath),
                WorkbookHash = snapshot.Value<string>("revision"), RemoteSnapshot = (JObject)snapshot.DeepClone(),
                Baseline = new JArray(), Items = items
            };
            // 리소스 연결만 프로젝트의 로컬 JSON에서 복원한다. 게임 수치는 시트 값만 쓴다.
            try
            {
                if (File.Exists(jsonPath) && JToken.Parse(File.ReadAllText(jsonPath)) is JArray local)
                    PreserveResourceKeys(items, local);
            }
            catch (JsonException) { }
            catch (IOException) { }
            session.Baseline = (JArray)items.DeepClone();
            return session;
        }

        private static void PreserveResourceKeys(JArray destination, JArray source, bool includeEmpty = false)
        {
            foreach (JObject row in source.OfType<JObject>())
            {
                string key = row.Value<string>("m_assetKey");
                if (row["m_assetKey"] == null || !includeEmpty && string.IsNullOrEmpty(key)) continue;
                if (!int.TryParse(row["m_id"]?.ToString(), out int id) || id <= 0) continue;
                string type = row.Value<string>("type"); if (type == "ItemData_Equipment") type = "ItemData_Equipment_New";
                var target = destination.OfType<JObject>().FirstOrDefault(x => x.Value<string>("type") == type && x.Value<int>("m_id") == id);
                if (target != null) target["m_assetKey"] = key;
            }
        }

        internal void KeepResourceKeysFrom(GameDataAuthoringSession source)
        {
            PreserveResourceKeys(Items, source.Items, true); PreserveResourceKeys(Baseline, source.Items, true);
        }

        public List<string> ValidateAll()
        {
            var validation = new GameDataAuthoringSession { Items = (JArray)Items.DeepClone(), Baseline = new JArray() };
            return validation.Validate(EquipmentSheetValidator.MigrationCandidates(Baseline));
        }

        internal List<string> MigrationWarnings()
        {
            var ids = EquipmentSheetValidator.MigrationCandidates(Baseline);
            ids.IntersectWith(EquipmentSheetValidator.MigrationCandidates(Items));
            return Items.OfType<JObject>().Where(x => x.Value<string>("type") == "ItemData_Equipment_New" && ids.Contains(x.Value<int>("m_id")))
                .Select(x => $"장비 #{x["m_id"]} {x["m_name"]}: 이관 중 · 생성 규칙 미설정(None, 0~0). 구조 저장·적용은 허용하며 사용 전 설정하세요.").ToList();
        }

        public void WriteApprovedJson()
        {
            if (RemoteSnapshot == null || Changes().Count != 0) throw new InvalidOperationException("승인된 원본만 게임에 적용할 수 있습니다.");
            var errors = ValidateAll();
            if (errors.Count > 0) throw new InvalidDataException(string.Join("\n", errors));
            if (Hash(JsonPath) != JsonHash) throw new IOException("게임 JSON이 외부 변경됐습니다. 다시 불러오세요.");
            Directory.CreateDirectory(Path.GetDirectoryName(JsonPath));
            string temp = JsonPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, Items.ToString(Formatting.Indented), new UTF8Encoding(false));
                if (Hash(JsonPath) != JsonHash) throw new IOException("저장 준비 중 게임 JSON이 변경됐습니다.");
                if (File.Exists(JsonPath))
                {
                    string backupDir = Path.GetFullPath(Path.Combine(Application.dataPath, "../Library/GameDataReviewBackups"));
                    Directory.CreateDirectory(backupDir);
                    string backup = Path.Combine(backupDir, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".json");
                    File.Replace(temp, JsonPath, backup);
                }
                else File.Move(temp, JsonPath);
                JsonHash = Hash(JsonPath);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private static bool IsNewEquipmentType(string type) => type is "ItemData_Equipment_New" or "EquipmentOptionPool";

        public void ImportEquipmentSheets()
        {
            if (Hash(JsonPath) != JsonHash) throw new IOException("JSON이 외부에서 변경됐습니다. 다시 불러온 뒤 가져오세요.");
            string importedHash = Hash(WorkbookPath);
            var sheets = XlsxSheetReader.Read(WorkbookPath);
            var rowIssues = EquipmentSheetValidator.ValidateRows(sheets);
            if (rowIssues.Count > 0) throw new InvalidDataException(string.Join("\n",rowIssues));
            var imported = NormalizeSheets(GameDataConverter.BuildExternalShape(sheets));
            foreach (var item in imported.OfType<JObject>().Where(x => IsNewEquipmentType(x.Value<string>("type"))))
            {
                JObject current = Find(item.Value<string>("type"),item.Value<int>("m_id"));
                if (current == null) Items.Add(item.DeepClone());
                else current.Replace(item.DeepClone());
            }
            if (Hash(WorkbookPath) != importedHash) throw new IOException("가져오는 중 xlsx가 변경됐습니다. 다시 가져오세요.");
            WorkbookHash = importedHash;
        }

        public string SaveDraft() => new JObject
        {
            ["workbook"] = WorkbookPath, ["json"] = JsonPath, ["workbookHash"] = WorkbookHash,
            ["jsonHash"] = JsonHash, ["baseline"] = Baseline, ["items"] = Items, ["remote"] = RemoteSnapshot
        }.ToString(Formatting.None);

        public static GameDataAuthoringSession RestoreDraft(string text)
        {
            JObject draft = JObject.Parse(text);
            MigrateEquipment((JArray)draft["baseline"]); MigrateEquipment((JArray)draft["items"]);
            return new GameDataAuthoringSession
            {
                WorkbookPath = draft.Value<string>("workbook"), JsonPath = draft.Value<string>("json"),
                WorkbookHash = draft.Value<string>("workbookHash"), JsonHash = draft.Value<string>("jsonHash"),
                Baseline = (JArray)draft["baseline"], Items = (JArray)draft["items"], RemoteSnapshot = draft["remote"] as JObject
            };
        }

        public List<Change> Changes()
        {
            var before = Index(Baseline);
            var after = Index(Items);
            return before.Keys.Union(after.Keys).Where(k => EditableTypes.Contains(k.type))
                .Where(k => !JToken.DeepEquals(before.GetValueOrDefault(k), after.GetValueOrDefault(k)))
                .Select(k => new Change { Type = k.type, Id = k.id, Before = before.GetValueOrDefault(k), After = after.GetValueOrDefault(k) }).ToList();
        }

        public JObject Find(string type, int id) => Items.OfType<JObject>().FirstOrDefault(x => Key(x) == (type, id));

        public JObject Add(string type, JObject copy = null)
        {
            if (!EditableTypes.Contains(type)) throw new InvalidOperationException("편집 대상이 아닌 데이터입니다.");
            int start = type switch
            {
                "ItemData_Fish" => 100001, "ItemData_Equipment" => 200001, "ItemData_Materials" => 300001,
                "BattleFishData" => 500001, "ShopProducts" => 1000001, "ItemData_Equipment_New" => 200001, "EquipmentOptionPool" => 900001, _ => throw new InvalidOperationException()
            };
            int id = Items.Concat(Baseline).OfType<JObject>().Where(x => x.Value<string>("type") == type || (type == "ItemData_Equipment_New" && x.Value<string>("type") == "ItemData_Equipment"))
                .Select(x => x.Value<int>("m_id")).DefaultIfEmpty(start - 1).Max() + 1;
            // 시트에만 존재하는 ID도 재사용하지 않는다.
            if (RemoteSnapshot == null)
                using (var workbook = new GameDataWorkbook(WorkbookPath))
                    while (workbook.ContainsId(type, id)) id = checked(id + 1);
            JObject item;
            if (copy == null)
            {
                var instance = (GameData)ScriptableObject.CreateInstance(GameDataTypes.BuildTypeMap()[type]);
                try { item = Serialize(instance); }
                finally { UnityEngine.Object.DestroyImmediate(instance); }
                item["m_name"] = "신규 데이터";
                if (type.StartsWith("ItemData_")) { item["m_type"] = type.Substring("ItemData_".Length).Replace("_New", ""); item["m_tier"] = 1; }
                if (type == "ItemData_Equipment_New") { item["m_mainStat"]="Str"; item["m_mainMin"]=0; item["m_mainMax"]=100; }
                if (type == "EquipmentOptionPool") { item["m_stat"]="Str"; item["m_operation"]="Add";
                    item["m_min"]=1; item["m_max"]=5; item["m_mountingAreas"]=new JArray("FishingRod"); item["m_weight"]=1; }
                if (type == "BattleFishData")
                {
                    item["m_maxHp"] = 100; item["m_minSize"] = 1; item["m_maxSize"] = 5;
                    item["m_qualityThresholds"] = new JArray(2, 3, 4, 5);
                }
                if (type == "ShopProducts") { item["m_itemType"] = "Materials"; item["m_tier"] = 1; item["m_price"] = 1; }
            }
            else
            {
                item = (JObject)copy.DeepClone();
                item["m_name"] = copy.Value<string>("m_name") + " 복사";
                // ID 기반 키를 쓰던 원본도 복제 후 같은 비주얼을 공유한다.
                if (type.StartsWith("ItemData_") && string.IsNullOrEmpty(item.Value<string>("m_assetKey")))
                    item["m_assetKey"] = $"{type}_{copy.Value<int>("m_id")}";
            }
            item["m_id"] = id;
            if (type == "ItemData_Equipment_New" && copy == null) item["m_assetKey"] = $"ItemData_Equipment_{id}";
            RemoveRetiredEquipmentFields(item);
            Items.Add(item);
            return item;
        }

        public List<string> Referrers(string type, int id)
        {
            var result = new List<string>();
            foreach (JObject item in Items.OfType<JObject>())
            {
                if (Key(item) == (type, id)) continue;
                if (References(item).Any(r => r.id == id && (r.type == type || (type == "ItemData_Equipment_New" && r.type == "ItemData_Equipment")))) result.Add($"{item.Value<string>("type")}#{item.Value<int>("m_id")} {item.Value<string>("m_name")}");
            }
            return result;
        }

        public void Delete(string type, int id)
        {
            List<string> refs = Referrers(type, id);
            if (refs.Count != 0) throw new InvalidOperationException("참조 중인 데이터를 먼저 수정/삭제하세요.\n" + string.Join("\n", refs.Take(15)));
            Find(type, id)?.Remove();
        }

        public List<string> Validate() => Validate(EquipmentSheetValidator.MigrationCandidates(Baseline));

        private List<string> Validate(IEnumerable<int> migrationIds)
        {
            var errors = new List<string>();
            Dictionary<(string type, int id), JObject> index;
            try { index = Index(Items); }
            catch (Exception e) { errors.Add(e.Message); return errors; }
            // 구 데이터는 읽기 기준으로만 보존한다. 편집/복제한 장비에는 폐기한 효과를 다시 저장하지 않는다.
            foreach (Change change in Changes())
                if (change.After != null) RemoveRetiredEquipmentFields(change.After);
            foreach (Change change in Changes())
            {
                JObject item = change.After;
                string context = $"{change.Type}#{change.Id}";
                if (item == null)
                {
                    errors.AddRange(Referrers(change.Type, change.Id).Select(x => $"{context}: {x}에서 참조 중입니다."));
                    continue;
                }
                if (change.Id <= 0) errors.Add($"{context}: ID는 양수여야 합니다.");
                if (string.IsNullOrWhiteSpace(item.Value<string>("m_name"))) errors.Add($"{context}: 이름이 비어 있습니다.");
                foreach (var reference in References(item))
                    if (!index.ContainsKey(reference) && !(reference.type == "ItemData_Equipment" && index.ContainsKey(("ItemData_Equipment_New",reference.id)))) errors.Add($"{context}: 참조 대상 {reference.type}#{reference.id}가 없습니다.");
                if (change.Type.StartsWith("ItemData_") && item.Value<string>("m_type") != change.Type.Substring(9).Replace("_New", ""))
                    errors.Add($"{context}: 아이템 종류가 데이터 타입과 다릅니다.");
                foreach (string name in new[] { "m_basePrice", "m_price", "m_tier", "m_aquariumProduceTime", "m_aquariumCapacity", "m_aquariumProduceAmount" })
                    if (item[name] != null && item.Value<double?>(name) < 0) errors.Add($"{context}: {name}은 음수일 수 없습니다.");
                if (change.Type == "BattleFishData")
                {
                    if (item["m_itemFish"] is not JObject) errors.Add($"{context}: 포획 아이템 물고기를 지정하세요.");
                    double min = item.Value<double>("m_minSize"), max = item.Value<double>("m_maxSize");
                    var thresholds = item["m_qualityThresholds"] as JArray;
                    if (min > max || item.Value<int>("m_maxHp") <= 0) errors.Add($"{context}: 크기 범위/체력이 올바르지 않습니다.");
                    if (thresholds == null || thresholds.Count != 4 || thresholds.Values<double>().Where((v, i) =>
                        v < min || v > max || (i > 0 && v <= thresholds[i - 1].Value<double>())).Any())
                        errors.Add($"{context}: 성급 경계값은 크기 범위 안의 오름차순 값 4개여야 합니다.");
                }
                if (change.Type == "ShopProducts" && (item.Value<int>("m_price") <= 0 || item.Value<string>("m_itemType") == "Fish"))
                    errors.Add($"{context}: 구매 가격은 1 이상이며, 현재 상점은 장비/재료/소모품만 판매할 수 있습니다.");
                if (change.Type == "ItemData_Materials" && item.Value<int>("m_aquariumRequiredPoints") <= 0)
                    errors.Add($"{context}: 재료 생산 필요 포인트는 1 이상이어야 합니다.");
                foreach (JValue scalar in item.Descendants().OfType<JValue>())
                    if (scalar.Type == JTokenType.Float && (double.IsNaN(scalar.Value<double>()) || double.IsInfinity(scalar.Value<double>())))
                        errors.Add($"{context}: 유한한 숫자만 입력할 수 있습니다.");
                foreach (JObject cost in item.Descendants().OfType<JObject>().Where(x => x["m_count"] != null))
                {
                    if (cost.Value<int>("m_count") <= 0) errors.Add($"{context}: 재료/드롭 수량은 1 이상이어야 합니다.");
                    if (cost["m_material"] is not JObject && cost["m_item"] is not JObject) errors.Add($"{context}: 재료/드롭 대상을 지정하세요.");
                    if (cost["m_probability"] != null && (cost.Value<double>("m_probability") < 0 || cost.Value<double>("m_probability") > 1))
                        errors.Add($"{context}: 드롭 확률은 0~1이어야 합니다.");
                }
                if (item["m_upgradeSteps"] is JArray steps && steps.OfType<JObject>().Any(x => x.Value<int>("m_goldCost") < 0))
                    errors.Add($"{context}: 강화 비용은 음수일 수 없습니다.");
                foreach (JArray costs in item.SelectTokens("$..m_materialCosts").OfType<JArray>())
                    if (costs.OfType<JObject>().Where(x => x["m_material"] is JObject)
                        .GroupBy(x => (x["m_material"].Value<string>("type"), x["m_material"].Value<int>("id"))).Any(g => g.Count() > 1))
                        errors.Add($"{context}: 같은 강화 재료를 여러 행에 넣을 수 없습니다. 한 행에 수량을 합치세요.");
            }
            errors.AddRange(EquipmentSheetValidator.ValidateItems(Items, migrationIds));
            return errors.Distinct().ToList();
        }

        /// <summary>두 파일을 먼저 완성한 뒤 교체한다. 실패 시 기존 파일로 복원하고 백업을 남긴다.</summary>
        public string Save()
        {
            if (RemoteSnapshot != null) throw new InvalidOperationException("Google 시트는 검토·승인을 통해 저장하세요.");
            List<string> errors = Validate();
            if (errors.Count != 0) throw new InvalidOperationException(string.Join("\n", errors));
            List<Change> changes = Changes();
            if (changes.Count == 0) return null;
            if (Hash(WorkbookPath) != WorkbookHash || Hash(JsonPath) != JsonHash)
                throw new IOException("편집 중 원본 xlsx 또는 JSON이 외부에서 변경됐습니다. 초안을 유지한 채 창의 내용을 확인하고, 다시 불러온 뒤 편집하세요.");

            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            string backup = Path.Combine(Path.GetDirectoryName(WorkbookPath), "GameDataEditorBackups", stamp);
            string stagedWorkbook = WorkbookPath + "." + stamp + ".tmp";
            string stagedJson = JsonPath + "." + stamp + ".tmp";
            Directory.CreateDirectory(backup);
            Directory.CreateDirectory(Path.GetDirectoryName(JsonPath));
            bool hadJson = File.Exists(JsonPath), workbookReplaced = false, jsonReplaced = false;
            string backupWorkbook = Path.Combine(backup, Path.GetFileName(WorkbookPath));
            string backupJson = Path.Combine(backup, "GameData.json");
            try
            {
                // Excel에서 원본이 열려 있으면 덮어쓰기 이전에 실패한다.
                using (File.Open(WorkbookPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                File.Copy(WorkbookPath, backupWorkbook);
                if (hadJson) File.Copy(JsonPath, backupJson);
                File.Copy(WorkbookPath, stagedWorkbook);
                using (var workbook = new GameDataWorkbook(stagedWorkbook)) { workbook.Apply(changes); workbook.Write(); }
                File.WriteAllText(stagedJson, Items.ToString(Formatting.Indented), new UTF8Encoding(false));
                using (var check = new GameDataWorkbook(stagedWorkbook)) check.Verify(changes);
                JArray.Parse(File.ReadAllText(stagedJson));
                if (Hash(WorkbookPath) != WorkbookHash || Hash(JsonPath) != JsonHash)
                    throw new IOException("저장 준비 중 원본 파일이 변경됐습니다. 저장하지 않았습니다.");
                File.Replace(stagedWorkbook, WorkbookPath, null);
                workbookReplaced = true;
                if (hadJson) File.Replace(stagedJson, JsonPath, null); else File.Move(stagedJson, JsonPath);
                jsonReplaced = true;
                string savedWorkbookHash = Hash(WorkbookPath), savedJsonHash = Hash(JsonPath);
                WorkbookHash = savedWorkbookHash; JsonHash = savedJsonHash;
                Baseline = (JArray)Items.DeepClone();
                return backup;
            }
            catch
            {
                if (workbookReplaced) File.Copy(backupWorkbook, WorkbookPath, true);
                if (jsonReplaced) { if (hadJson) File.Copy(backupJson, JsonPath, true); else File.Delete(JsonPath); }
                throw;
            }
            finally
            {
                if (File.Exists(stagedWorkbook)) File.Delete(stagedWorkbook);
                if (File.Exists(stagedJson)) File.Delete(stagedJson);
            }
        }

        public static Dictionary<(string type, int id), JObject> Index(JArray items)
        {
            var result = new Dictionary<(string, int), JObject>();
            foreach (JToken token in items)
            {
                if (token is not JObject item || item["type"] == null || item["m_id"] == null)
                    throw new InvalidDataException("타입/ID가 없는 JSON 항목이 있습니다.");
                if (!result.TryAdd(Key(item), item)) throw new InvalidDataException($"중복 데이터: {Key(item)}");
            }
            return result;
        }

        public static (string type, int id) Key(JObject item) => (item.Value<string>("type"), item.Value<int>("m_id"));

        public static IEnumerable<(string type, int id)> References(JObject item)
        {
            foreach (JObject obj in item.DescendantsAndSelf().OfType<JObject>())
                if (obj["id"] != null && obj["type"] != null) yield return (obj.Value<string>("type"), obj.Value<int>("id"));
            if (item.Value<string>("type") == "ShopProducts")
                yield return ("ItemData_" + item.Value<string>("m_itemType"), item.Value<int>("m_baseId"));
            // 합성 레시피는 재료 참조를 문자열로 보관한다.
            if (item["m_ingredients"]?.Type == JTokenType.String)
                foreach (string entry in item.Value<string>("m_ingredients").Split(';'))
                {
                    string[] parts = entry.Split(':');
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int id)) yield return (parts[0], id);
                }
            if (item.Value<string>("type") == "RandomTableData" && item["m_entries"]?.Type == JTokenType.String)
                foreach (string entry in item.Value<string>("m_entries").Split(';'))
                {
                    string[] parts = entry.Split(':');
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int id)) yield return (ItemTypeName(parts[0]), id);
                }
            if (item["m_resultType"] != null && item["m_resultId"] != null)
                yield return (ItemTypeName(item.Value<string>("m_resultType")), item.Value<int>("m_resultId"));
        }

        private static string ItemTypeName(string name) => name switch
        {
            "RandomDrop" or "ItemData_RandomDrop" => "RandomTableData",
            "Fish" or "Materials" or "Equipment" or "Consumables" => "ItemData_" + name,
            _ => name
        };

        public static IEnumerable<FieldInfo> Fields(Type type)
        {
            var hierarchy = new Stack<Type>();
            for (Type current = type; current != null && current != typeof(ScriptableObject); current = current.BaseType)
                hierarchy.Push(current);
            foreach (Type current in hierarchy)
                foreach (FieldInfo field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (!field.IsStatic && !field.IsNotSerialized && !IsRetiredStatField(field.Name)
                        && (field.IsPublic || field.IsDefined(typeof(SerializeField), true))) yield return field;
        }

        public static JsonSerializerSettings Settings(Func<string, int, GameData> resolver = null) => new()
        {
            ContractResolver = new AuthoringContractResolver(),
            Converters = { new GameDataRefConverter(resolver), new StringEnumConverter() }
        };

        public static JObject Serialize(GameData data)
        {
            var result = new JObject { ["type"] = data.GetType().Name };
            var serializer = JsonSerializer.Create(Settings());
            foreach (FieldInfo field in Fields(data.GetType()))
            {
                object value = field.GetValue(data);
                result[field.Name] = value == null ? JValue.CreateNull() : JToken.FromObject(value, serializer);
            }
            return result;
        }

        internal static bool IsRetiredStatField(string name)
            => name is "m_baseModifiers" or "m_modifiers" or "m_attackMainStat";

        private static bool IsRetiredEquipmentColumn(string sheet, string column)
            => (sheet is "ItemData_Equipment" or "ItemData_Equipment_New" or "EquipmentUpgrades")
                && RetiredEquipmentColumns.Contains(column);

        private static JArray NormalizeSheets(JObject external)
        {
            // 공유 런타임 변환기에 전달하기 전에 구 장비 효과를 걷어내므로 읽기 경로에서도 재조립하지 않는다.
            foreach (string sheet in new[] { "ItemData_Equipment", "ItemData_Equipment_New", "EquipmentUpgrades" })
                if (external[sheet] is JObject rows)
                    foreach (JObject row in rows.Properties().Select(p => p.Value).OfType<JObject>())
                        foreach (string column in RetiredEquipmentColumns) row.Remove(column);
            var types = GameDataTypes.BuildTypeMap();
            JArray normalized = ExternalSheetNormalizer.Normalize(external, types);
            MigrateEquipment(normalized);
            // 빈 선택 칸은 SO의 필드 초기값을 사용한다. null을 int/enum에 대입하지 않는다.
            foreach (JObject item in normalized.OfType<JObject>())
                if (types.TryGetValue(item.Value<string>("type"), out Type type))
                    foreach (FieldInfo field in Fields(type))
                        if (field.FieldType.IsValueType && Nullable.GetUnderlyingType(field.FieldType) == null
                            && (item[field.Name]?.Type == JTokenType.Null || item[field.Name]?.Type == JTokenType.String
                                && string.IsNullOrWhiteSpace(item.Value<string>(field.Name))))
                            item.Remove(field.Name);
            return normalized;
        }

        internal static void MigrateEquipment(JArray items)
        {
            // 값의 의미가 다른 구 스탯을 신형 주스탯으로 추측해서 변환하지 않는다.
            foreach (JObject item in items.OfType<JObject>().ToArray())
            {
                string type = item.Value<string>("type");
                if (type is not ("ItemData_Equipment" or "ItemData_Equipment_New")) continue;
                int id = item.Value<int>("m_id");
                JObject current = items.OfType<JObject>().FirstOrDefault(x => x.Value<string>("type") == "ItemData_Equipment_New" && x.Value<int>("m_id") == id);
                if (type == "ItemData_Equipment" && current != null) { item.Remove(); continue; }
                item["type"] = "ItemData_Equipment_New";
                if (string.IsNullOrWhiteSpace(item.Value<string>("m_assetKey"))) item["m_assetKey"] = $"ItemData_Equipment_{id}";
                if (string.IsNullOrWhiteSpace(item.Value<string>("m_mainStat"))) item["m_mainStat"] = "None";
                if (item["m_mainMin"] == null || string.IsNullOrWhiteSpace(item["m_mainMin"].ToString())) item["m_mainMin"] = 0;
                if (item["m_mainMax"] == null || string.IsNullOrWhiteSpace(item["m_mainMax"].ToString())) item["m_mainMax"] = 0;
                RemoveRetiredEquipmentFields(item);
            }
            foreach (JObject reference in items.Descendants().OfType<JObject>())
                if (reference["id"] != null && reference.Value<string>("type") == "ItemData_Equipment") reference["type"] = "ItemData_Equipment_New";
        }

        internal static void RemoveRetiredEquipmentFields(JObject item)
        {
            if (item.Value<string>("type") is not ("ItemData_Equipment" or "ItemData_Equipment_New")) return;
            foreach (string column in RetiredEquipmentColumns) item.Remove(column);
            if (item["m_upgradeSteps"] is JArray steps)
                foreach (JObject step in steps.OfType<JObject>())
                    foreach (string column in RetiredEquipmentColumns) step.Remove(column);
        }

        private sealed class AuthoringContractResolver : SerializeFieldContractResolver
        {
            protected override IList<JsonProperty> CreateProperties(Type type, MemberSerialization memberSerialization)
                => base.CreateProperties(type, memberSerialization).Where(p => !IsRetiredStatField(p.PropertyName)).ToList();
        }

        public static string Hash(string path)
        {
            if (!File.Exists(path)) return "";
            using var algorithm = SHA256.Create();
            using var stream = File.OpenRead(path);
            return Convert.ToBase64String(algorithm.ComputeHash(stream));
        }
    }
}
