using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DesktopCompanion.Core;
using DesktopCompanion.Data;
using DesktopCompanion.Views;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace DesktopCompanion.EditorTools
{
    /// <summary>런타임 객체와 분리된 편집 창. 저장 데이터는 다음 Play부터 로드된다.</summary>
    public sealed partial class GameDataEditorWindow : EditorWindow
    {
        private const string PathPref = "DesktopCompanion.GameDataAuthoring.XlsxPath";
        private static readonly string[] TypeLabels = { "물고기 아이템", "낚시 물고기", "기존 장비", "재료", "상점목록", "장비", "보조옵션" };
        private static readonly int[] BrowserTypes = { 0, 1, 5, 3, 4, 6 };
        private static readonly string[] BrowserLabels = { "물고기 아이템", "낚시 물고기", "장비", "재료", "상점목록", "보조옵션" };
        [SerializeField] private string m_workbookPath;
        [SerializeField] private string m_draft;
        [SerializeField] private int m_typeIndex;
        [SerializeField] private int m_selectedId;
        [SerializeField] private string m_selectedType;
        [SerializeField] private string m_search = "";
        private GameDataAuthoringSession m_session;
        private readonly Dictionary<(string type, int id), GameData> m_instances = new();
        private SerializedObject m_selected;
        private Vector2 m_listScroll, m_detailScroll;
        private bool m_revealSelection;
        private Action m_pendingNavigation;
        private bool m_navigationScheduled;
        private string m_message;
        private MessageType m_messageType;
        private Sprite m_icon;
        private GameObject m_model;
        private static string RecoveryPath => Path.GetFullPath(Path.Combine(Application.dataPath, "../Library/GameDataEditorDraft.json"));

        [MenuItem("Tools/DesktopCompanion/GameData 편집기")]
        public static void Open() => GetWindow<GameDataEditorWindow>("GameData 편집기");

        private void OnEnable()
        {
            minSize = new Vector2(980, 680);
            if (m_typeIndex == 2) m_typeIndex = 5;
            if (!InSelectedCategory(m_selectedType)) m_selectedType = null;
            saveChangesMessage = "GameData 편집 내용이 저장되지 않았습니다. xlsx와 JSON에 저장할까요?";
            m_workbookPath ??= EditorPrefs.GetString(PathPref, Path.GetFullPath(Path.Combine(Application.dataPath, "../Docs/GameData.xlsx")));
            if (string.IsNullOrEmpty(m_draft) && File.Exists(RecoveryPath)) m_draft = File.ReadAllText(RecoveryPath);
            if (!string.IsNullOrEmpty(m_draft)) Run(() => { m_session = GameDataAuthoringSession.RestoreDraft(m_draft); RebuildInstances(); SyncDraft(); });
        }

        private void OnDisable()
        {
            EditorApplication.delayCall -= FinishNavigation;
            m_pendingNavigation = null; m_navigationScheduled = false;
            DestroyInstances(); ClearPreview(); ClearGrantData();
        }

        private static void ReleaseTextInput()
        {
            if (Event.current == null) return;
            GUI.FocusControl(null); GUIUtility.keyboardControl = 0; EditorGUIUtility.editingTextField = false;
        }

        private void Navigate(Action action)
        {
            // 이전 상세 화면이 포커스 해제를 한 번 처리한 후 대상을 바꾼다.
            ReleaseTextInput(); m_pendingNavigation = action; Repaint();
        }

        private void FinishNavigation()
        {
            m_navigationScheduled = false;
            if (this == null) return;
            Action action = m_pendingNavigation; m_pendingNavigation = null;
            Run(() =>
            {
                if (m_selected?.targetObject is GameData previous && m_selected.ApplyModifiedPropertiesWithoutUndo()) Capture(previous);
                action?.Invoke();
            });
            Repaint();
        }

        private void DestroyInstances()
        {
            m_selected?.Dispose(); m_selected = null;
            foreach (GameData data in m_instances.Values) if (data != null) DestroyImmediate(data);
            m_instances.Clear();
        }

        private string CategoryType => GameDataAuthoringSession.EditableTypes[Mathf.Clamp(m_typeIndex, 0, TypeLabels.Length - 1)];
        private string SelectedType => m_selectedType ?? CategoryType;
        private bool InSelectedCategory(string type) => type == CategoryType || (CategoryType == "ItemData_Equipment_New" && type == "ItemData_Equipment");
        private GameData SelectedData => m_instances.GetValueOrDefault((SelectedType, m_selectedId));

        private void OnGUI()
        {
            try { DrawContents(); }
            finally
            {
                if (m_pendingNavigation != null && !m_navigationScheduled && Event.current.type == EventType.Repaint)
                { m_navigationScheduled = true; EditorApplication.delayCall += FinishNavigation; }
            }
        }

        private void DrawContents()
        {
            if (!DrawNavigation()) return;
            using (new EditorGUI.DisabledScope(m_busy))
            {
                if (m_session?.RemoteSnapshot != null) DrawRemoteToolbar();
                else using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
                {
                    GUILayout.Label(new GUIContent(m_session == null ? "로컬 xlsx" : Path.GetFileName(m_workbookPath), m_workbookPath), EditorStyles.miniLabel);
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("파일 선택", EditorStyles.toolbarButton)) ChooseWorkbook();
                    if (GUILayout.Button("다시 불러오기", EditorStyles.toolbarButton)) Reload();
                }
                DrawMessagePanel(m_message, m_messageType, ref m_messageScroll);
                if (m_session == null)
                {
                    GUILayout.Space(32);
                    GUILayout.Label("게임 데이터 편집", EditorStyles.largeLabel);
                    GUILayout.Label("Google 시트를 열거나 로컬 xlsx 파일을 선택하세요.", EditorStyles.wordWrappedLabel);
                    return;
                }
                int browserIndex = Mathf.Max(0, Array.IndexOf(BrowserTypes, m_typeIndex));
                int type = BrowserTypes[GUILayout.Toolbar(browserIndex, BrowserLabels, GUILayout.Height(30))];
                if (type != m_typeIndex) Navigate(() => { m_typeIndex = type; m_selectedType = null; m_listScroll = Vector2.zero; m_detailTab = 0; Select(0); });
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUILayout.VerticalScope(GUILayout.Width(BrowserWidth))) DrawList();
                    using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                    using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode)) DrawDetail();
                }
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
                    {
                    DrawActions();
                    if (m_session.RemoteSnapshot != null) DrawSubmit();
                    else using (new EditorGUILayout.HorizontalScope())
                    {
                        GUILayout.Label($"변경 {m_session.Changes().Count}건", EditorStyles.miniLabel);
                        GUILayout.FlexibleSpace();
                        if (GUILayout.Button("장비 시트 가져오기", GUILayout.Width(140))) Run(() => { m_session.ImportEquipmentSheets(); RebuildInstances(); SyncDraft(); });
                        if (GUILayout.Button("검증", GUILayout.Width(70))) ValidateData();
                        using (new EditorGUI.DisabledScope(!hasUnsavedChanges))
                            if (GUILayout.Button("xlsx + JSON 저장", GUILayout.Width(140))) SaveChanges();
                    }
                    }
                }
                if (EditorApplication.isPlayingOrWillChangePlaymode) GUILayout.Label("Play 중에는 편집을 잠급니다.", EditorStyles.miniLabel);
            }
        }

        private void DrawActions()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("신규 생성", GUILayout.Height(28))) Navigate(() => SelectCreated(m_session.Add(CategoryType)));
                using (new EditorGUI.DisabledScope(SelectedData == null))
                {
                    if (GUILayout.Button("복제", GUILayout.Height(28))) Navigate(() => SelectCreated(m_session.Add(SelectedType, m_session.Find(SelectedType, m_selectedId))));
                    if (GUILayout.Button("삭제", GUILayout.Height(28))) Navigate(DeleteSelected);
                    if (GUILayout.Button("시트 행 복사", GUILayout.Height(28))) Navigate(CopySelectedRow);
                }
                if (SelectedData is ItemData_Fish fish && GUILayout.Button("낚시 데이터 생성", GUILayout.Height(28))) Navigate(() =>
                {
                    var battle = m_session.Add("BattleFishData"); battle["m_name"] = fish.Name;
                    battle["m_itemFish"] = new JObject { ["type"] = "ItemData_Fish", ["id"] = fish.ID };
                    m_typeIndex = 1; m_detailTab = 0; SelectCreated(battle);
                });
                if (CategoryType.Contains("Equipment") && GUILayout.Button("장비 공통 규칙", GUILayout.Height(28))) EquipmentCommonSettingsEditor.Open();
            }
        }

        private void SelectCreated(JObject item)
        {
            m_search = ""; m_selectedType = item.Value<string>("type");
            m_selectedId = item.Value<int>("m_id"); m_detailTab = 0;
            RebuildInstances(); m_revealSelection = true; SyncDraft();
        }

        private void CopySelectedRow()
        {
            string sheet = GameDataSheetRows.SheetName(SelectedType);
            string[] headers;
            if (m_session.RemoteSnapshot != null) headers = m_session.RemoteSnapshot["tabs"][sheet][0].Values<string>().ToArray();
            else
            {
                var rows = XlsxSheetReader.Read(m_session.WorkbookPath);
                if (!rows.TryGetValue(sheet, out var table) || !table.TryGetValue(1, out var columns)) throw new InvalidOperationException("복사 대상 시트의 헤더가 없습니다.");
                headers = Enumerable.Range(1, columns.Keys.Max()).Select(c => columns.GetValueOrDefault(c)?.ToString() ?? "").ToArray();
            }
            EditorGUIUtility.systemCopyBuffer = GameDataSheetRows.ClipboardRow(m_session.Find(SelectedType, m_selectedId), headers);
            Show($"{sheet}의 빈 행 첫 셀(A열)에 붙여넣으세요. 강화 비용은 별도 탭 데이터입니다.", MessageType.Info);
        }

        private void ChooseWorkbook()
        {
            string path = EditorUtility.OpenFilePanel("원본 GameData xlsx", Path.GetDirectoryName(m_workbookPath), "xlsx");
            if (string.IsNullOrEmpty(path)) return;
            if (!CanDiscard()) return;
            m_workbookPath = path; LoadSession();
        }

        private bool CanDiscard() => !hasUnsavedChanges || EditorUtility.DisplayDialog("초안 버리기", "저장하지 않은 변경 내용을 버리고 다시 불러올까요?", "버리고 불러오기", "취소");
        private void Reload() { if (CanDiscard()) LoadSession(); }

        private void LoadSession() => Run(() =>
        {
            GameDataAuthoringSession loaded = GameDataAuthoringSession.Open(m_workbookPath, Path.Combine(Application.streamingAssetsPath, "Data/GameData.json"));
            m_session = loaded; m_workbookPath = loaded.WorkbookPath;
            EditorPrefs.SetString(PathPref, m_workbookPath);
            RebuildInstances(); SyncDraft();
            Show("불러왔습니다. JSON과 시트가 다르면 JSON 값을 표시합니다. 지역/출현 풀은 기존 도구에서 설정하세요.", MessageType.Info);
        });

        private void DrawList()
        {
            m_search = EditorGUILayout.TextField(m_search, EditorStyles.toolbarSearchField);
            var items = m_instances.Where(x => InSelectedCategory(x.Key.type)).Select(x => x.Value)
                .Where(x => string.IsNullOrEmpty(m_search) || ($"{x.ID} {x.Name}").IndexOf(m_search, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.ID).ToArray();
            GUILayout.Label($"{items.Length}개", EditorStyles.miniLabel);
            int columns = Mathf.Max(1, Mathf.FloorToInt((BrowserWidth - 22) / 112));
            if (m_revealSelection && Event.current.type == EventType.Layout)
            {
                int index = Array.FindIndex(items, x => x.ID == m_selectedId && x.GetType().Name == SelectedType);
                if (index >= 0) m_listScroll.y = (index / columns) * (112 + EditorGUIUtility.standardVerticalSpacing);
                m_revealSelection = false;
            }
            m_listScroll = EditorGUILayout.BeginScrollView(m_listScroll);
            var title = new GUIStyle(EditorStyles.wordWrappedMiniLabel) { alignment = TextAnchor.MiddleCenter };
            for (int i = 0; i < items.Length; i += columns)
                using (new EditorGUILayout.HorizontalScope())
                    for (int j = i; j < Math.Min(items.Length, i + columns); j++)
                    {
                        GameData item = items[j];
                        Rect cell = GUILayoutUtility.GetRect(108, 112, GUILayout.Width(108), GUILayout.Height(112));
                        Color previous = GUI.backgroundColor;
                        bool selected = m_selectedId == item.ID && SelectedType == item.GetType().Name;
                        if (selected) GUI.backgroundColor = new Color(.35f, .65f, .95f);
                        GUI.Box(cell, GUIContent.none, EditorStyles.helpBox); GUI.backgroundColor = previous;
                        if (selected)
                        {
                            Color border = new Color(.3f, .65f, .95f);
                            EditorGUI.DrawRect(new Rect(cell.x, cell.y, cell.width, 2), border);
                            EditorGUI.DrawRect(new Rect(cell.x, cell.yMax - 2, cell.width, 2), border);
                            EditorGUI.DrawRect(new Rect(cell.x, cell.y, 2, cell.height), border);
                            EditorGUI.DrawRect(new Rect(cell.xMax - 2, cell.y, 2, cell.height), border);
                        }
                        if (GUI.Button(cell, new GUIContent("", $"{item.ID}  {item.Name}"), GUIStyle.none))
                            Navigate(() => { m_selectedType = item.GetType().Name; m_detailTab = 0; Select(item.ID); });
                        Sprite icon = Icon(item);
                        if (icon != null)
                        {
                            GUI.DrawTexture(new Rect(cell.x + 22, cell.y + 5, 64, 64), icon.texture, ScaleMode.ScaleToFit);
                            GUI.Label(new Rect(cell.x + 4, cell.y + 71, cell.width - 8, 25), item.Name, title);
                        }
                        else GUI.Label(new Rect(cell.x + 6, cell.y + 10, cell.width - 12, 78), item.Name, title);
                        GUI.Label(new Rect(cell.x + 4, cell.y + 96, cell.width - 8, 13), item.ID.ToString(), EditorStyles.centeredGreyMiniLabel);
                    }
            if (items.Length == 0) GUILayout.Label("검색 결과가 없습니다.", EditorStyles.centeredGreyMiniLabel);
            EditorGUILayout.EndScrollView();
        }

        private void Select(int id)
        {
            ReleaseTextInput();
            m_selectedId = id;
            m_selected?.Dispose();
            m_selected = SelectedData == null ? null : new SerializedObject(SelectedData);
            m_icon = null; m_model = null; ClearPreview();
        }

        private void RebuildInstances()
        {
            ReleaseTextInput();
            DestroyInstances();
            var types = GameDataTypes.BuildTypeMap();
            foreach (JObject item in m_session.Items.OfType<JObject>())
            {
                if (!types.TryGetValue(item.Value<string>("type"), out Type type)) continue;
                var data = (GameData)CreateInstance(type);
                data.hideFlags = HideFlags.HideInHierarchy | HideFlags.DontSave;
                m_instances.Add(GameDataAuthoringSession.Key(item), data);
            }
            var settings = GameDataAuthoringSession.Settings((type, id) => m_instances.GetValueOrDefault((type, id)));
            foreach (JObject item in m_session.Items.OfType<JObject>())
            {
                if (!m_instances.TryGetValue(GameDataAuthoringSession.Key(item), out GameData data)) continue;
                JsonConvert.PopulateObject(item.ToString(Formatting.None), data, settings);
                data.name = $"{data.ID} {data.Name}";
            }
            if (!m_instances.ContainsKey((SelectedType, m_selectedId)))
                m_selectedType = m_instances.Keys.FirstOrDefault(k => k.id == m_selectedId && InSelectedCategory(k.type)).type;
            Select(m_selectedId);
        }

        private void DrawDetail()
        {
            GameData data = SelectedData;
            if (data == null) { GUILayout.Label("격자에서 데이터를 선택하세요.", EditorStyles.centeredGreyMiniLabel); return; }
            m_detailScroll.x = 0;
            m_detailScroll = GUILayout.BeginScrollView(m_detailScroll, false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            using (new EditorGUILayout.VerticalScope(GUILayout.Width(DetailContentWidth)))
            {
                GUILayout.Label(data.Name, new GUIStyle(EditorStyles.largeLabel) { wordWrap = true }, GUILayout.MinWidth(0), GUILayout.MaxWidth(DetailContentWidth));
                GUILayout.Label($"ID {data.ID}", EditorStyles.miniLabel);
                DrawResourcePreview(data);
                string[] tabs = data switch
                {
                    ItemData_Fish => new[] { "기본 정보", "수족관 생산", "리소스" },
                    BattleFishData => new[] { "기본 정보", "낚시 · 드롭", "리소스" },
                    ItemData_Equipment_New => new[] { "기본 정보", "주스탯", "강화 비용", "리소스" },
                    ItemData_Equipment => new[] { "기본 정보", "강화 비용", "리소스" },
                    ShopProducts => new[] { "기본 정보", "판매 대상" },
                    _ when SelectedType == "EquipmentOptionPool" => new[] { "기본 정보", "효과 · 확률" },
                    _ => new[] { "기본 정보", "리소스" }
                };
                int detail = GUILayout.Toolbar(Mathf.Clamp(m_detailTab, 0, tabs.Length - 1), tabs, GUILayout.Height(27));
                if (detail != m_detailTab) Navigate(() => m_detailTab = detail);
                m_detailTab = Mathf.Clamp(m_detailTab, 0, tabs.Length - 1);
                string tab = tabs[m_detailTab];
                m_selected.Update();
                if (tab == "리소스") DrawAssets(data);
                else if (tab == "판매 대상") DrawShopTarget();
                else
                {
                    string[] fields = tab switch
                    {
                        "수족관 생산" => new[] { "m_aquariumMaterial", "m_aquariumProduceTime", "m_aquariumDecreaseCount", "m_aquariumCapacity", "m_aquariumProduceAmount" },
                        "낚시 · 드롭" => new[] { "m_maxHp", "m_battleTimeVariable", "m_minSize", "m_maxSize", "m_qualityThresholds", "m_isBoss", "m_drops" },
                        "주스탯" => new[] { "m_mainStat", "m_mainMin", "m_mainMax" },
                        "강화 비용" => new[] { "m_upgradeSteps" },
                        "효과 · 확률" => new[] { "m_stat", "m_operation", "m_min", "m_max", "m_mountingAreas", "m_weight" },
                        _ => new[] { "m_name", "m_tier", "m_rarity", "m_basePrice", "m_description", "m_mountingArea", "m_itemFish", "m_price", "m_isSummon", "m_aquariumRequiredPoints" }
                    };
                    foreach (string name in fields)
                    {
                        var field = GameDataAuthoringSession.Fields(data.GetType()).FirstOrDefault(f => f.Name == name);
                        SerializedProperty property = m_selected.FindProperty(name);
                        if (field != null && property != null)
                        {
                            string label = Label(name);
                            if (SelectedType == "EquipmentOptionPool" && name is "m_min" or "m_max")
                            {
                                var operation = m_selected.FindProperty("m_operation");
                                bool percent = operation.enumNames[operation.enumValueIndex] == "Multiply";
                                label = name == "m_min" ? "최소 증가량" : "최대 증가량";
                                if (percent) label = name == "m_min" ? "최소 증가율 (%)" : "최대 증가율 (%)";
                            }
                            DrawProperty(property, field.FieldType, new GUIContent(label,
                                name == "m_operation" ? "Add: 고정 증가. Multiply: 퍼센트 증가(5 = 5%). 같은 효과의 퍼센트는 합산합니다." : ""));
                        }
                    }
                }
                if (m_selected.ApplyModifiedPropertiesWithoutUndo()) Capture(data);
            }
            GUILayout.EndScrollView();
        }

        private void DrawProperty(SerializedProperty property, Type type, GUIContent label)
        {
            if (typeof(GameData).IsAssignableFrom(type))
            {
                DrawReference(property, type, label);
                return;
            }
            if (property.isArray && property.propertyType != SerializedPropertyType.String)
            {
                property.isExpanded = EditorGUILayout.Foldout(property.isExpanded, $"{label.text} ({property.arraySize})", true);
                if (!property.isExpanded) return;
                EditorGUI.indentLevel++;
                int count = Mathf.Clamp(EditorGUILayout.DelayedIntField("개수", property.arraySize), 0, 1000);
                if (count != property.arraySize) property.arraySize = count;
                for (int i = 0; i < property.arraySize; i++)
                    DrawProperty(property.GetArrayElementAtIndex(i), type.GetElementType(), new GUIContent($"{i + 1}"));
                EditorGUI.indentLevel--; return;
            }
            if (property.propertyType == SerializedPropertyType.Generic)
            {
                property.isExpanded = EditorGUILayout.Foldout(property.isExpanded, label, true);
                if (!property.isExpanded) return;
                EditorGUI.indentLevel++;
                foreach (var field in GameDataAuthoringSession.Fields(type))
                {
                    SerializedProperty child = property.FindPropertyRelative(field.Name);
                    if (child != null) DrawProperty(child, field.FieldType, new GUIContent(Label(field.Name)));
                }
                EditorGUI.indentLevel--; return;
            }
            if (property.name == "m_aquariumRequiredPoints")
                property.intValue = EditorGUILayout.IntField(label, property.intValue);
            else EditorGUILayout.PropertyField(property, label, true);
        }

        private void DrawShopTarget()
        {
            var itemType = m_selected.FindProperty("m_itemType");
            var baseId = m_selected.FindProperty("m_baseId");
            int oldType = itemType.intValue;
            int nextType = EditorGUILayout.IntPopup("판매 아이템 종류", itemType.intValue,
                new[] { "장비", "재료", "소모품" }, new[] { (int)ItemType.Equipment, (int)ItemType.Materials, (int)ItemType.Consumables });
            if (oldType != nextType) { itemType.intValue = nextType; baseId.intValue = 0; }
            string type = "ItemData_" + itemType.enumNames[itemType.enumValueIndex];
            GameData[] options = m_instances.Where(x => x.Key.type == type || (type == "ItemData_Equipment" && x.Key.type == "ItemData_Equipment_New"))
                .GroupBy(x => x.Key.id).Select(g => g.OrderByDescending(x => x.Key.type == "ItemData_Equipment_New").First().Value).OrderBy(x => x.ID).ToArray();
            GameData selected = options.FirstOrDefault(x => x.ID == baseId.intValue);
            Sprite icon = Icon(selected);
            if (GUILayout.Button(new GUIContent(selected == null ? "판매 아이템 선택" : selected.Name, icon == null ? null : icon.texture), GUILayout.Height(40)))
            {
                GameData owner = SelectedData;
                PopupWindow.Show(GUILayoutUtility.GetLastRect(), new GameDataIconPicker(options, Icon, picked =>
                {
                    if (owner == null || EditorApplication.isPlayingOrWillChangePlaymode) return;
                    using var serialized = new SerializedObject(owner);
                    serialized.FindProperty("m_baseId").intValue = picked == null ? 0 : picked.ID;
                    serialized.ApplyModifiedPropertiesWithoutUndo(); Capture(owner); Repaint();
                }));
            }
        }

        private void DrawAssets(GameData data)
        {
            if (data is not ItemData && data is not BattleFishData) return;
            if (data is ItemData) DrawIconDrop(data);
            DrawAsset(data, AssetUsage.Icon, data is ItemData);
            DrawAsset(data, AssetUsage.Model, data is BattleFishData);
            var keyProperty = m_selected.FindProperty("m_assetKey");
            if (keyProperty != null) EditorGUILayout.PropertyField(keyProperty, new GUIContent("로컬 리소스 키", "프로젝트와 JSON에서만 사용하며 시트에는 기록하지 않습니다."));
            foreach (string warning in GameDataEditorAssets.Validate(data)) EditorGUILayout.HelpBox(warning, MessageType.Warning);
        }

        private void DrawAsset(GameData data, string usage, bool visible)
        {
            if (!visible) return;
            string key = AssetKeys.Of(data, usage);
            EditorGUILayout.SelectableLabel(key, EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
            var registered = GameDataEditorAssets.Find(key);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (usage == AssetUsage.Icon)
                {
                    if (m_icon == null && registered != null) m_icon = AssetDatabase.LoadAssetAtPath<Sprite>(registered.AssetPath);
                    m_icon = (Sprite)EditorGUILayout.ObjectField("아이콘", m_icon, typeof(Sprite), false);
                }
                else
                {
                    if (m_model == null && registered != null) m_model = AssetDatabase.LoadAssetAtPath<GameObject>(registered.AssetPath);
                    m_model = (GameObject)EditorGUILayout.ObjectField("모델 prefab", m_model, typeof(GameObject), false);
                }
                if (GUILayout.Button("연결 / 등록", GUILayout.Width(95))) Run(() =>
                {
                    GameDataEditorAssets.Connect(data, usage == AssetUsage.Icon ? m_icon : m_model, usage);
                    Capture(data); m_selected.Update();
                    m_icon = null; m_model = null;
                    Show("에셋을 연결했습니다. 다른 용도의 키도 확인한 뒤 데이터 저장을 누르세요.", MessageType.Info);
                });
            }
        }

        private void Capture(GameData data)
        {
            JObject item = m_session.Find(data.GetType().Name, data.ID);
            item.Merge(GameDataAuthoringSession.Serialize(data), new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace, MergeNullValueHandling = MergeNullValueHandling.Merge });
            GameDataAuthoringSession.RemoveRetiredEquipmentFields(item);
            data.name = $"{data.ID} {data.Name}"; SyncDraft();
        }

        private void DeleteSelected() => Run(() =>
        {
            GameData data = SelectedData;
            List<string> references = m_session.Referrers(SelectedType, m_selectedId);
            if (references.Count > 0) throw new InvalidOperationException("참조 중인 데이터를 먼저 수정/삭제하세요.\n" + string.Join("\n", references.Take(15)));
            if (!EditorUtility.DisplayDialog("데이터 삭제", $"{data.ID} {data.Name}\n저장 시 시트와 JSON에서 삭제됩니다. 계속할까요?", "삭제", "취소")) return;
            m_session.Delete(SelectedType, m_selectedId); RebuildInstances(); Select(0); SyncDraft();
        });

        private void ValidateData() => Run(() =>
        {
            List<string> errors = m_session.RemoteSnapshot == null ? m_session.Validate() : m_session.ValidateAll();
            var warnings = m_session.Changes().Where(c => c.After != null).SelectMany(c =>
                m_instances.TryGetValue((c.Type, c.Id), out GameData data) ? GameDataEditorAssets.Validate(data) : new List<string>()).ToList();
            warnings.AddRange(m_session.MigrationWarnings());
            Show(errors.Count == 0 && warnings.Count == 0 ? "변경 데이터 검증을 통과했습니다." : string.Join("\n", errors.Concat(warnings)),
                errors.Count > 0 ? MessageType.Error : warnings.Count > 0 ? MessageType.Warning : MessageType.Info);
        });

        public override void SaveChanges()
        {
            if (m_session == null || EditorApplication.isPlayingOrWillChangePlaymode) return;
            if (m_session.RemoteSnapshot != null) { Show("Google 시트 변경은 검증 후 변경 요청으로 제출하세요.", MessageType.Info); return; }
            Run(() =>
            {
                int count = m_session.Changes().Count;
                string backup = m_session.Save();
                SyncDraft(); AssetDatabase.Refresh();
                Show($"{count}건을 xlsx와 JSON에 저장했습니다. 다음 Play부터 적용됩니다.\n백업: {backup}", MessageType.Info);
                base.SaveChanges();
            });
        }

        public override void DiscardChanges()
        {
            m_session = null; m_draft = null; DestroyInstances();
            if (File.Exists(RecoveryPath)) File.Delete(RecoveryPath);
            base.DiscardChanges();
        }
        private void SyncDraft()
        {
            m_draft = m_session.SaveDraft(); hasUnsavedChanges = m_session.Changes().Count > 0;
            if (hasUnsavedChanges) File.WriteAllText(RecoveryPath, m_draft);
            else if (File.Exists(RecoveryPath)) File.Delete(RecoveryPath);
            Repaint();
        }
        private void Run(Action action) { try { action(); } catch (Exception e) { Show(e.Message, MessageType.Error); Debug.LogException(e); } }
        private void Show(string text, MessageType type) { m_message = text; m_messageType = type; m_messageScroll = Vector2.zero; Repaint(); }

        internal static string Label(string field) => field switch
        {
            "m_id" => "ID (자동 배정)", "m_name" => "이름", "m_assetKey" => "에셋 키 베이스 (빈칸 = 기본 규약)",
            "m_type" => "아이템 종류", "m_tier" => "티어", "m_basePrice" => "판매 기준가", "m_description" => "설명",
            "m_rarity" => "등급", "m_mountingArea" => "장비 부위",
            "m_upgradeSteps" => "강화 비용 단계", "m_goldCost" => "골드 비용",
            "m_materialCosts" => "재료 비용", "m_material" => "재료", "m_count" => "수량",
            "m_mainStat" => "주스탯 종류", "m_mainMin" => "주스탯 최솟값", "m_mainMax" => "주스탯 최댓값",
            "m_stat" => "효과 대상", "m_operation" => "연산 방식",
            "m_min" => "최소 수치", "m_max" => "최대 수치",
            "m_mountingAreas" => "허용 부위", "m_weight" => "추첨 가중치",
            "m_aquariumMaterial" => "수족관 생산 재료",
            "m_aquariumProduceTime" => "생산 주기 (초)", "m_aquariumDecreaseCount" => "성급당 주기 감소량",
            "m_aquariumCapacity" => "수족관 수용량 비용", "m_aquariumProduceAmount" => "생산 포인트",
            "m_aquariumRequiredPoints" => "재료 1개 생산 필요 포인트", "m_star" => "성급", "m_size" => "크기",
            "m_itemFish" => "포획 아이템 물고기", "m_maxHp" => "체력", "m_battleTimeVariable" => "전투 시간 변수",
            "m_minSize" => "최소 크기", "m_maxSize" => "최대 크기", "m_qualityThresholds" => "성급 경계값",
            "m_isBoss" => "보스", "m_drops" => "드롭 목록", "m_item" => "아이템", "m_probability" => "확률 (0~1)",
            "m_baseId" => "판매 아이템 ID", "m_itemType" => "판매 아이템 종류", "m_isSummon" => "소환 상품",
            "m_price" => "구매 가격", _ => ObjectNames.NicifyVariableName(field)
        };
    }
}
