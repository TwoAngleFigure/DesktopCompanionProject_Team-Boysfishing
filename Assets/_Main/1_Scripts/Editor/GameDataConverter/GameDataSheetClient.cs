using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;

namespace DesktopCompanion.EditorTools
{
    /// <summary>Google 브라우저 로그인과 승인 게이트웨이 통신. 계정 이름은 서버가 결정한다.</summary>
    internal sealed class GameDataSheetClient
    {
        private const string Prefix = "DesktopCompanion.GameData.Review.";
        internal static string ApiUrl { get => EditorPrefs.GetString(Prefix + "Api"); set => EditorPrefs.SetString(Prefix + "Api", value); }
        internal static string LoginUrl { get => EditorPrefs.GetString(Prefix + "Login"); set => EditorPrefs.SetString(Prefix + "Login", value); }
        private static string SessionKey => Prefix + "Session." + Application.dataPath;
        private static JObject Session
        {
            get
            {
                string text = SessionState.GetString(SessionKey, "");
                if (string.IsNullOrEmpty(text)) return null;
                JObject session;
                try { session = JObject.Parse(text); }
                catch (JsonException) { SessionState.EraseString(SessionKey); return null; }
                // 다른 배포로 토큰을 보내지 않는다. 창/도메인 재로드와 별개로 Unity 종료 시 비워진다.
                if (session.Value<string>("api") != ApiUrl || session.Value<string>("login") != LoginUrl) return null;
                return session;
            }
        }
        private static string Token => Session?.Value<string>("token");
        internal string Email => SignedIn ? Session?.Value<string>("email") : null;
        internal bool SignedIn => !string.IsNullOrEmpty(Token);

        private static void StoreSession(JObject result)
        {
            if (string.IsNullOrWhiteSpace(result.Value<string>("token")) || string.IsNullOrWhiteSpace(result.Value<string>("email")))
                throw new IOException("로그인 응답에 계정 정보가 없습니다. 다시 로그인하세요.");
            var session = (JObject)result.DeepClone();
            session["api"] = ApiUrl; session["login"] = LoginUrl;
            SessionState.SetString(SessionKey, session.ToString(Formatting.None));
        }

        private static void ClearSession(string token)
        {
            if (Token == token) SessionState.EraseString(SessionKey);
        }

        internal static void CheckUrl(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out Uri uri) || uri.Scheme != "https" ||
                uri.Host != "script.google.com" || !uri.AbsolutePath.StartsWith("/macros/s/", StringComparison.Ordinal) ||
                !uri.AbsolutePath.EndsWith("/exec", StringComparison.Ordinal) || uri.Query.Length != 0 || uri.UserInfo.Length != 0)
                throw new InvalidOperationException("Apps Script의 https://script.google.com/macros/s/.../exec 배포 URL을 입력하세요.");
        }

        internal async Task Login()
        {
            CheckUrl(ApiUrl); CheckUrl(LoginUrl);
            string state = Guid.NewGuid().ToString("N");
            var bytes = new byte[32]; using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            string verifier = Convert.ToBase64String(bytes);
            string challenge;
            using (var sha = SHA256.Create()) challenge = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(verifier)).Select(x => x.ToString("x2")));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                string redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
                Application.OpenURL(LoginUrl + "?redirect=" + Uri.EscapeDataString(redirect) + "&state=" + state + "&challenge=" + challenge);
                string code = await ReceiveCallback(listener, state, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5));
                var result = (JObject)await Call("exchange", new JObject { ["code"] = code, ["verifier"] = verifier });
                StoreSession(result);
            }
            finally { listener.Stop(); }
        }

        // Browsers may open an idle connection before sending the real callback.
        // Socket work runs independently of Unity's editor update/focus cycle.
        internal static async Task<string> ReceiveCallback(TcpListener listener, string state, TimeSpan timeout, TimeSpan requestTimeout)
        {
            using var lifetime = new CancellationTokenSource(timeout);
            using var stop = lifetime.Token.Register(listener.Stop);
            var reads = new List<Task<string>>();
            Task<TcpClient> accept = null;
            try
            {
                accept = listener.AcceptTcpClientAsync();
                while (true)
                {
                    Task completed = await Task.WhenAny(reads.Cast<Task>().Append(accept)).ConfigureAwait(false);
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (completed == accept)
                    {
                        TcpClient client = await accept.ConfigureAwait(false);
                        reads.Add(ReadCallback(client, state, requestTimeout, lifetime.Token));
                        accept = listener.AcceptTcpClientAsync();
                        continue;
                    }
                    var read = (Task<string>)completed;
                    reads.Remove(read);
                    string code = await read.ConfigureAwait(false);
                    if (code != null) return code;
                }
            }
            catch (Exception) when (lifetime.IsCancellationRequested)
            {
                throw new TimeoutException("로그인 대기 시간이 만료됐습니다. Google 팀 계정 로그인을 다시 누르고 새 페이지에서 진행하세요.");
            }
            finally
            {
                lifetime.Cancel();
                if (accept != null)
                    try { (await accept.ConfigureAwait(false)).Close(); }
                    catch (SocketException) { }
                    catch (ObjectDisposedException) { }
                    catch (OperationCanceledException) { }
                await Task.WhenAll(reads).ConfigureAwait(false);
            }
        }

        private static async Task<string> ReadCallback(TcpClient client, string state, TimeSpan requestTimeout, CancellationToken lifetime)
        {
            using (client)
            using (var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime))
            {
                request.CancelAfter(requestTimeout);
                using var close = request.Token.Register(client.Close);
                try
                {
                    using NetworkStream stream = client.GetStream();
                    var buffer = new byte[8192]; int count = 0;
                    bool headersComplete = false;
                    while (count < buffer.Length)
                    {
                        int n = await stream.ReadAsync(buffer, count, buffer.Length - count, request.Token).ConfigureAwait(false);
                        if (n == 0) return null;
                        count += n;
                        if (Encoding.ASCII.GetString(buffer, 0, count).Contains("\r\n\r\n")) { headersComplete = true; break; }
                    }
                    if (!headersComplete) return null;
                    string[] firstLine = Encoding.ASCII.GetString(buffer, 0, count).Split(new[] { "\r\n" }, StringSplitOptions.None)[0].Split(' ');
                    string code = null;
                    if (firstLine.Length == 3 && firstLine[0] == "GET" && firstLine[1].StartsWith("/?", StringComparison.Ordinal))
                    {
                        var query = new Dictionary<string, string>();
                        bool unique = true;
                        foreach (string pair in firstLine[1].Substring(2).Split('&'))
                        {
                            string[] parts = pair.Split(new[] { '=' }, 2);
                            if (parts.Length != 2 || !query.TryAdd(Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1]))) { unique = false; break; }
                        }
                        if (unique && query.GetValueOrDefault("state") == state && !string.IsNullOrWhiteSpace(query.GetValueOrDefault("code")))
                            code = query["code"];
                    }
                    byte[] page = Encoding.UTF8.GetBytes(code != null ? "Google response received. Return to Unity to check the connection." : "Invalid callback. Restart Google login from Unity.");
                    byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 " + (code != null ? "200 OK" : "400 Bad Request") + "\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: " + page.Length + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head, 0, head.Length, request.Token).ConfigureAwait(false);
                    await stream.WriteAsync(page, 0, page.Length, request.Token).ConfigureAwait(false);
                    return code;
                }
                catch (IOException) { return null; }
                catch (SocketException) { return null; }
                catch (ObjectDisposedException) { return null; }
                catch (OperationCanceledException) { return null; }
                catch (UriFormatException) { return null; }
            }
        }

        internal async Task<JToken> Call(string action, JObject data = null)
        {
            CheckUrl(ApiUrl);
            var payload = data == null ? new JObject() : (JObject)data.DeepClone();
            string token = Token;
            payload["action"] = action; payload["token"] = token;
            using var request = new UnityWebRequest(ApiUrl, "POST")
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(payload.ToString(Formatting.None))),
                downloadHandler = new DownloadHandlerBuffer(), timeout = action is "snapshot" or "submit" or "approve" ? 180 : 60, redirectLimit = 5
            };
            request.SetRequestHeader("Content-Type", "application/json");
            var completion = new TaskCompletionSource<bool>();
            request.SendWebRequest().completed += _ => completion.TrySetResult(true);
            await completion.Task;
            if (request.result != UnityWebRequest.Result.Success)
                throw new IOException(action == "approve" ? "승인 응답을 받지 못했습니다. 변경 검토를 새로고침해 처리 상태를 확인하세요."
                    : "시트 서버에 연결하지 못했습니다. 배포 권한과 URL을 확인하세요. " + request.responseCode);
            return ReadResponse(request.downloadHandler.text, token);
        }

        private static JToken ReadResponse(string text, string token)
        {
            JObject response;
            try { response = JObject.Parse(text); }
            catch (JsonException) { throw new IOException("시트 서버가 JSON을 반환하지 않았습니다. API용 배포는 소유자로 실행하고 익명 호출을 허용해야 합니다."); }
            if (response.Value<bool?>("ok") != true)
            {
                string error = response.Value<string>("error") ?? "시트 서버 요청이 실패했습니다.";
                if (error == "로그인이 만료됐습니다. 다시 로그인하세요." || error == "등록된 팀 계정이 아닙니다.") ClearSession(token);
                throw new InvalidOperationException(error);
            }
            return response["data"];
        }

        internal async Task Logout()
        {
            string token = Token;
            try { if (SignedIn) await Call("logout"); }
            finally { ClearSession(token); }
        }
    }
}
