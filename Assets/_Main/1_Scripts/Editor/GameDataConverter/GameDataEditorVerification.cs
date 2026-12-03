using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using DesktopCompanion.Core;
using DesktopCompanion.Data;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace DesktopCompanion.EditorTools
{
    /// <summary>실제 xlsx/JSON의 복사본으로 저장·역변환·복구를 검증한다. 원본은 변경하지 않는다.</summary>
    public static class GameDataEditorVerification
    {
        private static int s_checks;
        private static readonly List<string> s_results = new();

        [MenuItem("Tools/DesktopCompanion/GameData 편집기 회귀 검사")]
        public static void Run()
        {
            s_checks = 0; s_results.Clear();
            string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string sourceWorkbook = Path.Combine(root, "Docs/GameData_NewNeoUltraSuper.xlsx");
            string sourceJson = Path.Combine(Application.streamingAssetsPath, "Data/GameData.json");
            string workbookHash = GameDataAuthoringSession.Hash(sourceWorkbook), jsonHash = GameDataAuthoringSession.Hash(sourceJson);
            string directory = Path.Combine(root, "Logs/GameDataEditorVerification", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(directory);
            string workbook = Path.Combine(directory, "GameData.xlsx"), json = Path.Combine(directory, "GameData.json");
            File.Copy(sourceWorkbook, workbook); File.Copy(sourceJson, json);
            try
            {
                GameDataAuthoringSession session = GameDataAuthoringSession.Open(workbook, json);
                Check(session.Changes().Count == 0, "불러오기만 하면 변경 없음");
                Check(session.Items.OfType<JObject>().Count(x => x.Value<string>("type") == "ItemData_Equipment") ==
                    JArray.Parse(File.ReadAllText(sourceJson)).OfType<JObject>().Count(x => x.Value<string>("type") == "ItemData_Equipment"), "JSON에만 있는 최신 항목 보존");
                var oldParts = Parts(workbook);
                var oldJson = (JArray)session.Items.DeepClone();
                JObject sourceEquipment = session.Items.OfType<JObject>().First(x => x.Value<string>("type") == "ItemData_Equipment");
                JObject equipment = session.Add("ItemData_Equipment", sourceEquipment);
                int equipmentId = equipment.Value<int>("m_id");
                Check(equipmentId != sourceEquipment.Value<int>("m_id") && equipment.Value<string>("m_assetKey") == $"ItemData_Equipment_{sourceEquipment.Value<int>("m_id")}", "복제 ID/비주얼 공유 키");
                var equipmentSteps = (JArray)equipment["m_upgradeSteps"];
                while (equipmentSteps.Count > 2) equipmentSteps.Last.Remove();
                equipment["m_baseModifiers"] = new JArray(
                    new JObject { ["m_stat"] = "DamagePerClick", ["m_operation"] = "Add", ["m_value"] = 15.25 },
                    new JObject { ["m_stat"] = "DamagePerClick", ["m_operation"] = "Multiply", ["m_value"] = 1.2 });
                Check(!JToken.DeepEquals(equipment["m_baseModifiers"], sourceEquipment["m_baseModifiers"]), "복제 배열은 원본과 독립");

                JObject material = session.Add("ItemData_Materials");
                int materialId = material.Value<int>("m_id"); material["m_name"] = "테스트 & <재료>";
                material["m_description"] = "여러 줄\n설명 보존";
                JObject fish = session.Add("ItemData_Fish");
                fish["m_aquariumMaterial"] = Ref("ItemData_Materials", materialId);
                JObject battle = session.Add("BattleFishData");
                battle["m_itemFish"] = Ref("ItemData_Fish", fish.Value<int>("m_id"));
                battle["m_drops"] = new JArray(new JObject { ["m_item"] = Ref("ItemData_Materials", materialId), ["m_count"] = 2, ["m_probability"] = 0.5 });
                JObject shop = session.Add("ShopProducts");
                shop["m_itemType"] = "Equipment"; shop["m_baseId"] = equipmentId; shop["m_price"] = 750;
                Check(session.Referrers("ItemData_Materials", materialId).Count == 2, "새 물고기/드롭 참조 검색");
                ExpectFailure(() => session.Delete("ItemData_Materials", materialId), "참조 중인 재료 삭제 차단");
                Check(session.Referrers("ItemData_Equipment", equipmentId).Count == 1, "상점의 ID 참조 검색");
                Check(session.Referrers("ItemData_Equipment", sourceEquipment.Value<int>("m_id")).Any(x => x.StartsWith("RandomTableData")), "랜덤 보상 문자열 참조 검색");

                JObject firstShop = session.Items.OfType<JObject>().First(x => x.Value<string>("type") == "ShopProducts");
                int deletedShopId = firstShop.Value<int>("m_id"); session.Delete("ShopProducts", deletedShopId);
                JObject edit = session.Items.OfType<JObject>().First(x => x.Value<string>("type") == "ItemData_Materials");
                edit["m_name"] = "기존 재료 수정";
                Check(session.Validate().Count == 0, "유효한 변경 데이터 검증");
                var draft = GameDataAuthoringSession.RestoreDraft(session.SaveDraft());
                Check(JToken.DeepEquals(session.Items, draft.Items) && draft.Changes().Count == session.Changes().Count, "도메인 리로드 초안 복원");
                var changes = session.Changes();
                string backup = session.Save();
                Check(File.Exists(Path.Combine(backup, "GameData.xlsx")) && File.Exists(Path.Combine(backup, "GameData.json")), "두 원본 파일 백업");
                Check(session.Changes().Count == 0, "저장 후 변경 상태 초기화");
                Check(GameDataAuthoringSession.Hash(Path.Combine(backup, "GameData.xlsx")) == workbookHash, "xlsx 백업은 원본과 동일");
                var saved = JArray.Parse(File.ReadAllText(json));
                Check(!saved.OfType<JObject>().Any(x => x.Value<string>("type") == "ShopProducts" && x.Value<int>("m_id") == deletedShopId), "JSON 삭제 적용");
                var touched = new HashSet<(string, int)>(changes.Select(x => (x.Type, x.Id)));
                Check(oldJson.OfType<JObject>().Where(x => !touched.Contains(GameDataAuthoringSession.Key(x))).All(x =>
                    JToken.DeepEquals(x, saved.OfType<JObject>().Single(y => GameDataAuthoringSession.Key(y) == GameDataAuthoringSession.Key(x)))), "미편집 JSON 항목/밸런스 보존");

                var newParts = Parts(workbook);
                foreach (string part in new[] { "xl/styles.xml", "xl/sharedStrings.xml" })
                    if (oldParts.ContainsKey(part)) Check(oldParts[part].SequenceEqual(newParts[part]), part + " 원문 보존");
                XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                var patchedPaths = SheetPaths(newParts);
                var oldPaths = SheetPaths(oldParts);
                foreach (string type in oldPaths.Keys.Where(x => !changes.Any(c => c.Type == x) && x != "EquipmentUpgrades"))
                    Check(oldParts[oldPaths[type]].SequenceEqual(newParts[patchedPaths[type]]), type + " 비대상 시트 보존");
                var sheets = XlsxSheetReader.Read(workbook);
                JObject shape = GameDataConverter.BuildExternalShape(sheets);
                JArray normalized = ExternalSheetNormalizer.Normalize(shape, GameDataTypes.BuildTypeMap());
                foreach (var change in changes.Where(x => x.After != null))
                {
                    JObject roundtrip = normalized.OfType<JObject>().Single(x => GameDataAuthoringSession.Key(x) == (change.Type, change.Id));
                    Check(roundtrip.Value<string>("m_name") == change.After.Value<string>("m_name"), change.Type + " 시트/정규화 이름 왕복");
                }
                JObject roundEquipment = normalized.OfType<JObject>().Single(x => GameDataAuthoringSession.Key(x) == ("ItemData_Equipment", equipmentId));
                var actualModifiers = (JArray)roundEquipment["m_baseModifiers"];
                var expectedModifiers = (JArray)equipment["m_baseModifiers"];
                Check(actualModifiers.Count == expectedModifiers.Count && actualModifiers.Select((x, i) =>
                    x.Value<string>("m_stat") == expectedModifiers[i].Value<string>("m_stat") &&
                    x.Value<string>("m_operation") == expectedModifiers[i].Value<string>("m_operation") &&
                    Math.Abs(x.Value<double>("m_value") - expectedModifiers[i].Value<double>("m_value")) < 0.00001).All(x => x), "동일 스탯 Add/Multiply 왕복 (float 오차 허용)");
                Check(((JArray)roundEquipment["m_upgradeSteps"]).Count == 2, "장비 복제 강화 단계 왕복");
                JObject roundFish = normalized.OfType<JObject>().Single(x => GameDataAuthoringSession.Key(x) == GameDataAuthoringSession.Key(fish));
                Check(JToken.DeepEquals(roundFish["m_aquariumMaterial"], fish["m_aquariumMaterial"]), "물고기 재료 참조 왕복");
                JObject roundBattle = normalized.OfType<JObject>().Single(x => GameDataAuthoringSession.Key(x) == GameDataAuthoringSession.Key(battle));
                Check(JToken.DeepEquals(roundBattle["m_drops"], battle["m_drops"]) && roundBattle["m_qualityThresholds"].Values<double>().SequenceEqual(battle["m_qualityThresholds"].Values<double>()), "드롭/성급 배열 왕복");
                Check((string)sheets["ShopProducts"][1][1] == "m_id", "신규 상점 시트의 첫 열은 ID");

                // 실제 런타임 로더를 통해 다음 Play와 같은 2-pass 참조 복원을 검사한다.
                string runtimeDirectory = Path.Combine(directory, "Runtime"); Directory.CreateDirectory(runtimeDirectory);
                File.Copy(json, Path.Combine(runtimeDirectory, "GameData.json"));
                Check(JsonDataLoader.TryLoadAll(runtimeDirectory, out List<GameData> loaded), "런타임 JSON 로드");
                try
                {
                    var loadedBattle = loaded.OfType<BattleFishData>().Single(x => x.ID == battle.Value<int>("m_id"));
                    Check(loadedBattle.ItemFish != null && loadedBattle.ItemFish.ID == fish.Value<int>("m_id") && loadedBattle.Drops[0].Item.ID == materialId, "런타임 참조/드롭 복원");
                    var loadedEquipment = loaded.OfType<ItemData_Equipment>().Single(x => x.ID == equipmentId);
                    Check(loadedEquipment.MaxUpgradeLevel == 2 && loadedEquipment.GetModifiers(0).Length == 2, "런타임 장비 효과/강화 복원");
                }
                finally { foreach (GameData data in loaded) UnityEngine.Object.DestroyImmediate(data); }

                // 다른 파일에서 수정했으면 두 원본을 덮어쓰지 않는다.
                var conflict = GameDataAuthoringSession.Open(workbook, json);
                conflict.Find("ShopProducts", shop.Value<int>("m_id"))["m_price"] = 900;
                File.AppendAllText(json, "\n");
                string beforeConflict = GameDataAuthoringSession.Hash(workbook);
                ExpectFailure(() => conflict.Save(), "외부 파일 변경 충돌 차단");
                Check(GameDataAuthoringSession.Hash(workbook) == beforeConflict, "충돌 시 xlsx 보존");

                // JSON 교체가 실패해도 이미 교체한 xlsx를 복원한다.
                var rollback = GameDataAuthoringSession.Open(workbook, json);
                rollback.Find("ShopProducts", shop.Value<int>("m_id"))["m_price"] = 1000;
                string rollbackWorkbook = GameDataAuthoringSession.Hash(workbook), rollbackJson = GameDataAuthoringSession.Hash(json);
                using (File.Open(json, FileMode.Open, FileAccess.Read, FileShare.Read))
                    ExpectFailure(() => rollback.Save(), "JSON 잠금 시 저장 실패 처리");
                Check(GameDataAuthoringSession.Hash(workbook) == rollbackWorkbook && GameDataAuthoringSession.Hash(json) == rollbackJson, "두 파일 저장 실패 시 원복");
                Check(rollback.Changes().Count > 0, "실패 후 편집 초안 유지");

                // 삭제된 장비의 하위 시트도 비우고 다른 장비는 보존한다.
                rollback.Delete("ShopProducts", shop.Value<int>("m_id")); rollback.Delete("ItemData_Equipment", equipmentId); rollback.Save();
                var finalSheets = XlsxSheetReader.Read(workbook);
                var final = ExternalSheetNormalizer.Normalize(GameDataConverter.BuildExternalShape(finalSheets), GameDataTypes.BuildTypeMap());
                Check(!final.OfType<JObject>().Any(x => GameDataAuthoringSession.Key(x) == ("ItemData_Equipment", equipmentId)), "장비 삭제 적용");
                int parentColumn = finalSheets["EquipmentUpgrades"][1].Single(x => (string)x.Value == "equipment_id").Key;
                Check(!finalSheets["EquipmentUpgrades"].Where(x => x.Key >= 3).Any(x => x.Value.TryGetValue(parentColumn, out object parent) && Convert.ToInt32(parent) == equipmentId), "삭제 장비 강화 행 정리");

                Check(GameDataAuthoringSession.Hash(sourceWorkbook) == workbookHash && GameDataAuthoringSession.Hash(sourceJson) == jsonHash, "실제 프로젝트 원본 무변경");
                File.WriteAllText(Path.Combine(directory, "results.txt"), string.Join("\n", s_results), new UTF8Encoding(false));
                Debug.Log($"[GameDataEditorVerification] PASS {s_checks} checks. {directory}");
                if (Application.isBatchMode) EditorApplication.Exit(0);
            }
            catch (Exception e)
            {
                File.WriteAllText(Path.Combine(directory, "results.txt"), string.Join("\n", s_results) + "\nFAIL: " + e, new UTF8Encoding(false));
                Debug.LogException(e);
                if (Application.isBatchMode) EditorApplication.Exit(1); else throw;
            }
        }

        private static JObject Ref(string type, int id) => new() { ["type"] = type, ["id"] = id };
        private static void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException("검사 실패: " + label);
            s_checks++; s_results.Add("PASS " + label);
        }
        private static void ExpectFailure(Action action, string label)
        {
            bool failed = false;
            try { action(); } catch (IOException) { failed = true; } catch (InvalidOperationException) { failed = true; }
            Check(failed, label);
        }
        private static Dictionary<string, byte[]> Parts(string path)
        {
            using var zip = ZipFile.OpenRead(path);
            return zip.Entries.ToDictionary(x => x.FullName, x => { using var stream = x.Open(); using var bytes = new MemoryStream(); stream.CopyTo(bytes); return bytes.ToArray(); });
        }
        private static Dictionary<string, string> SheetPaths(Dictionary<string, byte[]> parts)
        {
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            XDocument Read(string name) { using var stream = new MemoryStream(parts[name]); return XDocument.Load(stream); }
            var targets = Read("xl/_rels/workbook.xml.rels").Root.Elements()
                .ToDictionary(x => (string)x.Attribute("Id"), x => (string)x.Attribute("Target"));
            return Read("xl/workbook.xml").Root.Element(ns + "sheets").Elements()
                .ToDictionary(x => (string)x.Attribute("name"), x => { string target = targets[(string)x.Attribute(rel + "id")]; return target.StartsWith("/") ? target.TrimStart('/') : "xl/" + target; });
        }
    }
}
