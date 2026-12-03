using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using DesktopCompanion.Core;
using DesktopCompanion.Data;
using DesktopCompanion.Entities;
using DesktopCompanion.Save;
using DesktopCompanion.Systems;
using DesktopCompanion.Views;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DesktopCompanion.EditorTools
{
    /// <summary>배치 전용 PR 검사. 별도 JSON 한 파일을 임시 배치하여 두 번의 실제 Play를 검증한다.</summary>
    [InitializeOnLoad]
    public static class GameDataPrVerification
    {
        private const string StateKey = "GameDataPrVerification.State";
        private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private static JObject s_state;
        private static string DirectoryPath => SessionState.GetString(StateKey, "");

        static GameDataPrVerification()
        {
            EditorApplication.playModeStateChanged += HandlePlayState;
            Application.logMessageReceived += HandleLog;
            EditorApplication.update += Watchdog;
        }

        public static void Run()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("PR 검사는 별도 Unity 배치 프로세스에서 실행하세요. 열려 있는 작업 씬을 변경하지 않습니다.");
            Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
            string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string directory = Path.Combine(root, "Logs/GameDataPrVerification", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            System.IO.Directory.CreateDirectory(directory);
            SessionState.SetString(StateKey, directory);
            string sourceWorkbook = Path.Combine(root, "Docs/GameData_NewNeoUltraSuper.xlsx");
            string sourceJson = Path.Combine(Application.streamingAssetsPath, "Data/GameData.json");
            string userSave = Path.Combine(Application.persistentDataPath, "save.json");
            s_state = new JObject
            {
                ["phase"] = "preparing", ["startedUtcTicks"] = DateTime.UtcNow.Ticks, ["playCycles"] = 0,
                ["sourceWorkbook"] = sourceWorkbook, ["sourceJson"] = sourceJson,
                ["workbookHash"] = GameDataAuthoringSession.Hash(sourceWorkbook), ["jsonHash"] = GameDataAuthoringSession.Hash(sourceJson),
                ["userSave"] = userSave, ["userSaveHash"] = GameDataAuthoringSession.Hash(userSave),
                ["dummyPath"] = Path.Combine(Application.streamingAssetsPath, "Data/__GameDataPrDummy_" + Guid.NewGuid().ToString("N") + ".json")
            };
            Persist();
            try
            {
                PrepareFixture();
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                // 새 프로젝트의 에디터 검색 인덱스 초기화가 끝난 다음 Play를 시작한다.
                s_state["phase"] = "waiting-first";
                s_state["playAfterUtcTicks"] = DateTime.UtcNow.AddSeconds(3).Ticks; Persist();
                AssetDatabase.Refresh();
            }
            catch (Exception e) { Fail("준비", e); Finish(); }
        }

        private static void PrepareFixture()
        {
            string workbook = Path.Combine(DirectoryPath, "GameData.xlsx"), json = Path.Combine(DirectoryPath, "GameData.json");
            File.Copy(s_state.Value<string>("sourceWorkbook"), workbook);
            File.Copy(s_state.Value<string>("sourceJson"), json);
            // 첫 헤더가 빈 열의 기존 설명도 추가 열 생성 시 보존되어야 한다.
            EditSheet(workbook, "ItemData_Equipment", doc =>
            {
                var row = doc.Descendants(Ns + "row").Single(x => (string)x.Attribute("r") == "2");
                var cell = row.Elements(Ns + "c").FirstOrDefault(x => (string)x.Attribute("r") == "V2");
                if (cell == null) { cell = new XElement(Ns + "c", new XAttribute("r", "V2")); row.Add(cell); }
                cell.RemoveNodes(); cell.SetAttributeValue("t", "inlineStr");
                cell.Add(new XElement(Ns + "is", new XElement(Ns + "t", "PR_KEEP_UNHEADED_NOTE")));
            });
            var session = GameDataAuthoringSession.Open(workbook, json);
            Check("시트 읽기", session.Changes().Count == 0, "불러오기 무변경");
            JObject sourceRod = session.Items.OfType<JObject>().First(x => x.Value<string>("type") == "ItemData_Equipment" && x.Value<string>("m_mountingArea") == "FishingRod");
            JObject rod = session.Add("ItemData_Equipment", sourceRod);
            rod["m_name"] = "PR 더미 낚싯대 A"; rod["m_description"] = "기본 공격력 +17 / 보조 치확 +0.07 / 골드 +0.23";
            rod["m_baseModifiers"] = Mods(("DamagePerClick", "Add", 17), ("ManualDamagePerHitMultiply", "Add", 0.35),
                ("CriticalChance", "Add", 0.07), ("GoldGettingMultiply", "Add", 0.23), ("InventorySize", "Add", 3));
            JObject material = session.Add("ItemData_Materials"); material["m_name"] = "PR 강화 재료";
            int materialId = material.Value<int>("m_id");
            rod["m_upgradeSteps"] = new JArray(Step(10, materialId, 3, 29, 0.13, 0.41, 7), Step(20, materialId, 4, 45, 0.19, 0.55, 9));
            JObject replacement = session.Add("ItemData_Equipment", rod); replacement["m_name"] = "PR 더미 낚싯대 B";
            replacement["m_baseModifiers"] = Mods(("DamagePerClick", "Add", 31), ("CriticalChance", "Add", 0.02));
            replacement["m_upgradeSteps"] = new JArray();
            JObject reel = session.Add("ItemData_Equipment", rod); reel["m_name"] = "PR 더미 릴"; reel["m_mountingArea"] = "Reel";
            reel["m_baseModifiers"] = Mods(("CriticalChance", "Add", 0.05), ("DamagePerClick", "Add", 3), ("MapMovementSpeedPerTime", "Add", 0.4));
            reel["m_upgradeSteps"] = new JArray();
            JObject multiply = session.Add("ItemData_Equipment", rod); multiply["m_name"] = "PR 곱연산 낚싯대";
            // 일부러 Multiply를 먼저 둔다. 장착/배열 순서와 무관하게 Add 후 Multiply여야 한다.
            multiply["m_baseModifiers"] = Mods(("DamagePerClick", "Multiply", 1.5), ("DamagePerClick", "Add", 10),
                ("GoldGettingMultiply", "Multiply", 1.2), ("GoldGettingMultiply", "Add", 0.1));
            multiply["m_upgradeSteps"] = new JArray();
            JObject allStats = session.Add("ItemData_Equipment", rod); allStats["m_name"] = "PR 전체 스탯 낚싯대";
            allStats["m_baseModifiers"] = new JArray(Enum.GetNames(typeof(PlayerStat)).Select(stat =>
                new JObject { ["m_stat"] = stat, ["m_operation"] = "Add", ["m_value"] = AddedValue(stat) }));
            allStats["m_upgradeSteps"] = new JArray();
            JObject allFactors = session.Add("ItemData_Equipment", reel); allFactors["m_name"] = "PR 전체 곱연산 릴";
            allFactors["m_baseModifiers"] = new JArray(Enum.GetNames(typeof(PlayerStat)).Select(stat =>
                new JObject { ["m_stat"] = stat, ["m_operation"] = "Multiply", ["m_value"] = 1.25 }));
            allFactors["m_upgradeSteps"] = new JArray();
            JObject fish = session.Add("ItemData_Fish"); fish["m_name"] = "PR 더미 물고기";
            fish["m_aquariumMaterial"] = Ref("ItemData_Materials", materialId);
            JObject battle = session.Add("BattleFishData"); battle["m_name"] = "PR 더미 낚시 물고기";
            battle["m_itemFish"] = Ref("ItemData_Fish", fish.Value<int>("m_id"));
            JObject shop = session.Add("ShopProducts"); shop["m_name"] = "PR 더미 장비 상품";
            shop["m_itemType"] = "Equipment"; shop["m_baseId"] = rod["m_id"].DeepClone(); shop["m_price"] = 50; shop["m_tier"] = 1;
            var ids = new JObject { ["rod"] = rod["m_id"].DeepClone(), ["replacement"] = replacement["m_id"].DeepClone(),
                ["reel"] = reel["m_id"].DeepClone(), ["multiply"] = multiply["m_id"].DeepClone(), ["material"] = materialId,
                ["fish"] = fish["m_id"].DeepClone(), ["battle"] = battle["m_id"].DeepClone(), ["shop"] = shop["m_id"].DeepClone(),
                ["allStats"] = allStats["m_id"].DeepClone(), ["allFactors"] = allFactors["m_id"].DeepClone() };
            s_state["ids"] = ids;
            var changedKeys = session.Changes().Select(x => (x.Type, x.Id)).ToHashSet();
            Check("시트 내보내기", session.Validate().Count == 0, "더미 10개 데이터 유효성");
            session.Save();
            var sheets = XlsxSheetReader.Read(workbook);
            Check("시트 내보내기", sheets["ItemData_Equipment"][2].Values.Contains("PR_KEEP_UNHEADED_NOTE"), "헤더 없는 설명 셀 보존");
            var normalized = ExternalSheetNormalizer.Normalize(GameDataConverter.BuildExternalShape(sheets), GameDataTypes.BuildTypeMap());
            var exported = new JArray(normalized.OfType<JObject>().Where(x => changedKeys.Contains(GameDataAuthoringSession.Key(x))).Select(x => x.DeepClone()));
            Check("시트 읽기", exported.Count == 10, "내보낸 시트에서 더미 10개 다시 읽기");
            var sheetOnly = GameDataAuthoringSession.Open(workbook, Path.Combine(DirectoryPath, "NoRuntimeJson.json"));
            Check("시트 읽기", sheetOnly.Find("ItemData_Equipment", ids.Value<int>("rod"))?.Value<string>("m_name") == "PR 더미 낚싯대 A", "JSON 없이 xlsx 단독 읽기");
            JObject roundRod = exported.OfType<JObject>().Single(x => GameDataAuthoringSession.Key(x) == ("ItemData_Equipment", ids.Value<int>("rod")));
            Check("시트 내보내기", ((JArray)roundRod["m_baseModifiers"]).Count == 5 && ((JArray)roundRod["m_upgradeSteps"]).Count == 2, "기본/보조 5개 및 강화 2단계 왕복");
            var duplicate = (JObject)session.Find("ItemData_Equipment", ids.Value<int>("rod")).DeepClone();
            var costs = (JArray)duplicate["m_upgradeSteps"][0]["m_materialCosts"];
            costs.Add(costs[0].DeepClone());
            JObject actual = session.Find("ItemData_Equipment", ids.Value<int>("rod"));
            JToken validSteps = actual["m_upgradeSteps"].DeepClone(); actual["m_upgradeSteps"] = duplicate["m_upgradeSteps"].DeepClone();
            Check("추가 회귀", session.Validate().Count > 0, "동일 강화 재료 중복 입력 차단"); actual["m_upgradeSteps"] = validSteps;
            actual["m_upgradeSteps"] = validSteps.DeepClone(); actual["m_upgradeSteps"][0]["m_materialCosts"][0]["m_material"] = JValue.CreateNull();
            Check("추가 회귀", session.Validate().Count > 0, "미선택 강화 재료 저장 차단"); actual["m_upgradeSteps"] = validSteps;
            JToken validMods = actual["m_baseModifiers"].DeepClone(); actual["m_baseModifiers"] = Mods(("CriticalChance", "Add", double.NaN));
            Check("추가 회귀", session.Validate().Count > 0, "NaN 스탯 저장 차단"); actual["m_baseModifiers"] = validMods;

            string poisoned = Path.Combine(DirectoryPath, "StaleFormula.xlsx"); File.Copy(workbook, poisoned);
            EditSheet(poisoned, "ItemData_Equipment", doc =>
            {
                XElement cell = doc.Descendants(Ns + "c").First(x => (string)x.Attribute("r") == "E3");
                cell.RemoveNodes(); cell.Attribute("t")?.Remove(); cell.Add(new XElement(Ns + "f", "1+1"));
            });
            Check("시트 읽기", Throws(() => GameDataAuthoringSession.Open(poisoned, Path.Combine(DirectoryPath, "Absent.json"))), "입력 수식 캐시 누락 차단");
            // 새 스탯 열이 이전 압축 표현을 남기지 않는지도 검사한다.
            JObject editedMultiply = session.Find("ItemData_Equipment", ids.Value<int>("multiply"));
            JToken both = editedMultiply["m_baseModifiers"].DeepClone();
            editedMultiply["m_baseModifiers"] = Mods(("DamagePerClick", "Add", 12)); session.Save();
            var switched = ExternalSheetNormalizer.Normalize(GameDataConverter.BuildExternalShape(XlsxSheetReader.Read(workbook)), GameDataTypes.BuildTypeMap());
            Check("시트 내보내기", ((JArray)switched.OfType<JObject>().Single(x => GameDataAuthoringSession.Key(x) == ("ItemData_Equipment", ids.Value<int>("multiply")))["m_baseModifiers"]).Count == 1, "압축 스탯에서 단일 열로 전환할 때 이전 효과 제거");
            editedMultiply["m_baseModifiers"] = new JArray(); session.Save();
            switched = ExternalSheetNormalizer.Normalize(GameDataConverter.BuildExternalShape(XlsxSheetReader.Read(workbook)), GameDataTypes.BuildTypeMap());
            var cleared = switched.OfType<JObject>().Single(x => GameDataAuthoringSession.Key(x) == ("ItemData_Equipment", ids.Value<int>("multiply")));
            Check("시트 내보내기", cleared["m_baseModifiers"] == null || ((JArray)cleared["m_baseModifiers"]).Count == 0, "스탯 전체 삭제 왕복");
            editedMultiply["m_baseModifiers"] = both; session.Save();
            File.WriteAllText(s_state.Value<string>("dummyPath"), exported.ToString(Formatting.Indented), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(DirectoryPath, "exported-dummy-data.json"), exported.ToString(Formatting.Indented), new UTF8Encoding(false));
            Persist();
        }

        private static void HandlePlayState(PlayModeStateChange state)
        {
            if (string.IsNullOrEmpty(DirectoryPath)) return;
            LoadState();
            if (state == PlayModeStateChange.EnteredPlayMode)
            {
                s_state["playReady"] = true; Persist();
            }
            else if (state == PlayModeStateChange.EnteredEditMode && s_state.Value<string>("phase") == "restart")
            {
                s_state["phase"] = "waiting-second";
                s_state["playAfterUtcTicks"] = DateTime.UtcNow.AddSeconds(3).Ticks; Persist();
            }
        }

        private sealed class Context : IDisposable
        {
            public DataManager Data;
            public EntityManager Entities;
            public SystemManager Systems;
            public PlayerSystem Player;
            public InventorySystem Inventory;
            public CurrencySystem Currency;
            public ShopSystem Shop;
            public SaveManager Save;
            public GameObject Host;
            public void Dispose()
            {
                if (Host != null) UnityEngine.Object.DestroyImmediate(Host);
                if (Data != null) foreach (GameData data in Data.GetAllLoaded()) UnityEngine.Object.DestroyImmediate(data);
            }
        }

        private static Context Boot(bool restore)
        {
            var c = new Context();
            try
            {
                c.Data = new DataManager(); c.Data.Load(); // 실제 StreamingAssets 경로, 테스트 SO 주입 없음
                c.Entities = new EntityManager(c.Data);
                // 실제 조립 루트의 팩토리 등록을 재사용한다. 비활성 호스트라 유저 세이브를 읽거나 쓰지 않는다.
                c.Host = new GameObject("PR verification factory host"); c.Host.SetActive(false);
                var root = c.Host.AddComponent<GameManager>();
                typeof(GameManager).GetField("m_entityManager", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(root, c.Entities);
                typeof(GameManager).GetMethod("RegisterEntityFactories", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(root, null);
                c.Systems = new SystemManager(c.Entities, c.Data);
                c.Player = new PlayerSystem(); c.Inventory = new InventorySystem(); c.Currency = new CurrencySystem(); c.Shop = new ShopSystem();
                c.Systems.Register(c.Player); c.Systems.Register(c.Currency); c.Systems.Register(c.Inventory); c.Systems.Register(c.Shop);
                c.Systems.InitializePhase1();
                c.Save = new SaveManager(Path.Combine(DirectoryPath, "test-player-save.json"));
                foreach (var system in c.Systems.AllSystems) if (system is ISaveable saveable) c.Save.Register(saveable);
                if (restore) Check("게임 적용", c.Save.TryLoad(), "테스트 세이브 복원 요청");
                c.Systems.InitializePhase2(); return c;
            }
            catch { c.Dispose(); throw; }
        }

        private static void RunPlay()
        {
            LoadState();
            try
            {
                s_state["playCycles"] = s_state.Value<int>("playCycles") + 1;
                Check("게임 적용", EditorApplication.isPlaying && Application.isPlaying, "실제 Unity Play Mode 진입: " + s_state.Value<string>("phase"));
                using Context c = Boot(s_state.Value<string>("phase") == "second");
                if (s_state.Value<string>("phase") == "second")
                {
                    var expected = (JObject)s_state["savedStats"];
                    Check("게임 적용", EqualStats(Snapshot(c.Player), expected), "두 번째 Play에서도 장착/강화/보조 스탯 복원");
                    Check("게임 적용", c.Entities.Get<Entity_Equipment>(c.Player.GetEquippedItemHandle(EquipmentMountingArea.FishingRod))?.UpgradeLevel == 2, "두 번째 Play 강화 +2 복원");
                    s_state["phase"] = "finishing";
                }
                else
                {
                    TestEquipment(c);
                    s_state["phase"] = "restart";
                }
            }
            catch (Exception e) { Fail("게임 적용", e); s_state["phase"] = "finishing"; }
            Persist(); EditorApplication.ExitPlaymode();
        }

        private static void TestEquipment(Context c)
        {
            JObject ids = (JObject)s_state["ids"];
            JObject baseline = Snapshot(c.Player);
            TestGameManagerAwake();
            TestAllStatsAndExistingBalance(c);
            Check("게임 적용", c.Data.GetData<ItemData_Equipment>(ids.Value<int>("rod")) != null && c.Data.GetData<ItemData_Materials>(ids.Value<int>("material")) != null, "시트에서 읽은 장비/재료를 실제 DataManager가 로드");
            Check("게임 적용", c.Data.GetData<BattleFishData>(ids.Value<int>("battle"))?.ItemFish?.ID == ids.Value<int>("fish"), "새 낚시 물고기 참조 복원");
            Check("게임 적용", c.Shop.Products.Any(x => x.ID == ids.Value<int>("shop")), "새 상점 목록 반영");
            c.Currency.SetGold(10000);
            Check("게임 적용", c.Shop.BuyItem(ids.Value<int>("shop"), 1), "더미 장비를 실제 상점에서 구매");
            var rod = c.Inventory.GetSlots(ItemType.Equipment).First(h => c.Entities.Get<Entity_Equipment>(h)?.DataId == ids.Value<int>("rod"));
            Check("게임 적용", c.Currency.CurrentGold == 9950, "구매 가격 50 차감");
            c.Player.Equip(EquipmentMountingArea.FishingRod, rod);
            Check("기본·보조 스탯", Near(c.Player.BaseDamagePerClick, baseline.Value<double>("DamagePerClick") + 17), "낚싯대 주 스탯 공격력 +17");
            Check("기본·보조 스탯", Near(c.Player.BaseCriticalChance, baseline.Value<double>("CriticalChance") + 0.07) && Near(c.Player.BaseGoldGettingMultiply, baseline.Value<double>("GoldGettingMultiply") + 0.23), "낚싯대 보조 스탯 치확 +0.07 / 골드 배율 +0.23");
            Check("기본·보조 스탯", c.Player.BaseInventorySize == baseline.Value<int>("InventorySize") + 3, "다른 부위용 인벤토리 스탯도 보조 옵션으로 반영");
            var once = Snapshot(c.Player); c.Player.CaculatedStat(); c.Player.CaculatedStat();
            Check("추가 회귀", EqualStats(once, Snapshot(c.Player)), "반복 재계산 시 스탯 누적 없음");
            EntityHandle reel = c.Entities.Create<ItemData_Equipment>(ids.Value<int>("reel")); c.Inventory.AddItem(reel); c.Player.Equip(EquipmentMountingArea.Reel, reel);
            Check("기본·보조 스탯", Near(c.Player.BaseDamagePerClick, baseline.Value<double>("DamagePerClick") + 20) && Near(c.Player.BaseCriticalChance, baseline.Value<double>("CriticalChance") + 0.12), "서로 다른 부위의 주/보조 스탯 합산");
            var tooltip = ItemTooltipBuilder.FromEntity(rod, c.Entities);
            Check("추가 회귀", tooltip?.Equipment?.Modifiers.Length == 5 && tooltip.Equipment.Modifiers.Any(x => x.Stat == PlayerStat.GoldGettingMultiply), "장비 툴팁 데이터에 보조 옵션 포함");
            int gold = c.Currency.CurrentGold;
            Check("강화", !c.Player.TryReinforceEquipment(rod) && c.Currency.CurrentGold == gold && c.Entities.Get<Entity_Equipment>(rod).UpgradeLevel == 0, "재료 부족 강화 실패 시 골드/레벨 유지");
            EntityHandle material = c.Entities.Create<ItemData_Materials>(ids.Value<int>("material"));
            c.Entities.Get<Entity_Materials>(material).SetQuantity(10); c.Inventory.AddItem(material);
            Check("강화", c.Player.TryReinforceEquipment(rod), "더미 장비 +1 강화");
            Check("강화", c.Currency.CurrentGold == gold - 10 && c.Inventory.GetTotalQuantityByDataId(ItemType.Materials, ids.Value<int>("material")) == 7, "+1 비용 골드 10 / 재료 3 차감");
            Check("강화", Near(c.Player.BaseDamagePerClick, baseline.Value<double>("DamagePerClick") + 32) && Near(c.Player.BaseCriticalChance, baseline.Value<double>("CriticalChance") + 0.18) && Near(c.Player.BaseGoldGettingMultiply, baseline.Value<double>("GoldGettingMultiply") + 0.41), "+1 주/보조 스탯은 단계 정의로 교체");
            Check("강화", c.Player.TryReinforceEquipment(rod) && c.Entities.Get<Entity_Equipment>(rod).UpgradeLevel == 2, "더미 장비 +2 강화");
            Check("강화", c.Currency.CurrentGold == gold - 30 && c.Inventory.GetTotalQuantityByDataId(ItemType.Materials, ids.Value<int>("material")) == 3, "+2까지 누적 비용 정확");
            int maxGold = c.Currency.CurrentGold;
            Check("강화", !c.Player.TryReinforceEquipment(rod) && c.Currency.CurrentGold == maxGold, "최대 강화 초과 차단 및 비용 유지");
            EntityHandle replacement = c.Entities.Create<ItemData_Equipment>(ids.Value<int>("replacement")); c.Inventory.AddItem(replacement); c.Player.Equip(EquipmentMountingArea.FishingRod, replacement);
            Check("기본·보조 스탯", Near(c.Player.BaseDamagePerClick, baseline.Value<double>("DamagePerClick") + 34) && Near(c.Player.BaseCriticalChance, baseline.Value<double>("CriticalChance") + 0.07) && Near(c.Player.BaseGoldGettingMultiply, baseline.Value<double>("GoldGettingMultiply")), "장비 교체 시 이전 강화/보조 옵션 제거");
            Check("추가 회귀", c.Inventory.GetSlots(ItemType.Equipment).Contains(rod), "교체한 이전 장비 인벤토리 반환");
            c.Player.Equip(EquipmentMountingArea.FishingRod, default); c.Player.Equip(EquipmentMountingArea.Reel, default);
            Check("기본·보조 스탯", EqualStats(Snapshot(c.Player), baseline), "모든 장비 해제 시 기본 스탯 원복");
            EntityHandle multiplied = c.Entities.Create<ItemData_Equipment>(ids.Value<int>("multiply")); c.Inventory.AddItem(multiplied); c.Player.Equip(EquipmentMountingArea.FishingRod, multiplied);
            Check("곱연산", Near(c.Player.BaseDamagePerClick, (int)((baseline.Value<double>("DamagePerClick") + 10) * 1.5)), "같은 스탯 Add 후 Multiply", $"expected={(int)((baseline.Value<double>("DamagePerClick") + 10) * 1.5)}, actual={c.Player.BaseDamagePerClick}");
            Check("곱연산", Near(c.Player.BaseGoldGettingMultiply, (baseline.Value<double>("GoldGettingMultiply") + 0.1) * 1.2), "보조 스탯 Add 후 Multiply", $"expected={(baseline.Value<double>("GoldGettingMultiply") + 0.1) * 1.2}, actual={c.Player.BaseGoldGettingMultiply}");
            c.Player.Equip(EquipmentMountingArea.FishingRod, default);
            c.Player.Equip(EquipmentMountingArea.FishingRod, rod); c.Player.Equip(EquipmentMountingArea.Reel, reel);
            s_state["savedStats"] = Snapshot(c.Player);
            c.Save.Save();
            Check("게임 적용", File.Exists(Path.Combine(DirectoryPath, "test-player-save.json")), "별도 테스트 세이브 저장");
        }

        private static void TestGameManagerAwake()
        {
            string userSave = s_state.Value<string>("userSave");
            // 실제 Awake는 기본 세이브를 읽는다. 검사 중에는 읽기 공유 잠금으로 원본 쓰기를 차단한다.
            using FileStream saveGuard = File.Exists(userSave) ? File.Open(userSave, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            var host = new GameObject("PR actual GameManager Awake"); host.SetActive(false);
            GameManager root = host.AddComponent<GameManager>();
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            try
            {
                host.SetActive(true); // Unity가 실제 Awake를 호출하여 전체 System을 두 단계로 초기화한다.
                root.enabled = false; // 뷰/Addressables의 비동기 Start는 이번 데이터 검사의 범위 밖이다.
                var data = (DataManager)typeof(GameManager).GetField("m_dataManager", flags).GetValue(root);
                var systems = (SystemManager)typeof(GameManager).GetField("m_systemManager", flags).GetValue(root);
                var saves = (SaveManager)typeof(GameManager).GetField("m_saveManager", flags).GetValue(root);
                Check("게임 적용", data?.GetData<ItemData_Equipment>(((JObject)s_state["ids"]).Value<int>("rod")) != null, "실제 GameManager.Awake의 정상 JSON 경로로 더미 장비 로드");
                Check("게임 적용", saves != null && systems?.GetSystem<ShopSystem>()?.Products.Any(x => x.ID == ((JObject)s_state["ids"]).Value<int>("shop")) == true
                    && systems.GetSystem<PlayerSystem>().PlayerHandle.Value != Guid.Empty && systems.GetSystem<FishingSystem>() != null,
                    "전체 GameManager 시스템 초기화/세이브 읽기 완료", "registered systems=" + systems?.AllSystems.Count());
                s_state["gameManagerAwake"] = true;
            }
            finally
            {
                // 실제 유저 세이브를 기록하는 OnApplicationQuit가 호출될 여지를 제거한다.
                typeof(GameManager).GetField("m_saveManager", flags).SetValue(root, null);
                var data = (DataManager)typeof(GameManager).GetField("m_dataManager", flags).GetValue(root);
                UnityEngine.Object.DestroyImmediate(host);
                if (data != null) foreach (GameData entry in data.GetAllLoaded()) UnityEngine.Object.DestroyImmediate(entry);
            }
        }

        private static JObject Snapshot(PlayerSystem p) => new()
        {
            ["DamagePerClick"] = p.BaseDamagePerClick, ["ManualDamagePerHitMultiply"] = p.BaseManualDamagePerHitMultiply,
            ["BattleTimeVariable"] = p.BaseBattleTimeVariable, ["CriticalChance"] = p.BaseCriticalChance,
            ["CriticalMultiply"] = p.BaseCriticalMultiply, ["AutoBattleCooltime"] = p.BaseAutoBattleCooltime,
            ["AutoSpeedPerTime"] = p.BaseAutoSpeedPerTime, ["AutoDamagePerHitMultiply"] = p.BaseAutoDamagePerHitMultiply,
            ["ProbabilityAtFishSize"] = p.BaseProbabilityAtFishSize, ["ProbabilityAtFishRarity"] = p.BaseProbabilityAtFishRarity,
            ["GoldGettingMultiply"] = p.BaseGoldGettingMultiply, ["MapMovementSpeedPerTime"] = p.BaseMapMovementSpeedPerTime,
            ["InventorySize"] = p.BaseInventorySize
        };

        private static double AddedValue(string stat) => stat switch
        {
            "DamagePerClick" => 4, "BattleTimeVariable" => 3, "InventorySize" => 2,
            "AutoBattleCooltime" => 0.2, "AutoSpeedPerTime" => 0.3, _ => 0.1
        };

        private static JObject RawBase(PlayerData p) => new()
        {
            ["DamagePerClick"] = p.BaseDamagePerClick, ["ManualDamagePerHitMultiply"] = p.BaseManualDamagePerHitMultiply,
            ["BattleTimeVariable"] = p.BaseBattleTimeVariable, ["CriticalChance"] = p.BaseCriticalChance,
            ["CriticalMultiply"] = p.BaseCriticalMultiply, ["AutoBattleCooltime"] = p.BaseAutoBattleCooltime,
            ["AutoSpeedPerTime"] = p.BaseAutoSpeedPerTime, ["AutoDamagePerHitMultiply"] = p.BaseAutoDamagePerHitMultiply,
            ["ProbabilityAtFishSize"] = p.BaseProbabilityAtFishSize, ["ProbabilityAtFishRarity"] = p.BaseProbabilityAtFishRarity,
            ["GoldGettingMultiply"] = p.BaseGoldGettingMultiply, ["MapMovementSpeedPerTime"] = p.BaseMapMovementSpeedPerTime,
            ["InventorySize"] = p.BaseInventorySize
        };

        private static double Visible(string name, double raw) => name switch
        {
            "AutoBattleCooltime" => Math.Max(0.1f, (float)raw), "AutoSpeedPerTime" => 1f / Math.Max(0.1f, (float)raw),
            "DamagePerClick" or "BattleTimeVariable" or "InventorySize" => (int)raw, _ => (float)raw
        };

        private static void TestAllStatsAndExistingBalance(Context c)
        {
            var raw = RawBase(c.Data.GetData<PlayerData>(1));
            var playerEntity = c.Entities.Get<Entity_Player>(c.Player.PlayerHandle);
            EntityHandle a = c.Entities.Create<ItemData_Equipment>(((JObject)s_state["ids"]).Value<int>("allStats"));
            EntityHandle b = c.Entities.Create<ItemData_Equipment>(((JObject)s_state["ids"]).Value<int>("allFactors"));
            playerEntity.Equip(EquipmentMountingArea.FishingRod, a); c.Player.CaculatedStat();
            foreach (string stat in Enum.GetNames(typeof(PlayerStat)))
            {
                double expected = raw.Value<double>(stat) + (stat == "AutoBattleCooltime" ? -AddedValue(stat) : AddedValue(stat));
                Check("전체 스탯", Near(Snapshot(c.Player).Value<double>(stat), Visible(stat, expected)), stat + " Add 반영");
            }
            playerEntity.Equip(EquipmentMountingArea.Reel, b); c.Player.CaculatedStat();
            foreach (string stat in Enum.GetNames(typeof(PlayerStat)))
            {
                double expected = (raw.Value<double>(stat) + (stat == "AutoBattleCooltime" ? -AddedValue(stat) : AddedValue(stat))) * 1.25;
                Check("전체 스탯", Near(Snapshot(c.Player).Value<double>(stat), Visible(stat, expected)), stat + " 다른 부위의 Multiply 반영");
            }
            var firstOrder = Snapshot(c.Player);
            playerEntity.Unequip(EquipmentMountingArea.FishingRod); playerEntity.Unequip(EquipmentMountingArea.Reel);
            playerEntity.Equip(EquipmentMountingArea.Reel, b); playerEntity.Equip(EquipmentMountingArea.FishingRod, a); c.Player.CaculatedStat();
            Check("추가 회귀", EqualStats(Snapshot(c.Player), firstOrder), "장착 순서를 바꿔도 Add/Multiply 결과 동일");
            playerEntity.Unequip(EquipmentMountingArea.Reel); playerEntity.Unequip(EquipmentMountingArea.FishingRod);

            var mismatches = new List<string>(); int cases = 0;
            void VerifyLegacy(GameData data, StatModifier[] modifiers)
            {
                JObject expected = (JObject)raw.DeepClone();
                foreach (string stat in Enum.GetNames(typeof(PlayerStat)))
                {
                    float value = raw.Value<float>(stat);
                    foreach (StatModifier mod in modifiers ?? Array.Empty<StatModifier>())
                    {
                        if (mod.Stat.ToString() != stat) continue;
                        if (mod.Operation != ModifierOperation.Add) { mismatches.Add("기존 데이터에 Multiply 발견"); continue; }
                        bool integer = stat is "DamagePerClick" or "BattleTimeVariable" or "InventorySize";
                        value += (stat == "AutoBattleCooltime" ? -1 : 1) * (integer ? (int)mod.Value : mod.Value);
                    }
                    expected[stat] = Visible(stat, value);
                }
                c.Player.CaculatedStat(); cases++;
                if (!EqualStats(Snapshot(c.Player), expected)) mismatches.Add(data.GetType().Name + "#" + data.ID);
            }
            int firstDummy = ((JObject)s_state["ids"]).Value<int>("rod");
            foreach (ItemData_Equipment equipment in c.Data.GetAll<ItemData_Equipment>().Where(x => x.ID < firstDummy))
            {
                EntityHandle handle = c.Entities.Create<ItemData_Equipment>(equipment.ID);
                var entity = c.Entities.Get<Entity_Equipment>(handle); playerEntity.Equip(equipment.MountingArea, handle);
                for (int level = 0; level <= equipment.MaxUpgradeLevel; level++) { entity.SetUpgradeLevel(level); VerifyLegacy(equipment, entity.CurrentModifiers); }
                playerEntity.Unequip(equipment.MountingArea);
            }
            foreach (ItemData_Consumables consumable in c.Data.GetAll<ItemData_Consumables>())
            {
                EntityHandle handle = c.Entities.Create<ItemData_Consumables>(consumable.ID); playerEntity.Equip(consumable.MountingArea, handle);
                VerifyLegacy(consumable, consumable.Modifiers); playerEntity.Unequip(consumable.MountingArea);
            }
            c.Player.CaculatedStat();
            Check("기존 밸런스 회귀", mismatches.Count == 0, $"기존 장비 전체 강화 단계/소모품 {cases}개 상태에서 기존 Add 계산 유지", string.Join(", ", mismatches.Take(8)));
            s_state["legacyStates"] = cases;
        }
        private static bool EqualStats(JObject actual, JObject expected) => expected.Properties().All(x => Near(actual.Value<double>(x.Name), x.Value.Value<double>()));
        private static bool Near(double a, double b) => Math.Abs(a - b) < 0.0001;
        private static JArray Mods(params (string stat, string operation, double value)[] values) => new(values.Select(x => new JObject { ["m_stat"] = x.stat, ["m_operation"] = x.operation, ["m_value"] = x.value }));
        private static JObject Ref(string type, int id) => new() { ["type"] = type, ["id"] = id };
        private static JObject Step(int gold, int material, int count, int damage, double crit, double reward, int capacity) => new()
        {
            ["m_goldCost"] = gold, ["m_materialCosts"] = new JArray(new JObject { ["m_material"] = Ref("ItemData_Materials", material), ["m_count"] = count }),
            ["m_modifiers"] = Mods(("DamagePerClick", "Add", damage), ("CriticalChance", "Add", crit), ("GoldGettingMultiply", "Add", reward), ("InventorySize", "Add", capacity))
        };
        private static bool Throws(Action action) { try { action(); return false; } catch (InvalidDataException) { return true; } catch (InvalidOperationException) { return true; } }

        private static void EditSheet(string path, string name, Action<XDocument> edit)
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
            XDocument Read(string part) { using Stream stream = zip.GetEntry(part).Open(); return XDocument.Load(stream); }
            XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            string id = (string)Read("xl/workbook.xml").Descendants(Ns + "sheet").Single(x => (string)x.Attribute("name") == name).Attribute(rel + "id");
            string target = (string)Read("xl/_rels/workbook.xml.rels").Root.Elements().Single(x => (string)x.Attribute("Id") == id).Attribute("Target");
            string part = target.StartsWith("/") ? target.TrimStart('/') : "xl/" + target;
            XDocument document = Read(part); edit(document); zip.GetEntry(part).Delete(); using Stream output = zip.CreateEntry(part).Open(); document.Save(output);
        }

        private static void Check(string group, bool success, string label, string detail = null)
        {
            File.AppendAllText(Path.Combine(DirectoryPath, "results.ndjson"), new JObject { ["group"] = group, ["pass"] = success, ["test"] = label, ["detail"] = detail }.ToString(Formatting.None) + "\n", new UTF8Encoding(false));
            Debug.Log($"[GameDataPrVerification] {(success ? "PASS" : "FAIL")} {group}: {label} {detail}");
        }
        private static void Fail(string group, Exception e) => Check(group, false, e.GetType().Name, e.ToString());
        private static void Persist() => File.WriteAllText(Path.Combine(DirectoryPath, "state.json"), s_state.ToString(Formatting.Indented), new UTF8Encoding(false));
        private static void LoadState() => s_state = JObject.Parse(File.ReadAllText(Path.Combine(DirectoryPath, "state.json")));
        private static void HandleLog(string message, string trace, LogType type)
        {
            if (string.IsNullOrEmpty(DirectoryPath) || type is not (LogType.Error or LogType.Exception or LogType.Assert)) return;
            File.AppendAllText(Path.Combine(DirectoryPath, "unexpected-errors.txt"), message + "\n" + trace + "\n", new UTF8Encoding(false));
        }
        private static void Watchdog()
        {
            if (string.IsNullOrEmpty(DirectoryPath)) return;
            if (s_state == null) LoadState();
            string phase = s_state.Value<string>("phase");
            if (phase == "finishing")
            {
                if (!EditorApplication.isPlayingOrWillChangePlaymode) Finish();
                return;
            }
            if (phase is "waiting-first" or "waiting-second")
            {
                if (DateTime.UtcNow.Ticks >= s_state.Value<long>("playAfterUtcTicks") && !EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    s_state["phase"] = phase == "waiting-first" ? "first" : "second";
                    s_state["playReady"] = false; Persist(); EditorApplication.EnterPlaymode();
                }
                return;
            }
            // delayCall의 다른 콜백이 예외를 내도 이 검사의 실행 예약이 사라지지 않게 한다.
            if (s_state.Value<bool>("playReady") && EditorApplication.isPlaying && phase is "first" or "second")
            {
                s_state["playReady"] = false; Persist(); RunPlay(); return;
            }
            if (TimeSpan.FromTicks(DateTime.UtcNow.Ticks - s_state.Value<long>("startedUtcTicks")).TotalSeconds < 240) return;
            Check("추가 회귀", false, "Play 검사 시간 초과"); s_state["phase"] = "finishing"; Persist();
            if (EditorApplication.isPlaying) EditorApplication.ExitPlaymode(); else Finish();
        }
        private static void Finish()
        {
            if (string.IsNullOrEmpty(DirectoryPath)) return;
            LoadState();
            string directory = DirectoryPath;
            string dummy = s_state.Value<string>("dummyPath");
            if (File.Exists(dummy)) File.Delete(dummy);
            if (File.Exists(dummy + ".meta")) File.Delete(dummy + ".meta");
            Check("원복", !File.Exists(dummy) && !File.Exists(dummy + ".meta"), "임시 게임 데이터/메타 제거");
            Check("원복", GameDataAuthoringSession.Hash(s_state.Value<string>("sourceWorkbook")) == s_state.Value<string>("workbookHash"), "원본 시트 무변경");
            Check("원복", GameDataAuthoringSession.Hash(s_state.Value<string>("sourceJson")) == s_state.Value<string>("jsonHash"), "게임 JSON 무변경");
            Check("원복", GameDataAuthoringSession.Hash(s_state.Value<string>("userSave")) == s_state.Value<string>("userSaveHash"), "실제 유저 세이브 무변경");
            Check("게임 적용", s_state.Value<int>("playCycles") == 2, "실제 Play 진입 2회 완료");
            if (File.Exists(Path.Combine(directory, "unexpected-errors.txt"))) Check("추가 회귀", false, "예상하지 않은 Unity 오류 로그", File.ReadAllText(Path.Combine(directory, "unexpected-errors.txt")));
            List<JObject> results = File.ReadAllLines(Path.Combine(directory, "results.ndjson")).Select(JObject.Parse).ToList();
            int failures = results.Count(x => !x.Value<bool>("pass"));
            File.WriteAllText(Path.Combine(directory, "summary.json"), new JObject { ["passed"] = results.Count - failures, ["failed"] = failures,
                ["unity"] = Application.unityVersion, ["twoPlayCycles"] = s_state.Value<int>("playCycles") == 2,
                ["legacyStates"] = s_state["legacyStates"], ["gameManagerAwake"] = s_state["gameManagerAwake"],
                ["results"] = new JArray(results) }.ToString(Formatting.Indented), new UTF8Encoding(false));
            SessionState.EraseString(StateKey);
            AssetDatabase.Refresh();
            Debug.Log($"[GameDataPrVerification] RESULT passed={results.Count - failures} failed={failures} directory={directory}");
            EditorApplication.Exit(failures == 0 ? 0 : 1);
        }
    }
}
