using System;
using System.Collections.Generic;
using UnityEngine;

namespace DesktopCompanion.Domain.World
{
    /// <summary>
    /// 배의 항해 상태머신, 일반·단거리 비례 축소 속도 프로파일(TDD D-02),
    /// 연속 논리 이동 및 프레임 틱 연산을 총괄하는 순수 C# 도메인 항해 엔진
    /// </summary>
    public class VoyageEngine : IWorldDomainEvents
    {
        public event Action<WorldCellData> OnCellEntered;
        public event Action<int, EnvironmentType> OnAreaChanged;
        public event Action<VoyageState> OnVoyageStateChanged;
        public event Action<AnchorType, WorldCellData> OnAnchored;

        public VoyageState CurrentState { get; private set; } = VoyageState.Anchored;
        public Vector2 CurrentLogicalPosition { get; private set; }
        public WorldCellData CurrentCell { get; private set; }

        public float MaxSpeed { get; set; } = 5f;
        public float CurrentSpeed => m_currentSpeed;
        public float EffectiveMaxSpeed => m_effectiveMaxSpeed;
        public float EffectiveDepartureDuration => m_effectiveDepartTime;
        public float EffectiveArrivalDuration => m_effectiveArrivalTime;
        public bool IsShortVoyage => m_isShortVoyage;
        public float RemainingTravelTime => m_remainingTravelTime;
        public float TotalTravelTime => m_totalTravelTime;
        public float TravelProgress => (CurrentState != VoyageState.Anchored && m_totalTravelTime > 0f)
            ? Mathf.Clamp01(1f - (m_remainingTravelTime / m_totalTravelTime))
            : 0f;

        private WorldVoyageConfig m_config = WorldVoyageConfig.Default;

        private float m_currentSpeed = 0f;
        private float m_departStartSpeed = 0f;
        private float m_arrivingStartSpeed = 0f;
        private float m_stoppingStartSpeed = 0f;

        private float m_effectiveMaxSpeed = 5f;
        private float m_effectiveDepartTime = 2f;
        private float m_effectiveArrivalTime = 3f;
        private float m_effectiveStoppingTime = 1.5f;
        private bool m_isShortVoyage = false;

        private float m_stateTimer = 0f;
        private float m_remainingTravelTime = 0f;
        private float m_totalTravelTime = 0f;

        private readonly List<Vector2> m_activeWaypoints = new List<Vector2>();
        private int m_waypointIndex = 0;

        public void SetInitialPosition(Vector2 worldPos, WorldGridDomain gridDomain)
        {
            CurrentLogicalPosition = worldPos;
            if (gridDomain != null)
            {
                Vector2Int coord = gridDomain.WorldToCell(worldPos);
                if (gridDomain.TryGetCell(coord, out var cell))
                {
                    CurrentCell = cell;
                }
            }
            m_currentSpeed = 0f;
            m_remainingTravelTime = 0f;
            m_totalTravelTime = 0f;
            m_activeWaypoints.Clear();
            m_waypointIndex = 0;
            CurrentState = VoyageState.Anchored;
        }

        public void ApplyConfig(WorldVoyageConfig config)
        {
            m_config = config;
            m_config.MaxSpeed = Mathf.Max(0.1f, config.MaxSpeed);
            m_config.DepartureDuration = Mathf.Max(0f, config.DepartureDuration);
            m_config.ArrivalDuration = Mathf.Max(0f, config.ArrivalDuration);
            m_config.StoppingDuration = Mathf.Max(0f, config.StoppingDuration);
            m_config.ArrivalTolerance = Mathf.Max(0.0001f, config.ArrivalTolerance);
            MaxSpeed = m_config.MaxSpeed;
        }

        public void ConfigureTimings(float departureTime, float arrivalTime, float stoppingTime, float maxSpeed)
        {
            var cfg = m_config;
            cfg.DepartureDuration = Mathf.Max(0f, departureTime);
            cfg.ArrivalDuration = Mathf.Max(0f, arrivalTime);
            cfg.StoppingDuration = Mathf.Max(0f, stoppingTime);
            cfg.MaxSpeed = Mathf.Max(0.1f, maxSpeed);
            ApplyConfig(cfg);
        }

        /// <summary>
        /// 항해 시작 또는 출항·항해 중 목적지 즉시 변경 (TDD D-02, D-04, FSD FR-04·FR-05·FR-07·R-01)
        /// </summary>
        public bool StartVoyage(List<Vector2Int> cellPath, WorldGridDomain gridDomain)
        {
            return StartVoyage(cellPath, gridDomain, m_config);
        }

        public bool StartVoyage(List<Vector2Int> cellPath, WorldGridDomain gridDomain, WorldVoyageConfig config)
        {
            if (cellPath == null || cellPath.Count == 0 || gridDomain == null) return false;

            // 입항 감속 중 또는 중단 감속 중에는 목적지 변경 무시 (FSD FR-07, §4)
            if (CurrentState == VoyageState.Arriving || CurrentState == VoyageState.Stopping)
                return false;

            ApplyConfig(config);

            m_activeWaypoints.Clear();
            for (int i = 0; i < cellPath.Count; i++)
            {
                m_activeWaypoints.Add(gridDomain.CellToWorld(cellPath[i]));
            }
            m_waypointIndex = 0;

            float totalDistance = ComputeRemainingDistance();
            if (totalDistance <= m_config.ArrivalTolerance)
            {
                m_activeWaypoints.Clear();
                return false;
            }

            float maxSpeed = m_config.MaxSpeed;
            float departTime = m_config.DepartureDuration;
            float arrivalTime = m_config.ArrivalDuration;
            float minFullProfileDist = 0.5f * maxSpeed * (departTime + arrivalTime);

            if (CurrentState == VoyageState.Anchored)
            {
                m_departStartSpeed = 0f;
                m_currentSpeed = 0f;

                if (minFullProfileDist > 0f && totalDistance < minFullProfileDist)
                {
                    // 단거리 비례 축소 (삼각형 속도 곡선, TDD D-02)
                    float scale = Mathf.Sqrt(totalDistance / minFullProfileDist);
                    m_effectiveMaxSpeed = Mathf.Max(0.05f, maxSpeed * scale);
                    m_effectiveDepartTime = departTime * scale;
                    m_effectiveArrivalTime = arrivalTime * scale;
                    m_isShortVoyage = true;
                    m_totalTravelTime = m_effectiveDepartTime + m_effectiveArrivalTime;
                }
                else
                {
                    m_effectiveMaxSpeed = maxSpeed;
                    m_effectiveDepartTime = departTime;
                    m_effectiveArrivalTime = arrivalTime;
                    m_isShortVoyage = false;
                    float cruiseDist = Mathf.Max(0f, totalDistance - minFullProfileDist);
                    m_totalTravelTime = departTime + (cruiseDist / maxSpeed) + arrivalTime;
                }

                m_remainingTravelTime = m_totalTravelTime;
                if (m_effectiveDepartTime <= 0f)
                {
                    m_currentSpeed = m_effectiveMaxSpeed;
                    if (m_isShortVoyage)
                    {
                        m_arrivingStartSpeed = m_currentSpeed;
                        ChangeState(VoyageState.Arriving);
                    }
                    else
                    {
                        ChangeState(VoyageState.Traveling);
                    }
                }
                else
                {
                    ChangeState(VoyageState.Departing);
                }
                return true;
            }

            // 출항 중(Departing) 또는 항해 중(Traveling) 목적지 즉시 변경 (TDD D-04, FSD FR-07)
            float decelDistFromCurrent = 0.5f * m_currentSpeed * arrivalTime;
            if (totalDistance <= decelDistFromCurrent && m_currentSpeed > 0.01f)
            {
                // 새 목적지가 현재 속도에서 바로 감속해야 닿는 초단거리인 경우 즉시 입항 감속 진입
                m_effectiveMaxSpeed = Mathf.Max(m_currentSpeed, maxSpeed);
                m_effectiveDepartTime = 0f;
                m_effectiveArrivalTime = (2f * totalDistance) / m_currentSpeed;
                m_isShortVoyage = true;
                m_totalTravelTime = m_effectiveArrivalTime;
                m_remainingTravelTime = m_totalTravelTime;
                m_arrivingStartSpeed = m_currentSpeed;
                ChangeState(VoyageState.Arriving);
                return true;
            }

            if (CurrentState == VoyageState.Departing)
            {
                // 현재 가속 속도(m_currentSpeed)를 유지한 채 새 경로로 가속 구간 재계산
                m_departStartSpeed = m_currentSpeed;
                float remainingAccelRatio = Mathf.Clamp01(1f - (m_currentSpeed / maxSpeed));
                float remainDepartTime = departTime * remainingAccelRatio;
                float remainAccelDist = 0.5f * (m_currentSpeed + maxSpeed) * remainDepartTime;
                float fullDecelDist = 0.5f * maxSpeed * arrivalTime;

                if (totalDistance < remainAccelDist + fullDecelDist)
                {
                    // 가속 중 단거리로 바뀐 경우: 현재 속도에서 도달 가능한 정점 속도와 시간 산출
                    float denom = Mathf.Max(0.001f, departTime + arrivalTime);
                    float peakSpeed = Mathf.Max(m_currentSpeed, Mathf.Sqrt(Mathf.Max(0f, (2f * totalDistance * maxSpeed + m_currentSpeed * m_currentSpeed * departTime) / denom)));
                    peakSpeed = Mathf.Min(peakSpeed, maxSpeed);
                    float effDepartT = departTime * Mathf.Clamp01((peakSpeed - m_currentSpeed) / maxSpeed);
                    float effArriveT = arrivalTime * (peakSpeed / maxSpeed);
                    m_effectiveMaxSpeed = peakSpeed;
                    m_effectiveDepartTime = effDepartT;
                    m_effectiveArrivalTime = effArriveT;
                    m_isShortVoyage = true;
                    m_totalTravelTime = effDepartT + effArriveT;
                }
                else
                {
                    m_effectiveMaxSpeed = maxSpeed;
                    m_effectiveDepartTime = remainDepartTime;
                    m_effectiveArrivalTime = arrivalTime;
                    m_isShortVoyage = false;
                    float cruiseDist = Mathf.Max(0f, totalDistance - remainAccelDist - fullDecelDist);
                    m_totalTravelTime = remainDepartTime + (cruiseDist / maxSpeed) + arrivalTime;
                }

                m_remainingTravelTime = m_totalTravelTime;
                m_stateTimer = 0f;
                return true;
            }

            // Traveling 중 목적지 변경: 최고 속도 유지
            m_currentSpeed = maxSpeed;
            m_effectiveMaxSpeed = maxSpeed;
            m_effectiveDepartTime = 0f;
            m_effectiveArrivalTime = arrivalTime;
            m_isShortVoyage = false;
            float fullDecel = 0.5f * maxSpeed * arrivalTime;
            float remainingCruise = Mathf.Max(0f, totalDistance - fullDecel);
            m_totalTravelTime = (remainingCruise / maxSpeed) + arrivalTime;
            m_remainingTravelTime = m_totalTravelTime;
            return true;
        }

        /// <summary>
        /// 출항 중(Departing) 또는 항해 중(Traveling) 중단 요청 (TDD D-04, FSD FR-06)
        /// 입항 감속 중·중단 감속 중·정박 중에는 무시한다.
        /// </summary>
        public bool CancelVoyage()
        {
            return CancelVoyage(m_config);
        }

        public bool CancelVoyage(WorldVoyageConfig config)
        {
            if (CurrentState != VoyageState.Departing && CurrentState != VoyageState.Traveling)
                return false;

            ApplyConfig(config);
            m_stoppingStartSpeed = m_currentSpeed;
            m_effectiveStoppingTime = m_config.StoppingDuration;
            m_stateTimer = 0f;

            if (m_effectiveStoppingTime <= 0f || m_currentSpeed <= 0.001f)
            {
                CompleteVoyage(isInterrupted: true);
                return true;
            }

            ChangeState(VoyageState.Stopping);
            return true;
        }

        public void Tick(float dt, WorldGridDomain gridDomain)
        {
            Tick(dt, gridDomain, m_config);
        }

        public void Tick(float dt, WorldGridDomain gridDomain, WorldVoyageConfig config)
        {
            if (CurrentState == VoyageState.Anchored || dt <= 0f) return;

            m_config.ArrivalTolerance = Mathf.Max(0.0001f, config.ArrivalTolerance);
            if (gridDomain != null)
            {
                gridDomain.AreaHysteresisCells = Mathf.Max(0, config.AreaHysteresisCells);
            }

            // 1. 상태별 속도 곡선 및 남은 시간 갱신
            UpdateSpeedAndState(dt);
            if (CurrentState == VoyageState.Anchored) return;

            // 2. 논리적 좌표 연속 이동 (경로 웨이포인트 따라 이동, 오버슈트 방지)
            float stepBudget = m_currentSpeed * dt;
            AdvanceAlongWaypoints(stepBudget, gridDomain);
            if (CurrentState == VoyageState.Anchored) return;

            // 3. 남은 거리 기반 입항 감속(Arriving) 전이 및 남은 시간 1프레임 동기화 (TDD 위험 1, FSD NFR-01)
            float remainingDist = ComputeRemainingDistance();
            if (CurrentState == VoyageState.Traveling)
            {
                float decelDist = 0.5f * m_effectiveMaxSpeed * m_effectiveArrivalTime;
                if (remainingDist <= decelDist + m_config.ArrivalTolerance)
                {
                    m_arrivingStartSpeed = m_currentSpeed;
                    if (m_effectiveArrivalTime <= 0f)
                    {
                        SnapToFinalWaypoint(gridDomain);
                        CompleteVoyage(isInterrupted: false);
                        return;
                    }
                    m_remainingTravelTime = m_effectiveArrivalTime;
                    ChangeState(VoyageState.Arriving);
                }
                else
                {
                    m_remainingTravelTime = ((remainingDist - decelDist) / Mathf.Max(0.01f, m_effectiveMaxSpeed)) + m_effectiveArrivalTime;
                }
            }
            else if (CurrentState == VoyageState.Departing)
            {
                float departRemainT = Mathf.Max(0f, m_effectiveDepartTime - m_stateTimer);
                if (m_isShortVoyage)
                {
                    m_remainingTravelTime = departRemainT + m_effectiveArrivalTime;
                }
                else
                {
                    float departRemainDist = 0.5f * (m_currentSpeed + m_effectiveMaxSpeed) * departRemainT;
                    float decelDist = 0.5f * m_effectiveMaxSpeed * m_effectiveArrivalTime;
                    float cruiseRemainDist = Mathf.Max(0f, remainingDist - departRemainDist - decelDist);
                    m_remainingTravelTime = departRemainT + (cruiseRemainDist / Mathf.Max(0.01f, m_effectiveMaxSpeed)) + m_effectiveArrivalTime;
                }
            }
            else if (CurrentState == VoyageState.Arriving)
            {
                m_remainingTravelTime = Mathf.Max(0f, m_effectiveArrivalTime - m_stateTimer);
                if (m_remainingTravelTime <= 0f || remainingDist <= m_config.ArrivalTolerance)
                {
                    SnapToFinalWaypoint(gridDomain);
                    CompleteVoyage(isInterrupted: false);
                }
            }
        }

        private void UpdateSpeedAndState(float dt)
        {
            m_stateTimer += dt;

            switch (CurrentState)
            {
                case VoyageState.Departing:
                    float departRatio = (m_effectiveDepartTime > 0f) ? Mathf.Clamp01(m_stateTimer / m_effectiveDepartTime) : 1f;
                    m_currentSpeed = Mathf.Lerp(m_departStartSpeed, m_effectiveMaxSpeed, departRatio);
                    if (departRatio >= 1f)
                    {
                        m_currentSpeed = m_effectiveMaxSpeed;
                        if (m_isShortVoyage)
                        {
                            m_arrivingStartSpeed = m_currentSpeed;
                            ChangeState(VoyageState.Arriving);
                        }
                        else
                        {
                            ChangeState(VoyageState.Traveling);
                        }
                    }
                    break;

                case VoyageState.Traveling:
                    m_currentSpeed = m_effectiveMaxSpeed;
                    break;

                case VoyageState.Arriving:
                    float remainT = Mathf.Max(0f, m_effectiveArrivalTime - m_stateTimer);
                    float remainingDist = ComputeRemainingDistance();
                    if (remainT <= dt || remainingDist <= m_config.ArrivalTolerance)
                    {
                        m_currentSpeed = remainingDist / Mathf.Max(dt, 0.0001f);
                    }
                    else
                    {
                        // 선형 감속의 잔여 거리-시간 정합식 v = 2d / t 로 프레임 드리프트 자동 보정
                        m_currentSpeed = Mathf.Min(m_arrivingStartSpeed, (2f * remainingDist) / remainT);
                    }
                    break;

                case VoyageState.Stopping:
                    float stopRatio = (m_effectiveStoppingTime > 0f) ? Mathf.Clamp01(m_stateTimer / m_effectiveStoppingTime) : 1f;
                    m_currentSpeed = Mathf.Lerp(m_stoppingStartSpeed, 0f, stopRatio);
                    m_remainingTravelTime = Mathf.Max(0f, m_effectiveStoppingTime - m_stateTimer);
                    if (stopRatio >= 1f || m_currentSpeed <= 0.005f)
                    {
                        CompleteVoyage(isInterrupted: true);
                    }
                    break;
            }
        }

        private void AdvanceAlongWaypoints(float stepBudget, WorldGridDomain gridDomain)
        {
            if (m_activeWaypoints.Count == 0 || m_waypointIndex >= m_activeWaypoints.Count)
                return;

            while (stepBudget > 0f && m_waypointIndex < m_activeWaypoints.Count)
            {
                Vector2 targetPos = m_activeWaypoints[m_waypointIndex];
                float distToWaypoint = Vector2.Distance(CurrentLogicalPosition, targetPos);

                if (distToWaypoint <= stepBudget + m_config.ArrivalTolerance)
                {
                    CurrentLogicalPosition = targetPos;
                    stepBudget = Mathf.Max(0f, stepBudget - distToWaypoint);
                    UpdateCellAndArea(gridDomain);

                    m_waypointIndex++;
                    if (m_waypointIndex >= m_activeWaypoints.Count)
                    {
                        if (CurrentState != VoyageState.Stopping)
                        {
                            CompleteVoyage(isInterrupted: false);
                        }
                        return;
                    }
                }
                else
                {
                    CurrentLogicalPosition = Vector2.MoveTowards(CurrentLogicalPosition, targetPos, stepBudget);
                    stepBudget = 0f;
                    UpdateCellAndArea(gridDomain);
                }
            }
        }

        private void SnapToFinalWaypoint(WorldGridDomain gridDomain)
        {
            if (m_activeWaypoints.Count > 0)
            {
                CurrentLogicalPosition = m_activeWaypoints[m_activeWaypoints.Count - 1];
                m_waypointIndex = m_activeWaypoints.Count;
                UpdateCellAndArea(gridDomain);
            }
        }

        private void UpdateCellAndArea(WorldGridDomain gridDomain)
        {
            if (gridDomain == null) return;

            Vector2Int cellCoord = gridDomain.WorldToCell(CurrentLogicalPosition);
            if (cellCoord.x != CurrentCell.X || cellCoord.y != CurrentCell.Y)
            {
                if (gridDomain.TryGetCell(cellCoord, out var newCell))
                {
                    CurrentCell = newCell;
                    OnCellEntered?.Invoke(newCell);

                    if (gridDomain.EvaluateAreaWithHysteresis(newCell.AreaId, out int stableAreaId))
                    {
                        OnAreaChanged?.Invoke(stableAreaId, newCell.EnvType);
                    }
                }
            }
        }

        public float ComputeRemainingDistance()
        {
            if (m_activeWaypoints.Count == 0 || m_waypointIndex >= m_activeWaypoints.Count)
                return 0f;

            float total = Vector2.Distance(CurrentLogicalPosition, m_activeWaypoints[m_waypointIndex]);
            for (int i = m_waypointIndex; i < m_activeWaypoints.Count - 1; i++)
            {
                total += Vector2.Distance(m_activeWaypoints[i], m_activeWaypoints[i + 1]);
            }
            return total;
        }

        private void CompleteVoyage(bool isInterrupted)
        {
            m_currentSpeed = 0f;
            m_remainingTravelTime = 0f;
            m_isShortVoyage = false;
            m_activeWaypoints.Clear();
            m_waypointIndex = 0;

            ChangeState(VoyageState.Anchored);

            AnchorType anchorType;
            if (isInterrupted)
            {
                // 중단 요청에 의한 정지는 PortId와 무관하게 Interrupted (FSD R-02, Q-06)
                anchorType = AnchorType.Interrupted;
            }
            else
            {
                anchorType = (CurrentCell.PortId > 0) ? AnchorType.DestinationPort : AnchorType.FreePoint;
            }

            OnAnchored?.Invoke(anchorType, CurrentCell);
        }

        private void ChangeState(VoyageState newState)
        {
            CurrentState = newState;
            m_stateTimer = 0f;
            OnVoyageStateChanged?.Invoke(CurrentState);
        }
    }
}
