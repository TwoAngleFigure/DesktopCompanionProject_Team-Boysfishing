using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using DesktopCompanion.Core;
using DesktopCompanion.Data;
using DesktopCompanion.Entities;
using DesktopCompanion.Save;
using DesktopCompanion.Systems;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace DesktopCompanion.EditorTools
{
    /// <summary>지급 예약은 에디터 세션에 보관하고 게임의 마지막 저장 이후에만 적용한다.</summary>
    internal static class GameDataEditorInventory
    {
        private static string Key => "DesktopCompanion.GameData.InventoryGrants." + Application.dataPath;
        internal static string LastMessage => SessionState.GetString(Key + ".message", "");
        internal static bool LastFailed => SessionState.GetBool(Key + ".failed", false);
        private static JArray Pending => JArray.Parse(SessionState.GetString(Key, "[]"));
        internal static JArray Reservations => (JArray)Pending.DeepClone();
        internal static int PendingCount => Pending.OfType<JObject>().Sum(x => x.Value<int>("quantity"));
        private static JsonSerializerSettings Settings => new() { Converters = { new StringEnumConverter() } };

        [InitializeOnLoadMethod]
        private static void Initialize()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        private static void OnPlayModeChanged(PlayModeStateChange state)
        {
            if (Pending.Count == 0) return;
            if (state == PlayModeStateChange.ExitingPlayMode)
            {
                var inventory = RuntimeInventory();
                if (inventory == null) return;
                var pending = Pending;
                foreach (JObject request in pending) request["fishCapacity"] = inventory.GetMaxSlotCount(ItemType.Fish);
                Store(pending);
            }
            else if (state == PlayModeStateChange.EnteredEditMode)
                EditorApplication.delayCall += ApplyPending;
        }

        private static InventorySystem RuntimeInventory()
        {
            var game = UnityEngine.Object.FindAnyObjectByType<GameManager>();
            var field = typeof(GameManager).GetField("m_systemManager", BindingFlags.Instance | BindingFlags.NonPublic);
            return game != null && field?.GetValue(game) is SystemManager systems ? systems.GetSystem<InventorySystem>() : null;
        }

        internal static void Queue(ItemData item, int quantity, float size, ItemQuality quality, EquipmentStateSave equipment = null, GameDataAuthoringSession session = null)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isPlaying) throw new InvalidOperationException("Play 전환이 끝난 뒤 지급을 예약하세요.");
            var inventory = EditorApplication.isPlaying ? RuntimeInventory() : null;
            if (EditorApplication.isPlaying && inventory == null) throw new InvalidOperationException("게임 인벤토리 초기화를 기다리세요.");
            string jsonPath = Path.Combine(Application.streamingAssetsPath, "Data/GameData.json");
            string savePath = Path.Combine(Application.persistentDataPath, "save.json");
            JObject request = Prepare(jsonPath, savePath, item.GetType().Name, item.ID, quantity, size, quality, inventory?.GetMaxSlotCount(ItemType.Fish) ?? 0, equipment, item,
                session?.RemoteSnapshot != null ? session.Baseline : null, session?.RemoteSnapshot != null ? session.Items : null);
            var pending = Pending; pending.Add(request); Store(pending);
            Message("지급 예약은 Play 종료 후 save.json에 반영합니다. 현재 Play의 인벤토리는 변경하지 않습니다.", false);
        }

        internal static JObject Prepare(string jsonPath, string savePath, string type, int id, int quantity, float size, ItemQuality quality, int fishCapacity, EquipmentStateSave equipment = null, ItemData expectedDefinition = null, JArray approvedItems = null, JArray editedItems = null)
        {
            if (quantity < 1 || quantity > 100 || !Enum.IsDefined(typeof(ItemQuality), quality) || float.IsNaN(size) || float.IsInfinity(size) || size < 0)
                throw new InvalidOperationException("수량은 1~100, 개체 크기는 0 이상이며 유효한 성급이 필요합니다.");
            if (approvedItems == null && !File.Exists(jsonPath)) throw new FileNotFoundException("게임에 적용된 GameData.json이 없습니다.", jsonPath);
            string sourceHash = GameDataAuthoringSession.Hash(jsonPath);
            var instances = approvedItems == null ? LoadDefinitions(jsonPath) : LoadDefinitions(approvedItems);
            try
            {
                if (!instances.TryGetValue((type, id), out var selected) || selected is not ItemData item)
                    throw new InvalidOperationException("GameData.json에 적용된 아이템만 지급할 수 있습니다. 승인본 적용 후 Play를 다시 시작하세요.");
                if (expectedDefinition != null && !SameDefinition(expectedDefinition, item))
                    throw new InvalidOperationException("선택한 데이터는 원본과 다른 미승인 초안입니다. 변경 승인 후 시트를 다시 읽고 예약하세요.");
                if (approvedItems != null && equipment != null && editedItems != null)
                {
                    if (equipment.Options == null || equipment.Options.Any(x => x == null)) throw new InvalidOperationException("보조옵션 목록을 확인하세요.");
                    var edited = LoadDefinitions(editedItems);
                    try
                    {
                        foreach (var option in equipment.Options)
                            if (!instances.TryGetValue(("EquipmentOptionPool", option.OptionId ?? 0), out GameData original)
                                || !edited.TryGetValue(("EquipmentOptionPool", option.OptionId ?? 0), out GameData current) || !SameDefinition(original, current))
                                throw new InvalidOperationException("선택한 보조옵션에 미승인 변경이 있습니다. 변경 승인 후 시트를 다시 읽으세요.");
                    }
                    finally { foreach (GameData row in edited.Values) UnityEngine.Object.DestroyImmediate(row); }
                }
                var dataManager = new DataManager(); dataManager.Load(instances.Values);
                var slots = new JArray();
                int count = item is ItemData_Materials or ItemData_Consumables ? 1 : quantity;
                var random = new System.Random();
                for (int i = 0; i < count; i++)
                {
                    var slot = new InventorySave.SlotSave { handle = Guid.NewGuid().ToString(), dataId = id, itemType = item.Type, quality = quality, size = size };
                    if (item is ItemData_Materials or ItemData_Consumables) slot.quantity = quantity;
                    else if (item is ItemData_Equipment_New definition)
                    {
                        if (equipment != null) slot.equipmentState = ValidateEquipment(definition, equipment, dataManager);
                        else
                        {
                            if (!EquipmentRule.TryCreateState(dataManager, new EquipmentCreateRequest(id, EquipmentSource.Reward), random, out var state, out var error)
                                || !EquipmentRule.TryCaptureState(state, out var snapshot, out error))
                                throw new InvalidOperationException("장비 생성 규칙을 확인하세요: " + error);
                            slot.equipmentState = snapshot;
                        }
                    }
                    else if (item is not ItemData_Fish && item is not ItemData_Equipment)
                        throw new InvalidOperationException("인벤토리에 넣을 수 없는 종류입니다.");
                    slots.Add(JObject.FromObject(slot, JsonSerializer.Create(Settings)));
                }
                if (sourceHash != GameDataAuthoringSession.Hash(jsonPath)) throw new IOException("아이템 생성 중 GameData.json이 변경됐습니다.");
                var request = new JObject { ["id"] = Guid.NewGuid().ToString("N"), ["name"] = item.Name, ["type"] = type, ["dataId"] = id, ["jsonPath"] = Path.GetFullPath(jsonPath), ["sourceHash"] = sourceHash,
                    ["savePath"] = Path.GetFullPath(savePath), ["quantity"] = quantity, ["fishCapacity"] = fishCapacity, ["slots"] = slots };
                if (approvedItems != null) request["approvedDefinitions"] = ApprovedDefinitions(approvedItems, type, id, equipment);
                return request;
            }
            finally { foreach (GameData data in instances.Values) UnityEngine.Object.DestroyImmediate(data); }
        }

        private static JArray ApprovedDefinitions(JArray items, string type, int id, EquipmentStateSave equipment)
        {
            var index = GameDataAuthoringSession.Index(items);
            var needed = new Queue<(string type, int id)>(); needed.Enqueue((type, id));
            if (equipment != null) foreach (var option in equipment.Options) needed.Enqueue(("EquipmentOptionPool", option.OptionId ?? 0));
            var visited = new HashSet<(string type, int id)>(); var result = new JArray();
            while (needed.Count > 0)
            {
                var key = needed.Dequeue();
                if (key.type == "ItemData_Equipment") key.type = "ItemData_Equipment_New";
                if (!visited.Add(key)) continue;
                if (!index.TryGetValue(key, out JObject row)) throw new InvalidOperationException($"승인된 참조 데이터가 없습니다: {key.type}#{key.id}");
                result.Add(row.DeepClone());
                foreach (var reference in GameDataAuthoringSession.References(row).Where(x => x.id > 0)) needed.Enqueue(reference);
            }
            return result;
        }

        internal static Dictionary<(string type, int id), GameData> LoadDefinitions(string jsonPath)
        {
            if (!File.Exists(jsonPath)) throw new FileNotFoundException("게임에 적용된 GameData.json이 없습니다.", jsonPath);
            JToken parsed = JToken.Parse(File.ReadAllText(jsonPath));
            var types = GameDataTypes.BuildTypeMap();
            JArray items = parsed as JArray ?? (parsed is JObject external ? ExternalSheetNormalizer.Normalize(external, types) : null);
            if (items == null) throw new InvalidDataException("GameData.json 형식을 확인하세요.");
            return LoadDefinitions(items);
        }

        internal static bool SameDefinition(GameData left, GameData right)
            => left != null && right != null && JToken.DeepEquals(GameDataAuthoringSession.Serialize(left), GameDataAuthoringSession.Serialize(right));

        internal static Dictionary<(string type, int id), GameData> LoadDefinitions(JArray items)
        {
            items = (JArray)items.DeepClone(); GameDataAuthoringSession.MigrateEquipment(items);
            GameDataAuthoringSession.Index(items);
            var types = GameDataTypes.BuildTypeMap();
            var instances = new Dictionary<(string type, int id), GameData>();
            try
            {
                foreach (JObject row in items)
                    if (types.TryGetValue(row.Value<string>("type"), out Type type))
                    {
                        var instance = (GameData)ScriptableObject.CreateInstance(type);
                        instance.hideFlags = HideFlags.HideInHierarchy | HideFlags.DontSave;
                        instances.Add(GameDataAuthoringSession.Key(row), instance);
                    }
                var settings = GameDataAuthoringSession.Settings((kind, key) => instances.GetValueOrDefault((kind, key)));
                foreach (JObject row in items)
                    if (instances.TryGetValue(GameDataAuthoringSession.Key(row), out GameData data)) JsonConvert.PopulateObject(row.ToString(), data, settings);
                return instances;
            }
            catch { foreach (var data in instances.Values) UnityEngine.Object.DestroyImmediate(data); throw; }
        }

        private static EquipmentStateSave ValidateEquipment(ItemData_Equipment_New definition, EquipmentStateSave equipment, DataManager data)
        {
            if (!EquipmentRule.TryRestoreState(definition, equipment, out var state, out var error)
                || equipment.Main != null && equipment.Main.Kind != definition.MainStat.ToString())
                throw new InvalidOperationException("레어도에 맞는 주스탯과 보조옵션을 지정하세요: " + error);
            foreach (var option in equipment.Options)
            {
                var row = data.GetData<EquipmentOptionPool>(option.OptionId ?? 0);
                if (row == null || !row.MountingAreas.Contains(definition.MountingArea) || row.Stat.ToString() != option.Stat || row.Operation.ToString() != option.Operation)
                    throw new InvalidOperationException("장비 부위에 맞는 저장된 보조옵션을 선택하세요.");
            }
            EquipmentRule.TryCaptureState(state, out var snapshot, out _);
            return snapshot;
        }

        internal static void Clear() { Store(new JArray()); Message("지급 예약을 취소했습니다.", false); }
        internal static void Cancel(string id)
        {
            var pending = Pending;
            foreach (JObject request in pending.OfType<JObject>().Where(x => x.Value<string>("id") == id).ToArray()) request.Remove();
            Store(pending); Message("선택한 지급 예약을 취소했습니다.", false);
        }
        private static void Store(JArray requests) => SessionState.SetString(Key, requests.ToString(Formatting.None));
        private static void Message(string text, bool failed) { SessionState.SetString(Key + ".message", text); SessionState.SetBool(Key + ".failed", failed); }

        private static void ApplyPending()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            var pending = Pending;
            foreach (var group in pending.OfType<JObject>().GroupBy(x => x.Value<string>("savePath")).ToArray())
            {
                try
                {
                    string backup = ApplyReservations(group.Key, new JArray(group.Select(x => x.DeepClone())));
                    var remaining = Pending;
                    var ids = group.Select(x => x.Value<string>("id")).ToHashSet();
                    foreach (JObject request in remaining.OfType<JObject>().Where(x => ids.Contains(x.Value<string>("id"))).ToArray()) request.Remove();
                    Store(remaining);
                    AssetDatabase.Refresh();
                    Message("Play 종료 후 인벤토리 지급을 저장했습니다. 다음 Play에서 확인하세요.\n백업: " + backup, false);
                    Debug.Log("[GameData 편집기] " + LastMessage);
                }
                catch (Exception e) { Message("지급 예약을 유지했습니다: " + e.Message, true); Debug.LogError("[GameData 편집기] " + LastMessage); }
            }
        }

        private static ItemType SlotType(ItemType type) => type == ItemType.Consumables ? ItemType.Materials : type;

        internal static string ApplyReservations(string savePath, JArray requests)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) throw new InvalidOperationException("게임의 마지막 저장 후에만 지급할 수 있습니다.");
            if (!requests.OfType<JObject>().Any(x => x["approvedDefinitions"] is JArray)) return ApplyToSave(savePath, requests);
            if (!File.Exists(savePath)) throw new FileNotFoundException("정상 Play 종료로 save.json을 먼저 생성하세요. 예약은 유지됩니다.", savePath);
            var saved = JObject.Parse(File.ReadAllText(savePath))["entries"]?["inventory"];
            var handles = saved?.Type == JTokenType.String ? JObject.Parse(saved.Value<string>())["slots"]?.Select(x => x.Value<string>("handle")).ToHashSet() : null;
            if (handles != null && requests.SelectMany(x => x["slots"]).All(x => handles.Contains(x.Value<string>("handle")))) return "이미 적용된 지급 예약";
            string jsonPath = requests[0].Value<string>("jsonPath"), beforeHash = GameDataAuthoringSession.Hash(jsonPath);
            if (requests.Any(x => x.Value<string>("jsonPath") != jsonPath || x.Value<string>("sourceHash") != beforeHash))
                throw new IOException("예약 후 게임 데이터가 변경됐습니다. 예약을 취소하고 다시 생성하세요.");
            JToken parsed = File.Exists(jsonPath) ? JToken.Parse(File.ReadAllText(jsonPath)) : new JArray();
            JArray items = parsed as JArray ?? (parsed is JObject external ? ExternalSheetNormalizer.Normalize(external, GameDataTypes.BuildTypeMap()) : null);
            if (items == null) throw new InvalidDataException("GameData.json 형식을 확인하세요.");
            GameDataAuthoringSession.MigrateEquipment(items);
            var index = GameDataAuthoringSession.Index(items); var approved = new Dictionary<(string type, int id), JObject>();
            foreach (JObject row in requests.SelectMany(x => x["approvedDefinitions"] as JArray ?? new JArray()))
            {
                var key = GameDataAuthoringSession.Key(row);
                if (approved.TryGetValue(key, out JObject previous) && !JToken.DeepEquals(previous, row))
                    throw new InvalidOperationException("서로 다른 원본 값의 지급 예약이 있습니다. 최신 시트로 다시 예약하세요.");
                approved[key] = row;
            }
            foreach (var entry in approved)
            {
                if (index.TryGetValue(entry.Key, out JObject current)) current.Replace(entry.Value.DeepClone());
                else items.Add(entry.Value.DeepClone());
            }
            string folder = Path.Combine(Path.GetDirectoryName(savePath), "GameDataEditorBackups"); Directory.CreateDirectory(folder);
            Directory.CreateDirectory(Path.GetDirectoryName(jsonPath));
            string stamp = Guid.NewGuid().ToString("N"), temp = jsonPath + "." + stamp + ".tmp", backup = Path.Combine(folder, stamp + "-GameData.json");
            bool existed = File.Exists(jsonPath), replaced = false; string appliedHash = null;
            try
            {
                File.WriteAllText(temp, items.ToString(Formatting.Indented), new UTF8Encoding(false));
                if (GameDataAuthoringSession.Hash(jsonPath) != beforeHash) throw new IOException("지급 준비 중 게임 데이터가 변경됐습니다.");
                if (existed) File.Replace(temp, jsonPath, backup); else File.Move(temp, jsonPath);
                replaced = true; appliedHash = GameDataAuthoringSession.Hash(jsonPath);
                var adjusted = (JArray)requests.DeepClone(); foreach (JObject request in adjusted) request["sourceHash"] = appliedHash;
                return ApplyToSave(savePath, adjusted);
            }
            catch
            {
                if (replaced)
                {
                    if (GameDataAuthoringSession.Hash(jsonPath) != appliedHash) throw new IOException("지급 중 게임 데이터가 외부 변경돼 자동 복구하지 못했습니다. 백업: " + backup);
                    if (existed) { File.Copy(backup, temp, true); File.Replace(temp, jsonPath, null); }
                    else File.Delete(jsonPath);
                }
                throw;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal static string ApplyToSave(string savePath, JArray requests)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) throw new InvalidOperationException("게임의 마지막 저장 후에만 지급할 수 있습니다.");
            if (!File.Exists(savePath)) throw new FileNotFoundException("정상 Play 종료로 save.json을 먼저 생성하세요. 예약은 유지됩니다.", savePath);
            foreach (JObject request in requests)
                if (request.Value<string>("sourceHash") != GameDataAuthoringSession.Hash(request.Value<string>("jsonPath")))
                    throw new IOException("지급 예약 후 GameData.json이 변경됐습니다. 예약을 취소하고 다시 생성하세요.");
            string beforeHash = GameDataAuthoringSession.Hash(savePath);
            var root = JObject.Parse(File.ReadAllText(savePath));
            if (root.Value<int?>("schemaVersion") is not int schema || schema > SaveManager.SchemaVersion || schema < 1 || root["entries"] is not JObject entries)
                throw new InvalidDataException("지원하지 않는 save.json 형식입니다.");
            var inventory = entries["inventory"] == null ? JObject.FromObject(new InventorySave(), JsonSerializer.Create(Settings))
                : entries["inventory"].Type == JTokenType.String ? JObject.Parse(entries.Value<string>("inventory")) : throw new InvalidDataException("인벤토리 저장 형식이 잘못됐습니다.");
            if (inventory["slots"] is not JArray slots) throw new InvalidDataException("인벤토리 슬롯 형식이 잘못됐습니다.");
            var handles = new HashSet<string>(); var occupied = new HashSet<(ItemType type, int index)>();
            foreach (JObject existing in slots)
            {
                ItemType type = SlotType(existing["itemType"].ToObject<ItemType>(JsonSerializer.Create(Settings)));
                int index = existing.Value<int>("slotIndex");
                if (index < 0 || !handles.Add(existing.Value<string>("handle")) || !occupied.Add((type, index)))
                    throw new InvalidDataException("기존 인벤토리에 중복 핸들/슬롯이 있습니다.");
            }
            int added = 0;
            foreach (JObject request in requests)
            foreach (JObject pending in request["slots"])
            {
                if (handles.Contains(pending.Value<string>("handle"))) continue;
                var slot = (JObject)pending.DeepClone();
                ItemType type = SlotType(slot["itemType"].ToObject<ItemType>(JsonSerializer.Create(Settings)));
                int index = 0; while (occupied.Contains((type, index))) index++;
                if (type == ItemType.Fish && index >= request.Value<int>("fishCapacity")) throw new InvalidOperationException("물고기 인벤토리가 가득 찼습니다. 공간을 확보한 뒤 다시 Play를 종료하세요.");
                slot["slotIndex"] = index; slots.Add(slot); handles.Add(slot.Value<string>("handle")); occupied.Add((type, index)); added++;
            }
            if (added == 0) return "이미 적용된 지급 예약";
            entries["inventory"] = inventory.ToString(Formatting.None);
            string folder = Path.Combine(Path.GetDirectoryName(savePath), "GameDataEditorBackups"); Directory.CreateDirectory(folder);
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N");
            string backup = Path.Combine(folder, stamp + "-save.json"), temp = savePath + "." + stamp + ".tmp";
            try
            {
                File.WriteAllText(temp, root.ToString(Formatting.Indented), new UTF8Encoding(false));
                JObject.Parse(File.ReadAllText(temp));
                if (beforeHash != GameDataAuthoringSession.Hash(savePath)) throw new IOException("지급 처리 중 save.json이 변경됐습니다.");
                File.Replace(temp, savePath, backup);
                return backup;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
