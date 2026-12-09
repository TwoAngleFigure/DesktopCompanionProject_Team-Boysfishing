using UnityEngine;

namespace DesktopCompanion.Data
{
    /// <summary>보조옵션 정의 한 행. ID/이름은 GameData, 수치는 실제 증가량 또는 퍼센트 포인트다.</summary>
    public sealed class EquipmentOptionPool : GameData
    {
        [SerializeField] private PlayerStat_New m_stat;
        [SerializeField] private ModifierOperation_New m_operation;
        [SerializeField] private float m_min;
        [SerializeField] private float m_max;
        [SerializeField] private EquipmentMountingArea[] m_mountingAreas;
        [SerializeField] private int m_weight;

        public PlayerStat_New Stat => m_stat;
        public ModifierOperation_New Operation => m_operation;
        public float Min => m_min;
        public float Max => m_max;
        public EquipmentMountingArea[] MountingAreas => m_mountingAreas ?? System.Array.Empty<EquipmentMountingArea>();
        public int Weight => m_weight;
    }
}
