using System;
using UnityEngine;

namespace DesktopCompanion.Domain.World
{
    /// <summary>
    /// 유니티 에디터 툴(World Grid Painter)에서 편집한 2픽셀 육각형 그리드의 물/육지(항해 가능 여부) 데이터를
    /// 1셀 = 1비트(약 65KB)로 초경량 압축 저장하는 ScriptableObject 에셋입니다.
    /// 런타임(StageSystem)은 이 에셋이 존재할 경우 RGB 픽셀 판정 대신 편집된 데이터를 최우선으로 로드합니다.
    /// </summary>
    [CreateAssetMenu(fileName = "WorldGridMask_01", menuName = "DesktopCompanion/World/World Grid Mask Asset")]
    public class WorldGridMaskAsset : ScriptableObject
    {
        [Header("그리드 해상도 메타데이터")]
        [SerializeField] private int m_gridWidth = 1024;
        [SerializeField] private int m_gridHeight = 512;
        [SerializeField] private int m_pixelsPerGrid = 2;
        [SerializeField] private float m_mapWidth = 2048f;
        [SerializeField] private float m_mapHeight = 1024f;

        [Header("에디터 참조용 원본 지도 텍스처 (선택)")]
        [SerializeField] private Texture2D m_referenceMapTexture;

        // 524,288셀을 1비트/셀로 압축 저장 (65,536 bytes = 약 64KB)
        // 인스펙터 렌더링 렉 방지를 위해 숨김 처리
        [HideInInspector]
        [SerializeField] private byte[] m_navigableBitMask;

        public int GridWidth => m_gridWidth;
        public int GridHeight => m_gridHeight;
        public int PixelsPerGrid => m_pixelsPerGrid;
        public float MapWidth => m_mapWidth;
        public float MapHeight => m_mapHeight;
        public Texture2D ReferenceMapTexture
        {
            get => m_referenceMapTexture;
            set => m_referenceMapTexture = value;
        }

        public int TotalCells => m_gridWidth * m_gridHeight;

        public bool IsValid
        {
            get
            {
                if (m_gridWidth <= 0 || m_gridHeight <= 0 || m_navigableBitMask == null)
                    return false;
                int requiredBytes = (m_gridWidth * m_gridHeight + 7) >> 3;
                return m_navigableBitMask.Length >= requiredBytes;
            }
        }

        /// <summary>
        /// 지정된 해상도에 맞춰 비트마스크 버퍼를 초기화합니다.
        /// </summary>
        public void Allocate(int gridWidth, int gridHeight, int pixelsPerGrid = 2, float mapWidth = 2048f, float mapHeight = 1024f)
        {
            m_gridWidth = Mathf.Max(1, gridWidth);
            m_gridHeight = Mathf.Max(1, gridHeight);
            m_pixelsPerGrid = Mathf.Max(1, pixelsPerGrid);
            m_mapWidth = Mathf.Max(1f, mapWidth);
            m_mapHeight = Mathf.Max(1f, mapHeight);

            int requiredBytes = (m_gridWidth * m_gridHeight + 7) >> 3;
            m_navigableBitMask = new byte[requiredBytes];
        }

        /// <summary>
        /// 특정 그리드 셀 (x, y)이 항해 가능한 물 타일인지 O(1) 비트 연산으로 조회합니다.
        /// </summary>
        public bool GetNavigable(int x, int y)
        {
            if (!IsValid || x < 0 || x >= m_gridWidth || y < 0 || y >= m_gridHeight)
                return false;

            int bitIndex = y * m_gridWidth + x;
            int byteIndex = bitIndex >> 3;
            int bitOffset = bitIndex & 7;
            return (m_navigableBitMask[byteIndex] & (1 << bitOffset)) != 0;
        }

        /// <summary>
        /// 특정 그리드 셀 (x, y)의 물/육지 여부를 설정합니다. 값이 실제로 바뀌었으면 true를 반환합니다.
        /// </summary>
        public bool SetNavigable(int x, int y, bool isNavigable)
        {
            if (!IsValid || x < 0 || x >= m_gridWidth || y < 0 || y >= m_gridHeight)
                return false;

            int bitIndex = y * m_gridWidth + x;
            int byteIndex = bitIndex >> 3;
            int mask = 1 << (bitIndex & 7);

            bool current = (m_navigableBitMask[byteIndex] & mask) != 0;
            if (current == isNavigable)
                return false;

            if (isNavigable)
                m_navigableBitMask[byteIndex] |= (byte)mask;
            else
                m_navigableBitMask[byteIndex] &= (byte)~mask;

            return true;
        }

        /// <summary>
        /// 현재 항해 가능한 물 셀의 총 개수를 반환합니다.
        /// </summary>
        public int CountNavigableCells()
        {
            if (!IsValid) return 0;

            int total = m_gridWidth * m_gridHeight;
            int count = 0;
            for (int i = 0; i < total; i++)
            {
                if ((m_navigableBitMask[i >> 3] & (1 << (i & 7))) != 0)
                    count++;
            }
            return count;
        }

        /// <summary>
        /// 에디터 실행 취소(Undo/Redo)용 초경량(64KB) 스냅샷 복제본을 생성합니다.
        /// </summary>
        public byte[] CloneMaskBytes()
        {
            if (m_navigableBitMask == null) return null;
            byte[] copy = new byte[m_navigableBitMask.Length];
            Buffer.BlockCopy(m_navigableBitMask, 0, copy, 0, m_navigableBitMask.Length);
            return copy;
        }

        /// <summary>
        /// 저장된 스냅샷으로 비트마스크 상태를 즉시 복원합니다.
        /// </summary>
        public bool RestoreMaskBytes(byte[] snapshot)
        {
            if (snapshot == null || m_navigableBitMask == null || snapshot.Length != m_navigableBitMask.Length)
                return false;

            Buffer.BlockCopy(snapshot, 0, m_navigableBitMask, 0, snapshot.Length);
            return true;
        }
    }
}
