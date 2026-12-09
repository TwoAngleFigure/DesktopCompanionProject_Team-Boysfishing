# GameData 편집기

Unity 메뉴 `Tools > DesktopCompanion > GameData 편집기`에서 연다. 로컬 원본은 `Docs/GameData.xlsx`다. Google Sheets 원본과 개인 xlsx는 별도로 관리하며, xlsx는 Git에 포함하지 않는다.

## 장비와 보조옵션

- `ItemData_Equipment` 시트에서 `m_mainStat`이 입력된 행은 `ItemData_Equipment_New`로 변환한다. 빈 기존 행은 기존 타입을 유지한다. 신규 장비는 `m_mainMin`, `m_mainMax`를 직접 사용하며 그룹 ID나 별도 수치 규칙 ID를 쓰지 않는다.
- `EquipmentOptionPool`은 `m_id`, `m_name`, `m_stat`, `m_operation`, `m_min`, `m_max`, `m_mountingAreas`, `m_weight`의 8열이다. 부위 목록은 `FishingRod,Gloves`처럼 쉼표로 구분한다.
- `Add`는 실제 증가량, `Multiply`는 퍼센트 포인트다. 5는 5%다. 같은 효과 대상은 `(기본값 + 고정 증가 합계) × (1 + 퍼센트 증가 합계 / 100)`으로 계산한다.
- 옵션 종류는 허용 부위로 거른 뒤 가중치로 복원 추출한다. 0 가중치는 제외한다. 옵션 수치는 min~max의 float 범위에서 균등 추첨하고, 화면 표시를 위한 반올림으로 저장값을 변경하지 않는다.
- 레어도 가중치는 `Tools > DesktopCompanion > 장비 공통 규칙`의 `Assets/Resources/EquipmentCommonSettings.asset` 한 곳에서 수정한다. 기본값은 Normal부터 Legendary까지 5/4/3/2/1이다. Play 중에는 편집을 잠근다.
- 랜덤 생산은 레어도 → 주스탯 → 보조옵션 순서다. 주스탯의 전체 min~max 수치 폭을 20%씩 나누고 간격 1로 추첨한다. 하한 포함·상한 제외이며 Legendary만 max를 포함한다. 도달 가능한 빈 구간이나 잘못된 후보는 난수 소비 전에 거부한다.
- 보조옵션 개수는 Normal 0, Uncommon 1, Rare 2, Epic 3, Legendary 4의 명시적 표다. enum 숫자에 의존하지 않는다.
- 상점의 기존 고정 프로필은 랜덤 생산 설정과 독립적으로 유지한다. 저장에는 옵션 ID와 확정된 대상·연산·수치를 보관한다. 버전 1 스냅샷도 ID 0으로 복원하며 재추첨하지 않는다.

## 편집과 저장

기존 JSON의 미편집 데이터를 보존한다. JSON에 없는 새 규격 장비와 옵션은 선택한 시트에서 초안으로 가져온다. 기존 항목을 시트 값으로 갱신하려면 **장비 시트 가져오기**를 누른다. 가져오기는 삭제를 자동 동기화하지 않는다. **장비**와 **보조옵션**에서 생성·수정·복제·삭제하고, 기존 정의는 **기존 장비**에 남긴다.

**검증** 후 **xlsx + JSON 저장**을 누르면 변경한 행만 반영한다. 신규 장비도 기존 `ItemData_Equipment` 탭에 쓰고 `_New` 탭, 폐기 그룹 열, 구 스탯 효과 열은 새로 만들지 않는다. 다른 시트·행·수식·서식을 보존하며, 외부 변경 감지·백업·저장 실패 복구를 유지한다. 강화 단계는 골드·재료 비용을 유지하고 강화 효과 기획은 변경하지 않는다.

최초 xlsx는 자동 생성하지 않는다. Google Sheets에서 받은 파일을 준비한다. 미저장 초안은 `Library/GameDataEditorDraft.json`에 보관한다. 에디터 편집·가져오기·저장은 Play 중 잠기며 저장 내용은 다음 Play부터 적용한다. Addressables 아이콘·모델 연결은 기존 키와 등록 기능을 사용한다.

## 런타임 연동 경계

신규 `StatSystem`은 `Entity_Equipment_New.State`를 모아 유효 주스탯을 계산한 뒤 세부스탯 수식과 보정을 적용한다. 플레이어의 원본 주스탯을 덮어쓰지 않는다. `PlayerSystem_New` 장착/해제 및 신규 장비의 인벤토리·플레이어 스냅샷 저장/복원 경로를 지원한다.

현재 게임 루트는 기존 전투·UI가 사용하는 `PlayerSystem`을 계속 등록한다. 두 플레이어 시스템은 같은 SaveId를 사용하므로 동시에 등록하지 않는다. 신규 플레이어를 게임 전체의 기본 경로로 바꾸는 전환은 전투·UI의 구 스탯 API 이관과 함께 별도로 진행해야 한다. 신규 장비 팩토리는 등록하며 신규 경로 검증은 별도의 임시 데이터로 수행한다.

PR 검증용 자동 실행 스크립트와 Editor/Tests 폴더는 배포 코드에 포함하지 않는다. 검증 결과는 PR 본문에 기록한다.
