using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace DesktopCompanion.EditorTools
{
    public sealed partial class GameDataEditorWindow
    {
        private readonly GameDataSheetClient m_cloud = new();
        private bool m_busy;
        [SerializeField] private int m_page;
        [SerializeField] private string m_proposalTitle = "";
        private JArray m_reviews = new();
        private JObject m_review;
        private readonly HashSet<string> m_reviewAccepted = new();
        private Vector2 m_reviewScroll;

        private bool DrawNavigation()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                int[] pages = { 0, 3, 1, 2 };
                int page = pages[GUILayout.Toolbar(Mathf.Max(0, Array.IndexOf(pages, m_page)), new[] { "데이터 편집", "인벤토리 지급", "변경 검토", "연결 설정" }, EditorStyles.toolbarButton, GUILayout.Width(390))];
                if (page != m_page) Navigate(() => m_page = page);
                GUILayout.FlexibleSpace();
                GUILayout.Label(m_busy ? "처리 중..." : m_cloud.Email ?? (m_session?.RemoteSnapshot != null ? "Google · 로그인 필요" : "로컬 모드"), EditorStyles.miniLabel);
                using (new EditorGUI.DisabledScope(m_busy || !m_cloud.SignedIn || EditorApplication.isPlayingOrWillChangePlaymode))
                    if (GUILayout.Button("Google 시트 열기", EditorStyles.toolbarButton)) Navigate(() => CloudRun(LoadGoogle));
            }
            if (m_page == 1) { DrawReview(); return false; }
            if (m_page == 2) { DrawConnection(); return false; }
            if (m_page == 3) { DrawGrantPage(); return false; }
            return true;
        }

        private void DrawConnection()
        {
            GUILayout.Space(16); GUILayout.Label("Google Sheets 연결", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("한 Apps Script 프로젝트의 API용 배포와 로그인용 배포를 등록합니다. 최초 설정은 GoogleSheetsReview/README.md를 확인하세요.", MessageType.Info);
            using (new EditorGUI.DisabledScope(m_busy))
            {
                string api = EditorGUILayout.DelayedTextField("API 배포 URL", GameDataSheetClient.ApiUrl);
                string login = EditorGUILayout.DelayedTextField("로그인 배포 URL", GameDataSheetClient.LoginUrl);
                if (api != GameDataSheetClient.ApiUrl || login != GameDataSheetClient.LoginUrl)
                {
                    if (m_cloud.SignedIn) { Show("연결을 변경하려면 먼저 로그아웃하세요.", MessageType.Warning); }
                    else { GameDataSheetClient.ApiUrl = api; GameDataSheetClient.LoginUrl = login; }
                }
                if (GUILayout.Button(m_cloud.SignedIn ? "Google 로그아웃" : "Google 팀 계정 로그인", GUILayout.Height(32)))
                    CloudRun(async () => { if (m_cloud.SignedIn) await m_cloud.Logout(); else await m_cloud.Login(); });
            }
            GUILayout.Label("로그인은 브라우저에서 완료한 뒤 Unity로 돌아갑니다. 창을 닫거나 코드를 다시 컴파일해도 유지하며, Unity 종료·명시적 로그아웃·서버 세션 만료 시 다시 로그인합니다.", EditorStyles.wordWrappedMiniLabel);
            DrawMessagePanel(m_message, m_messageType, ref m_messageScroll);
        }

        private async Task LoadGoogle()
        {
            if (!CanDiscard()) return;
            JObject snapshot = (JObject)await m_cloud.Call("snapshot");
            m_session = GameDataAuthoringSession.OpenRemote(snapshot, Path.Combine(Application.streamingAssetsPath, "Data/GameData.json"));
            RebuildInstances(); SyncDraft(); m_page = 0;
            var issues = m_session.ValidateAll();
            var migration = m_session.MigrationWarnings();
            if (issues.Count > 0 || migration.Count > 0)
            {
                Show((issues.Count > 0 ? "시트를 읽었습니다. 아래 오류를 수정한 뒤 요청할 수 있습니다.\n" : "시트를 읽었습니다. 미설정 장비도 신형 구조로 저장·적용할 수 있습니다.\n")
                    + string.Join("\n", issues.Concat(migration)), MessageType.Warning);
                return;
            }
            Show("Google 시트 원본을 읽었습니다. 수정 후 변경 요청을 보내면 다른 팀원이 검토할 수 있습니다.", MessageType.Info);
        }

        private void DrawRemoteToolbar()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                string sourceName = m_session.RemoteSnapshot?["source"]?.Value<string>("name") ?? "Google 원본";
                GUILayout.Label(sourceName + (hasUnsavedChanges ? " · 편집 초안" : " · 승인된 원본"), EditorStyles.miniLabel);
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(m_busy || EditorApplication.isPlayingOrWillChangePlaymode))
                {
                    if (GUILayout.Button("승인본 게임 적용", EditorStyles.toolbarButton)) CloudRun(ApplyGoogle);
                }
            }
        }

        private async Task ApplyGoogle()
        {
            // 편집 초안 대신 서버의 최신 원본을 별도로 받아 게임에 적용한다.
            JObject snapshot = (JObject)await m_cloud.Call("snapshot");
            var approved = GameDataAuthoringSession.OpenRemote(snapshot, m_session.JsonPath);
            approved.KeepResourceKeysFrom(m_session);
            approved.WriteApprovedJson(); m_session.KeepResourceKeysFrom(m_session); SyncDraft(); LoadGrantData(); AssetDatabase.Refresh();
            Show("승인된 원본을 GameData.json에 적용했습니다. 다음 Play부터 반영됩니다.", MessageType.Info);
        }

        private void DrawSubmit()
        {
            if (m_session?.RemoteSnapshot == null) return;
            using (new EditorGUILayout.HorizontalScope())
            {
                m_proposalTitle = EditorGUILayout.TextField("변경 제목", m_proposalTitle);
                using (new EditorGUI.DisabledScope(m_busy || !m_cloud.SignedIn || !hasUnsavedChanges || EditorApplication.isPlayingOrWillChangePlaymode))
                    if (GUILayout.Button("검증 후 변경 요청", GUILayout.Width(135), GUILayout.Height(26))) CloudRun(async () =>
                    {
                        var errors = m_session.ValidateAll();
                        if (errors.Count > 0) throw new InvalidOperationException(string.Join("\n", errors));
                        JObject proposal = (JObject)await m_cloud.Call("submit", new JObject
                        {
                            ["title"] = m_proposalTitle, ["revision"] = m_session.RemoteSnapshot["revision"],
                            ["patch"] = GameDataSheetRows.Patch(m_session, m_session.RemoteSnapshot)
                        });
                        SetReview(proposal); m_page = 1;
                        m_reviews = (JArray)await m_cloud.Call("list");
                        Show("변경 요청을 보냈습니다. 원본은 승인 후 변경됩니다.", MessageType.Info);
                    });
            }
        }

        private void SetReview(JObject review)
        {
            m_review = review; m_reviewAccepted.Clear(); m_reviewScroll = Vector2.zero;
            var chosen = review["accepted"] as JArray;
            if (chosen != null) foreach (string key in chosen.Values<string>()) m_reviewAccepted.Add(key);
            else if (review.Value<string>("status") == "pending")
                foreach (JObject unit in review["units"] as JArray ?? new JArray()) m_reviewAccepted.Add(unit.Value<string>("key"));
        }

        private static string ReviewStatus(string status) => status switch
        {
            "pending" => "검토 대기", "approved" => "승인", "partially_approved" => "부분 승인", "rejected" => "반려",
            "applying" => "반영 중", "needs_check" => "확인 필요", _ => status
        };

        private void DrawReview()
        {
            using (new EditorGUI.DisabledScope(m_busy || !m_cloud.SignedIn))
                if (GUILayout.Button("변경 요청 새로고침", GUILayout.Height(28))) CloudRun(async () => m_reviews = (JArray)await m_cloud.Call("list"));
            if (!m_cloud.SignedIn) EditorGUILayout.HelpBox("연결 설정에서 팀 계정으로 로그인하세요.", MessageType.Info);
            DrawMessagePanel(m_message, m_messageType, ref m_messageScroll);
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUILayout.VerticalScope(GUILayout.Width(280)))
                    foreach (JObject review in m_reviews.OfType<JObject>())
                        using (new EditorGUI.DisabledScope(m_busy))
                            if (GUILayout.Button($"[{ReviewStatus(review.Value<string>("status"))}] {review["title"]}\n{review["author"]}", GUILayout.Height(48)))
                                CloudRun(async () => SetReview((JObject)await m_cloud.Call("get", new JObject { ["id"] = review["id"] })));
                using (new EditorGUILayout.VerticalScope())
                {
                    if (m_review == null) { GUILayout.Label("검토할 요청을 선택하세요."); return; }
                    GUILayout.Label(m_review.Value<string>("title"), EditorStyles.boldLabel);
                    GUILayout.Label($"작성 {m_review["author"]}  ·  상태 {ReviewStatus(m_review.Value<string>("status"))}", EditorStyles.miniLabel);
                    bool editable = !m_busy && m_cloud.SignedIn && m_review.Value<string>("status") == "pending";
                    var units = m_review["units"] as JArray;
                    if (units == null) { EditorGUILayout.HelpBox("서버가 부분 승인을 지원하지 않습니다. 최신 Apps Script API 배포를 적용하세요.", MessageType.Warning); return; }
                    EditorGUILayout.HelpBox("수정 항목은 필드별로 선택합니다. 신규·삭제·강화 비용은 구조를 유지하도록 묶음 처리합니다. 체크하지 않은 변경은 반려하고 요청을 종료합니다.", MessageType.Info);
                    using (new EditorGUI.DisabledScope(!editable))
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        if (GUILayout.Button("전체 선택")) foreach (JObject unit in units) m_reviewAccepted.Add(unit.Value<string>("key"));
                        if (GUILayout.Button("전체 해제")) m_reviewAccepted.Clear();
                        GUILayout.Label($"승인 {m_reviewAccepted.Count} / {units.Count}", EditorStyles.miniLabel);
                    }
                    m_reviewScroll = EditorGUILayout.BeginScrollView(m_reviewScroll);
                    string previous = null;
                    foreach (JObject unit in units)
                    {
                        string group = $"{unit["tab"]}  #{unit["id"]}";
                        if (group != previous) { GUILayout.Space(6); GUILayout.Label(group, EditorStyles.boldLabel); previous = group; }
                        using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                        {
                            string kind = unit.Value<string>("kind"), key = unit.Value<string>("key");
                            string label = kind switch { "field" => Label(unit.Value<string>("field")), "create" => "신규 항목 전체", "delete" => "항목 삭제", _ => "강화 비용 변경" };
                            using (new EditorGUI.DisabledScope(!editable))
                            {
                                bool accepted = EditorGUILayout.ToggleLeft(label + " 허용", m_reviewAccepted.Contains(key));
                                if (accepted) m_reviewAccepted.Add(key); else m_reviewAccepted.Remove(key);
                            }
                            if (kind == "field")
                                EditorGUILayout.SelectableLabel($"이전  {unit["before"]}\n변경  {unit["after"]}", EditorStyles.wordWrappedMiniLabel, GUILayout.MinHeight(36));
                            else if (kind == "delete") GUILayout.Label(unit["before"]?.ToString() ?? "", EditorStyles.wordWrappedMiniLabel);
                            else if (kind == "create")
                                foreach (JProperty cell in ((JObject)unit["after"]).Properties()) EditorGUILayout.LabelField(Label(cell.Name), cell.Value.ToString(), EditorStyles.wordWrappedMiniLabel);
                            else EditorGUILayout.SelectableLabel($"이전  {unit["before"]}\n변경  {unit["after"]}", EditorStyles.textArea, GUILayout.Height(100));
                        }
                    }
                    EditorGUILayout.EndScrollView();
                    using (new EditorGUI.DisabledScope(!editable || EditorApplication.isPlayingOrWillChangePlaymode))
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        using (new EditorGUI.DisabledScope(m_reviewAccepted.Count == 0))
                            if (GUILayout.Button($"선택 {m_reviewAccepted.Count}개 승인 · 나머지 반려", GUILayout.Height(32))) DecideReview(true);
                        if (GUILayout.Button("전체 반려", GUILayout.Height(32))) DecideReview(false);
                    }
                }
            }
        }

        private void DecideReview(bool approve)
        {
            var accepted = new JArray(m_reviewAccepted.OrderBy(key => key));
            if (!EditorUtility.DisplayDialog(approve ? "선택 변경 승인" : "변경 반려", $"{m_review["title"]}\n" +
                (approve ? $"체크한 {accepted.Count}개 변경만 시트에 반영하고 나머지는 반려합니다." : "이 요청의 모든 변경을 반려합니다."), "처리", "취소")) return;
            CloudRun(async () =>
            {
                var request = new JObject { ["id"] = m_review["id"] };
                if (approve)
                {
                    JObject capabilities;
                    try { capabilities = (JObject)await m_cloud.Call("capabilities"); }
                    catch (InvalidOperationException) when (m_cloud.SignedIn) { throw new InvalidOperationException("서버가 부분 승인을 지원하지 않습니다. 최신 API 배포를 적용하세요."); }
                    if (capabilities.Value<int?>("partialApproval") != 1) throw new InvalidOperationException("서버의 부분 승인 버전을 확인하세요.");
                    request["accepted"] = accepted; request["selectionVersion"] = 1;
                }
                SetReview((JObject)await m_cloud.Call(approve ? "approve" : "reject", request));
                m_reviews = (JArray)await m_cloud.Call("list");
                Show(approve ? "선택한 변경을 반영하고 미선택 변경은 반려했습니다." : "요청 전체를 반려했습니다.", MessageType.Info);
            });
        }

        private async void CloudRun(Func<Task> action)
        {
            if (m_busy) return;
            m_busy = true; Repaint();
            try { await action(); }
            catch (Exception e) { if (this != null) Show(e.Message, MessageType.Error); }
            finally { m_busy = false; if (this != null) Repaint(); }
        }
    }
}
