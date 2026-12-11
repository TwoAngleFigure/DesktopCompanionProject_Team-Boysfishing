using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using DesktopCompanion.Domain.World;
using DesktopCompanion.Systems;
using DesktopCompanion.Views;

namespace DesktopCompanion.EditorTools
{
    /// <summary>
    /// 월드맵 2픽셀 육각형 그리드의 물/육지(항해 가능 여부)를
    /// 마우스 브러시로 직접 편집하고 WorldGridMaskAsset(.asset)으로 저장하는 독립형 유니티 에디터 툴입니다.
    /// 메뉴 위치: Tools -> DesktopCompanion -> World Grid Painter
    /// </summary>
    public class WorldGridPainterWindow : EditorWindow
    {
        private enum BrushMode
        {
            Water = 0, // 💧 물 뚫기 (항해 가능 = true)
            Land = 1   // ⛰️ 육지 막기 (항해 불가 = false)
        }

        private const string DEFAULT_MAP_PATH = "Assets/Resource/UI_Sprite/Map/Map_01.png";
        private const string DEFAULT_RESOURCES_DIR = "Assets/_Member/0_KDH/Resources";
        private const string DEFAULT_ASSET_PATH = StageSystem.DEFAULT_GRID_MASK_ASSET_PATH;
        private const int MAX_UNDO_STEPS = 30;
        private const float LEFT_PANEL_WIDTH = 250f;
        private const float TOOLBAR_HEIGHT = 28f;
        private const float STATUSBAR_HEIGHT = 24f;

        // 편집 대상 데이터 및 참조 맵
        private WorldGridMaskAsset m_maskAsset;
        private Texture2D m_mapTexture;
        private Texture2D m_overlayTexture;
        private Color32[] m_overlayPixels;
        private int m_overlayTexWidth = 0;
        private int m_overlayTexHeight = 0;

        // 부분 텍스처 갱신용 Dirty Rect (2048x1024 오버레이에서 60fps 초고속 페인팅 보장)
        private bool m_hasDirtyRect = false;
        private int m_dirtyMinX, m_dirtyMinY, m_dirtyMaxX, m_dirtyMaxY;

        // 브러시 및 표시 옵션
        private BrushMode m_brushMode = BrushMode.Water;
        private int m_brushSize = 2; // 1 = 1x1픽셀, 2 = 2x2픽셀(4픽셀), 3 이상 = 원형 브러시 (이동은 항상 1픽셀 단위!)
        private float m_overlayAlpha = 0.48f;
        private Color m_waterTint = new Color(0.15f, 0.72f, 1.0f, 1f);
        private Color m_landTint = new Color(0.95f, 0.25f, 0.22f, 1f);
        private bool m_showMaskOverlay = true;
        private bool m_showStageNodes = true;
        private bool m_showHexAreas = true;

        // 캔버스 줌/팬 상태
        private float m_zoom = 1.0f;
        private Vector2 m_panOffset = Vector2.zero;
        private bool m_isFittedOnce = false;

        // 페인팅 / 입력 상태
        private bool m_isPainting = false;
        private bool m_isPanning = false;
        private Vector2Int m_lastPaintedCell = new Vector2Int(-1, -1);
        private Vector2Int m_hoverCell = new Vector2Int(-1, -1);
        private bool m_isDirty = false;
        private bool m_strokeChangedAny = false;
        private byte[] m_strokePreSnapshot;

        // 초경량(64KB) 자체 Undo / Redo 스택
        private readonly List<byte[]> m_undoStack = new List<byte[]>();
        private readonly List<byte[]> m_redoStack = new List<byte[]>();

        // 통계 캐시
        private int m_cachedWaterCount = 0;

        // 스테이지 영역 가이드 캐시
        private List<StageAreaRectConfig> m_stageConfigs = new List<StageAreaRectConfig>();

        [MenuItem("Tools/DesktopCompanion/World Grid Painter")]
        public static void OpenWindow()
        {
            var window = GetWindow<WorldGridPainterWindow>("World Grid Painter");
            window.minSize = new Vector2(820f, 520f);
            window.Show();
        }

        private void OnEnable()
        {
            wantsMouseMove = true;
            AutoLoadReferences();
            RefreshStageConfigs();
            RebuildOverlayTexture();
        }

        private void OnDisable()
        {
            DestroyOverlayTexture();
        }

        private void AutoLoadReferences()
        {
            if (m_mapTexture == null)
            {
                m_mapTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(DEFAULT_MAP_PATH);
            }

            if (m_maskAsset == null)
            {
                m_maskAsset = AssetDatabase.LoadAssetAtPath<WorldGridMaskAsset>(DEFAULT_ASSET_PATH);
            }

            if (m_maskAsset != null && m_maskAsset.ReferenceMapTexture != null && m_mapTexture == null)
            {
                m_mapTexture = m_maskAsset.ReferenceMapTexture;
            }
        }

        private void RefreshStageConfigs()
        {
            m_stageConfigs.Clear();
            var views = UnityEngine.Object.FindObjectsByType<WorldMapUIView>(FindObjectsInactive.Include);
            for (int i = 0; i < views.Length; i++)
            {
                if (views[i] != null && views[i].StageAreaRects != null && views[i].StageAreaRects.Count > 0)
                {
                    m_stageConfigs.AddRange(views[i].StageAreaRects);
                    break;
                }
            }

            StageSystem.PopulateDefaultStageAreaRects(ref m_stageConfigs, null);
        }

        private void OnGUI()
        {
            HandleKeyboardShortcuts();
            DrawTopToolbar();

            Rect bodyRect = new Rect(0f, TOOLBAR_HEIGHT, position.width, position.height - TOOLBAR_HEIGHT - STATUSBAR_HEIGHT);
            Rect leftPanelRect = new Rect(bodyRect.x, bodyRect.y, LEFT_PANEL_WIDTH, bodyRect.height);
            Rect canvasRect = new Rect(bodyRect.x + LEFT_PANEL_WIDTH, bodyRect.y, Mathf.Max(100f, bodyRect.width - LEFT_PANEL_WIDTH), bodyRect.height);

            DrawLeftPanel(leftPanelRect);
            DrawCanvasArea(canvasRect);
            DrawStatusBar(new Rect(0f, position.height - STATUSBAR_HEIGHT, position.width, STATUSBAR_HEIGHT));
        }

        // =========================================================================
        // 상단 툴바
        // =========================================================================
        private void DrawTopToolbar()
        {
            GUILayout.BeginHorizontal(EditorStyles.toolbar, GUILayout.Height(TOOLBAR_HEIGHT));

            if (GUILayout.Button("⚡ RGB 자동 초안 생성", EditorStyles.toolbarButton, GUILayout.Width(145f)))
            {
                BakeFromMapTextureRGB();
            }

            GUI.enabled = m_maskAsset != null && m_maskAsset.IsValid;
            string saveLabel = m_isDirty ? "💾 에셋 저장 *" : "💾 에셋 저장";
            if (GUILayout.Button(saveLabel, EditorStyles.toolbarButton, GUILayout.Width(100f)))
            {
                SaveMaskAsset();
            }

            GUILayout.Space(8f);

            GUI.enabled = m_undoStack.Count > 0;
            if (GUILayout.Button($"↩ 실행취소 ({m_undoStack.Count})", EditorStyles.toolbarButton, GUILayout.Width(105f)))
            {
                PerformUndo();
            }

            GUI.enabled = m_redoStack.Count > 0;
            if (GUILayout.Button($"↪ 다시실행 ({m_redoStack.Count})", EditorStyles.toolbarButton, GUILayout.Width(105f)))
            {
                PerformRedo();
            }
            GUI.enabled = true;

            GUILayout.FlexibleSpace();

            if (GUILayout.Button("🔍 화면 맞춤", EditorStyles.toolbarButton, GUILayout.Width(82f)))
            {
                m_isFittedOnce = false;
                Repaint();
            }

            GUILayout.Label($"줌: {Mathf.RoundToInt(m_zoom * 100f)}%", EditorStyles.miniLabel, GUILayout.Width(65f));
            GUILayout.EndHorizontal();
        }

        // =========================================================================
        // 좌측 도구 패널
        // =========================================================================
        private void DrawLeftPanel(Rect panelRect)
        {
            EditorGUI.DrawRect(panelRect, new Color(0.18f, 0.18f, 0.18f, 1f));
            EditorGUI.DrawRect(new Rect(panelRect.xMax - 1f, panelRect.y, 1f, panelRect.height), new Color(0.1f, 0.1f, 0.1f, 1f));

            GUILayout.BeginArea(new Rect(panelRect.x + 8f, panelRect.y + 8f, panelRect.width - 16f, panelRect.height - 16f));

            EditorGUILayout.LabelField("📁 데이터 에셋 설정", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            m_maskAsset = (WorldGridMaskAsset)EditorGUILayout.ObjectField("마스크 에셋", m_maskAsset, typeof(WorldGridMaskAsset), false);
            if (EditorGUI.EndChangeCheck())
            {
                m_undoStack.Clear();
                m_redoStack.Clear();
                m_isDirty = false;
                if (m_maskAsset != null && m_maskAsset.ReferenceMapTexture != null)
                {
                    m_mapTexture = m_maskAsset.ReferenceMapTexture;
                }
                RebuildOverlayTexture();
            }

            m_mapTexture = (Texture2D)EditorGUILayout.ObjectField("참조 지도", m_mapTexture, typeof(Texture2D), false);

            if (m_maskAsset == null)
            {
                EditorGUILayout.HelpBox("아직 저장된 마스크 에셋이 없습니다.\n상단의 [⚡ RGB 자동 초안 생성] 버튼을 누르면 에셋이 자동으로 생성됩니다!", MessageType.Info);
            }

            GUILayout.Space(10f);
            EditorGUILayout.LabelField("🎨 브러시 도구 (단축키: 1 / 2)", EditorStyles.boldLabel);

            GUILayout.BeginHorizontal();
            Color prevBg = GUI.backgroundColor;

            GUI.backgroundColor = (m_brushMode == BrushMode.Water) ? new Color(0.3f, 0.8f, 1f) : Color.white;
            if (GUILayout.Button("💧 물 뚫기 (1)", GUILayout.Height(30f)))
            {
                m_brushMode = BrushMode.Water;
            }

            GUI.backgroundColor = (m_brushMode == BrushMode.Land) ? new Color(1f, 0.45f, 0.42f) : Color.white;
            if (GUILayout.Button("⛰️ 육지 막기 (2)", GUILayout.Height(30f)))
            {
                m_brushMode = BrushMode.Land;
            }

            GUI.backgroundColor = prevBg;
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);
            m_brushSize = EditorGUILayout.IntSlider("브러시 크기 ([ / ])", m_brushSize, 1, 40);
            EditorGUILayout.LabelField($"  └ 1픽셀 단위 이동 | 현재 도장: {m_brushSize}×{m_brushSize} px", EditorStyles.miniLabel);

            GUILayout.Space(10f);
            EditorGUILayout.LabelField("👁️ 오버레이 & 가이드 표시", EditorStyles.boldLabel);

            EditorGUI.BeginChangeCheck();
            m_showMaskOverlay = EditorGUILayout.Toggle("물/육지 마스크 표시", m_showMaskOverlay);
            m_overlayAlpha = EditorGUILayout.Slider("마스크 투명도", m_overlayAlpha, 0.05f, 0.9f);
            m_waterTint = EditorGUILayout.ColorField("물 표시 색상", m_waterTint);
            m_landTint = EditorGUILayout.ColorField("육지 표시 색상", m_landTint);
            if (EditorGUI.EndChangeCheck())
            {
                RebuildOverlayTexture();
            }

            m_showStageNodes = EditorGUILayout.Toggle("스테이지 항구 노드", m_showStageNodes);
            m_showHexAreas = EditorGUILayout.Toggle("육각 해역 테두리", m_showHexAreas);

            if (GUILayout.Button("씬에서 스테이지 해역 새로고침"))
            {
                RefreshStageConfigs();
                Repaint();
            }

            GUILayout.Space(12f);
            EditorGUILayout.LabelField("📊 그리드 현황", EditorStyles.boldLabel);
            if (m_maskAsset != null && m_maskAsset.IsValid)
            {
                int total = m_maskAsset.TotalCells;
                int land = total - m_cachedWaterCount;
                EditorGUILayout.LabelField($"해상도: {m_maskAsset.GridWidth} × {m_maskAsset.GridHeight} ({m_maskAsset.PixelsPerGrid}px)");
                EditorGUILayout.LabelField($"💧 물 타일: {m_cachedWaterCount:N0}칸");
                EditorGUILayout.LabelField($"⛰️ 육지 타일: {land:N0}칸");
                EditorGUILayout.LabelField($"저장 용량: {(m_maskAsset.TotalCells >> 3) / 1024f:F1} KB (초경량)");
            }
            else
            {
                EditorGUILayout.LabelField("로드된 데이터 없음");
            }

            GUILayout.FlexibleSpace();
            EditorGUILayout.HelpBox(
                "• 좌클릭 드래그: 물/육지 칠하기\n" +
                "• 우클릭/휠 드래그: 지도 이동\n" +
                "• 마우스 휠: 커서 기준 줌인/아웃\n" +
                "• 1, 2: 브러시 전환 | [, ]: 크기\n" +
                "• Ctrl+Z / Ctrl+Y: 실행취소/다시실행",
                MessageType.None);

            GUILayout.EndArea();
        }

        // =========================================================================
        // 우측 메인 캔버스 (지도 + 마스크 오버레이 + 줌/팬 + 브러시 페인팅)
        // =========================================================================
        private void DrawCanvasArea(Rect canvasRect)
        {
            EditorGUI.DrawRect(canvasRect, new Color(0.11f, 0.12f, 0.14f, 1f));

            float baseWidth = m_mapTexture != null ? m_mapTexture.width : 2048f;
            float baseHeight = m_mapTexture != null ? m_mapTexture.height : 1024f;

            if (!m_isFittedOnce && canvasRect.width > 10f && canvasRect.height > 10f)
            {
                FitCanvasToRect(canvasRect, baseWidth, baseHeight);
                m_isFittedOnce = true;
            }

            Rect mapDrawRect = new Rect(
                canvasRect.x + m_panOffset.x,
                canvasRect.y + m_panOffset.y,
                baseWidth * m_zoom,
                baseHeight * m_zoom
            );

            HandleCanvasInput(canvasRect, mapDrawRect);

            GUI.BeginClip(canvasRect);
            Rect localMapRect = new Rect(m_panOffset.x, m_panOffset.y, baseWidth * m_zoom, baseHeight * m_zoom);

            // 1) 원본 월드맵 텍스처 그리기
            if (m_mapTexture != null)
            {
                GUI.DrawTexture(localMapRect, m_mapTexture, ScaleMode.StretchToFill, true);
            }
            else
            {
                EditorGUI.DrawRect(localMapRect, new Color(0.2f, 0.35f, 0.45f, 1f));
            }

            // 2) 물/육지 비트마스크 오버레이 그리기
            if (m_showMaskOverlay && m_overlayTexture != null)
            {
                GUI.DrawTexture(localMapRect, m_overlayTexture, ScaleMode.StretchToFill, true);
            }

            // 3) 육각형 해역 테두리 & 스테이지 항구 마커 가이드 그리기
            if (m_showHexAreas || m_showStageNodes)
            {
                DrawStageGuidesInClip(localMapRect, baseWidth, baseHeight);
            }

            // 4) 커서 브러시 프리뷰 원 그리기
            if (m_maskAsset != null && m_maskAsset.IsValid && m_hoverCell.x >= 0)
            {
                DrawBrushCursorPreview(localMapRect);
            }

            GUI.EndClip();
        }

        private void DrawStageGuidesInClip(Rect localMapRect, float mapW, float mapH)
        {
            Color[] palette =
            {
                new Color(0.2f, 0.85f, 1.0f, 0.9f),
                new Color(0.3f, 0.95f, 0.5f, 0.9f),
                new Color(1.0f, 0.75f, 0.2f, 0.9f),
                new Color(0.95f, 0.45f, 0.85f, 0.9f),
                new Color(0.65f, 0.55f, 1.0f, 0.9f),
                new Color(1.0f, 0.45f, 0.45f, 0.9f)
            };

            Handles.BeginGUI();
            for (int i = 0; i < m_stageConfigs.Count; i++)
            {
                var cfg = m_stageConfigs[i];
                if (cfg == null) continue;

                Color c = palette[i % palette.Length];
                Vector2 basePos = StageSystem.GetDefaultStageMapPosition(cfg.m_stageId);

                if (m_showHexAreas)
                {
                    Vector2 mainCenter = basePos + cfg.m_centerOffset;
                    DrawHexOutlineGUI(localMapRect, mapW, mapH, mainCenter, cfg.m_hexRadius, cfg.m_scale, c);

                    if (cfg.m_additionalStamps != null)
                    {
                        for (int s = 0; s < cfg.m_additionalStamps.Count; s++)
                        {
                            var stamp = cfg.m_additionalStamps[s];
                            if (stamp == null || stamp.m_hexRadius <= 0f) continue;
                            DrawHexOutlineGUI(localMapRect, mapW, mapH, basePos + stamp.m_offset, stamp.m_hexRadius, stamp.m_scale, c);
                        }
                    }
                }

                if (m_showStageNodes)
                {
                    Vector2 guiPos = WorldToLocalGuiPos(basePos, localMapRect, mapW, mapH);
                    Handles.color = c;
                    Handles.DrawWireDisc(new Vector3(guiPos.x, guiPos.y, 0f), Vector3.forward, cfg.m_portRadius * m_zoom);
                    Handles.DrawSolidDisc(new Vector3(guiPos.x, guiPos.y, 0f), Vector3.forward, Mathf.Clamp(4f * m_zoom, 3f, 7f));

                    GUIStyle labelStyle = new GUIStyle(EditorStyles.miniBoldLabel)
                    {
                        alignment = TextAnchor.MiddleCenter,
                        normal = { textColor = Color.white }
                    };
                    Rect labelRect = new Rect(guiPos.x - 65f, guiPos.y - 22f, 130f, 16f);
                    EditorGUI.DrawRect(labelRect, new Color(0f, 0f, 0f, 0.55f));
                    GUI.Label(labelRect, cfg.m_stageName, labelStyle);
                }
            }
            Handles.EndGUI();
        }

        private void DrawHexOutlineGUI(Rect localMapRect, float mapW, float mapH, Vector2 worldCenter, float apothemRadius, Vector2 scale, Color color)
        {
            if (apothemRadius <= 0f) return;
            float sx = Mathf.Max(0.1f, Mathf.Abs(scale.x));
            float sy = Mathf.Max(0.1f, Mathf.Abs(scale.y));
            float circumRadius = apothemRadius / 0.8660254f;

            Vector3[] pts = new Vector3[7];
            for (int v = 0; v < 6; v++)
            {
                float rad = (30f + v * 60f) * Mathf.Deg2Rad;
                Vector2 worldVert = worldCenter + new Vector2(Mathf.Cos(rad) * circumRadius * sx, Mathf.Sin(rad) * circumRadius * sy);
                Vector2 guiVert = WorldToLocalGuiPos(worldVert, localMapRect, mapW, mapH);
                pts[v] = new Vector3(guiVert.x, guiVert.y, 0f);
            }
            pts[6] = pts[0];

            Handles.color = new Color(color.r, color.g, color.b, 0.85f);
            Handles.DrawAAPolyLine(2f, pts);
        }

        private void DrawBrushCursorPreview(Rect localMapRect)
        {
            float pxW = localMapRect.width / m_maskAsset.GridWidth;
            float pxH = localMapRect.height / m_maskAsset.GridHeight;

            // GUI Y축은 위→아래, 마스크 Y축은 아래→위 (1픽셀 단위 정확한 커서 표시)
            float guiYBottomUp = m_maskAsset.GridHeight - 1 - m_hoverCell.y;

            Handles.BeginGUI();
            Color cursorColor = (m_brushMode == BrushMode.Water) ? new Color(0.2f, 0.9f, 1f, 0.95f) : new Color(1f, 0.3f, 0.25f, 0.95f);
            Handles.color = cursorColor;

            if (m_brushSize <= 2)
            {
                // 크기 1(1x1px) 또는 2(2x2px)일 때 실제로 칠해질 정확한 사각 픽셀 테두리 표시
                float x0 = localMapRect.x + m_hoverCell.x * pxW;
                float y0 = localMapRect.y + (guiYBottomUp - (m_brushSize - 1)) * pxH;
                float w = m_brushSize * pxW;
                float h = m_brushSize * pxH;

                Vector3[] rectPts = new Vector3[5]
                {
                    new Vector3(x0, y0, 0f),
                    new Vector3(x0 + w, y0, 0f),
                    new Vector3(x0 + w, y0 + h, 0f),
                    new Vector3(x0, y0 + h, 0f),
                    new Vector3(x0, y0, 0f)
                };
                Handles.DrawAAPolyLine(2f, rectPts);
            }
            else
            {
                float cx = localMapRect.x + (m_hoverCell.x + 0.5f) * pxW;
                float cy = localMapRect.y + (guiYBottomUp + 0.5f) * pxH;
                float radiusPx = Mathf.Max(2f, (m_brushSize * 0.5f) * pxW);
                Handles.DrawWireDisc(new Vector3(cx, cy, 0f), Vector3.forward, radiusPx);
            }

            Handles.EndGUI();
        }

        // =========================================================================
        // 입력 처리 (줌, 팬, 브러시 페인팅, 단축키)
        // =========================================================================
        private void HandleCanvasInput(Rect canvasRect, Rect mapDrawRect)
        {
            Event e = Event.current;
            if (e == null) return;

            bool insideCanvas = canvasRect.Contains(e.mousePosition);

            // 현재 커서 셀 업데이트
            if (insideCanvas && m_maskAsset != null && m_maskAsset.IsValid)
            {
                m_hoverCell = ScreenToCell(e.mousePosition, mapDrawRect, m_maskAsset.GridWidth, m_maskAsset.GridHeight);
                if (e.type == EventType.MouseMove)
                {
                    Repaint();
                }
            }
            else if (!insideCanvas)
            {
                m_hoverCell = new Vector2Int(-1, -1);
            }

            // 1) 마우스 휠 줌인 / 줌아웃 (커서 기준)
            if (insideCanvas && e.type == EventType.ScrollWheel)
            {
                float oldZoom = m_zoom;
                float zoomFactor = e.delta.y > 0f ? 0.85f : 1.18f;
                m_zoom = Mathf.Clamp(m_zoom * zoomFactor, 0.35f, 16.0f);

                Vector2 mouseLocal = e.mousePosition - canvasRect.position;
                Vector2 mapRel = (mouseLocal - m_panOffset) / oldZoom;
                m_panOffset = mouseLocal - mapRel * m_zoom;

                e.Use();
                Repaint();
                return;
            }

            // 2) 우클릭 또는 휠 클릭 드래그: 캔버스 이동(Pan)
            if (insideCanvas && e.type == EventType.MouseDown && (e.button == 1 || e.button == 2))
            {
                m_isPanning = true;
                e.Use();
                return;
            }
            if (m_isPanning && e.type == EventType.MouseDrag)
            {
                m_panOffset += e.delta;
                e.Use();
                Repaint();
                return;
            }
            if (m_isPanning && (e.type == EventType.MouseUp || e.rawType == EventType.MouseUp))
            {
                m_isPanning = false;
                e.Use();
                return;
            }

            // 3) 좌클릭 드래그: 물/육지 브러시 페인팅
            if (insideCanvas && e.type == EventType.MouseDown && e.button == 0)
            {
                if (m_maskAsset != null && m_maskAsset.IsValid)
                {
                    m_isPainting = true;
                    m_strokeChangedAny = false;
                    m_strokePreSnapshot = m_maskAsset.CloneMaskBytes();

                    Vector2Int cell = ScreenToCell(e.mousePosition, mapDrawRect, m_maskAsset.GridWidth, m_maskAsset.GridHeight);
                    PaintBrushCircle(cell.x, cell.y, m_brushMode == BrushMode.Water);
                    m_lastPaintedCell = cell;

                    ApplyOverlayChanges();
                    e.Use();
                    Repaint();
                }
                return;
            }

            if (m_isPainting && e.type == EventType.MouseDrag)
            {
                if (m_maskAsset != null && m_maskAsset.IsValid)
                {
                    Vector2Int cell = ScreenToCell(e.mousePosition, mapDrawRect, m_maskAsset.GridWidth, m_maskAsset.GridHeight);
                    PaintBrushLine(m_lastPaintedCell, cell, m_brushMode == BrushMode.Water);
                    m_lastPaintedCell = cell;

                    ApplyOverlayChanges();
                    e.Use();
                    Repaint();
                }
                return;
            }

            if (m_isPainting && (e.type == EventType.MouseUp || e.rawType == EventType.MouseUp))
            {
                m_isPainting = false;
                if (m_strokeChangedAny && m_strokePreSnapshot != null)
                {
                    PushUndoSnapshot(m_strokePreSnapshot);
                    m_isDirty = true;
                    EditorUtility.SetDirty(m_maskAsset);
                }
                m_strokePreSnapshot = null;
                e.Use();
                Repaint();
            }
        }

        private void HandleKeyboardShortcuts()
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.KeyDown) return;

            if (e.control || e.command)
            {
                if (e.keyCode == KeyCode.Z)
                {
                    PerformUndo();
                    e.Use();
                    return;
                }
                if (e.keyCode == KeyCode.Y)
                {
                    PerformRedo();
                    e.Use();
                    return;
                }
                if (e.keyCode == KeyCode.S)
                {
                    SaveMaskAsset();
                    e.Use();
                    return;
                }
            }

            if (e.keyCode == KeyCode.Alpha1)
            {
                m_brushMode = BrushMode.Water;
                e.Use();
                Repaint();
            }
            else if (e.keyCode == KeyCode.Alpha2)
            {
                m_brushMode = BrushMode.Land;
                e.Use();
                Repaint();
            }
            else if (e.keyCode == KeyCode.LeftBracket)
            {
                m_brushSize = Mathf.Max(1, m_brushSize - 1);
                e.Use();
                Repaint();
            }
            else if (e.keyCode == KeyCode.RightBracket)
            {
                m_brushSize = Mathf.Min(40, m_brushSize + 1);
                e.Use();
                Repaint();
            }
        }

        // =========================================================================
        // 브러시 칠하기 & 오버레이 텍스처 갱신
        // =========================================================================
        private void PaintBrushLine(Vector2Int from, Vector2Int to, bool isWater)
        {
            int dx = Mathf.Abs(to.x - from.x);
            int dy = Mathf.Abs(to.y - from.y);
            int steps = Mathf.Max(1, Mathf.Max(dx, dy));

            for (int i = 0; i <= steps; i++)
            {
                float t = (float)i / steps;
                int x = Mathf.RoundToInt(Mathf.Lerp(from.x, to.x, t));
                int y = Mathf.RoundToInt(Mathf.Lerp(from.y, to.y, t));
                PaintBrushCircle(x, y, isWater);
            }
        }

        private void PaintBrushCircle(int centerX, int centerY, bool isWater)
        {
            int w = m_maskAsset.GridWidth;
            int h = m_maskAsset.GridHeight;
            Color32 targetColor = isWater ? GetWaterOverlayColor() : GetLandOverlayColor();

            // 크기 1(1x1픽셀) 또는 2(2x2픽셀 = 4픽셀 도장): 커서 위치에서 1픽셀 단위로 자유롭게 이동하며 칠함
            if (m_brushSize <= 2)
            {
                for (int dy = 0; dy < m_brushSize; dy++)
                {
                    int py = centerY + dy;
                    if (py < 0 || py >= h) continue;
                    for (int dx = 0; dx < m_brushSize; dx++)
                    {
                        int px = centerX + dx;
                        if (px < 0 || px >= w) continue;

                        if (m_maskAsset.SetNavigable(px, py, isWater))
                        {
                            m_strokeChangedAny = true;
                            m_cachedWaterCount += isWater ? 1 : -1;
                            WritePixelToOverlay(px, py, targetColor, trackDirty: true);
                        }
                    }
                }
                return;
            }

            // 크기 3 이상: 1픽셀 기준 원형 브러시
            float radius = m_brushSize * 0.5f;
            float rSq = radius * radius;
            int rInt = Mathf.CeilToInt(radius);

            int minY = Mathf.Max(0, centerY - rInt);
            int maxY = Mathf.Min(h - 1, centerY + rInt);
            int minX = Mathf.Max(0, centerX - rInt);
            int maxX = Mathf.Min(w - 1, centerX + rInt);

            for (int y = minY; y <= maxY; y++)
            {
                int dy = y - centerY;
                for (int x = minX; x <= maxX; x++)
                {
                    int dx = x - centerX;
                    if (dx * dx + dy * dy > rSq) continue;

                    if (m_maskAsset.SetNavigable(x, y, isWater))
                    {
                        m_strokeChangedAny = true;
                        m_cachedWaterCount += isWater ? 1 : -1;
                        WritePixelToOverlay(x, y, targetColor, trackDirty: true);
                    }
                }
            }
        }

        private void WritePixelToOverlay(int px, int py, Color32 color, bool trackDirty)
        {
            if (m_overlayPixels == null || px < 0 || px >= m_overlayTexWidth || py < 0 || py >= m_overlayTexHeight) return;

            m_overlayPixels[py * m_overlayTexWidth + px] = color;

            if (trackDirty)
            {
                if (!m_hasDirtyRect)
                {
                    m_hasDirtyRect = true;
                    m_dirtyMinX = m_dirtyMaxX = px;
                    m_dirtyMinY = m_dirtyMaxY = py;
                }
                else
                {
                    if (px < m_dirtyMinX) m_dirtyMinX = px;
                    if (px > m_dirtyMaxX) m_dirtyMaxX = px;
                    if (py < m_dirtyMinY) m_dirtyMinY = py;
                    if (py > m_dirtyMaxY) m_dirtyMaxY = py;
                }
            }
        }

        private void ApplyOverlayChanges()
        {
            if (m_overlayTexture == null || m_overlayPixels == null || !m_hasDirtyRect) return;

            int bw = m_dirtyMaxX - m_dirtyMinX + 1;
            int bh = m_dirtyMaxY - m_dirtyMinY + 1;
            Color32[] subBlock = new Color32[bw * bh];

            for (int y = 0; y < bh; y++)
            {
                int srcRow = (m_dirtyMinY + y) * m_overlayTexWidth + m_dirtyMinX;
                int dstRow = y * bw;
                System.Array.Copy(m_overlayPixels, srcRow, subBlock, dstRow, bw);
            }

            m_overlayTexture.SetPixels32(m_dirtyMinX, m_dirtyMinY, bw, bh, subBlock);
            m_overlayTexture.Apply(false, false);
            m_hasDirtyRect = false;
        }

        private void RebuildOverlayTexture()
        {
            if (m_maskAsset == null || !m_maskAsset.IsValid)
            {
                DestroyOverlayTexture();
                m_cachedWaterCount = 0;
                return;
            }

            int w = m_maskAsset.GridWidth;
            int h = m_maskAsset.GridHeight;

            if (m_overlayTexture == null || m_overlayTexWidth != w || m_overlayTexHeight != h)
            {
                DestroyOverlayTexture();
                m_overlayTexWidth = w;
                m_overlayTexHeight = h;
                m_overlayTexture = new Texture2D(w, h, TextureFormat.RGBA32, false)
                {
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave
                };
                m_overlayPixels = new Color32[w * h];
            }

            Color32 waterCol = GetWaterOverlayColor();
            Color32 landCol = GetLandOverlayColor();
            int waterCount = 0;

            for (int y = 0; y < h; y++)
            {
                int rowOffset = y * w;
                for (int x = 0; x < w; x++)
                {
                    bool isWater = m_maskAsset.GetNavigable(x, y);
                    if (isWater) waterCount++;
                    m_overlayPixels[rowOffset + x] = isWater ? waterCol : landCol;
                }
            }

            m_cachedWaterCount = waterCount;
            m_hasDirtyRect = false;
            m_overlayTexture.SetPixels32(m_overlayPixels);
            m_overlayTexture.Apply(false, false);
            Repaint();
        }

        private void DestroyOverlayTexture()
        {
            if (m_overlayTexture != null)
            {
                DestroyImmediate(m_overlayTexture);
                m_overlayTexture = null;
            }
            m_overlayPixels = null;
            m_overlayTexWidth = 0;
            m_overlayTexHeight = 0;
            m_hasDirtyRect = false;
        }

        private Color32 GetWaterOverlayColor()
        {
            byte a = (byte)Mathf.RoundToInt(Mathf.Clamp01(m_overlayAlpha) * 255f);
            return new Color32(
                (byte)Mathf.RoundToInt(m_waterTint.r * 255f),
                (byte)Mathf.RoundToInt(m_waterTint.g * 255f),
                (byte)Mathf.RoundToInt(m_waterTint.b * 255f),
                a);
        }

        private Color32 GetLandOverlayColor()
        {
            byte a = (byte)Mathf.RoundToInt(Mathf.Clamp01(m_overlayAlpha) * 255f);
            return new Color32(
                (byte)Mathf.RoundToInt(m_landTint.r * 255f),
                (byte)Mathf.RoundToInt(m_landTint.g * 255f),
                (byte)Mathf.RoundToInt(m_landTint.b * 255f),
                a);
        }

        // =========================================================================
        // RGB 자동 초안 생성 & 에셋 저장
        // =========================================================================
        private void BakeFromMapTextureRGB()
        {
            if (m_mapTexture == null)
            {
                m_mapTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(DEFAULT_MAP_PATH);
                if (m_mapTexture == null)
                {
                    EditorUtility.DisplayDialog("참조 지도 없음", "참조 지도 텍스처(Map_01.png)를 먼저 연결해주세요.", "확인");
                    return;
                }
            }

            if (!m_mapTexture.isReadable)
            {
                EditorUtility.DisplayDialog("읽기 권한 필요", $"'{m_mapTexture.name}' 텍스처의 Import Settings에서 Read/Write Enabled를 체크해주세요.", "확인");
                return;
            }

            bool createdNew = false;
            if (m_maskAsset == null)
            {
                EnsureResourcesDirectory();
                m_maskAsset = CreateInstance<WorldGridMaskAsset>();
                AssetDatabase.CreateAsset(m_maskAsset, DEFAULT_ASSET_PATH);
                createdNew = true;
            }
            else if (m_maskAsset.IsValid)
            {
                PushUndoSnapshot(m_maskAsset.CloneMaskBytes());
            }

            // 1픽셀(2048x1024) 정밀 마스크로 초안 생성 -> 에디터에서 1픽셀 단위로 자유롭게 이동하며 편집 가능
            const int step = 1;
            int gridW = m_mapTexture.width;
            int gridH = m_mapTexture.height;
            m_maskAsset.Allocate(gridW, gridH, step, m_mapTexture.width, m_mapTexture.height);
            m_maskAsset.ReferenceMapTexture = m_mapTexture;

            Color32[] pixels = m_mapTexture.GetPixels32();
            int texW = m_mapTexture.width;
            int texH = m_mapTexture.height;

            for (int y = 0; y < gridH; y++)
            {
                int rowIndex = y * texW;
                for (int x = 0; x < gridW; x++)
                {
                    Color32 c = pixels[rowIndex + x];
                    bool isWater = ((int)c.b - ((int)c.r + 38)) > 0;
                    m_maskAsset.SetNavigable(x, y, isWater);
                }
            }

            m_isDirty = true;
            EditorUtility.SetDirty(m_maskAsset);
            if (createdNew)
            {
                AssetDatabase.SaveAssets();
                m_isDirty = false;
            }

            RebuildOverlayTexture();
            Debug.Log($"[WorldGridPainter] ⚡ RGB 자동 초안 생성 완료! ({gridW}x{gridH}, 물 타일: {m_cachedWaterCount:N0}개)");
        }

        private void SaveMaskAsset()
        {
            if (m_maskAsset == null || !m_maskAsset.IsValid) return;

            string existingPath = AssetDatabase.GetAssetPath(m_maskAsset);
            if (string.IsNullOrEmpty(existingPath))
            {
                EnsureResourcesDirectory();
                AssetDatabase.CreateAsset(m_maskAsset, DEFAULT_ASSET_PATH);
            }

            EditorUtility.SetDirty(m_maskAsset);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            m_isDirty = false;
            Debug.Log($"[WorldGridPainter] 💾 '{m_maskAsset.name}' 에셋 저장 완료! (Play 시 StageSystem에 자동 반영됩니다)");
            Repaint();
        }

        private static void EnsureResourcesDirectory()
        {
            if (!Directory.Exists(DEFAULT_RESOURCES_DIR))
            {
                Directory.CreateDirectory(DEFAULT_RESOURCES_DIR);
                AssetDatabase.Refresh();
            }
        }

        // =========================================================================
        // Undo / Redo (64KB 스냅샷 스택)
        // =========================================================================
        private void PushUndoSnapshot(byte[] snapshot)
        {
            if (snapshot == null) return;
            m_undoStack.Add(snapshot);
            if (m_undoStack.Count > MAX_UNDO_STEPS)
            {
                m_undoStack.RemoveAt(0);
            }
            m_redoStack.Clear();
        }

        private void PerformUndo()
        {
            if (m_maskAsset == null || m_undoStack.Count == 0) return;

            byte[] current = m_maskAsset.CloneMaskBytes();
            byte[] prev = m_undoStack[m_undoStack.Count - 1];
            m_undoStack.RemoveAt(m_undoStack.Count - 1);

            if (current != null) m_redoStack.Add(current);
            m_maskAsset.RestoreMaskBytes(prev);
            m_isDirty = true;
            EditorUtility.SetDirty(m_maskAsset);
            RebuildOverlayTexture();
        }

        private void PerformRedo()
        {
            if (m_maskAsset == null || m_redoStack.Count == 0) return;

            byte[] current = m_maskAsset.CloneMaskBytes();
            byte[] next = m_redoStack[m_redoStack.Count - 1];
            m_redoStack.RemoveAt(m_redoStack.Count - 1);

            if (current != null) m_undoStack.Add(current);
            m_maskAsset.RestoreMaskBytes(next);
            m_isDirty = true;
            EditorUtility.SetDirty(m_maskAsset);
            RebuildOverlayTexture();
        }

        // =========================================================================
        // 하단 상태바 & 좌표 변환 유틸리티
        // =========================================================================
        private void DrawStatusBar(Rect barRect)
        {
            EditorGUI.DrawRect(barRect, new Color(0.15f, 0.15f, 0.15f, 1f));
            EditorGUI.DrawRect(new Rect(barRect.x, barRect.y, barRect.width, 1f), new Color(0.08f, 0.08f, 0.08f, 1f));

            GUILayout.BeginArea(barRect);
            GUILayout.BeginHorizontal();
            GUILayout.Space(8f);

            if (m_maskAsset != null && m_maskAsset.IsValid && m_hoverCell.x >= 0)
            {
                bool isWater = m_maskAsset.GetNavigable(m_hoverCell.x, m_hoverCell.y);
                float cellSize = m_maskAsset.MapWidth / m_maskAsset.GridWidth;
                float wx = -m_maskAsset.MapWidth * 0.5f + m_hoverCell.x * cellSize;
                float wy = -m_maskAsset.MapHeight * 0.5f + m_hoverCell.y * cellSize;
                string stateText = isWater ? "💧 물 (항해 가능)" : "⛰️ 육지 (이동 불가)";

                GUILayout.Label($"커서: Pixel({m_hoverCell.x}, {m_hoverCell.y})  |  월드({wx:F0}, {wy:F0})  |  상태: {stateText}", EditorStyles.miniLabel);
            }
            else
            {
                GUILayout.Label("지도 위에 마우스를 올려 좌표를 확인하고 좌클릭으로 칠하세요.", EditorStyles.miniLabel);
            }

            GUILayout.FlexibleSpace();
            GUILayout.Label("Tools/DesktopCompanion/World Grid Painter", EditorStyles.miniLabel);
            GUILayout.Space(8f);
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
        }

        private void FitCanvasToRect(Rect canvasRect, float mapW, float mapH)
        {
            float pad = 24f;
            float zoomX = (canvasRect.width - pad * 2f) / mapW;
            float zoomY = (canvasRect.height - pad * 2f) / mapH;
            m_zoom = Mathf.Clamp(Mathf.Min(zoomX, zoomY), 0.35f, 4.0f);
            m_panOffset = new Vector2(
                (canvasRect.width - mapW * m_zoom) * 0.5f,
                (canvasRect.height - mapH * m_zoom) * 0.5f
            );
        }

        private static Vector2Int ScreenToCell(Vector2 mousePos, Rect mapDrawRect, int gridW, int gridH)
        {
            float u = (mousePos.x - mapDrawRect.x) / mapDrawRect.width;
            float vTopDown = (mousePos.y - mapDrawRect.y) / mapDrawRect.height;
            float vBottomUp = 1f - vTopDown;

            int x = Mathf.Clamp(Mathf.FloorToInt(u * gridW), 0, gridW - 1);
            int y = Mathf.Clamp(Mathf.FloorToInt(vBottomUp * gridH), 0, gridH - 1);
            return new Vector2Int(x, y);
        }

        private static Vector2 WorldToLocalGuiPos(Vector2 worldPos, Rect localMapRect, float mapW, float mapH)
        {
            float u = (worldPos.x + mapW * 0.5f) / mapW;
            float vBottomUp = (worldPos.y + mapH * 0.5f) / mapH;
            float vTopDown = 1f - vBottomUp;

            return new Vector2(
                localMapRect.x + u * localMapRect.width,
                localMapRect.y + vTopDown * localMapRect.height
            );
        }
    }
}
