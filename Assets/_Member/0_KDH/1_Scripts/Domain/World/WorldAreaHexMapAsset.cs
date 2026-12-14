using System;
using System.Collections.Generic;
using UnityEngine;

namespace DesktopCompanion.Domain.World
{
    /// <summary>
    /// 에디터 툴(World Area Painter)에서 스테이지별로 커스터마이징한 표시 색상 및 항구 반경(Port Radius) 저장 구조체
    /// </summary>
    [Serializable]
    public class StageAreaStyleEntry
    {
        public int m_stageId;
        public Color m_color = new Color(0.2f, 0.78f, 1f, 1f);
        public float m_portRadius = 28f;
    }

    /// <summary>
    /// 문명(Civilization) 스타일의 월드맵 전체 정육각형(Pointy-Top Odd-R) 지역(해역) 타일맵 데이터를
    /// 저장하는 초경량 ScriptableObject 에셋입니다.
    /// 각 육각 타일은 하나의 명확한 StageId(0 = 공해/미지정)를 가지므로 교집합 충돌이 원천 차단됩니다.
    /// </summary>
    [CreateAssetMenu(fileName = "WorldAreaHexMap_01", menuName = "DesktopCompanion/World/World Area Hex Map Asset")]
    public class WorldAreaHexMapAsset : ScriptableObject
    {
        private const float SQRT3 = 1.7320508f;

        [Header("육각형 타일맵 메타데이터")]
        [SerializeField] private float m_mapWidth = 2048f;
        [SerializeField] private float m_mapHeight = 1024f;
        [SerializeField] private float m_hexWidth = 32f; // Pointy-Top 정육각형의 좌우 폭 (픽셀)
        [SerializeField] private int m_cols = 0;
        [SerializeField] private int m_rows = 0;

        [Header("에디터 참조용 원본 지도 텍스처 (선택)")]
        [SerializeField] private Texture2D m_referenceMapTexture;

        [Header("스테이지별 색상 및 항구 반경(Port Radius) 설정")]
        [SerializeField] private List<StageAreaStyleEntry> m_stageStyles = new List<StageAreaStyleEntry>();

        // 각 육각 타일이 소속된 StageId (0 = 공해/미지정, 600001~ = 해당 스테이지 해역)
        [HideInInspector]
        [SerializeField] private int[] m_areaIds;

        public float MapWidth => m_mapWidth;
        public float MapHeight => m_mapHeight;
        public float HexWidth => m_hexWidth;
        public float CircumRadius => m_hexWidth / SQRT3;
        public float RowSpacing => 1.5f * CircumRadius;
        public int Cols => m_cols;
        public int Rows => m_rows;
        public int TotalHexCount => m_cols * m_rows;

        public Texture2D ReferenceMapTexture
        {
            get => m_referenceMapTexture;
            set => m_referenceMapTexture = value;
        }

        public bool IsValid =>
            m_cols > 0 && m_rows > 0 && m_hexWidth > 1f &&
            m_areaIds != null && m_areaIds.Length == m_cols * m_rows;

        /// <summary>
        /// 맵 크기와 육각 타일 폭(hexWidth)에 맞춰 전체 정육각형 타일 배열을 초기화합니다.
        /// </summary>
        public void Allocate(float mapWidth, float mapHeight, float hexWidth)
        {
            m_mapWidth = Mathf.Max(64f, mapWidth);
            m_mapHeight = Mathf.Max(64f, mapHeight);
            m_hexWidth = Mathf.Clamp(hexWidth, 8f, 256f);

            float rowSpacing = RowSpacing;
            // 홀수 줄 오프셋과 상하 뾰족한 모서리까지 맵 전체를 빈틈없이 덮도록 여유 1칸 포함
            m_cols = Mathf.CeilToInt(m_mapWidth / m_hexWidth) + 1;
            m_rows = Mathf.CeilToInt(m_mapHeight / rowSpacing) + 1;
            m_areaIds = new int[m_cols * m_rows];
        }

        /// <summary>
        /// 육각 타일 (col, row)의 정중앙 월드 좌표를 반환합니다.
        /// </summary>
        public Vector2 HexToWorld(int col, int row)
        {
            float originX = -m_mapWidth * 0.5f;
            float originY = -m_mapHeight * 0.5f;
            float rowOffset = ((row & 1) == 1) ? (0.5f * m_hexWidth) : 0f;

            float wx = originX + col * m_hexWidth + rowOffset;
            float wy = originY + row * RowSpacing;
            return new Vector2(wx, wy);
        }

        /// <summary>
        /// 월드 좌표(worldPos)가 속하는 정확한 정육각형 타일 (col, row)을 O(1)로 반환합니다.
        /// </summary>
        public Vector2Int WorldToHex(Vector2 worldPos)
        {
            if (!IsValid) return Vector2Int.zero;

            float originX = -m_mapWidth * 0.5f;
            float originY = -m_mapHeight * 0.5f;
            float rowSpacing = RowSpacing;

            int approxRow = Mathf.Clamp(Mathf.RoundToInt((worldPos.y - originY) / rowSpacing), 0, m_rows - 1);
            int minR = Mathf.Max(0, approxRow - 1);
            int maxR = Mathf.Min(m_rows - 1, approxRow + 1);

            Vector2Int bestHex = Vector2Int.zero;
            float bestDistSq = float.MaxValue;

            for (int r = minR; r <= maxR; r++)
            {
                float rowOffset = ((r & 1) == 1) ? (0.5f * m_hexWidth) : 0f;
                int approxCol = Mathf.Clamp(Mathf.RoundToInt((worldPos.x - originX - rowOffset) / m_hexWidth), 0, m_cols - 1);
                int minC = Mathf.Max(0, approxCol - 1);
                int maxC = Mathf.Min(m_cols - 1, approxCol + 1);

                for (int c = minC; c <= maxC; c++)
                {
                    Vector2 center = HexToWorld(c, r);
                    float dx = worldPos.x - center.x;
                    float dy = worldPos.y - center.y;
                    float dSq = dx * dx + dy * dy;
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        bestHex = new Vector2Int(c, r);
                    }
                }
            }

            return bestHex;
        }

        /// <summary>
        /// 두 Odd-R 육각 타일 사이의 육각형 격자 거리(칸 수)를 반환합니다.
        /// </summary>
        public static int HexDistance(Vector2Int a, Vector2Int b)
        {
            int aq = a.x - ((a.y - (a.y & 1)) >> 1);
            int ar = a.y;
            int bq = b.x - ((b.y - (b.y & 1)) >> 1);
            int br = b.y;

            int dq = aq - bq;
            int dr = ar - br;
            int ds = -dq - dr;
            return (Mathf.Abs(dq) + Mathf.Abs(dr) + Mathf.Abs(ds)) >> 1;
        }

        public int GetAreaId(int col, int row)
        {
            if (!IsValid || col < 0 || col >= m_cols || row < 0 || row >= m_rows)
                return 0;
            return m_areaIds[row * m_cols + col];
        }

        public bool SetAreaId(int col, int row, int stageId)
        {
            if (!IsValid || col < 0 || col >= m_cols || row < 0 || row >= m_rows)
                return false;

            int idx = row * m_cols + col;
            if (m_areaIds[idx] == stageId)
                return false;

            m_areaIds[idx] = stageId;
            return true;
        }

        /// <summary>
        /// 특정 월드 좌표가 속한 해역의 StageId(0이면 공해)를 O(1)로 조회합니다.
        /// </summary>
        public int GetAreaIdAtWorldPos(Vector2 worldPos)
        {
            if (!IsValid) return 0;
            Vector2Int hex = WorldToHex(worldPos);
            return GetAreaId(hex.x, hex.y);
        }

        public int[] CloneAreaIds()
        {
            if (m_areaIds == null) return null;
            int[] copy = new int[m_areaIds.Length];
            Array.Copy(m_areaIds, copy, m_areaIds.Length);
            return copy;
        }

        public bool RestoreAreaIds(int[] snapshot)
        {
            if (snapshot == null || m_areaIds == null || snapshot.Length != m_areaIds.Length)
                return false;
            Array.Copy(snapshot, m_areaIds, snapshot.Length);
            return true;
        }

        private StageAreaStyleEntry FindStyleEntry(int stageId)
        {
            if (m_stageStyles == null) return null;
            for (int i = 0; i < m_stageStyles.Count; i++)
            {
                if (m_stageStyles[i] != null && m_stageStyles[i].m_stageId == stageId)
                    return m_stageStyles[i];
            }
            return null;
        }

        private StageAreaStyleEntry GetOrCreateStyleEntry(int stageId, Color defaultColor, float defaultPortRadius = 28f)
        {
            if (m_stageStyles == null) m_stageStyles = new List<StageAreaStyleEntry>();
            var entry = FindStyleEntry(stageId);
            if (entry == null)
            {
                entry = new StageAreaStyleEntry
                {
                    m_stageId = stageId,
                    m_color = defaultColor,
                    m_portRadius = defaultPortRadius
                };
                m_stageStyles.Add(entry);
            }
            return entry;
        }

        public Color GetStageColor(int stageId, Color fallbackColor)
        {
            var entry = FindStyleEntry(stageId);
            return entry != null ? entry.m_color : fallbackColor;
        }

        public bool SetStageColor(int stageId, Color newColor, float defaultPortRadius = 28f)
        {
            newColor.a = 1f;
            var entry = GetOrCreateStyleEntry(stageId, newColor, defaultPortRadius);
            if (entry.m_color == newColor) return false;
            entry.m_color = newColor;
            return true;
        }

        public float GetPortRadius(int stageId, float fallbackRadius = 28f)
        {
            var entry = FindStyleEntry(stageId);
            return (entry != null && entry.m_portRadius > 0f) ? entry.m_portRadius : fallbackRadius;
        }

        public bool SetPortRadius(int stageId, float newRadius, Color defaultColor)
        {
            float clamped = Mathf.Clamp(newRadius, 4f, 200f);
            var entry = GetOrCreateStyleEntry(stageId, defaultColor, clamped);
            if (Mathf.Approximately(entry.m_portRadius, clamped)) return false;
            entry.m_portRadius = clamped;
            return true;
        }
    }
}
