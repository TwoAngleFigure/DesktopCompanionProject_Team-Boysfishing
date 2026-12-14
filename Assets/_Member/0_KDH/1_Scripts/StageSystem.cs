using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using DesktopCompanion.Domain.World;
using DesktopCompanion.Data;
using DesktopCompanion.Save;
using DesktopCompanion.Views;

namespace DesktopCompanion.Systems
{
    /// <summary>
    /// 스테이지 식별 및 공식 항구 반경 메타 정보 구조체
    /// 실제 소속 해역(지역) 범위와 모양은 전용 에디터 툴(World Area Painter)에서 육각 타일맵(WorldAreaHexMapAsset)으로 편집합니다.
    /// </summary>
    [Serializable]
    public class StageAreaRectConfig
    {
        [Tooltip("대상 스테이지 ID (예: 600001 ~ 600010)")]
        public int m_stageId;

        [Tooltip("인스펙터 식별용 이름")]
        public string m_stageName;

        [Tooltip("공식 항구 정박지로 인정할 노드(MapPosition) 중심 반경")]
        public float m_portRadius = 28f;
    }

    /// <summary>
    /// [신규 월드 시스템 파사드]: GameManager 및 레거시 시스템들과의 100% 무중단 호환을 유지하면서,
    /// 내부적으로는 2픽셀 육각형(Odd-R Hex) 그리드 도메인(WorldGridDomain) 및 순수 항해 엔진(VoyageEngine)으로 구동되는 시스템
    /// </summary>
    public class StageSystem : SystemBase, ITickable, ISaveable
    {
        public string SaveId => "stage_system";
        public Type StateType => typeof(StageSaveData);

        [Header("월드 맵 에셋 및 2픽셀 육각형 그리드 설정")]
        [Tooltip("에디터 툴(World Grid Painter)로 편집·저장한 물/육지 마스크 에셋 (Resources/WorldGridMask_01 우선 로드)")]
        [SerializeField] private WorldGridMaskAsset m_gridMaskAsset;

        [Tooltip("에디터 툴(World Area Painter)로 편집·저장한 문명 스타일 육각 해역 에셋 (Resources/WorldAreaHexMap_01 우선 로드)")]
        [SerializeField] private WorldAreaHexMapAsset m_areaHexMapAsset;

        [Tooltip("그리드 파싱에 사용할 원본 월드맵 텍스처 (마스크 에셋이 없을 때 폴백으로 사용, 비워두어도 Map_01.png 자동 탐색)")]
        [SerializeField] private Texture2D m_mapTexture;

        [Tooltip("그리드 1칸당 픽셀 크기 (기본값: 2픽셀 초정밀 육각 그리드)")]
        [Range(1, 10)]
        [SerializeField] private int m_pixelsPerGrid = 2;

        [Header("스테이지 메타 정보 (ID / 이름 / 항구 반경)")]
        [SerializeField] private List<StageAreaRectConfig> m_stageAreaRects = new List<StageAreaRectConfig>();

        // 신규 순수 C# 도메인 엔진 코어
        public WorldGridDomain GridDomain { get; private set; } = new WorldGridDomain();
        public VoyageEngine VoyageEngine { get; private set; } = new VoyageEngine();
        public WorldPathfinder Pathfinder { get; private set; } = new WorldPathfinder();
        public IAreaAccessPolicy AccessPolicy { get; set; } = new AlwaysOpenAccessPolicy();

        public IReadOnlyList<StageAreaRectConfig> StageAreaRects => m_stageAreaRects;

        // 도메인 브로드캐스팅 이벤트 중계
        public event Action<WorldCellData> OnCellEntered
        {
            add => VoyageEngine.OnCellEntered += value;
            remove => VoyageEngine.OnCellEntered -= value;
        }

        public event Action<int, EnvironmentType> OnAreaChanged
        {
            add => VoyageEngine.OnAreaChanged += value;
            remove => VoyageEngine.OnAreaChanged -= value;
        }

        public event Action<VoyageState> OnVoyageStateChanged
        {
            add => VoyageEngine.OnVoyageStateChanged += value;
            remove => VoyageEngine.OnVoyageStateChanged -= value;
        }

        public event Action<AnchorType, WorldCellData> OnAnchored
        {
            add => VoyageEngine.OnAnchored += value;
            remove => VoyageEngine.OnAnchored -= value;
        }

        // 이동 거절 피드백 이벤트 (TDD §7, FSD FR-02·FR-03)
        public event Action<MoveRejectInfo> OnMoveRejected;

        public bool IsPathfinding => Pathfinder.IsSearching;

        // =========================================================================
        // 레거시 UI 및 낚시 시스템 호환 이벤트 / 프로퍼티 (기존 시그니처 100% 유지)
        // =========================================================================
        public event Action<int> OnStageChanged;
        public event Action<int, float> OnTravelStarted;
        public event Action OnTravelCanceled;
        public event Action<StageData> OnAreaStageChanged;

        public VoyageState CurrentState => VoyageEngine.CurrentState;
        public bool IsTraveling => CurrentState != VoyageState.Anchored;
        public float RemainingTravelTime => VoyageEngine.RemainingTravelTime;
        public float RemainingDistance => RemainingTravelTime * MaxSpeed;
        public float TravelProgress => VoyageEngine.TravelProgress;
        public Vector2 CurrentLogicalPosition => VoyageEngine.CurrentLogicalPosition;
        public float MaxSpeed => VoyageEngine.MaxSpeed;
        public float CurrentSpeed => VoyageEngine.CurrentSpeed;

        public StageData GetStageData(int stageId) => DataManager.GetData<StageData>(stageId);

        public StageData CurrentStageData
        {
            get
            {
                int currentAreaId = VoyageEngine.CurrentCell.AreaId > 0 ? VoyageEngine.CurrentCell.AreaId : m_lastStageId;
                return DataManager.GetData<StageData>(currentAreaId) ?? DataManager.GetData<StageData>(m_lastStageId);
            }
        }

        public StageData CurrentAreaStageData => CurrentStageData;
        public StageData TargetStageData => DataManager.GetData<StageData>(m_targetStageId);

        public List<TierPool> GetAvailableTierPools(int playerLicense)
        {
            var availablePools = new List<TierPool>();
            var stageData = CurrentStageData;
            if (stageData == null || stageData.TierPools == null) return availablePools;

            foreach (var pool in stageData.TierPools)
            {
                if (playerLicense >= pool.RequiredLicense)
                {
                    availablePools.Add(pool);
                }
            }
            return availablePools;
        }

        public IReadOnlyList<StageData> GetAllStageDatas() => DataManager.GetAll<StageData>();

        // 내부 상태 변수
        private RecordSystem m_recordSystem;
        private int m_lastStageId = 600001;
        private int m_targetStageId = 0;
        private int m_pendingTargetStageId = 0;
        private bool m_hasRestoredPosition = false;
        private Vector2 m_restoredPosition = Vector2.zero;
        private const float MAP_WIDTH = 2048f;
        private const float MAP_HEIGHT = 1024f;

        /// <summary>
        /// 설정 데이터(WorldVoyageConfigData)를 DataManager에서 조회하고 없으면 코드 대비값을 반환한다 (TDD D-03, §6.5).
        /// </summary>
        public WorldVoyageConfig ResolveVoyageConfig()
        {
            if (DataManager != null)
            {
                var configs = DataManager.GetAll<WorldVoyageConfigData>();
                if (configs != null && configs.Count > 0 && configs[0] != null)
                {
                    return configs[0].ToDomainConfig();
                }
            }
            return WorldVoyageConfig.Default;
        }

        private void OnValidate()
        {
            if (m_pixelsPerGrid < 1) m_pixelsPerGrid = 2;
            PopulateDefaultStageAreaRects(ref m_stageAreaRects, null);
#if UNITY_EDITOR
            if (m_mapTexture == null)
            {
                m_mapTexture = UnityEditor.AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/Resource/UI_Sprite/Map/Map_01.png");
            }
#endif
        }

        public const string DEFAULT_GRID_MASK_RESOURCE_NAME = "WorldGridMask_01";
        public const string DEFAULT_GRID_MASK_ASSET_PATH = "Assets/_Member/0_KDH/Resources/WorldGridMask_01.asset";
        public const string DEFAULT_AREA_HEX_MAP_RESOURCE_NAME = "WorldAreaHexMap_01";
        public const string DEFAULT_AREA_HEX_MAP_ASSET_PATH = "Assets/_Member/0_KDH/Resources/WorldAreaHexMap_01.asset";

        public override void Initialize()
        {
            SyncStageAreaRectsFromSceneView();
            PopulateDefaultStageAreaRects(ref m_stageAreaRects, DataManager?.GetAll<StageData>());

            // 1순위: 에디터 툴(World Grid Painter)로 편집·저장된 WorldGridMaskAsset 로드
            WorldGridMaskAsset maskAsset = ResolveGridMaskAsset();
            if (maskAsset != null && maskAsset.IsValid)
            {
                BuildGridFromMaskAsset(maskAsset);
            }
            else
            {
                // 2순위(폴백): 마스크 에셋이 없을 경우 기존 Map_01.png RGB 픽셀 자동 판정
                Texture2D mapTex = ResolveMapTexture();
                if (mapTex != null)
                {
                    BuildGridFromTexture(mapTex);
                }
                else
                {
                    Debug.LogError("[StageSystem] Map_01 텍스처와 마스크 에셋을 모두 찾지 못해 기본 그리드로 폴백합니다.");
                    BuildDefaultGrid();
                }
            }

            // 항해 설정 데이터 적용 (없으면 코드 대비값 폴백, TDD D-03)
            WorldVoyageConfig cfg = ResolveVoyageConfig();
            m_lastStageId = cfg.DefaultStartStageId;
            GridDomain.AreaHysteresisCells = cfg.AreaHysteresisCells;
            VoyageEngine.ApplyConfig(cfg);
        }

        public override void PostInitialize()
        {
            m_recordSystem = SystemManager.GetSystem<RecordSystem>();

            Vector2 initialPos;
            if (m_hasRestoredPosition)
            {
                initialPos = m_restoredPosition;
            }
            else
            {
                var stageData = DataManager.GetData<StageData>(m_lastStageId);
                initialPos = stageData != null ? stageData.MapPosition : Vector2.zero;
            }
            VoyageEngine.SetInitialPosition(initialPos, GridDomain);

            VoyageEngine.OnAreaChanged += (newAreaId, env) =>
            {
                if (newAreaId <= 0) return;
                m_lastStageId = newAreaId;
                var stage = DataManager.GetData<StageData>(newAreaId);
                if (stage != null)
                {
                    OnAreaStageChanged?.Invoke(stage);
                }
                OnStageChanged?.Invoke(newAreaId);
            };

            VoyageEngine.OnAnchored += (anchorType, cell) =>
            {
                if (anchorType != AnchorType.Interrupted)
                {
                    if (m_targetStageId != 0)
                    {
                        m_lastStageId = m_targetStageId;
                        m_targetStageId = 0;
                    }
                    else if (cell.AreaId > 0)
                    {
                        m_lastStageId = cell.AreaId;
                    }

                    OnStageChanged?.Invoke(m_lastStageId);
                    m_recordSystem?.RecordStageArrived(m_lastStageId);
                }
                else
                {
                    if (cell.AreaId > 0)
                    {
                        m_lastStageId = cell.AreaId;
                    }
                    m_targetStageId = 0;
                    OnStageChanged?.Invoke(m_lastStageId);
                }
            };
        }

        public void Tick(float dt)
        {
            WorldVoyageConfig cfg = ResolveVoyageConfig();

            if (Pathfinder.IsSearching)
            {
                StepPendingPathfind(cfg);
            }

            VoyageEngine.Tick(dt, GridDomain, cfg);
        }

        public void MoveToWorldPosition(Vector2 targetWorldPos, int targetStageId = 0)
        {
            // 입항 감속 중·중단 감속 중·경로 탐색 중에는 목적지 변경 무시 (FSD FR-07, NFR-02, TDD D-04·D-05)
            if (CurrentState == VoyageState.Arriving || CurrentState == VoyageState.Stopping || Pathfinder.IsSearching)
            {
                return;
            }

            Vector2Int startCell = GridDomain.WorldToCell(VoyageEngine.CurrentLogicalPosition);
            Vector2Int targetCell = GridDomain.WorldToCell(targetWorldPos);

            if (!Pathfinder.BeginFindPath(startCell, targetCell, GridDomain, AccessPolicy, out MoveRejectInfo rejectInfo))
            {
                if (rejectInfo.Reason != MoveRejectReason.SameLocation && rejectInfo.Reason != MoveRejectReason.Busy)
                {
                    OnMoveRejected?.Invoke(rejectInfo);
                }
                return;
            }

            m_pendingTargetStageId = targetStageId;
            StepPendingPathfind(ResolveVoyageConfig());
        }

        private void StepPendingPathfind(WorldVoyageConfig cfg)
        {
            PathfindStatus status = Pathfinder.StepFindPath(cfg.PathfindNodeBudgetPerTick, out List<Vector2Int> path, out MoveRejectInfo rejectInfo);
            if (status == PathfindStatus.InProgress)
            {
                return;
            }

            int targetStageId = m_pendingTargetStageId;
            m_pendingTargetStageId = 0;

            if (status != PathfindStatus.Succeeded || path == null || path.Count == 0)
            {
                if (rejectInfo.Reason != MoveRejectReason.None)
                {
                    OnMoveRejected?.Invoke(rejectInfo);
                }
                return;
            }

            if (targetStageId == 0 && GridDomain.TryGetCell(path[path.Count - 1], out var destCell))
            {
                targetStageId = destCell.PortId > 0 ? destCell.PortId : (destCell.AreaId > 0 ? destCell.AreaId : m_lastStageId);
            }

            if (VoyageEngine.StartVoyage(path, GridDomain, cfg))
            {
                m_targetStageId = targetStageId;
                OnTravelStarted?.Invoke(targetStageId, VoyageEngine.TotalTravelTime);
            }
        }

        public void MoveToStage(int targetStageId)
        {
            var targetStage = DataManager.GetData<StageData>(targetStageId);
            if (targetStage != null)
            {
                MoveToWorldPosition(targetStage.MapPosition, targetStageId);
            }
        }

        public void CancelTravel()
        {
            if (Pathfinder.IsSearching)
            {
                Pathfinder.CancelFindPath();
                m_pendingTargetStageId = 0;
            }

            // 출항 중(Departing)과 항해 중(Traveling) 모두 중단 허용 (FSD FR-06, TDD D-04)
            if (CurrentState == VoyageState.Departing || CurrentState == VoyageState.Traveling)
            {
                if (VoyageEngine.CancelVoyage(ResolveVoyageConfig()))
                {
                    OnTravelCanceled?.Invoke();
                }
            }
        }

        // =========================================================================
        // 레거시 StageWorldView 호환용 스텁 메서드 (점진적 전환용)
        // =========================================================================
        public void SyncSpeed(float speed) { }
        public void SequenceComplete_Departure() { }
        public void SequenceComplete_Arrival() { }
        public void SequenceComplete_Stop() { }

        // =========================================================================
        // 맵 텍스처 안전 로더 & 2픽셀 육각형 그리드 + 사각형 해역 빌더
        // =========================================================================
        public WorldGridMaskAsset ResolveGridMaskAsset()
        {
            if (m_gridMaskAsset != null && m_gridMaskAsset.IsValid)
                return m_gridMaskAsset;

            m_gridMaskAsset = Resources.Load<WorldGridMaskAsset>(DEFAULT_GRID_MASK_RESOURCE_NAME);
            if (m_gridMaskAsset != null && m_gridMaskAsset.IsValid)
                return m_gridMaskAsset;

#if UNITY_EDITOR
            m_gridMaskAsset = UnityEditor.AssetDatabase.LoadAssetAtPath<WorldGridMaskAsset>(DEFAULT_GRID_MASK_ASSET_PATH);
#endif
            return m_gridMaskAsset;
        }

        public WorldAreaHexMapAsset ResolveAreaHexMapAsset()
        {
            if (m_areaHexMapAsset != null && m_areaHexMapAsset.IsValid)
                return m_areaHexMapAsset;

            m_areaHexMapAsset = Resources.Load<WorldAreaHexMapAsset>(DEFAULT_AREA_HEX_MAP_RESOURCE_NAME);
            if (m_areaHexMapAsset != null && m_areaHexMapAsset.IsValid)
                return m_areaHexMapAsset;

#if UNITY_EDITOR
            m_areaHexMapAsset = UnityEditor.AssetDatabase.LoadAssetAtPath<WorldAreaHexMapAsset>(DEFAULT_AREA_HEX_MAP_ASSET_PATH);
#endif
            return m_areaHexMapAsset;
        }

        public Texture2D ResolveMapTexture()
        {
            if (m_mapTexture != null) return m_mapTexture;

            m_mapTexture = Resources.Load<Texture2D>("Map_01");
            if (m_mapTexture != null) return m_mapTexture;

            // 씬 내 WorldMapUIView 또는 UI Image 컴포넌트에 연결된 Map_01 스프라이트에서 텍스처 추출
            var images = UnityEngine.Object.FindObjectsByType<Image>(FindObjectsInactive.Include);
            for (int i = 0; i < images.Length; i++)
            {
                var sp = images[i] != null ? images[i].sprite : null;
                if (sp != null && sp.texture != null && sp.texture.name.Contains("Map_01"))
                {
                    m_mapTexture = sp.texture;
                    return m_mapTexture;
                }
            }

#if UNITY_EDITOR
            m_mapTexture = UnityEditor.AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/Resource/UI_Sprite/Map/Map_01.png");
#endif
            return m_mapTexture;
        }

        private void SyncStageAreaRectsFromSceneView()
        {
            var views = UnityEngine.Object.FindObjectsByType<WorldMapUIView>(FindObjectsInactive.Include);
            for (int i = 0; i < views.Length; i++)
            {
                if (views[i] != null && views[i].StageAreaRects != null && views[i].StageAreaRects.Count > 0)
                {
                    m_stageAreaRects = new List<StageAreaRectConfig>(views[i].StageAreaRects);
                    break;
                }
            }
        }

        public static void PopulateDefaultStageAreaRects(ref List<StageAreaRectConfig> targetList, IReadOnlyList<StageData> allStages)
        {
            if (targetList == null)
            {
                targetList = new List<StageAreaRectConfig>();
            }

            int[] defaultIds = { 600001, 600002, 600003, 600004, 600005, 600006, 600007, 600008, 600009, 600010 };
            string[] defaultNames =
            {
                "푸른 하천1 (600001)", "갯벌 연안1 (600002)", "냉수대 앞바다1 (600003)",
                "푸른 하천2 (600004)", "갯벌 연안2 (600005)", "냉수대 앞바다2 (600006)",
                "푸른 하천3 (600007)", "갯벌 연안3 (600008)", "냉수대 앞바다3 (600009)",
                "냉수대 앞바다4 (600010)"
            };

            for (int i = 0; i < defaultIds.Length; i++)
            {
                int id = defaultIds[i];
                bool exists = false;
                for (int j = 0; j < targetList.Count; j++)
                {
                    if (targetList[j] != null && targetList[j].m_stageId == id)
                    {
                        if (string.IsNullOrEmpty(targetList[j].m_stageName))
                            targetList[j].m_stageName = defaultNames[i];
                        if (targetList[j].m_portRadius <= 12f)
                            targetList[j].m_portRadius = 28f;
                        exists = true;
                        break;
                    }
                }

                if (!exists)
                {
                    targetList.Add(new StageAreaRectConfig
                    {
                        m_stageId = id,
                        m_stageName = defaultNames[i],
                        m_portRadius = 28f
                    });
                }
            }

            if (allStages != null)
            {
                for (int i = 0; i < allStages.Count; i++)
                {
                    var st = allStages[i];
                    if (st == null) continue;
                    bool found = false;
                    for (int j = 0; j < targetList.Count; j++)
                    {
                        if (targetList[j].m_stageId == st.ID)
                        {
                            targetList[j].m_stageName = $"{st.Name} ({st.ID})";
                            found = true;
                            break;
                        }
                    }

                    // 추후 시트에 신규 스테이지가 추가되더라도 누락 없이 자동 등록
                    if (!found)
                    {
                        targetList.Add(new StageAreaRectConfig
                        {
                            m_stageId = st.ID,
                            m_stageName = $"{st.Name} ({st.ID})",
                            m_portRadius = 28f
                        });
                    }
                }
            }
        }

        public static Vector2 GetDefaultStageMapPosition(int stageId)
        {
            return stageId switch
            {
                600001 => new Vector2(125f, 125f),
                600002 => new Vector2(-225f, -175f),
                600003 => new Vector2(225f, 200f),
                600004 => new Vector2(0f, 0f),
                600005 => new Vector2(-400f, 225f),
                600006 => new Vector2(525f, 175f),
                600007 => new Vector2(-150f, 0f),
                600008 => new Vector2(-500f, -200f),
                600009 => new Vector2(125f, -150f),
                600010 => new Vector2(375f, -200f),
                _ => Vector2.zero
            };
        }

        private void BuildGridFromMaskAsset(WorldGridMaskAsset maskAsset)
        {
            int targetStep = Mathf.Max(1, m_pixelsPerGrid); // 런타임 A* 목표 해상도 (기본 2픽셀 초고속 육각 그리드)
            int maskStep = Mathf.Max(1, maskAsset.PixelsPerGrid);
            int downsample = (maskStep < targetStep) ? (targetStep / maskStep) : 1;

            int width = maskAsset.GridWidth / downsample;
            int height = maskAsset.GridHeight / downsample;
            float mapW = maskAsset.MapWidth > 0f ? maskAsset.MapWidth : MAP_WIDTH;
            float mapH = maskAsset.MapHeight > 0f ? maskAsset.MapHeight : MAP_HEIGHT;
            float cellSize = mapW / width;
            Vector2 origin = new Vector2(-mapW * 0.5f, -mapH * 0.5f);

            var cellData = new WorldCellData[width, height];

            WorldAreaHexMapAsset areaHexMap = ResolveAreaHexMapAsset();
            bool hasAreaHexMap = (areaHexMap != null && areaHexMap.IsValid);

            int stageCount = m_stageAreaRects.Count;
            int[] stageIds = new int[stageCount];
            Vector2[] portPositions = new Vector2[stageCount];
            float[] portRadiiSq = new float[stageCount];

            for (int i = 0; i < stageCount; i++)
            {
                var cfg = m_stageAreaRects[i];
                stageIds[i] = cfg.m_stageId;
                StageData st = DataManager.GetData<StageData>(cfg.m_stageId);
                Vector2 basePos = st != null ? st.MapPosition : GetDefaultStageMapPosition(cfg.m_stageId);
                portPositions[i] = basePos;
                float configuredPortRadius = hasAreaHexMap ? areaHexMap.GetPortRadius(cfg.m_stageId, cfg.m_portRadius) : cfg.m_portRadius;
                float pr = Mathf.Max(cellSize * 2f, configuredPortRadius);
                portRadiiSq[i] = pr * pr;
            }

            const float FALLBACK_AREA_RADIUS_SQ = 160f * 160f;

            int waterCellCount = 0;
            int maskW = maskAsset.GridWidth;
            int maskH = maskAsset.GridHeight;

            for (int y = 0; y < height; y++)
            {
                float hexRowWorldOffset = ((y & 1) == 1) ? 0.5f * cellSize : 0f;
                int hexRowMaskOffset = ((y & 1) == 1) ? (downsample >> 1) : 0;
                float cellWorldY = origin.y + (y + 0.5f) * cellSize;

                for (int x = 0; x < width; x++)
                {
                    bool isWater;
                    if (downsample <= 1)
                    {
                        isWater = maskAsset.GetNavigable(x, y);
                    }
                    else
                    {
                        int waterPx = 0;
                        int totalPx = downsample * downsample;
                        int baseMx = x * downsample + hexRowMaskOffset;
                        int baseMy = y * downsample;

                        for (int dy = 0; dy < downsample; dy++)
                        {
                            int my = Mathf.Clamp(baseMy + dy, 0, maskH - 1);
                            for (int dx = 0; dx < downsample; dx++)
                            {
                                int mx = Mathf.Clamp(baseMx + dx, 0, maskW - 1);
                                if (maskAsset.GetNavigable(mx, my))
                                    waterPx++;
                            }
                        }

                        isWater = (waterPx * 2 > totalPx);
                    }

                    if (isWater) waterCellCount++;

                    float cellWorldX = origin.x + (x + 0.5f) * cellSize + hexRowWorldOffset;
                    Vector2 cellWorldPos = new Vector2(cellWorldX, cellWorldY);

                    int resolvedAreaId = hasAreaHexMap ? areaHexMap.GetAreaIdAtWorldPos(cellWorldPos) : 0;
                    int portId = 0;
                    float bestFallbackDistSq = float.MaxValue;
                    float bestPortDistSq = float.MaxValue;

                    for (int s = 0; s < stageCount; s++)
                    {
                        Vector2 basePos = portPositions[s];
                        float pdx = cellWorldPos.x - basePos.x;
                        float pdy = cellWorldPos.y - basePos.y;
                        float distSq = pdx * pdx + pdy * pdy;

                        if (!hasAreaHexMap && distSq <= FALLBACK_AREA_RADIUS_SQ && distSq < bestFallbackDistSq)
                        {
                            bestFallbackDistSq = distSq;
                            resolvedAreaId = stageIds[s];
                        }

                        if (distSq <= portRadiiSq[s] && distSq < bestPortDistSq)
                        {
                            bestPortDistSq = distSq;
                            portId = stageIds[s];
                        }
                    }

                    if (portId > 0 && resolvedAreaId == 0)
                    {
                        resolvedAreaId = portId;
                    }

                    EnvironmentType env = (portId > 0) ? EnvironmentType.Port : EnvironmentType.Ocean;
                    cellData[x, y] = new WorldCellData((short)x, (short)y, isWater, resolvedAreaId, env, portId);
                }
            }

            GridDomain.Initialize(width, height, cellSize, origin, cellData, m_lastStageId);
            string areaSource = hasAreaHexMap ? $"육각 해역 에셋('{areaHexMap.name}')" : "기본 반경 폴백";
            Debug.Log($"[StageSystem] 🎨 에디터 마스크 에셋('{maskAsset.name}', {maskW}x{maskH}) + {areaSource} → {width}x{height} 2px 그리드 로드 완료! (물 셀: {waterCellCount:N0}개)");
        }

        private void BuildGridFromTexture(Texture2D tex)
        {
            int step = Mathf.Max(1, m_pixelsPerGrid); // 기본 2픽셀
            int width = tex.width / step;             // 2048 / 2 = 1024
            int height = tex.height / step;           // 1024 / 2 = 512
            float cellSize = MAP_WIDTH / width;       // 2.0 월드 유닛
            Vector2 origin = new Vector2(-MAP_WIDTH * 0.5f, -MAP_HEIGHT * 0.5f);

            Color32[] pixels = tex.GetPixels32();
            int texWidth = tex.width;
            int texHeight = tex.height;

            var cellData = new WorldCellData[width, height];

            WorldAreaHexMapAsset areaHexMap = ResolveAreaHexMapAsset();
            bool hasAreaHexMap = (areaHexMap != null && areaHexMap.IsValid);

            int stageCount = m_stageAreaRects.Count;
            int[] stageIds = new int[stageCount];
            Vector2[] portPositions = new Vector2[stageCount];
            float[] portRadiiSq = new float[stageCount];

            for (int i = 0; i < stageCount; i++)
            {
                var cfg = m_stageAreaRects[i];
                stageIds[i] = cfg.m_stageId;
                StageData st = DataManager.GetData<StageData>(cfg.m_stageId);
                Vector2 basePos = st != null ? st.MapPosition : GetDefaultStageMapPosition(cfg.m_stageId);
                portPositions[i] = basePos;
                float configuredPortRadius = hasAreaHexMap ? areaHexMap.GetPortRadius(cfg.m_stageId, cfg.m_portRadius) : cfg.m_portRadius;
                float pr = Mathf.Max(cellSize * 2f, configuredPortRadius);
                portRadiiSq[i] = pr * pr;
            }

            const float FALLBACK_AREA_RADIUS_SQ = 160f * 160f;

            int waterCellCount = 0;

            for (int y = 0; y < height; y++)
            {
                float hexRowWorldOffset = ((y & 1) == 1) ? 0.5f * cellSize : 0f;
                int hexRowPixelOffset = ((y & 1) == 1) ? (step >> 1) : 0;
                float cellWorldY = origin.y + (y + 0.5f) * cellSize;

                for (int x = 0; x < width; x++)
                {
                    bool isWater = EvaluateHexCellWater(pixels, texWidth, texHeight, x * step + hexRowPixelOffset, y * step, step);
                    if (isWater) waterCellCount++;

                    float cellWorldX = origin.x + (x + 0.5f) * cellSize + hexRowWorldOffset;
                    Vector2 cellWorldPos = new Vector2(cellWorldX, cellWorldY);

                    int resolvedAreaId = hasAreaHexMap ? areaHexMap.GetAreaIdAtWorldPos(cellWorldPos) : 0;
                    int portId = 0;
                    float bestFallbackDistSq = float.MaxValue;
                    float bestPortDistSq = float.MaxValue;

                    for (int s = 0; s < stageCount; s++)
                    {
                        Vector2 basePos = portPositions[s];
                        float pdx = cellWorldPos.x - basePos.x;
                        float pdy = cellWorldPos.y - basePos.y;
                        float distSq = pdx * pdx + pdy * pdy;

                        if (!hasAreaHexMap && distSq <= FALLBACK_AREA_RADIUS_SQ && distSq < bestFallbackDistSq)
                        {
                            bestFallbackDistSq = distSq;
                            resolvedAreaId = stageIds[s];
                        }

                        if (distSq <= portRadiiSq[s] && distSq < bestPortDistSq)
                        {
                            bestPortDistSq = distSq;
                            portId = stageIds[s];
                        }
                    }

                    if (portId > 0 && resolvedAreaId == 0)
                    {
                        resolvedAreaId = portId;
                    }

                    EnvironmentType env = (portId > 0) ? EnvironmentType.Port : EnvironmentType.Ocean;
                    cellData[x, y] = new WorldCellData((short)x, (short)y, isWater, resolvedAreaId, env, portId);
                }
            }

            GridDomain.Initialize(width, height, cellSize, origin, cellData, m_lastStageId);
            string areaSource = hasAreaHexMap ? $"육각 해역 에셋('{areaHexMap.name}')" : "기본 반경 폴백";
            Debug.Log($"[StageSystem] 🐝 2픽셀 육각형(Hex) 월드 그리드 초기화 완료 ({areaSource}): {width}x{height} (셀 크기: {cellSize:F1}px, 물 셀: {waterCellCount:N0}개)");
        }

        /// <summary>
        /// 2x2 (또는 step x step) 픽셀 영역의 물/육지 여부를 판정합니다.
        /// - 물 픽셀이 50%를 초과하면(예: 4픽셀 중 3~4개) 물(true)로 판정
        /// - 물 픽셀이 50% 미만이면(예: 4픽셀 중 0~1개) 땅(false)으로 판정
        /// - 정확히 5:5 동률(예: 4픽셀 중 2:2)일 때는 해안선 침범 방지를 위해 기본적으로 땅(false)으로 판정하되,
        ///   좁은 강줄기 중심부가 끊기지 않도록 정중앙 픽셀이 뚜렷한 물 색상일 때만 물(true)로 인정합니다.
        /// </summary>
        public static bool EvaluateHexCellWater(Color32[] pixels, int texWidth, int texHeight, int basePx, int basePy, int step)
        {
            int waterCount = 0;
            int totalCount = 0;
            int blueMarginSum = 0;

            for (int dy = 0; dy < step; dy++)
            {
                int py = Mathf.Clamp(basePy + dy, 0, texHeight - 1);
                int rowIndex = py * texWidth;

                for (int dx = 0; dx < step; dx++)
                {
                    int px = Mathf.Clamp(basePx + dx, 0, texWidth - 1);
                    Color32 c = pixels[rowIndex + px];

                    // 기존 b > r + 0.15f (255 기준 약 +38)와 동일한 기준의 연속 물 점수
                    int margin = (int)c.b - ((int)c.r + 38);
                    blueMarginSum += margin;
                    totalCount++;

                    if (margin > 0)
                    {
                        waterCount++;
                    }
                }
            }

            // 1) 과반수 초과 (예: 2x2에서 3픽셀 이상 물) -> 확실한 물
            if (waterCount * 2 > totalCount)
                return true;

            // 2) 과반수 미달 (예: 2x2에서 1픽셀 이하 물) -> 확실한 땅
            if (waterCount * 2 < totalCount)
                return false;

            // 3) 정확히 5:5 동률 (예: 2x2에서 물 2픽셀 : 땅 2픽셀)
            // 해안선 침범을 막기 위해 기본적으로 땅(false)으로 처리하되,
            // 정중앙 픽셀의 푸른 물 농도와 블록 전체 평균이 충분히 높을 때(좁은 강줄기 중심)만 물로 허용
            int centerPx = Mathf.Clamp(basePx + (step >> 1), 0, texWidth - 1);
            int centerPy = Mathf.Clamp(basePy + (step >> 1), 0, texHeight - 1);
            Color32 centerColor = pixels[centerPy * texWidth + centerPx];
            int centerMargin = (int)centerColor.b - ((int)centerColor.r + 48);

            return (centerMargin > 0) && (blueMarginSum > totalCount * 6);
        }

        private void BuildDefaultGrid()
        {
            int step = Mathf.Max(1, m_pixelsPerGrid);
            int width = Mathf.RoundToInt(MAP_WIDTH) / step;
            int height = Mathf.RoundToInt(MAP_HEIGHT) / step;
            float cellSize = step;
            Vector2 origin = new Vector2(-MAP_WIDTH * 0.5f, -MAP_HEIGHT * 0.5f);
            var cellData = new WorldCellData[width, height];

            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    cellData[x, y] = new WorldCellData((short)x, (short)y, true, 600001, EnvironmentType.Ocean);
                }
            }
            GridDomain.Initialize(width, height, cellSize, origin, cellData, 600001);
        }

        public object CaptureState()
        {
            var cell = VoyageEngine.CurrentCell;
            int areaId = cell.AreaId > 0 ? cell.AreaId : m_lastStageId;
            return new StageSaveData
            {
                currentStageDataId = areaId,
                savedPosX = VoyageEngine.CurrentLogicalPosition.x,
                savedPosY = VoyageEngine.CurrentLogicalPosition.y,
                hasCellCoord = true,
                lastCellX = cell.X,
                lastCellY = cell.Y,
                lastAreaId = areaId,
                lastPortId = cell.PortId
            };
        }

        public void RestoreState(object state)
        {
            if (state is StageSaveData saveData)
            {
                WorldVoyageConfig cfg = ResolveVoyageConfig();
                int fallbackStageId = cfg.DefaultStartStageId;
                m_lastStageId = saveData.lastAreaId > 0
                    ? saveData.lastAreaId
                    : (saveData.currentStageDataId > 0 ? saveData.currentStageDataId : fallbackStageId);

                // 1순위: 신규 셀 좌표 기반 복원 (항해 중 종료 포함, 유효 수면 검증, FSD FR-12)
                if (saveData.hasCellCoord && GridDomain.TryGetCell(new Vector2Int(saveData.lastCellX, saveData.lastCellY), out var savedCell) && savedCell.IsNavigable)
                {
                    m_restoredPosition = GridDomain.CellToWorld(new Vector2Int(savedCell.X, savedCell.Y));
                    m_hasRestoredPosition = true;
                    VoyageEngine.SetInitialPosition(m_restoredPosition, GridDomain);
                    return;
                }

                // 2순위: 기존 연속 좌표 저장분 복원
                if (saveData.savedPosX != 0f || saveData.savedPosY != 0f)
                {
                    Vector2 pos = new Vector2(saveData.savedPosX, saveData.savedPosY);
                    Vector2Int coord = GridDomain.WorldToCell(pos);
                    if (GridDomain.IsWalkable(coord))
                    {
                        m_restoredPosition = pos;
                        m_hasRestoredPosition = true;
                        VoyageEngine.SetInitialPosition(m_restoredPosition, GridDomain);
                        return;
                    }
                }

                // 3순위(구버전 폴백): currentStageDataId 또는 DefaultStartStageId 기본 시작 위치 복원
                var stage = DataManager?.GetData<StageData>(m_lastStageId) ?? DataManager?.GetData<StageData>(fallbackStageId);
                Vector2 fallbackPos = stage != null ? stage.MapPosition : Vector2.zero;
                m_restoredPosition = fallbackPos;
                m_hasRestoredPosition = true;
                VoyageEngine.SetInitialPosition(fallbackPos, GridDomain);
            }
        }
    }

    [Serializable]
    public class StageSaveData
    {
        public int currentStageDataId;
        public float savedPosX;
        public float savedPosY;
        public bool hasCellCoord;
        public int lastCellX;
        public int lastCellY;
        public int lastAreaId;
        public int lastPortId;
    }
}
