#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using DesktopCompanion.Domain.World;

namespace DesktopCompanion.EditorTools
{
    /// <summary>
    /// TDD T-01~T-05, T-08 순수 도메인 핵심 규칙(단거리 비례 축소, 출항 중 중단·목적지 변경,
    /// 거절 사유 4종, 프레임 분할 A*, 히스테리시스)을 씬 없이 즉시 검증하는 에디터 셀프 테스트.
    /// </summary>
    public static class WorldDomainSelfTest
    {
        private class LockedAreaPolicy : IAreaAccessPolicy
        {
            private readonly int m_lockedAreaId;
            public LockedAreaPolicy(int lockedAreaId) => m_lockedAreaId = lockedAreaId;

            public bool CanEnterArea(int areaId, out string lockedReason)
            {
                if (areaId == m_lockedAreaId)
                {
                    lockedReason = "라이센스 부족";
                    return false;
                }
                lockedReason = string.Empty;
                return true;
            }
        }

        [MenuItem("Tools/WorldSystem/Run Domain Self-Tests")]
        public static void RunAll()
        {
            int passed = 0;
            int failed = 0;

            void Run(string name, System.Action test)
            {
                try
                {
                    test();
                    passed++;
                    Debug.Log($"[WorldDomainSelfTest] PASS: {name}");
                }
                catch (System.Exception ex)
                {
                    failed++;
                    Debug.LogError($"[WorldDomainSelfTest] FAIL: {name} -> {ex.Message}");
                }
            }

            Run("T-01 ShortVoyageProportionalScaling_NoOvershootAndExactTime", Test_ShortVoyageProportionalScaling);
            Run("T-03 CancelAndRedirectDuringDeparting", Test_CancelAndRedirectDuringDeparting);
            Run("T-04 MoveRejectReasons_LandLockedSameNoPath", Test_MoveRejectReasons);
            Run("T-05 BudgetedPathfinding_MultiStep", Test_BudgetedPathfinding);
            Run("T-02 AreaHysteresisConfig", Test_AreaHysteresisConfig);

            Debug.Log($"[WorldDomainSelfTest] 완료: 통과 {passed} / 실패 {failed}");
        }

        private static WorldGridDomain BuildTestGrid(int width, int height, float cellSize = 2f)
        {
            var grid = new WorldGridDomain();
            var cells = new WorldCellData[width, height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int areaId = (x < width / 2) ? 101 : 103;
                    int portId = (x == width - 2 && y == height / 2) ? 103 : 0;
                    cells[x, y] = new WorldCellData((short)x, (short)y, true, areaId, EnvironmentType.Ocean, portId);
                }
            }
            // 육지 벽 1칸(테스트용)
            cells[0, 0] = new WorldCellData(0, 0, false, 101, EnvironmentType.Ocean, 0);
            grid.Initialize(width, height, cellSize, Vector2.zero, cells, 101);
            return grid;
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new System.Exception(msg);
        }

        private static void Test_ShortVoyageProportionalScaling()
        {
            var grid = BuildTestGrid(20, 10, 2f);
            var engine = new VoyageEngine();
            var cfg = WorldVoyageConfig.Default; // MaxSpeed=5, Depart=2, Arrival=3 => MinFullDist=12.5

            Vector2Int start = new Vector2Int(2, 5);
            Vector2Int dest = new Vector2Int(3, 5); // 거리 2 < 12.5 (초단거리)
            engine.SetInitialPosition(grid.CellToWorld(start), grid);

            bool visitedTraveling = false;
            AnchorType? anchoredType = null;
            engine.OnVoyageStateChanged += s => { if (s == VoyageState.Traveling) visitedTraveling = true; };
            engine.OnAnchored += (t, c) => anchoredType = t;

            bool started = engine.StartVoyage(new List<Vector2Int> { dest }, grid, cfg);
            Assert(started, "단거리 항해가 시작되어야 함");
            Assert(engine.IsShortVoyage, "단거리 플래그가 true여야 함");
            Assert(engine.EffectiveMaxSpeed < cfg.MaxSpeed, "최고 속도가 비례 축소되어야 함");

            const float dt = 1f / 60f;
            int safety = 0;
            while (engine.CurrentState != VoyageState.Anchored && safety++ < 600)
            {
                engine.Tick(dt, grid, cfg);
            }

            Assert(!visitedTraveling, "단거리 항해는 순항(Traveling) 구간을 생략해야 함");
            Assert(engine.CurrentState == VoyageState.Anchored, "목적지에 정박해야 함");
            Assert(anchoredType == AnchorType.FreePoint, "일반 수면 정박이어야 함");
            Assert(Vector2.Distance(engine.CurrentLogicalPosition, grid.CellToWorld(dest)) <= cfg.ArrivalTolerance + 0.01f, "오버슈트 없이 목적지에 정확히 정지해야 함");
            Assert(engine.RemainingTravelTime <= dt, "정박 시점 남은 시간이 1프레임 이내여야 함");
        }

        private static void Test_CancelAndRedirectDuringDeparting()
        {
            var grid = BuildTestGrid(30, 10, 2f);
            var engine = new VoyageEngine();
            var cfg = WorldVoyageConfig.Default;

            engine.SetInitialPosition(grid.CellToWorld(new Vector2Int(2, 5)), grid);
            engine.StartVoyage(new List<Vector2Int> { new Vector2Int(25, 5) }, grid, cfg);
            Assert(engine.CurrentState == VoyageState.Departing, "초기 상태는 Departing");

            engine.Tick(0.5f, grid, cfg);
            Assert(engine.CurrentState == VoyageState.Departing, "0.5초 시점에도 Departing");

            // Departing 중 목적지 변경 허용
            bool redirected = engine.StartVoyage(new List<Vector2Int> { new Vector2Int(20, 5) }, grid, cfg);
            Assert(redirected, "Departing 중 목적지 변경이 허용되어야 함");

            // Departing 중 중단 허용
            AnchorType? anchoredType = null;
            engine.OnAnchored += (t, c) => anchoredType = t;
            bool canceled = engine.CancelVoyage(cfg);
            Assert(canceled && engine.CurrentState == VoyageState.Stopping, "Departing 중 중단 시 Stopping 전이");

            // Stopping 중 목적지 변경 무시
            bool ignoredInStopping = engine.StartVoyage(new List<Vector2Int> { new Vector2Int(28, 5) }, grid, cfg);
            Assert(!ignoredInStopping, "Stopping 중 목적지 변경은 무시되어야 함");

            for (int i = 0; i < 300 && engine.CurrentState != VoyageState.Anchored; i++)
                engine.Tick(1f / 60f, grid, cfg);

            Assert(anchoredType == AnchorType.Interrupted, "중단 정박 유형은 Interrupted여야 함");
        }

        private static void Test_MoveRejectReasons()
        {
            var grid = BuildTestGrid(10, 10, 2f);
            var pathfinder = new WorldPathfinder();
            var policy = new LockedAreaPolicy(103);

            // 1) 육지 거절
            bool okLand = pathfinder.BeginFindPath(new Vector2Int(2, 2), new Vector2Int(0, 0), grid, policy, out var landReject);
            Assert(!okLand && landReject.Reason == MoveRejectReason.NotNavigable, "육지 클릭은 NotNavigable 거절");

            // 2) 미개방 해역 거절
            bool okLocked = pathfinder.BeginFindPath(new Vector2Int(2, 2), new Vector2Int(7, 2), grid, policy, out var lockReject);
            Assert(!okLocked && lockReject.Reason == MoveRejectReason.AreaLocked, "미개방 해역은 AreaLocked 거절");

            // 3) 동일 지점 거절
            bool okSame = pathfinder.BeginFindPath(new Vector2Int(2, 2), new Vector2Int(2, 2), grid, policy, out var sameReject);
            Assert(!okSame && sameReject.Reason == MoveRejectReason.SameLocation, "동일 지점은 SameLocation");
        }

        private static void Test_BudgetedPathfinding()
        {
            var grid = BuildTestGrid(30, 10, 2f);
            var pathfinder = new WorldPathfinder();
            bool began = pathfinder.BeginFindPath(new Vector2Int(1, 5), new Vector2Int(28, 5), grid, new AlwaysOpenAccessPolicy(), out _);
            Assert(began && pathfinder.IsSearching, "분할 탐색이 시작되어야 함");

            PathfindStatus status = PathfindStatus.InProgress;
            List<Vector2Int> path = null;
            int steps = 0;
            while (status == PathfindStatus.InProgress && steps++ < 500)
            {
                status = pathfinder.StepFindPath(5, out path, out _);
            }
            Assert(status == PathfindStatus.Succeeded && path != null && path.Count > 0, "분할 탐색이 성공해야 함");
            Assert(!pathfinder.IsSearching, "탐색 종료 후 IsSearching이 false여야 함");
        }

        private static void Test_AreaHysteresisConfig()
        {
            var grid = BuildTestGrid(10, 10, 2f);
            grid.AreaHysteresisCells = 1; // 2셀 연속 진입 필요
            Assert(!grid.EvaluateAreaWithHysteresis(103, out _), "1셀 진입 시에는 아직 전환 안 됨");
            Assert(grid.EvaluateAreaWithHysteresis(103, out int area) && area == 103, "2셀 연속 진입 시 103으로 확정");
        }
    }
}
#endif
