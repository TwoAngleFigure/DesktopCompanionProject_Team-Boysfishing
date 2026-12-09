using UnityEngine;

namespace DesktopCompanion.Data
{
    [CreateAssetMenu(menuName = "DesktopCompanion/Equipment Common Settings")]
    public sealed class EquipmentCommonSettings : ScriptableObject
    {
        public const string ResourceName = "EquipmentCommonSettings";
        [SerializeField, Min(0)] private int m_normalWeight = 5;
        [SerializeField, Min(0)] private int m_uncommonWeight = 4;
        [SerializeField, Min(0)] private int m_rareWeight = 3;
        [SerializeField, Min(0)] private int m_epicWeight = 2;
        [SerializeField, Min(0)] private int m_legendaryWeight = 1;

        public static EquipmentCommonSettings Load() => Resources.Load<EquipmentCommonSettings>(ResourceName);
        public int Weight(ItemRarity rarity) => rarity switch
        {
            ItemRarity.Normal => m_normalWeight, ItemRarity.Uncommon => m_uncommonWeight,
            ItemRarity.Rare => m_rareWeight, ItemRarity.Epic => m_epicWeight,
            ItemRarity.Legendary => m_legendaryWeight, _ => 0
        };
        public static int WeightOrDefault(EquipmentCommonSettings settings, ItemRarity rarity) => settings != null
            ? settings.Weight(rarity) : rarity switch
            {
                ItemRarity.Normal => 5, ItemRarity.Uncommon => 4, ItemRarity.Rare => 3,
                ItemRarity.Epic => 2, ItemRarity.Legendary => 1, _ => 0
            };
    }
}
