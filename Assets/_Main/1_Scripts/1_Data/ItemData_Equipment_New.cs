using UnityEngine;

namespace DesktopCompanion.Data
{
    /// <summary>장비의 정적 정의(부위·주스탯 범위·강화 비용).</summary>
    [CreateAssetMenu(menuName = "DesktopCompanion/Item/Equipment New")]
    public class ItemData_Equipment_New : ItemData
    {
        // ※ 현재 강화 단계는 개체별 상태 → Entity_Equipment_New.UpgradeLevel 소관.
        [SerializeField] private EquipmentMountingArea m_mountingArea;
        [SerializeField] private UpgradeStep[] m_upgradeSteps;     // [0]=1강 … [n-1]=n강

        [SerializeField] private MainStatKind m_mainStat;
        [SerializeField] private float m_mainMin;
        [SerializeField] private float m_mainMax;

        public MainStatKind MainStat => m_mainStat;
        public float MainMin => m_mainMin;
        public float MainMax => m_mainMax;

        public EquipmentMountingArea MountingArea => m_mountingArea;
        public int MaxUpgradeLevel => m_upgradeSteps != null ? m_upgradeSteps.Length : 0;

        /// <summary>다음 단계(currentLevel+1)로 올리는 비용. 최대 단계면 null.</summary>
        public UpgradeStep GetNextUpgradeStep(int currentLevel)
        {
            if (m_upgradeSteps == null || currentLevel >= m_upgradeSteps.Length)
            {
                return null;
            }
            return m_upgradeSteps[currentLevel];
        }
    }
}
