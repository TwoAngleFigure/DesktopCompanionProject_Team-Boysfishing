using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DesktopCompanion.Data;
using DesktopCompanion.Entities;
using DesktopCompanion.Systems;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace DesktopCompanion.EditorTools
{
    public sealed partial class GameDataEditorWindow
    {
        private static readonly ItemType[] GrantTypes = { ItemType.Fish, ItemType.Equipment, ItemType.Materials, ItemType.Consumables };
        private static readonly ItemRarity[] GrantRarities = { ItemRarity.Normal, ItemRarity.Uncommon, ItemRarity.Rare, ItemRarity.Epic, ItemRarity.Legendary };
        private Dictionary<(string type, int id), GameData> m_grantData = new();
        [SerializeField] private int m_grantTypeIndex;
        [SerializeField] private string m_grantSelectedType;
        [SerializeField] private int m_grantSelectedId;
        [SerializeField] private string m_grantSearch = "";
        [SerializeField] private int m_grantQuantity = 1;
        [SerializeField] private float m_grantFishSize = 1f;
        [SerializeField] private ItemQuality m_grantFishQuality = ItemQuality.OneStar;
        [SerializeField] private string m_grantEquipmentJson;
        private Vector2 m_grantListScroll, m_grantDetailScroll, m_reservationScroll;
        private string m_grantError;
        private string m_grantSourceDraft, m_grantApprovalError;
        private readonly HashSet<(string type, int id)> m_approvedGrantItems = new();
        private string GrantJsonPath => Path.Combine(Application.streamingAssetsPath, "Data/GameData.json");
        private bool GrantUsesSheet => m_session?.RemoteSnapshot != null;
        private ItemData GrantItem => m_grantData.GetValueOrDefault((m_grantSelectedType ?? "", m_grantSelectedId)) is ItemData item && item is not ItemData_Equipment ? item : null;

        private void ClearGrantData()
        {
            foreach (GameData data in m_grantData.Values) if (data != null) DestroyImmediate(data);
            m_grantData.Clear();
            m_approvedGrantItems.Clear(); m_grantSourceDraft = null; m_grantApprovalError = null;
        }

        private void LoadGrantData()
        {
            try
            {
                var data = GrantUsesSheet ? GameDataEditorInventory.LoadDefinitions(m_session.Items) : GameDataEditorInventory.LoadDefinitions(GrantJsonPath);
                ClearGrantData(); m_grantData = data; m_grantError = null;
                m_grantSourceDraft = GrantUsesSheet ? m_draft : null;
                if (GrantUsesSheet) ReadApprovedGrantItems();
                if (m_grantSelectedType == nameof(ItemData_Equipment))
                { m_grantSelectedType = null; m_grantSelectedId = 0; m_grantEquipmentJson = null; }
            }
            catch (Exception e) { m_grantError = e.Message; }
        }

        private void ReadApprovedGrantItems()
        {
            var applied = new Dictionary<(string type, int id), GameData>();
            try
            {
                applied = GameDataEditorInventory.LoadDefinitions(m_session.Baseline);
                foreach (var entry in m_grantData)
                    if (applied.TryGetValue(entry.Key, out GameData item) && GameDataEditorInventory.SameDefinition(entry.Value, item)) m_approvedGrantItems.Add(entry.Key);
            }
            catch (Exception e) { m_grantApprovalError = e.Message; }
            finally { foreach (GameData item in applied.Values) if (item != null) DestroyImmediate(item); }
        }

        private void DrawGrantPage()
        {
            if (m_grantData.Count == 0 && m_grantError == null || m_grantSourceDraft != (GrantUsesSheet ? m_draft : null)) LoadGrantData();
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                GUILayout.Label(GrantUsesSheet ? "Google Sheets · 편집 중인 데이터" : "GameData.json · 적용된 아이템", EditorStyles.miniLabel);
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(m_busy))
                    if (GUILayout.Button("데이터 새로고침", EditorStyles.toolbarButton))
                    {
                        if (GrantUsesSheet) CloudRun(async () => { await LoadGoogle(); m_page = 3; LoadGrantData(); });
                        else LoadGrantData();
                    }
                if (GrantUsesSheet)
                    using (new EditorGUI.DisabledScope(m_busy || !m_cloud.SignedIn || EditorApplication.isPlayingOrWillChangePlaymode))
                        if (GUILayout.Button("승인본 게임 적용", EditorStyles.toolbarButton)) CloudRun(ApplyGoogle);
            }
            EditorGUILayout.HelpBox("개체 값을 지정해 지급을 예약합니다. Play 종료 후 save.json에 추가되며 다음 Play에서 확인할 수 있습니다.", MessageType.Info);
            var messages = new List<string>();
            if (!string.IsNullOrEmpty(m_grantError)) messages.Add(m_grantError);
            if (!string.IsNullOrEmpty(m_grantApprovalError)) messages.Add("시트 원본의 승인 상태를 확인하지 못했습니다. " + m_grantApprovalError);
            if (!string.IsNullOrEmpty(GameDataEditorInventory.LastMessage)) messages.Add(GameDataEditorInventory.LastMessage);
            DrawMessagePanel(string.Join("\n", messages), !string.IsNullOrEmpty(m_grantError) || GameDataEditorInventory.LastFailed ? MessageType.Error
                : !string.IsNullOrEmpty(m_grantApprovalError) ? MessageType.Warning : MessageType.Info, ref m_grantMessageScroll);
            using (new EditorGUI.DisabledScope(m_busy))
            {
                int type = GUILayout.Toolbar(m_grantTypeIndex, new[] { "물고기", "장비", "재료", "소모품" }, GUILayout.Height(28));
                if (type != m_grantTypeIndex)
                    Navigate(() => { m_grantTypeIndex = type; m_grantSelectedType = null; m_grantSelectedId = 0; m_grantEquipmentJson = null; m_grantListScroll = Vector2.zero; });
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUILayout.VerticalScope(GUILayout.Width(Mathf.Max(300, position.width * .44f)))) DrawGrantBrowser();
                    using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox)) DrawGrantInstance();
                }
                DrawReservations();
            }
        }

        private void DrawGrantBrowser()
        {
            m_grantSearch = EditorGUILayout.TextField(m_grantSearch, EditorStyles.toolbarSearchField);
            var items = m_grantData.Values.OfType<ItemData>().Where(x => x is not ItemData_Equipment && x.Type == GrantTypes[m_grantTypeIndex])
                .Where(x => string.IsNullOrEmpty(m_grantSearch) || ($"{x.ID} {x.Name}").IndexOf(m_grantSearch, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.ID).ToArray();
            GUILayout.Label($"{items.Length}개", EditorStyles.miniLabel);
            if (m_grantTypeIndex == 1 && !m_grantData.Values.OfType<ItemData_Equipment_New>().Any())
                EditorGUILayout.HelpBox(GrantUsesSheet ? "열린 시트에 신형 장비가 없습니다. 장비의 주스탯 종류와 범위를 확인하세요." : "적용된 신형 장비가 없습니다. 신형 장비 정의를 GameData.json에 적용한 뒤 새로고침하세요.", MessageType.Info);
            m_grantListScroll = EditorGUILayout.BeginScrollView(m_grantListScroll);
            int columns = Mathf.Max(1, Mathf.FloorToInt((Mathf.Max(300, position.width * .44f) - 22) / 108));
            var title = new GUIStyle(EditorStyles.wordWrappedMiniLabel) { alignment = TextAnchor.MiddleCenter };
            for (int i = 0; i < items.Length; i += columns)
                using (new EditorGUILayout.HorizontalScope())
                for (int j = i; j < Math.Min(i + columns, items.Length); j++)
                {
                    ItemData item = items[j];
                    Rect cell = GUILayoutUtility.GetRect(104, 108, GUILayout.Width(104), GUILayout.Height(108));
                    bool selected = GrantItem == item;
                    GUI.Box(cell, GUIContent.none, selected ? "SelectionRect" : EditorStyles.helpBox);
                    Sprite icon = Icon(item);
                    if (icon != null) GUI.DrawTexture(new Rect(cell.x + 20, cell.y + 4, 64, 64), icon.texture, ScaleMode.ScaleToFit);
                    GUI.Label(new Rect(cell.x + 4, cell.y + (icon == null ? 15 : 69), cell.width - 8, icon == null ? 65 : 25), item.Name, title);
                    GUI.Label(new Rect(cell.x + 4, cell.y + 94, cell.width - 8, 13), item.ID.ToString(), EditorStyles.centeredGreyMiniLabel);
                    if (GUI.Button(cell, GUIContent.none, GUIStyle.none))
                        Navigate(() => { m_grantSelectedType = item.GetType().Name; m_grantSelectedId = item.ID; m_grantEquipmentJson = null; m_grantError = null; });
                }
            EditorGUILayout.EndScrollView();
        }

        private void DrawGrantInstance()
        {
            ItemData item = GrantItem;
            if (item == null) { GUILayout.Label("지급할 아이템을 선택하세요.", EditorStyles.centeredGreyMiniLabel); return; }
            m_grantDetailScroll = EditorGUILayout.BeginScrollView(m_grantDetailScroll);
            GUILayout.Label(item.Name, EditorStyles.largeLabel);
            GUILayout.Label($"ID {item.ID}", EditorStyles.miniLabel);
            m_grantQuantity = Mathf.Clamp(EditorGUILayout.IntField("지급 수량", m_grantQuantity), 1, 100);
            EquipmentStateSave equipment = null;
            if (item is ItemData_Fish)
            {
                m_grantFishSize = EditorGUILayout.FloatField("개체 크기", m_grantFishSize);
                m_grantFishQuality = (ItemQuality)EditorGUILayout.EnumPopup("개체 성급", m_grantFishQuality);
            }
            else if (item is ItemData_Equipment_New definition) equipment = DrawGrantEquipment(definition);
            GUILayout.Space(12);
            bool approved = !GrantUsesSheet || m_approvedGrantItems.Contains((item.GetType().Name, item.ID))
                && (equipment == null || equipment.Options.All(x => m_approvedGrantItems.Contains(("EquipmentOptionPool", x.OptionId ?? 0))));
            if (!approved) EditorGUILayout.HelpBox("선택한 아이템 또는 보조옵션에 미승인 편집이 있습니다. 변경 승인 후 시트를 다시 읽으세요. 팀 시트에서 읽은 원본은 바로 예약할 수 있습니다.", MessageType.Info);
            using (new EditorGUI.DisabledScope(!approved || EditorApplication.isCompiling || EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isPlaying))
                if (GUILayout.Button("지급 목록에 추가", GUILayout.Height(32)))
                {
                    try { GameDataEditorInventory.Queue(item, m_grantQuantity, m_grantFishSize, m_grantFishQuality, equipment, m_session); m_grantError = null; }
                    catch (Exception e) { m_grantError = e.Message; }
                }
            EditorGUILayout.EndScrollView();
        }

        private EquipmentStateSave DrawGrantEquipment(ItemData_Equipment_New definition)
        {
            EquipmentStateSave state = string.IsNullOrEmpty(m_grantEquipmentJson) ? null : JsonConvert.DeserializeObject<EquipmentStateSave>(m_grantEquipmentJson);
            if (state == null || state.DataId != definition.ID)
                state = new EquipmentStateSave { Version = EquipmentState.CurrentVersion, DataId = definition.ID, Rarity = ItemRarity.Normal.ToString(), Options = new List<EquipmentOptionSave>() };
            if (!Enum.TryParse(state.Rarity, out ItemRarity rarity)) rarity = ItemRarity.Normal;
            int rarityIndex = Mathf.Max(0, Array.IndexOf(GrantRarities, rarity));
            rarity = GrantRarities[EditorGUILayout.Popup("레어도", rarityIndex, GrantRarities.Select(x => x.ToString()).ToArray())];
            state.Rarity = rarity.ToString();
            if (definition.MainStat == MainStatKind.None) state.Main = null;
            else
            {
                state.Main ??= new MainStatValueSave { Value = definition.MainMin };
                state.Main.Kind = definition.MainStat.ToString();
                EditorGUILayout.LabelField("주스탯 종류", state.Main.Kind);
                state.Main.Value = EditorGUILayout.FloatField("주스탯 값", state.Main.Value ?? definition.MainMin);
                GUILayout.Label($"정의의 생성 범위 {definition.MainMin} ~ {definition.MainMax}", EditorStyles.miniLabel);
            }
            var candidates = m_grantData.Values.OfType<EquipmentOptionPool>().Where(x => x.MountingAreas.Contains(definition.MountingArea)).OrderBy(x => x.ID).ToArray();
            int count = EquipmentRule.OptionCount(rarity);
            while (state.Options.Count > count) state.Options.RemoveAt(state.Options.Count - 1);
            while (state.Options.Count < count) state.Options.Add(new EquipmentOptionSave());
            GUILayout.Space(8); GUILayout.Label($"보조옵션 {count}개", EditorStyles.boldLabel);
            for (int i = 0; i < state.Options.Count; i++)
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    if (candidates.Length == 0) { EditorGUILayout.HelpBox("이 부위에 붙일 보조옵션이 없습니다.", MessageType.Warning); continue; }
                    var option = state.Options[i];
                    int old = Array.FindIndex(candidates, x => x.ID == option.OptionId);
                    int next = EditorGUILayout.Popup($"옵션 {i + 1}", Mathf.Max(0, old), candidates.Select(x => $"{x.Name} · {x.Stat} · {x.Operation}").ToArray());
                    var row = candidates[next];
                    if (old != next) option.Value = row.Min;
                    option.OptionId = row.ID; option.Stat = row.Stat.ToString(); option.Operation = row.Operation.ToString();
                    option.Value = EditorGUILayout.FloatField(row.Operation == ModifierOperation_New.Multiply ? "증가율 (%)" : "증가량", option.Value ?? row.Min);
                    GUILayout.Label($"정의의 생성 범위 {row.Min} ~ {row.Max}", EditorStyles.miniLabel);
                }
            m_grantEquipmentJson = JsonConvert.SerializeObject(state);
            return state;
        }

        private void DrawReservations()
        {
            var requests = GameDataEditorInventory.Reservations;
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label($"지급 목록 · {GameDataEditorInventory.PendingCount}개", EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(requests.Count == 0))
                    if (GUILayout.Button("전체 예약 취소", GUILayout.Width(115))) GameDataEditorInventory.Clear();
            }
            if (requests.Count > 0)
            {
                m_reservationScroll = EditorGUILayout.BeginScrollView(m_reservationScroll, GUILayout.Height(95));
                foreach (JObject request in requests)
                    using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox))
                    {
                        JToken slot = request["slots"][0];
                        string spec = slot["equipmentState"] is JObject gear ? $"{gear["Rarity"]} · {gear["Main"]?["Kind"]} {gear["Main"]?["Value"]} · 보조 {gear["Options"]?.Count()}개"
                            : request.Value<string>("type") == "ItemData_Fish" ? $"크기 {slot["size"]} · {slot["quality"]}" : "";
                        GUILayout.Label($"{request["name"]} × {request["quantity"]}   {spec}", EditorStyles.miniLabel);
                        if (GUILayout.Button("취소", GUILayout.Width(45))) GameDataEditorInventory.Cancel(request.Value<string>("id"));
                    }
                EditorGUILayout.EndScrollView();
            }
        }
    }
}
