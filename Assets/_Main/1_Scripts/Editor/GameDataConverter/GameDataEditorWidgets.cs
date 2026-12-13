using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DesktopCompanion.Data;
using DesktopCompanion.Views;
using UnityEditor;
using UnityEngine;

namespace DesktopCompanion.EditorTools
{
    internal sealed class GameDataIconPicker : PopupWindowContent
    {
        private readonly GameData[] m_items;
        private readonly Action<GameData> m_pick;
        private readonly Func<GameData, Sprite> m_icon;
        private string m_search = "";
        private Vector2 m_scroll;
        internal GameDataIconPicker(IEnumerable<GameData> items, Func<GameData, Sprite> icon, Action<GameData> pick)
        { m_items = items.OrderBy(x => x.ID).ToArray(); m_icon = icon; m_pick = pick; }
        public override Vector2 GetWindowSize() => new(440, 360);
        public override void OnGUI(Rect rect)
        {
            m_search = EditorGUILayout.TextField(m_search, EditorStyles.toolbarSearchField);
            if (GUILayout.Button("선택 해제")) { m_pick(null); editorWindow.Close(); return; }
            m_scroll = EditorGUILayout.BeginScrollView(m_scroll);
            var items = m_items.Where(x => string.IsNullOrEmpty(m_search) || ($"{x.ID} {x.Name}").IndexOf(m_search, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
            for (int i = 0; i < items.Length; i += 4)
            {
                using (new EditorGUILayout.HorizontalScope())
                    for (int j = i; j < Math.Min(i + 4, items.Length); j++)
                    {
                        GameData item = items[j];
                        using (new EditorGUILayout.VerticalScope(GUILayout.Width(97)))
                        {
                            Sprite sprite = m_icon(item);
                            if (GUILayout.Button(new GUIContent(sprite == null ? item.Name : "", sprite == null ? null : sprite.texture, $"{item.ID} {item.Name}"), GUILayout.Width(92), GUILayout.Height(68)))
                            { m_pick(item); editorWindow.Close(); return; }
                            GUILayout.Label(item.Name, EditorStyles.centeredGreyMiniLabel, GUILayout.Width(92));
                        }
                    }
            }
            EditorGUILayout.EndScrollView();
        }
    }

    public sealed partial class GameDataEditorWindow
    {
        private const float MessageScrollHeight = 128f;
        private Vector2 m_messageScroll, m_grantMessageScroll;

        private void DrawMessagePanel(string text, MessageType type, ref Vector2 scroll)
        {
            if (string.IsNullOrEmpty(text)) return;
            var style = new GUIStyle(EditorStyles.wordWrappedLabel);
            float width = Mathf.Max(160, position.width - 56);
            float height = Mathf.Max(EditorGUIUtility.singleLineHeight, style.CalcHeight(new GUIContent(text), width));
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                GUILayout.Label(type == MessageType.Error ? "오류" : type == MessageType.Warning ? "확인 사항" : "안내", EditorStyles.miniBoldLabel);
                scroll.x = 0;
                scroll = GUILayout.BeginScrollView(scroll, false, false, GUIStyle.none, GUI.skin.verticalScrollbar, GUILayout.Height(Mathf.Min(height + 4, MessageScrollHeight)));
                EditorGUILayout.SelectableLabel(text, style, GUILayout.Height(height), GUILayout.MinWidth(0), GUILayout.MaxWidth(width));
                GUILayout.EndScrollView();
            }
        }

        private readonly Dictionary<string, Sprite> m_icons = new();
        private PreviewRenderUtility m_previewRenderer;
        private readonly List<Material> m_previewMaterials = new();
        private GameObject m_previewInstance;
        private Bounds m_previewBounds;
        private Vector2 m_previewAngles = new(145, 15);
        private float m_previewZoom = 1f;
        private GameObject m_previewTarget;
        [SerializeField] private int m_detailTab;
        private float BrowserWidth => Mathf.Clamp(position.width * .53f, 360, position.width - 360);
        private float DetailContentWidth => Mathf.Max(260, position.width - BrowserWidth - 48);

        private Sprite Icon(GameData data)
        {
            if (data == null) return null;
            string key = AssetKeys.Of(data, AssetUsage.Icon);
            if (!m_icons.TryGetValue(key, out Sprite icon))
            {
                var entry = GameDataEditorAssets.Find(key);
                icon = entry == null ? null : AssetDatabase.LoadAssetAtPath<Sprite>(entry.AssetPath);
                m_icons[key] = icon;
            }
            return icon;
        }
        private void ClearPreview()
        {
            ClearModelPreview(); m_icons.Clear();
        }
        private void ClearModelPreview()
        {
            m_previewRenderer?.Cleanup();
            foreach (Material material in m_previewMaterials) if (material != null) DestroyImmediate(material);
            m_previewMaterials.Clear();
            m_previewRenderer = null; m_previewInstance = null; m_previewTarget = null;
        }
        private void DrawReference(SerializedProperty property, Type type, GUIContent label)
        {
            GameData target = property.objectReferenceValue as GameData;
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.PrefixLabel(label);
                Sprite icon = Icon(target);
                if (GUILayout.Button(new GUIContent(target == null ? "선택" : target.Name, icon == null ? null : icon.texture), GUILayout.MinWidth(0), GUILayout.Height(36)))
                {
                    GameData owner = SelectedData; string path = property.propertyPath;
                    PopupWindow.Show(GUILayoutUtility.GetLastRect(), new GameDataIconPicker(m_instances.Values.Where(type.IsInstanceOfType), Icon, picked =>
                    {
                        if (owner == null || EditorApplication.isPlayingOrWillChangePlaymode) return;
                        using var serialized = new SerializedObject(owner);
                        serialized.FindProperty(path).objectReferenceValue = picked;
                        serialized.ApplyModifiedPropertiesWithoutUndo(); Capture(owner); Repaint();
                    }));
                }
            }
        }
        private void DrawResourcePreview(GameData data)
        {
            if (data is not BattleFishData) { ClearModelPreview(); return; }
            var entry = GameDataEditorAssets.Find(AssetKeys.Of(data, AssetUsage.Model));
            GameObject model = entry == null ? null : AssetDatabase.LoadAssetAtPath<GameObject>(entry.AssetPath);
            if (model == null) return;
            if (m_previewTarget != model)
            {
                ClearModelPreview();
                m_previewRenderer = new PreviewRenderUtility();
                m_previewTarget = model;
                m_previewInstance = m_previewRenderer.InstantiatePrefabInScene(model);
                m_previewInstance.SetActive(true);
                foreach (Animator animator in m_previewInstance.GetComponentsInChildren<Animator>(true)) animator.enabled = false;
                foreach (SkinnedMeshRenderer skin in m_previewInstance.GetComponentsInChildren<SkinnedMeshRenderer>(true)) skin.updateWhenOffscreen = true;
                Renderer[] renderers = m_previewInstance.GetComponentsInChildren<Renderer>();
                m_previewBounds = renderers.Length > 0 ? renderers[0].bounds : new Bounds(Vector3.zero, Vector3.one);
                foreach (Renderer renderer in renderers)
                {
                    m_previewBounds.Encapsulate(renderer.bounds);
                    Material[] materials = renderer.sharedMaterials;
                    for (int i = 0; i < materials.Length; i++)
                    {
                        Material original = materials[i];
                        Material previewMaterial = CreatePreviewMaterial(original);
                        if (previewMaterial == null) continue;
                        m_previewMaterials.Add(previewMaterial); materials[i] = previewMaterial;
                    }
                    renderer.sharedMaterials = materials;
                }
                m_previewZoom = 1f;
                m_previewRenderer.camera.fieldOfView = 30f;
                m_previewRenderer.camera.clearFlags = CameraClearFlags.SolidColor;
                m_previewRenderer.camera.backgroundColor = new Color(.12f, .13f, .15f);
                m_previewRenderer.ambientColor = new Color(.55f, .55f, .55f);
                m_previewRenderer.lights[0].intensity = 1.2f;
                m_previewRenderer.lights[0].transform.rotation = Quaternion.Euler(40, 40, 0);
                m_previewRenderer.lights[1].intensity = .8f;
                m_previewRenderer.lights[1].transform.rotation = Quaternion.Euler(320, 210, 0);
            }
            Rect area = GUILayoutUtility.GetRect(160, 170, GUILayout.ExpandWidth(true));
            int control = GUIUtility.GetControlID("GameDataModelPreview".GetHashCode(), FocusType.Passive, area);
            Event e = Event.current;
            if (e.type == EventType.MouseDown && area.Contains(e.mousePosition) && e.button == 0)
            { GUIUtility.hotControl = control; e.Use(); }
            else if (e.type == EventType.MouseDrag && GUIUtility.hotControl == control)
            { m_previewAngles += e.delta * .6f; e.Use(); Repaint(); }
            else if (e.type == EventType.MouseUp && GUIUtility.hotControl == control)
            { GUIUtility.hotControl = 0; e.Use(); }
            else if (e.type == EventType.ScrollWheel && area.Contains(e.mousePosition))
            { m_previewZoom = Mathf.Clamp(m_previewZoom * (1 + e.delta.y * .06f), .35f, 3f); e.Use(); Repaint(); }
            if (e.type != EventType.Repaint) return;
            float radius = Mathf.Max(.05f, m_previewBounds.extents.magnitude);
            float distance = radius / Mathf.Sin(15f * Mathf.Deg2Rad) * 1.1f * m_previewZoom;
            Quaternion rotation = Quaternion.Euler(m_previewAngles.y, m_previewAngles.x, 0);
            Camera camera = m_previewRenderer.camera;
            camera.transform.SetPositionAndRotation(m_previewBounds.center - rotation * Vector3.forward * distance, rotation);
            camera.nearClipPlane = Mathf.Max(.001f, distance - radius * 2f);
            camera.farClipPlane = distance + radius * 3f + 10f;
            m_previewRenderer.BeginPreview(area, GUIStyle.none);
            // URP로 렌더링한다. 기본 Inspector 미리보기의 빈 프레임에 의존하지 않는다.
            m_previewRenderer.Render(true, false);
            Texture texture = m_previewRenderer.EndPreview();
            GUI.DrawTexture(area, texture, ScaleMode.StretchToFill, false);
        }

        internal static Material CreatePreviewMaterial(Material original)
        {
            if (original == null) return null;
            string name = original.shader.name;
            // 픽셀 전용 패스와 런타임 페이드는 정적 미리보기에서 사용하지 않는다.
            if (name != "BFPixelizer/PixelizedLit" && !name.StartsWith("DesktopCompanion/DitherFade", StringComparison.Ordinal)) return null;
            Shader shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) return null;
            var material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            string textureProperty = original.HasProperty("_BaseMap") && original.GetTexture("_BaseMap") != null ? "_BaseMap" : "_MainTex";
            if (original.HasProperty(textureProperty))
            {
                material.SetTexture("_BaseMap", original.GetTexture(textureProperty));
                material.SetTextureScale("_BaseMap", original.GetTextureScale(textureProperty));
                material.SetTextureOffset("_BaseMap", original.GetTextureOffset(textureProperty));
            }
            material.SetColor("_BaseColor", original.HasProperty("_BaseColor") ? original.GetColor("_BaseColor") : Color.white);
            material.SetFloat("_Smoothness", .15f);
            return material;
        }
        private void DrawIconDrop(GameData data)
        {
            Rect area = GUILayoutUtility.GetRect(80, 80, GUILayout.ExpandWidth(true));
            GUI.Box(area, "");
            Sprite icon = Icon(data);
            if (icon != null) GUI.DrawTexture(new Rect(area.x + 8, area.y + 8, 64, 64), icon.texture, ScaleMode.ScaleToFit);
            GUI.Label(new Rect(area.x + 84, area.y + 12, area.width - 92, 58), "아이콘 PNG / Sprite 끌어놓기", EditorStyles.wordWrappedMiniLabel);
            Event e = Event.current;
            if (!GUI.enabled || EditorApplication.isPlayingOrWillChangePlaymode || !area.Contains(e.mousePosition) || e.type is not (EventType.DragUpdated or EventType.DragPerform)) return;
            bool valid = DragAndDrop.objectReferences.Length == 1 && DragAndDrop.objectReferences[0] is Sprite or Texture2D ||
                DragAndDrop.paths.Length == 1 && DragAndDrop.paths[0].EndsWith(".png", StringComparison.OrdinalIgnoreCase);
            DragAndDrop.visualMode = valid ? DragAndDropVisualMode.Copy : DragAndDropVisualMode.Rejected;
            if (e.type == EventType.DragPerform && valid)
            {
                DragAndDrop.AcceptDrag();
                string path = DragAndDrop.objectReferences.Length == 1 ? AssetDatabase.GetAssetPath(DragAndDrop.objectReferences[0]) : DragAndDrop.paths[0];
                Run(() =>
                {
                    if (!path.StartsWith("Assets/", StringComparison.Ordinal))
                    {
                        string folder = "Assets/_Main/7_Imported/GameDataIcons";
                        Directory.CreateDirectory(folder);
                        string destination = AssetDatabase.GenerateUniqueAssetPath(folder + "/" + Path.GetFileName(path));
                        File.Copy(path, destination); path = destination; AssetDatabase.ImportAsset(path);
                    }
                    var importer = AssetImporter.GetAtPath(path) as TextureImporter;
                    if (importer == null) throw new InvalidOperationException("PNG 텍스처를 선택하세요.");
                    if (importer.spriteImportMode == SpriteImportMode.Multiple) throw new InvalidOperationException("여러 Sprite가 있는 이미지는 Single 아이콘으로 분리하세요.");
                    if (importer.textureType != TextureImporterType.Sprite || importer.spriteImportMode != SpriteImportMode.Single)
                    { importer.textureType = TextureImporterType.Sprite; importer.spriteImportMode = SpriteImportMode.Single; importer.SaveAndReimport(); }
                    GameDataEditorAssets.Connect(data, AssetDatabase.LoadAssetAtPath<Sprite>(path), AssetUsage.Icon);
                    m_icons.Clear(); Capture(data); m_selected.Update();
                    Show("아이콘을 프로젝트에 등록하고 연결했습니다.", MessageType.Info);
                });
            }
            e.Use();
        }
    }
}
