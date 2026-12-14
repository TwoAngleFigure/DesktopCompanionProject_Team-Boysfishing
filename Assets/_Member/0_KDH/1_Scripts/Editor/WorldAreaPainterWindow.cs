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
    /// 문명(Civilization) 스타일의 전체 정육각형(Pointy-Top) 타일맵 위에서
    /// 각 스테이지의 소속 해역(지역) 범위와 모양을 클릭·드래그로 자유롭게 칠하고
    /// WorldAreaHexMapAsset(.asset)으로 저장하는 독립형 유니티 에디터 툴입니다.
    /// 메뉴 위치: Tools -> DesktopCompanion -> World Area Painter
    /// </summary>
    public class WorldAreaPainterWindow : EditorWindow
    {
        private const string DEFAULT_MAP_PATH = "Assets/Resource/UI_Sprite/Map/Map_01.png";
        private const string DEFAULT_RESOURCES_DIR = "Assets/_Member/0_KDH/Resources";
        private const string DEFAULT_ASSET_PATH = StageSystem.DEFAULT_AREA_HEX_MAP_ASSET_PATH;
        private const int MAX_UNDO_STEPS = 40;
        private const float LEFT_PANEL_WIDTH = 270f;
        private const float TOOLBAR_HEIGHT = 28f;
        private const float STATUSBAR_HEIGHT = 24f;

        // Pointy-Top 정육각형 6개 꼭짓점 단위 벡터 (30°, 90°, 150°, 210°, 270°, 330°)
        private static readonly float[] s_unitCos = new float[6];
        private static readonly float[] s_unitSin = new float[6];

        // 10개 스테이지 구분용 고유 팔레트 색상
        private static readonly Color[] s_stagePalette =
        {
            new Color(0.20f, 0.78f, 1.00f, 1f), // 600001: 하늘
            new Color(0.25f, 0.88f, 0.45f, 1f), // 600002: 초록
            new Color(1.00f, 0.70f, 0.18f, 1f), // 600003: 주황
            new Color(0.95f, 0.42f, 0.78f, 1f), // 600004: 분홍
            new Color(0.62f, 0.48f, 1.00f, 1f), // 600005: 보라
            new Color(1.00f, 0.36f, 0.36f, 1f), // 600006: 빨강
            new Color(0.18f, 0.90f, 0.82f, 1f), // 600007: 민트
            new Color(0.96f, 0.92f, 0.25f, 1f), // 600008: 노랑
            new Color(0.60f, 0.86f, 0.22f, 1f), // 600009: 연두
            new Color(0.35f, 0.52f, 1.00f, 1f), // 600010: 파랑
        };

        static WorldAreaPainterWindow()
        {
            for (int i = 0; i < 6; i++)
            {
                float rad = (30f + i * 60f) * Mathf.Deg2Rad;
                s_unitCos[i] = Mathf.Cos(rad);
                s_unitSin[i] = Mathf.Sin(rad);
            }
        }

        // 편집 대상 데이터 및 참조 맵
        private WorldAreaHexMapAsset m_areaAsset;
        private Texture2D m_mapTexture;

        // 팔레트 & 브러시 설정
        private int m_selectedStageId = 600001; // 0 = 공해/지우개
        private int m_brushHexRadius = 0;       // 0 = 단일 육각 1칸씩, 1 = 반경 1(7칸), ...
        private float m_targetHexWidth = 32f;   // 새 타일맵 생성 시 육각 타일 폭(px)

        // 표시 옵션
        private float m_fillAlpha = 0.45f;
        private bool m_showHexGridLines = true;
        private bool m_showStageNodes = true;
        private Vector2 m_paletteScrollPos = Vector2.zero;

        // 캔버스 줌/팬 상태
        private float m_zoom = 1.0f;
        private Vector2 m_panOffset = Vector2.zero;
        private bool m_isFittedOnce = false;

        // 입력 / 페인팅 상태
        private bool m_isPainting = false;
        private bool m_isPanning = false;
        private Vector2Int m_hoverHex = new Vector2Int(-1, -1);
        private Vector2Int m_lastPaintedHex = new Vector2Int(-1, -1);
        private bool m_isDirty = false;
        private bool m_strokeChangedAny = false;
        private int[] m_strokePreSnapshot;

        // Undo / Redo 스택
        private readonly List<int[]> m_undoStack = new List<int[]>();
        private readonly List<int[]> m_redoStack = new List<int[]>();

        // 스테이지 메타 및 카운트 캐시
        private List<StageAreaRectConfig> m_stageInfos = new List<StageAreaRectConfig>();
        private readonly Dictionary<int, int> m_stageColorIndexMap = new Dictionary<int, int>();
        private readonly Dictionary<int, int> m_stageHexCounts = new Dictionary<int, int>();
        private readonly Vector3[] m_polyBuffer = new Vector3[6];
        private readonly Vector3[] m_lineBuffer = new Vector3[7];

        [MenuItem("Tools/DesktopCompanion/World Area Painter")]
        public static void OpenWindow()
        {
            var window = GetWindow<WorldAreaPainterWindow>("World Area Painter");
            window.minSize = new Vector2(860f, 540f);
            window.Show();
        }

        private void OnEnable()
        {
            wantsMouseMove = true;
            AutoLoadReferences();
            RefreshStageInfos();
            RecountStageHexes();
        }

        private void AutoLoadReferences()
        {
            if (m_mapTexture == null)
            {
                m_mapTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(DEFAULT_MAP_PATH);
            }

            if (m_areaAsset == null)
            {
                m_areaAsset = AssetDatabase.LoadAssetAtPath<WorldAreaHexMapAsset>(DEFAULT_ASSET_PATH);
            }

            if (m_areaAsset != null)
            {
                m_targetHexWidth = m_areaAsset.HexWidth;
                if (m_mapTexture == null && m_areaAsset.ReferenceMapTexture != null)
                {
                    m_mapTexture = m_areaAsset.ReferenceMapTexture;
                }
            }
        }

        private void RefreshStageInfos()
        {
            m_stageInfos.Clear();
            var views = UnityEngine.Object.FindObjectsByType<WorldMapUIView>(FindObjectsInactive.Include);
            for (int i = 0; i < views.Length; i++)
            {
                if (views[i] != null && views[i].StageAreaRects != null && views[i].StageAreaRects.Count > 0)
                {
                    m_stageInfos.AddRange(views[i].StageAreaRects);
                    break;
                }
            }

            StageSystem.PopulateDefaultStageAreaRects(ref m_stageInfos, null);

            m_stageColorIndexMap.Clear();
            for (int i = 0; i < m_stageInfos.Count; i++)
            {
                if (m_stageInfos[i] != null)
                {
                    m_stageColorIndexMap[m_stageInfos[i].m_stageId] = i;
                }
            }
        }

        private void RecountStageHexes()
        {
            m_stageHexCounts.Clear();
            if (m_areaAsset == null || !m_areaAsset.IsValid) return;

            int cols = m_areaAsset.Cols;
            int rows = m_areaAsset.Rows;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    int id = m_areaAsset.GetAreaId(c, r);
                    if (id > 0)
                    {
                        m_stageHexCounts.TryGetValue(id, out int cnt);
                        m_stageHexCounts[id] = cnt + 1;
                    }
                }
            }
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

            if (GUILayout.Button("✨ 육각 타일맵 생성/초기화", EditorStyles.toolbarButton, GUILayout.Width(160f)))
            {
                CreateOrResetAreaAsset(fillDefaultAroundPorts: false);
            }

            if (GUILayout.Button("⚓ 항구 주변 자동 초안", EditorStyles.toolbarButton, GUILayout.Width(135f)))
            {
                CreateOrResetAreaAsset(fillDefaultAroundPorts: true);
            }

            GUI.enabled = m_areaAsset != null && m_areaAsset.IsValid;
            string saveLabel = m_isDirty ? "💾 에셋 저장 *" : "💾 에셋 저장";
            if (GUILayout.Button(saveLabel, EditorStyles.toolbarButton, GUILayout.Width(95f)))
            {
                SaveAreaAsset();
            }

            GUILayout.Space(8f);

            GUI.enabled = m_undoStack.Count > 0;
            if (GUILayout.Button($"↩ 실행취소 ({m_undoStack.Count})", EditorStyles.toolbarButton, GUILayout.Width(100f)))
            {
                PerformUndo();
            }

            GUI.enabled = m_redoStack.Count > 0;
            if (GUILayout.Button($"↪ 다시실행 ({m_redoStack.Count})", EditorStyles.toolbarButton, GUILayout.Width(100f)))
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
        // 좌측 팔레트 & 설정 패널
        // =========================================================================
        private void DrawLeftPanel(Rect panelRect)
        {
            EditorGUI.DrawRect(panelRect, new Color(0.18f, 0.18f, 0.18f, 1f));
            EditorGUI.DrawRect(new Rect(panelRect.xMax - 1f, panelRect.y, 1f, panelRect.height), new Color(0.1f, 0.1f, 0.1f, 1f));

            GUILayout.BeginArea(new Rect(panelRect.x + 8f, panelRect.y + 8f, panelRect.width - 16f, panelRect.height - 16f));

            EditorGUILayout.LabelField("📁 해역 타일맵 에셋", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            m_areaAsset = (WorldAreaHexMapAsset)EditorGUILayout.ObjectField("해역 에셋", m_areaAsset, typeof(WorldAreaHexMapAsset), false);
            if (EditorGUI.EndChangeCheck())
            {
                m_undoStack.Clear();
                m_redoStack.Clear();
                m_isDirty = false;
                if (m_areaAsset != null)
                {
                    m_targetHexWidth = m_areaAsset.HexWidth;
                    if (m_areaAsset.ReferenceMapTexture != null)
                        m_mapTexture = m_areaAsset.ReferenceMapTexture;
                }
                RecountStageHexes();
            }

            m_mapTexture = (Texture2D)EditorGUILayout.ObjectField("참조 지도", m_mapTexture, typeof(Texture2D), false);

            if (m_areaAsset == null || !m_areaAsset.IsValid)
            {
                EditorGUILayout.HelpBox("상단의 [✨ 육각 타일맵 생성] 또는 [⚓ 항구 주변 자동 초안] 버튼을 눌러 시작하세요!", MessageType.Info);
            }
            else
            {
                EditorGUILayout.LabelField($"타일맵: {m_areaAsset.Cols} × {m_areaAsset.Rows} ({m_areaAsset.TotalHexCount:N0}칸, 폭 {m_areaAsset.HexWidth:F0}px)", EditorStyles.miniLabel);
            }

            GUILayout.Space(8f);
            EditorGUILayout.LabelField("⬢ 육각 타일 크기 (px)", EditorStyles.boldLabel);
            m_targetHexWidth = EditorGUILayout.Slider(m_targetHexWidth, 16f, 80f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("24px", EditorStyles.miniButtonLeft)) { m_targetHexWidth = 24f; ResizeHexGridPreservePainting(); }
            if (GUILayout.Button("32px", EditorStyles.miniButtonMid))  { m_targetHexWidth = 32f; ResizeHexGridPreservePainting(); }
            if (GUILayout.Button("48px", EditorStyles.miniButtonMid))  { m_targetHexWidth = 48f; ResizeHexGridPreservePainting(); }
            if (GUILayout.Button("적용", EditorStyles.miniButtonRight)) { ResizeHexGridPreservePainting(); }
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);
            EditorGUILayout.LabelField("🖌️ 브러시 반경 ([ / ])", EditorStyles.boldLabel);
            m_brushHexRadius = EditorGUILayout.IntSlider(m_brushHexRadius, 0, 5);
            string brushDesc = m_brushHexRadius == 0 ? "단일 육각 타일 1칸씩 클릭/드래그" : $"육각 링 반경 {m_brushHexRadius}칸 묶음 칠하기";
            EditorGUILayout.LabelField($"  └ {brushDesc}", EditorStyles.miniLabel);

            GUILayout.Space(8f);
            EditorGUILayout.LabelField("🗺️ 지역(해역) 팔레트 선택", EditorStyles.boldLabel);

            // 지우개 (공해 = 0)
            DrawPaletteButton(0, "🌊 공해 / 지우개 (미지정)", new Color(0.55f, 0.55f, 0.55f, 1f), 0);

            // 10개 스테이지 팔레트 스크롤 목록 (각 행에서 색상 칩 클릭으로 자유 색상 지정 가능)
            m_paletteScrollPos = GUILayout.BeginScrollView(m_paletteScrollPos, GUILayout.ExpandHeight(true));
            for (int i = 0; i < m_stageInfos.Count; i++)
            {
                var info = m_stageInfos[i];
                if (info == null) continue;
                m_stageHexCounts.TryGetValue(info.m_stageId, out int count);
                DrawPaletteButton(info.m_stageId, info.m_stageName, GetStageColor(info.m_stageId), count);
            }
            GUILayout.EndScrollView();

            // 선택된 스테이지의 색상 & 항구 반경(Port Radius) 즉시 편집 섹션
            if (m_selectedStageId > 0)
            {
                GUILayout.Space(6f);
                EditorGUILayout.LabelField($"⚓ 선택 맵 설정 ({GetStageDisplayName(m_selectedStageId)})", EditorStyles.boldLabel);

                Color curColor = GetStageColor(m_selectedStageId);
                EditorGUI.BeginChangeCheck();
                Color newColor = EditorGUILayout.ColorField("맵 색상", curColor);
                if (EditorGUI.EndChangeCheck())
                {
                    ApplyStageColor(m_selectedStageId, newColor);
                }

                float curPortRadius = GetStagePortRadius(m_selectedStageId);
                EditorGUI.BeginChangeCheck();
                float newPortRadius = EditorGUILayout.Slider("항구 반경 (Port)", curPortRadius, 8f, 120f);
                if (EditorGUI.EndChangeCheck())
                {
                    ApplyStagePortRadius(m_selectedStageId, newPortRadius);
                }
            }

            GUILayout.Space(6f);
            EditorGUILayout.LabelField("👁️ 표시 옵션", EditorStyles.boldLabel);
            m_fillAlpha = EditorGUILayout.Slider("색상 투명도", m_fillAlpha, 0.1f, 0.85f);
            m_showHexGridLines = EditorGUILayout.Toggle("육각 격자선 표시", m_showHexGridLines);
            m_showStageNodes = EditorGUILayout.Toggle("스테이지 항구 노드", m_showStageNodes);

            EditorGUILayout.HelpBox(
                "• 좌클릭/드래그: 육각 타일 색칠\n" +
                "• Shift+좌클릭: 스포이드(지역 추출)\n" +
                "• 우클릭/휠 드래그: 지도 이동\n" +
                "• 마우스 휠: 줌 | [, ]: 브러시 크기",
                MessageType.None);

            GUILayout.EndArea();
        }

        private void DrawPaletteButton(int stageId, string label, Color color, int hexCount)
        {
            bool isSelected = (m_selectedStageId == stageId);
            Rect rowRect = GUILayoutUtility.GetRect(0f, 24f, GUILayout.ExpandWidth(true));

            Color bg = isSelected ? new Color(0.32f, 0.45f, 0.62f, 1f) : new Color(0.23f, 0.23f, 0.23f, 1f);
            EditorGUI.DrawRect(rowRect, bg);
            if (isSelected)
            {
                EditorGUI.DrawRect(new Rect(rowRect.x, rowRect.y, 3f, rowRect.height), Color.white);
            }

            // 색상 칩 (스테이지 행은 클릭 시 바로 컬러 피커로 색상 변경 가능!)
            Rect chipRect = new Rect(rowRect.x + 6f, rowRect.y + 3f, 22f, 18f);
            if (stageId > 0)
            {
                EditorGUI.BeginChangeCheck();
                Color picked = EditorGUI.ColorField(chipRect, GUIContent.none, color, false, false, false);
                if (EditorGUI.EndChangeCheck())
                {
                    ApplyStageColor(stageId, picked);
                }
            }
            else
            {
                EditorGUI.DrawRect(chipRect, color);
            }

            // 라벨 + 타일 개수 (칩 영역을 제외한 나머지를 클릭하면 해당 스테이지 선택)
            Rect selectRect = new Rect(chipRect.xMax + 4f, rowRect.y, rowRect.xMax - chipRect.xMax - 4f, rowRect.height);
            Rect labelRect = new Rect(chipRect.xMax + 5f, rowRect.y + 3f, rowRect.width - 80f, 18f);
            GUI.Label(labelRect, label, isSelected ? EditorStyles.boldLabel : EditorStyles.label);

            if (stageId > 0)
            {
                Rect countRect = new Rect(rowRect.xMax - 44f, rowRect.y + 4f, 40f, 16f);
                GUIStyle rightStyle = new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleRight };
                GUI.Label(countRect, $"{hexCount}칸", rightStyle);
            }

            if (Event.current.type == EventType.MouseDown && Event.current.button == 0 && selectRect.Contains(Event.current.mousePosition))
            {
                m_selectedStageId = stageId;
                Event.current.Use();
                Repaint();
            }

            GUILayout.Space(2f);
        }

        // =========================================================================
        // 우측 메인 캔버스 (지도 + 문명 스타일 정육각 타일맵 렌더링 + 입력)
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

            HandleCanvasInput(canvasRect, mapDrawRect, baseWidth, baseHeight);

            GUI.BeginClip(canvasRect);
            Rect localMapRect = new Rect(m_panOffset.x, m_panOffset.y, baseWidth * m_zoom, baseHeight * m_zoom);

            // 1) 원본 월드맵 텍스처 그리기
            if (m_mapTexture != null)
            {
                GUI.DrawTexture(localMapRect, m_mapTexture, ScaleMode.StretchToFill, true);
            }
            else
            {
                EditorGUI.DrawRect(localMapRect, new Color(0.18f, 0.30f, 0.42f, 1f));
            }

            // 2) 문명 스타일 전체 육각 타일맵 (채우기 + 격자선 + 커서 하이라이트)
            if (m_areaAsset != null && m_areaAsset.IsValid)
            {
                DrawHexTileMapInClip(canvasRect.size, localMapRect, baseWidth, baseHeight);
            }

            // 3) 스테이지 항구 노드 위치 가이드
            if (m_showStageNodes)
            {
                DrawStageNodesInClip(localMapRect, baseWidth, baseHeight);
            }

            GUI.EndClip();
        }

        private void DrawHexTileMapInClip(Vector2 clipSize, Rect localMapRect, float mapW, float mapH)
        {
            float hexW = m_areaAsset.HexWidth;
            float circumR = m_areaAsset.CircumRadius;
            float guiRadius = circumR * m_zoom;

            // 가시 영역 컬링 (화면에 보이는 육각 행/열 범위만 렌더링해 60fps 유지)
            Vector2 worldTopLeft = LocalGuiToWorldPos(Vector2.zero, localMapRect, mapW, mapH);
            Vector2 worldBottomRight = LocalGuiToWorldPos(clipSize, localMapRect, mapW, mapH);

            float minWorldX = Mathf.Min(worldTopLeft.x, worldBottomRight.x) - hexW;
            float maxWorldX = Mathf.Max(worldTopLeft.x, worldBottomRight.x) + hexW;
            float minWorldY = Mathf.Min(worldTopLeft.y, worldBottomRight.y) - hexW;
            float maxWorldY = Mathf.Max(worldTopLeft.y, worldBottomRight.y) + hexW;

            float originX = -m_areaAsset.MapWidth * 0.5f;
            float originY = -m_areaAsset.MapHeight * 0.5f;
            float rowSpacing = m_areaAsset.RowSpacing;

            int minRow = Mathf.Clamp(Mathf.FloorToInt((minWorldY - originY) / rowSpacing) - 1, 0, m_areaAsset.Rows - 1);
            int maxRow = Mathf.Clamp(Mathf.CeilToInt((maxWorldY - originY) / rowSpacing) + 1, 0, m_areaAsset.Rows - 1);
            int minCol = Mathf.Clamp(Mathf.FloorToInt((minWorldX - originX) / hexW) - 1, 0, m_areaAsset.Cols - 1);
            int maxCol = Mathf.Clamp(Mathf.CeilToInt((maxWorldX - originX) / hexW) + 1, 0, m_areaAsset.Cols - 1);

            Handles.BeginGUI();

            Color gridLineColor = new Color(1f, 1f, 1f, m_zoom >= 0.7f ? 0.24f : 0.14f);

            for (int r = minRow; r <= maxRow; r++)
            {
                for (int c = minCol; c <= maxCol; c++)
                {
                    Vector2 worldCenter = m_areaAsset.HexToWorld(c, r);
                    Vector2 guiCenter = WorldToLocalGuiPos(worldCenter, localMapRect, mapW, mapH);

                    int areaId = m_areaAsset.GetAreaId(c, r);

                    // 1) 색칠된 육각 타일 내부 채우기
                    if (areaId > 0)
                    {
                        Color fillCol = GetStageColor(areaId);
                        fillCol.a = m_fillAlpha;
                        FillHexPolyBuffer(guiCenter, guiRadius);
                        Handles.color = fillCol;
                        Handles.DrawAAConvexPolygon(m_polyBuffer);
                    }

                    // 2) 육각 격자 테두리
                    if (m_showHexGridLines)
                    {
                        FillHexLineBuffer(guiCenter, guiRadius);
                        Handles.color = (areaId > 0) ? new Color(1f, 1f, 1f, 0.35f) : gridLineColor;
                        Handles.DrawPolyLine(m_lineBuffer);
                    }
                }
            }

            // 3) 커서 호버 육각 타일(및 브러시 반경) 하이라이트
            if (m_hoverHex.x >= 0 && m_hoverHex.y >= 0)
            {
                Color hlColor = (m_selectedStageId == 0) ? Color.white : GetStageColor(m_selectedStageId);
                hlColor.a = 0.98f;
                Handles.color = hlColor;

                int r = m_brushHexRadius;
                int hMinR = Mathf.Max(0, m_hoverHex.y - r - 1);
                int hMaxR = Mathf.Min(m_areaAsset.Rows - 1, m_hoverHex.y + r + 1);
                int hMinC = Mathf.Max(0, m_hoverHex.x - r - 1);
                int hMaxC = Mathf.Min(m_areaAsset.Cols - 1, m_hoverHex.x + r + 1);

                for (int row = hMinR; row <= hMaxR; row++)
                {
                    for (int col = hMinC; col <= hMaxC; col++)
                    {
                        if (WorldAreaHexMapAsset.HexDistance(m_hoverHex, new Vector2Int(col, row)) <= r)
                        {
                            Vector2 wc = m_areaAsset.HexToWorld(col, row);
                            Vector2 gc = WorldToLocalGuiPos(wc, localMapRect, mapW, mapH);
                            FillHexLineBuffer(gc, guiRadius);
                            Handles.DrawAAPolyLine(2.8f, m_lineBuffer);
                        }
                    }
                }
            }

            Handles.EndGUI();
        }

        private void FillHexPolyBuffer(Vector2 center, float radius)
        {
            for (int i = 0; i < 6; i++)
            {
                m_polyBuffer[i] = new Vector3(center.x + s_unitCos[i] * radius, center.y - s_unitSin[i] * radius, 0f);
            }
        }

        private void FillHexLineBuffer(Vector2 center, float radius)
        {
            for (int i = 0; i < 6; i++)
            {
                m_lineBuffer[i] = new Vector3(center.x + s_unitCos[i] * radius, center.y - s_unitSin[i] * radius, 0f);
            }
            m_lineBuffer[6] = m_lineBuffer[0];
        }

        private void DrawStageNodesInClip(Rect localMapRect, float mapW, float mapH)
        {
            Handles.BeginGUI();
            GUIStyle labelStyle = new GUIStyle(EditorStyles.miniBoldLabel)
            {
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = Color.white }
            };

            for (int i = 0; i < m_stageInfos.Count; i++)
            {
                var info = m_stageInfos[i];
                if (info == null) continue;

                Vector2 basePos = StageSystem.GetDefaultStageMapPosition(info.m_stageId);
                Vector2 guiPos = WorldToLocalGuiPos(basePos, localMapRect, mapW, mapH);
                Color c = GetStageColor(info.m_stageId);
                float portRadius = GetStagePortRadius(info.m_stageId);
                float guiPortRadius = portRadius * m_zoom;
                bool isSelected = (m_selectedStageId == info.m_stageId);

                // 항구 반경(Port Radius)을 눈에 잘 보이게 반투명 원 + 선명한 테두리로 시각화
                Handles.color = new Color(c.r, c.g, c.b, isSelected ? 0.28f : 0.14f);
                Handles.DrawSolidDisc(new Vector3(guiPos.x, guiPos.y, 0f), Vector3.forward, guiPortRadius);

                Handles.color = isSelected ? Color.white : new Color(c.r, c.g, c.b, 0.95f);
                Handles.DrawWireDisc(new Vector3(guiPos.x, guiPos.y, 0f), Vector3.forward, guiPortRadius);
                if (isSelected)
                {
                    Handles.color = c;
                    Handles.DrawWireDisc(new Vector3(guiPos.x, guiPos.y, 0f), Vector3.forward, Mathf.Max(1f, guiPortRadius - 1.5f));
                }

                Handles.color = c;
                Handles.DrawSolidDisc(new Vector3(guiPos.x, guiPos.y, 0f), Vector3.forward, Mathf.Clamp(4.5f * m_zoom, 3.5f, 7f));

                Rect labelRect = new Rect(guiPos.x - 68f, guiPos.y - 24f, 136f, 16f);
                EditorGUI.DrawRect(labelRect, new Color(0f, 0f, 0f, isSelected ? 0.8f : 0.6f));
                string nodeLabel = isSelected ? $"{info.m_stageName} (R:{portRadius:F0})" : info.m_stageName;
                GUI.Label(labelRect, nodeLabel, labelStyle);
            }
            Handles.EndGUI();
        }

        // =========================================================================
        // 입력 처리
        // =========================================================================
        private void HandleCanvasInput(Rect canvasRect, Rect mapDrawRect, float mapW, float mapH)
        {
            Event e = Event.current;
            if (e == null) return;

            bool insideCanvas = canvasRect.Contains(e.mousePosition);

            if (insideCanvas && m_areaAsset != null && m_areaAsset.IsValid)
            {
                Vector2 worldPos = ScreenToWorldPos(e.mousePosition, mapDrawRect, mapW, mapH);
                Vector2Int newHover = m_areaAsset.WorldToHex(worldPos);
                if (newHover != m_hoverHex)
                {
                    m_hoverHex = newHover;
                    Repaint();
                }
            }
            else if (!insideCanvas && m_hoverHex.x >= 0)
            {
                m_hoverHex = new Vector2Int(-1, -1);
                Repaint();
            }

            // 1) 마우스 휠 줌
            if (insideCanvas && e.type == EventType.ScrollWheel)
            {
                float oldZoom = m_zoom;
                float factor = e.delta.y > 0f ? 0.85f : 1.18f;
                m_zoom = Mathf.Clamp(m_zoom * factor, 0.35f, 6.0f);

                Vector2 mouseLocal = e.mousePosition - canvasRect.position;
                Vector2 mapRel = (mouseLocal - m_panOffset) / oldZoom;
                m_panOffset = mouseLocal - mapRel * m_zoom;

                e.Use();
                Repaint();
                return;
            }

            // 2) 우클릭/휠 클릭 드래그: Pan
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

            // 3) Shift + 좌클릭: 스포이드 (클릭한 육각 타일의 지역을 즉시 선택)
            if (insideCanvas && e.type == EventType.MouseDown && e.button == 0 && e.shift)
            {
                if (m_areaAsset != null && m_areaAsset.IsValid && m_hoverHex.x >= 0)
                {
                    m_selectedStageId = m_areaAsset.GetAreaId(m_hoverHex.x, m_hoverHex.y);
                    e.Use();
                    Repaint();
                }
                return;
            }

            // 4) 좌클릭 / 드래그: 육각 타일 페인팅
            if (insideCanvas && e.type == EventType.MouseDown && e.button == 0)
            {
                if (m_areaAsset != null && m_areaAsset.IsValid && m_hoverHex.x >= 0)
                {
                    m_isPainting = true;
                    m_strokeChangedAny = false;
                    m_strokePreSnapshot = m_areaAsset.CloneAreaIds();

                    PaintHexBrush(m_hoverHex, m_selectedStageId);
                    m_lastPaintedHex = m_hoverHex;

                    e.Use();
                    Repaint();
                }
                return;
            }

            if (m_isPainting && e.type == EventType.MouseDrag)
            {
                if (m_areaAsset != null && m_areaAsset.IsValid && m_hoverHex.x >= 0 && m_hoverHex != m_lastPaintedHex)
                {
                    PaintHexBrush(m_hoverHex, m_selectedStageId);
                    m_lastPaintedHex = m_hoverHex;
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
                    EditorUtility.SetDirty(m_areaAsset);
                    RecountStageHexes();
                }
                m_strokePreSnapshot = null;
                e.Use();
                Repaint();
            }
        }

        private void PaintHexBrush(Vector2Int centerHex, int stageId)
        {
            int r = m_brushHexRadius;
            int minR = Mathf.Max(0, centerHex.y - r - 1);
            int maxR = Mathf.Min(m_areaAsset.Rows - 1, centerHex.y + r + 1);
            int minC = Mathf.Max(0, centerHex.x - r - 1);
            int maxC = Mathf.Min(m_areaAsset.Cols - 1, centerHex.x + r + 1);

            for (int row = minR; row <= maxR; row++)
            {
                for (int col = minC; col <= maxC; col++)
                {
                    if (WorldAreaHexMapAsset.HexDistance(centerHex, new Vector2Int(col, row)) <= r)
                    {
                        if (m_areaAsset.SetAreaId(col, row, stageId))
                        {
                            m_strokeChangedAny = true;
                        }
                    }
                }
            }
        }

        private void HandleKeyboardShortcuts()
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.KeyDown) return;

            if (e.control || e.command)
            {
                if (e.keyCode == KeyCode.Z) { PerformUndo(); e.Use(); return; }
                if (e.keyCode == KeyCode.Y) { PerformRedo(); e.Use(); return; }
                if (e.keyCode == KeyCode.S) { SaveAreaAsset(); e.Use(); return; }
            }

            if (e.keyCode == KeyCode.LeftBracket)
            {
                m_brushHexRadius = Mathf.Max(0, m_brushHexRadius - 1);
                e.Use();
                Repaint();
            }
            else if (e.keyCode == KeyCode.RightBracket)
            {
                m_brushHexRadius = Mathf.Min(5, m_brushHexRadius + 1);
                e.Use();
                Repaint();
            }
        }

        // =========================================================================
        // 에셋 생성 / 리사이즈 / 저장 / Undo
        // =========================================================================
        private void CreateOrResetAreaAsset(bool fillDefaultAroundPorts)
        {
            float mapW = m_mapTexture != null ? m_mapTexture.width : 2048f;
            float mapH = m_mapTexture != null ? m_mapTexture.height : 1024f;

            bool createdNew = false;
            if (m_areaAsset == null)
            {
                EnsureResourcesDirectory();
                m_areaAsset = CreateInstance<WorldAreaHexMapAsset>();
                AssetDatabase.CreateAsset(m_areaAsset, DEFAULT_ASSET_PATH);
                createdNew = true;
            }
            else if (m_areaAsset.IsValid)
            {
                PushUndoSnapshot(m_areaAsset.CloneAreaIds());
            }

            m_areaAsset.Allocate(mapW, mapH, m_targetHexWidth);
            m_areaAsset.ReferenceMapTexture = m_mapTexture;

            if (fillDefaultAroundPorts)
            {
                // 각 스테이지 항구 주변 반경(140px)에 기본 초안 육각 타일 자동 채우기 (교집합 시 중심 최근접)
                const float draftRadiusSq = 140f * 140f;
                for (int r = 0; r < m_areaAsset.Rows; r++)
                {
                    for (int c = 0; c < m_areaAsset.Cols; c++)
                    {
                        Vector2 wc = m_areaAsset.HexToWorld(c, r);
                        int bestId = 0;
                        float bestD = float.MaxValue;

                        for (int i = 0; i < m_stageInfos.Count; i++)
                        {
                            var info = m_stageInfos[i];
                            if (info == null) continue;
                            Vector2 pos = StageSystem.GetDefaultStageMapPosition(info.m_stageId);
                            float dSq = (wc - pos).sqrMagnitude;
                            if (dSq <= draftRadiusSq && dSq < bestD)
                            {
                                bestD = dSq;
                                bestId = info.m_stageId;
                            }
                        }

                        if (bestId > 0)
                        {
                            m_areaAsset.SetAreaId(c, r, bestId);
                        }
                    }
                }
            }

            m_isDirty = true;
            EditorUtility.SetDirty(m_areaAsset);
            if (createdNew)
            {
                AssetDatabase.SaveAssets();
                m_isDirty = false;
            }

            RecountStageHexes();
            Repaint();
            Debug.Log($"[WorldAreaPainter] ✨ 육각 해역 타일맵 생성 완료! ({m_areaAsset.Cols}x{m_areaAsset.Rows}, 폭 {m_areaAsset.HexWidth:F0}px)");
        }

        private void ResizeHexGridPreservePainting()
        {
            if (m_areaAsset == null || !m_areaAsset.IsValid)
            {
                CreateOrResetAreaAsset(fillDefaultAroundPorts: false);
                return;
            }

            if (Mathf.Approximately(m_areaAsset.HexWidth, m_targetHexWidth))
                return;

            // 기존 칠해둔 해역 모양을 새 육각 크기로 자동 리샘플링하여 보존
            var tempOld = CreateInstance<WorldAreaHexMapAsset>();
            tempOld.Allocate(m_areaAsset.MapWidth, m_areaAsset.MapHeight, m_areaAsset.HexWidth);
            tempOld.RestoreAreaIds(m_areaAsset.CloneAreaIds());

            m_areaAsset.Allocate(m_areaAsset.MapWidth, m_areaAsset.MapHeight, m_targetHexWidth);
            for (int r = 0; r < m_areaAsset.Rows; r++)
            {
                for (int c = 0; c < m_areaAsset.Cols; c++)
                {
                    Vector2 wc = m_areaAsset.HexToWorld(c, r);
                    int oldId = tempOld.GetAreaIdAtWorldPos(wc);
                    if (oldId > 0) m_areaAsset.SetAreaId(c, r, oldId);
                }
            }
            DestroyImmediate(tempOld);

            m_undoStack.Clear();
            m_redoStack.Clear();
            m_isDirty = true;
            EditorUtility.SetDirty(m_areaAsset);
            RecountStageHexes();
            Repaint();
        }

        private void SaveAreaAsset()
        {
            if (m_areaAsset == null || !m_areaAsset.IsValid) return;

            string existingPath = AssetDatabase.GetAssetPath(m_areaAsset);
            if (string.IsNullOrEmpty(existingPath))
            {
                EnsureResourcesDirectory();
                AssetDatabase.CreateAsset(m_areaAsset, DEFAULT_ASSET_PATH);
            }

            EditorUtility.SetDirty(m_areaAsset);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            m_isDirty = false;
            Debug.Log($"[WorldAreaPainter] 💾 '{m_areaAsset.name}' 육각 해역 에셋 저장 완료! (Play 시 StageSystem에 자동 반영됩니다)");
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

        private void PushUndoSnapshot(int[] snapshot)
        {
            if (snapshot == null) return;
            m_undoStack.Add(snapshot);
            if (m_undoStack.Count > MAX_UNDO_STEPS) m_undoStack.RemoveAt(0);
            m_redoStack.Clear();
        }

        private void PerformUndo()
        {
            if (m_areaAsset == null || m_undoStack.Count == 0) return;
            int[] cur = m_areaAsset.CloneAreaIds();
            int[] prev = m_undoStack[m_undoStack.Count - 1];
            m_undoStack.RemoveAt(m_undoStack.Count - 1);
            if (cur != null) m_redoStack.Add(cur);
            m_areaAsset.RestoreAreaIds(prev);
            m_isDirty = true;
            EditorUtility.SetDirty(m_areaAsset);
            RecountStageHexes();
            Repaint();
        }

        private void PerformRedo()
        {
            if (m_areaAsset == null || m_redoStack.Count == 0) return;
            int[] cur = m_areaAsset.CloneAreaIds();
            int[] next = m_redoStack[m_redoStack.Count - 1];
            m_redoStack.RemoveAt(m_redoStack.Count - 1);
            if (cur != null) m_undoStack.Add(cur);
            m_areaAsset.RestoreAreaIds(next);
            m_isDirty = true;
            EditorUtility.SetDirty(m_areaAsset);
            RecountStageHexes();
            Repaint();
        }

        // =========================================================================
        // 하단 상태바 & 좌표/색상 유틸리티
        // =========================================================================
        private void DrawStatusBar(Rect barRect)
        {
            EditorGUI.DrawRect(barRect, new Color(0.15f, 0.15f, 0.15f, 1f));
            EditorGUI.DrawRect(new Rect(barRect.x, barRect.y, barRect.width, 1f), new Color(0.08f, 0.08f, 0.08f, 1f));

            GUILayout.BeginArea(barRect);
            GUILayout.BeginHorizontal();
            GUILayout.Space(8f);

            if (m_areaAsset != null && m_areaAsset.IsValid && m_hoverHex.x >= 0)
            {
                Vector2 wc = m_areaAsset.HexToWorld(m_hoverHex.x, m_hoverHex.y);
                int id = m_areaAsset.GetAreaId(m_hoverHex.x, m_hoverHex.y);
                string areaName = GetStageDisplayName(id);
                GUILayout.Label($"커서: Hex({m_hoverHex.x}, {m_hoverHex.y})  |  월드({wc.x:F0}, {wc.y:F0})  |  소속 해역: {areaName}", EditorStyles.miniLabel);
            }
            else
            {
                GUILayout.Label("좌측 팔레트에서 스테이지를 고른 뒤 육각 타일을 클릭·드래그해 해역을 칠하세요.", EditorStyles.miniLabel);
            }

            GUILayout.FlexibleSpace();
            GUILayout.Label("Tools/DesktopCompanion/World Area Painter", EditorStyles.miniLabel);
            GUILayout.Space(8f);
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
        }

        private Color GetDefaultPaletteColor(int stageId)
        {
            if (stageId <= 0) return new Color(0.5f, 0.5f, 0.5f, 1f);
            if (m_stageColorIndexMap.TryGetValue(stageId, out int idx))
            {
                return s_stagePalette[idx % s_stagePalette.Length];
            }
            return s_stagePalette[Mathf.Abs(stageId) % s_stagePalette.Length];
        }

        private Color GetStageColor(int stageId)
        {
            Color fallback = GetDefaultPaletteColor(stageId);
            if (stageId <= 0 || m_areaAsset == null) return fallback;
            return m_areaAsset.GetStageColor(stageId, fallback);
        }

        private float GetStagePortRadius(int stageId)
        {
            float fallback = 28f;
            for (int i = 0; i < m_stageInfos.Count; i++)
            {
                if (m_stageInfos[i] != null && m_stageInfos[i].m_stageId == stageId)
                {
                    fallback = m_stageInfos[i].m_portRadius > 0f ? m_stageInfos[i].m_portRadius : 28f;
                    break;
                }
            }
            if (m_areaAsset == null) return fallback;
            return m_areaAsset.GetPortRadius(stageId, fallback);
        }

        private void ApplyStageColor(int stageId, Color newColor)
        {
            if (m_areaAsset == null) return;
            if (m_areaAsset.SetStageColor(stageId, newColor, GetStagePortRadius(stageId)))
            {
                m_isDirty = true;
                EditorUtility.SetDirty(m_areaAsset);
                Repaint();
            }
        }

        private void ApplyStagePortRadius(int stageId, float newRadius)
        {
            if (m_areaAsset != null)
            {
                if (m_areaAsset.SetPortRadius(stageId, newRadius, GetDefaultPaletteColor(stageId)))
                {
                    m_isDirty = true;
                    EditorUtility.SetDirty(m_areaAsset);
                }
            }

            for (int i = 0; i < m_stageInfos.Count; i++)
            {
                if (m_stageInfos[i] != null && m_stageInfos[i].m_stageId == stageId)
                {
                    m_stageInfos[i].m_portRadius = newRadius;
                    break;
                }
            }

            Repaint();
        }

        private string GetStageDisplayName(int stageId)
        {
            if (stageId <= 0) return "🌊 공해 (미지정)";
            for (int i = 0; i < m_stageInfos.Count; i++)
            {
                if (m_stageInfos[i] != null && m_stageInfos[i].m_stageId == stageId)
                    return m_stageInfos[i].m_stageName;
            }
            return $"Stage {stageId}";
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

        private static Vector2 WorldToLocalGuiPos(Vector2 worldPos, Rect localMapRect, float mapW, float mapH)
        {
            float u = (worldPos.x + mapW * 0.5f) / mapW;
            float vBottomUp = (worldPos.y + mapH * 0.5f) / mapH;
            return new Vector2(localMapRect.x + u * localMapRect.width, localMapRect.y + (1f - vBottomUp) * localMapRect.height);
        }

        private static Vector2 LocalGuiToWorldPos(Vector2 localGuiPos, Rect localMapRect, float mapW, float mapH)
        {
            float u = (localGuiPos.x - localMapRect.x) / localMapRect.width;
            float vTopDown = (localGuiPos.y - localMapRect.y) / localMapRect.height;
            float vBottomUp = 1f - vTopDown;
            return new Vector2(u * mapW - mapW * 0.5f, vBottomUp * mapH - mapH * 0.5f);
        }

        private static Vector2 ScreenToWorldPos(Vector2 screenMousePos, Rect mapDrawRect, float mapW, float mapH)
        {
            float u = (screenMousePos.x - mapDrawRect.x) / mapDrawRect.width;
            float vTopDown = (screenMousePos.y - mapDrawRect.y) / mapDrawRect.height;
            float vBottomUp = 1f - vTopDown;
            return new Vector2(u * mapW - mapW * 0.5f, vBottomUp * mapH - mapH * 0.5f);
        }
    }
}
