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
    public sealed class GameDataEditorWindow : EditorWindow
    {
        private const string PathPref = "DesktopCompanion.GameDataAuthoring.XlsxPath";
        private static readonly string[] TypeLabels = { "물고기 아이템", "낚시 물고기", "기존 장비", "재료", "상점목록", "장비", "보조옵션" };
        [SerializeField] private string m_workbookPath;
        [SerializeField] private string m_draft;
        [SerializeField] private int m_typeIndex;
        [SerializeField] private int m_selectedId;
        [SerializeField] private string m_search = "";
        private GameDataAuthoringSession m_session;
        private readonly Dictionary<(string type, int id), GameData> m_instances = new();
        private SerializedObject m_selected;
        private Vector2 m_listScroll, m_detailScroll;
        private string m_message;
        private MessageType m_messageType;
        private Sprite m_icon;
        private GameObject m_model;
        private static string RecoveryPath => Path.GetFullPath(Path.Combine(Application.dataPath, "../Library/GameDataEditorDraft.json"));

        [MenuItem("Tools/DesktopCompanion/GameData 편집기")]
        public static void Open() => GetWindow<GameDataEditorWindow>("GameData 편집기");

        private void OnEnable()
        {
            minSize = new Vector2(850, 600);
            saveChangesMessage = "GameData 편집 내용이 저장되지 않았습니다. xlsx와 JSON에 저장할까요?";
            m_workbookPath ??= EditorPrefs.GetString(PathPref, Path.GetFullPath(Path.Combine(Application.dataPath, "../Docs/GameData.xlsx")));
            if (string.IsNullOrEmpty(m_draft) && File.Exists(RecoveryPath)) m_draft = File.ReadAllText(RecoveryPath);
            if (!string.IsNullOrEmpty(m_draft)) Run(() => { m_session = GameDataAuthoringSession.RestoreDraft(m_draft); RebuildInstances(); SyncDraft(); });
        }

        private void OnDisable() => DestroyInstances();

        private void DestroyInstances()
        {
            m_selected?.Dispose(); m_selected = null;
            foreach (GameData data in m_instances.Values) if (data != null) DestroyImmediate(data);
            m_instances.Clear();
        }

        private string SelectedType => GameDataAuthoringSession.EditableTypes[Mathf.Clamp(m_typeIndex, 0, TypeLabels.Length - 1)];
        private GameData SelectedData => m_instances.GetValueOrDefault((SelectedType, m_selectedId));

        private void OnGUI()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                GUILayout.Label("시트", GUILayout.Width(28));
                using (new EditorGUI.DisabledScope(m_session != null))
                    m_workbookPath = GUILayout.TextField(m_workbookPath ?? "", EditorStyles.toolbarTextField, GUILayout.MinWidth(80), GUILayout.ExpandWidth(true));
                if (GUILayout.Button("파일 선택", EditorStyles.toolbarButton, GUILayout.Width(70))) ChooseWorkbook();
                if (GUILayout.Button(m_session == null ? "불러오기" : "다시 불러오기", EditorStyles.toolbarButton, GUILayout.Width(95))) Reload();
                using (new EditorGUI.DisabledScope(m_session == null || EditorApplication.isPlayingOrWillChangePlaymode))
                    if (GUILayout.Button("장비 시트 가져오기",EditorStyles.toolbarButton,GUILayout.Width(125)))
                        Run(() => { m_session.ImportEquipmentSheets(); RebuildInstances(); SyncDraft(); });
                using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
                    if (GUILayout.Button("장비 공통 규칙",EditorStyles.toolbarButton,GUILayout.Width(100))) EquipmentCommonSettingsEditor.Open();
            }
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(m_session == null || EditorApplication.isPlayingOrWillChangePlaymode))
                    if (GUILayout.Button("검증", EditorStyles.toolbarButton, GUILayout.Width(50))) ValidateData();
                using (new EditorGUI.DisabledScope(!hasUnsavedChanges || EditorApplication.isPlayingOrWillChangePlaymode))
                    if (GUILayout.Button("xlsx + JSON 저장", EditorStyles.toolbarButton, GUILayout.Width(125))) SaveChanges();
            }
            if (!string.IsNullOrEmpty(m_message)) EditorGUILayout.HelpBox(m_message, m_messageType);
            if (m_session == null)
            {
                EditorGUILayout.HelpBox("원본 xlsx를 선택하고 불러오세요. 현재 게임 JSON을 우선 표시하며 변경한 항목만 시트와 JSON에 저장합니다.", MessageType.Info);
                return;
            }
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                EditorGUILayout.HelpBox("Play 중에는 편집/저장을 잠급니다. 종료 후 저장하면 다음 Play에 적용됩니다.", MessageType.Info);
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUILayout.VerticalScope(GUILayout.Width(255))) DrawList();
                using (new EditorGUILayout.VerticalScope())
                using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
                {
                    float labelWidth = EditorGUIUtility.labelWidth;
                    EditorGUIUtility.labelWidth = Mathf.Min(240, (position.width - 280) * 0.45f);
                    try { DrawDetail(); } finally { EditorGUIUtility.labelWidth = labelWidth; }
                }
            }
            GUILayout.Label($"변경 {m_session.Changes().Count}건 · JSON의 최신 값 우선 · 저장 후 다음 Play 적용", EditorStyles.miniLabel);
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
            EditorGUI.BeginChangeCheck();
            m_typeIndex = EditorGUILayout.Popup(m_typeIndex, TypeLabels);
            if (EditorGUI.EndChangeCheck()) Select(0);
            m_search = EditorGUILayout.TextField(m_search, EditorStyles.toolbarSearchField);
            using (new EditorGUILayout.HorizontalScope())
            using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
            {
                if (GUILayout.Button("신규")) Run(() => { JObject item = m_session.Add(SelectedType); RebuildInstances(); Select(item.Value<int>("m_id")); SyncDraft(); });
                using (new EditorGUI.DisabledScope(SelectedData == null))
                {
                    if (GUILayout.Button("복제")) Run(() =>
                    {
                        JObject item = m_session.Add(SelectedType, m_session.Find(SelectedType, m_selectedId));
                        RebuildInstances(); Select(item.Value<int>("m_id")); SyncDraft();
                    });
                    if (GUILayout.Button("삭제")) DeleteSelected();
                }
            }
            m_listScroll = EditorGUILayout.BeginScrollView(m_listScroll, GUI.skin.box);
            foreach (JObject item in m_session.Items.OfType<JObject>().Where(x => x.Value<string>("type") == SelectedType).OrderBy(x => x.Value<int>("m_id")))
            {
                int id = item.Value<int>("m_id");
                string label = $"{id}  {item.Value<string>("m_name")}";
                if (!string.IsNullOrEmpty(m_search) && label.IndexOf(m_search, StringComparison.OrdinalIgnoreCase) < 0) continue;
                bool chosen = GUILayout.Toggle(id == m_selectedId, label, "Button", GUILayout.MinHeight(25));
                if (chosen && id != m_selectedId) Select(id);
            }
            EditorGUILayout.EndScrollView();
        }

        private void Select(int id)
        {
            m_selectedId = id;
            m_selected?.Dispose();
            m_selected = SelectedData == null ? null : new SerializedObject(SelectedData);
            m_icon = null; m_model = null;
        }

        private void RebuildInstances()
        {
            DestroyInstances();
            var types = GameDataTypes.BuildTypeMap();
            foreach (JObject item in m_session.Items.OfType<JObject>())
            {
                if (!types.TryGetValue(item.Value<string>("type"), out Type type)) continue;
                var data = (GameData)CreateInstance(type);
                data.hideFlags = HideFlags.HideAndDontSave;
                m_instances.Add(GameDataAuthoringSession.Key(item), data);
            }
            var settings = GameDataAuthoringSession.Settings((type, id) => m_instances.GetValueOrDefault((type, id)));
            foreach (JObject item in m_session.Items.OfType<JObject>())
            {
                if (!m_instances.TryGetValue(GameDataAuthoringSession.Key(item), out GameData data)) continue;
                JsonConvert.PopulateObject(item.ToString(Formatting.None), data, settings);
                data.name = $"{data.ID} {data.Name}";
            }
            Select(m_selectedId);
        }

        private void DrawDetail()
        {
            GameData data = SelectedData;
            if (data == null) { EditorGUILayout.HelpBox("목록에서 항목을 선택하거나 신규 데이터를 만드세요.", MessageType.Info); return; }
            m_detailScroll = EditorGUILayout.BeginScrollView(m_detailScroll);
            GUILayout.Label($"{data.ID}  {data.Name}", EditorStyles.boldLabel);
            m_selected.Update();
            foreach (var field in GameDataAuthoringSession.Fields(data.GetType()))
            {
                SerializedProperty property = m_selected.FindProperty(field.Name);
                if (property == null) continue;
                // ID는 참조 안정성을 위해 생성 시 자동 배정하고 고정한다.
                using (new EditorGUI.DisabledScope(field.Name is "m_id" or "m_type"))
                {
                    if (data is ShopProducts && field.Name == "m_itemType") continue;
                    if (data is ShopProducts && field.Name == "m_baseId") DrawShopTarget();
                    else DrawProperty(property, field.FieldType, new GUIContent(Label(field.Name), field.GetCustomAttributes(typeof(TooltipAttribute), true).OfType<TooltipAttribute>().FirstOrDefault()?.tooltip));
                }
            }
            // Foldout의 펼침 상태는 데이터 수정이 아니다. 실제 직렬화 값이 바뀐 경우만 초안에 반영한다.
            if (m_selected.ApplyModifiedPropertiesWithoutUndo()) Capture(data);

            if (data is ItemData_Fish fish)
            {
                EditorGUILayout.Space();
                if (GUILayout.Button("이 물고기의 낚시 데이터 생성")) Run(() =>
                {
                    JObject battle = m_session.Add("BattleFishData");
                    battle["m_name"] = fish.Name;
                    battle["m_itemFish"] = new JObject { ["type"] = "ItemData_Fish", ["id"] = fish.ID };
                    m_typeIndex = 1; RebuildInstances(); Select(battle.Value<int>("m_id")); SyncDraft();
                });
                EditorGUILayout.HelpBox("물고기 아이템과 낚시 데이터는 별개입니다. 낚시 데이터를 만든 뒤 지역 출현 풀은 따로 연결하세요.", MessageType.None);
            }
            DrawAssets(data);
            EditorGUILayout.EndScrollView();
        }

        private void DrawProperty(SerializedProperty property, Type type, GUIContent label)
        {
            if (typeof(GameData).IsAssignableFrom(type))
            {
                GameData[] options = m_instances.Values.Where(type.IsInstanceOfType).OrderBy(x => x.ID).ToArray();
                string[] names = new[] { "없음" }.Concat(options.Select(x => $"{x.ID}  {x.Name}")).ToArray();
                int current = Array.IndexOf(options, property.objectReferenceValue as GameData) + 1;
                int next = EditorGUILayout.Popup(label, current, names);
                if (next != current) property.objectReferenceValue = next == 0 ? null : options[next - 1];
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
            EditorGUILayout.PropertyField(property, label, true);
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
            string[] labels = new[] { "선택 안 됨" }.Concat(options.Select(x => $"{x.ID}  {x.Name}")).ToArray();
            int current = Array.FindIndex(options, x => x.ID == baseId.intValue) + 1;
            int next = EditorGUILayout.Popup("판매 아이템", current, labels);
            if (next != current) baseId.intValue = next == 0 ? 0 : options[next - 1].ID;
        }

        private void DrawAssets(GameData data)
        {
            if (data is not ItemData && data is not BattleFishData) return;
            EditorGUILayout.Space(); GUILayout.Label("Addressables", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("연결 버튼은 Addressables 설정과 preload 라벨을 즉시 저장합니다. 기존 주소는 유지하며, 아이콘과 모델은 같은 키 베이스를 사용합니다.", MessageType.None);
            DrawAsset(data, AssetUsage.Icon, data is ItemData);
            DrawAsset(data, AssetUsage.Model, data is ItemData_Fish || data is BattleFishData);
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
            List<string> errors = m_session.Validate();
            var warnings = m_session.Changes().Where(c => c.After != null).SelectMany(c =>
                m_instances.TryGetValue((c.Type, c.Id), out GameData data) ? GameDataEditorAssets.Validate(data) : new List<string>()).ToList();
            Show(errors.Count == 0 && warnings.Count == 0 ? "변경 데이터 검증을 통과했습니다." : string.Join("\n", errors.Concat(warnings).Take(20)),
                errors.Count > 0 ? MessageType.Error : warnings.Count > 0 ? MessageType.Warning : MessageType.Info);
        });

        public override void SaveChanges()
        {
            if (m_session == null || EditorApplication.isPlayingOrWillChangePlaymode) return;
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
        private void Show(string text, MessageType type) { m_message = text; m_messageType = type; Repaint(); }

        internal static string Label(string field) => field switch
        {
            "m_id" => "ID (자동 배정)", "m_name" => "이름", "m_assetKey" => "에셋 키 베이스 (빈칸 = 기본 규약)",
            "m_type" => "아이템 종류", "m_tier" => "티어", "m_basePrice" => "판매 기준가", "m_description" => "설명",
            "m_rarity" => "등급", "m_mountingArea" => "장비 부위",
            "m_upgradeSteps" => "강화 비용 단계", "m_goldCost" => "골드 비용",
            "m_materialCosts" => "재료 비용", "m_material" => "재료", "m_count" => "수량",
            "m_mainStat" => "주스탯 종류", "m_mainMin" => "주스탯 최솟값", "m_mainMax" => "주스탯 최댓값",
            "m_stat" => "효과 대상", "m_operation" => "연산 (Multiply는 퍼센트 증가)",
            "m_min" => "최소 수치 (Multiply: 5 = 5%)", "m_max" => "최대 수치",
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
