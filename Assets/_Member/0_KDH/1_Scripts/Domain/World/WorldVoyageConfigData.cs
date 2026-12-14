using System;
using UnityEngine;
using DesktopCompanion.Data;

namespace DesktopCompanion.Domain.World
{
    /// <summary>
    /// 순수 C# 도메인 엔진에서 사용하는 항해 조정값 스냅샷 (코드 기본값은 설정 데이터 누락 시 대비값)
    /// </summary>
    [Serializable]
    public struct WorldVoyageConfig
    {
        public float MaxSpeed;
        public float DepartureDuration;
        public float ArrivalDuration;
        public float StoppingDuration;
        public float ArrivalTolerance;
        public int AreaHysteresisCells;
        public int DefaultStartStageId;
        public int PathfindNodeBudgetPerTick;

        public static WorldVoyageConfig Default => new WorldVoyageConfig
        {
            MaxSpeed = 5f,
            DepartureDuration = 2f,
            ArrivalDuration = 3f,
            StoppingDuration = 1.5f,
            ArrivalTolerance = 0.001f,
            AreaHysteresisCells = 1,
            DefaultStartStageId = 600001,
            PathfindNodeBudgetPerTick = 2000
        };
    }

    /// <summary>
    /// 에디터/데이터 채널에서 밸런싱 가능한 월드 항해 설정 데이터 (TDD D-03, FSD §6)
    /// </summary>
    [CreateAssetMenu(menuName = "DesktopCompanion/World/VoyageConfig")]
    public class WorldVoyageConfigData : GameData
    {
        [Header("항해 속도 및 가감속 시간")]
        [SerializeField] private float m_maxSpeed = 5f;
        [SerializeField] private float m_departureDuration = 2f;
        [SerializeField] private float m_arrivalDuration = 3f;
        [SerializeField] private float m_stoppingDuration = 1.5f;

        [Header("판정 및 완충 설정")]
        [SerializeField] private float m_arrivalTolerance = 0.001f;
        [SerializeField] private int m_areaHysteresisCells = 1;
        [SerializeField] private int m_defaultStartStageId = 600001;
        [SerializeField] private int m_pathfindNodeBudgetPerTick = 2000;

        public float MaxSpeed => Mathf.Max(0.1f, m_maxSpeed);
        public float DepartureDuration => Mathf.Max(0f, m_departureDuration);
        public float ArrivalDuration => Mathf.Max(0f, m_arrivalDuration);
        public float StoppingDuration => Mathf.Max(0f, m_stoppingDuration);
        public float ArrivalTolerance => Mathf.Max(0.0001f, m_arrivalTolerance);
        public int AreaHysteresisCells => Mathf.Max(0, m_areaHysteresisCells);
        public int DefaultStartStageId => m_defaultStartStageId > 0 ? m_defaultStartStageId : 600001;
        public int PathfindNodeBudgetPerTick => Mathf.Max(100, m_pathfindNodeBudgetPerTick);

        public WorldVoyageConfig ToDomainConfig()
        {
            return new WorldVoyageConfig
            {
                MaxSpeed = MaxSpeed,
                DepartureDuration = DepartureDuration,
                ArrivalDuration = ArrivalDuration,
                StoppingDuration = StoppingDuration,
                ArrivalTolerance = ArrivalTolerance,
                AreaHysteresisCells = AreaHysteresisCells,
                DefaultStartStageId = DefaultStartStageId,
                PathfindNodeBudgetPerTick = PathfindNodeBudgetPerTick
            };
        }
    }
}
