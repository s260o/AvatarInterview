using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// 起動時に、同じ LAN にいるサーバー（ノート PC）を UDP ブロードキャストで探して接続先にする。
/// PC の IP アドレスが変わっても、Quest アプリを再ビルドしなくてよくなる。
///
/// 流れ
///   1. 「AVATAR_INTERVIEW_DISCOVER 乱数」を LAN 全体に送る（UDP、ServerSettings.json の discoveryPort、既定 47801）
///   2. サーバー（Server/server_discovery.py）が「HTTP はポート 8001」と返す
///   3. 返事をくれた相手の IP で http://IP:8001 を組み立て、ServerConfig の接続先にする
///   見つけるときだけ一度やり取りし、その後は今までどおり PC と直接通信する（遅延は変わらない）。
///
/// 接続先の決まり方（上から順に優先）
///   ① Quest 内の上書きファイル（persistentDataPath/server_override.json）… adb で置ける。再ビルド不要の非常用
///        { "apiBaseUrl": "http://192.168.x.x:8001" }
///   ② 自動検出で見つかったサーバー
///   ③ ServerSettings.json の apiBaseUrl（今までどおり。自動検出で見つからなかったとき）
///
/// なりすまし対策：返事に入っている proof（乱数を API トークンで HMAC したもの）を自分の apiKey で確かめ、
/// 一致したサーバーだけを採用する（トークンそのものは送受信しない）。
///
/// 通信が続けて失敗したら（ExperimentRemoteControl が知らせる）、もう一度探し直す（PC の Wi-Fi 再接続などで IP が変わった場合）。
/// シーンへの配置は不要（起動時に自動で作られる）。
/// </summary>
public class ServerDiscovery : MonoBehaviour
{
    public const string Magic = "AVATAR_INTERVIEW_DISCOVER";
    public const string Service = "avatar-interview";
    public const string OverrideFileName = "server_override.json";

    [Header("状態（読み取り専用）")]
    [SerializeField] private string foundUrl = "";
    [SerializeField] private string lastResult = "";

    /// <summary>起動時の検出（または上書きファイルの確認）が終わったか。終わるまで最初の通信を待つのに使う。</summary>
    public static bool Settled { get; private set; }

    /// <summary>今探している最中か。</summary>
    public static bool Searching { get; private set; }

    private static ServerDiscovery _instance;
    private static int _consecutiveFailures;
    private static float _lastSearchAt = -999f;

    private const float FirstSearchSeconds = 1.5f;   // 起動時に探す時間
    private const float RetrySearchSeconds = 1.0f;   // 探し直しのときの時間
    private const int FailuresBeforeRetry = 8;       // 何回続けて失敗したら探し直すか（ポーリング 0.25 秒なら約 2 秒〜）
    private const float MinRetryInterval = 5f;       // 探し直しの最短間隔（秒）

    private Task<Found> _task;
    private bool _usingOverride;

    private class Found
    {
        public string url;
        public string from;
        public string error;
    }

    [Serializable]
    private class Reply
    {
        public string service = "";
        public int v;
        public string scheme = "http";
        public int port;
        public string nonce = "";
        public string proof = "";
    }

    [Serializable]
    private class OverrideFile
    {
        public string apiBaseUrl = "";
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void AutoCreate()
    {
        Settled = false;
        Searching = false;
        _consecutiveFailures = 0;
        _lastSearchAt = -999f;
        if (_instance != null) return;
        var go = new GameObject("ServerDiscovery");
        DontDestroyOnLoad(go);
        _instance = go.AddComponent<ServerDiscovery>();
    }

    void Start()
    {
        // ① 上書きファイル（adb で Quest に置いたもの）があれば、それを使って検出はしない
        string ov = ReadOverrideFile();
        if (!string.IsNullOrEmpty(ov))
        {
            _usingOverride = true;
            foundUrl = ov;
            lastResult = "上書きファイルを使用";
            ServerConfig.SetRuntimeBaseUrl(ov, $"上書きファイル {OverrideFileName}");
            Settled = true;
            return;
        }
        if (!ServerConfig.AutoDiscover)
        {
            lastResult = "自動検出しない設定（ServerSettings.json の autoDiscover=false）";
            Debug.Log($"[ServerDiscovery] {lastResult}。接続先: {ServerConfig.ApiBaseUrl}");
            Settled = true;
            return;
        }
        StartSearch(FirstSearchSeconds);
    }

    void Update()
    {
        if (_task == null || !_task.IsCompleted) return;
        Found r = null;
        try { r = _task.Result; }
        catch (Exception e) { r = new Found { error = e.GetBaseException().Message }; }
        _task = null;
        Searching = false;

        if (r != null && !string.IsNullOrEmpty(r.url))
        {
            string url = r.url;
            // Editor で同じ PC のサーバーが見つかった場合は localhost で接続する（今までどおり認証なしで通る）
            if (IsOwnAddress(r.from)) url = url.Replace("//" + r.from + ":", "//127.0.0.1:");
            foundUrl = url;
            lastResult = $"見つかりました（{r.from}）";
            _consecutiveFailures = 0;
            ServerConfig.SetRuntimeBaseUrl(url, $"自動検出: {r.from} が応答");
        }
        else
        {
            lastResult = "見つかりませんでした" + (r != null && !string.IsNullOrEmpty(r.error) ? $"（{r.error}）" : "");
            Debug.LogWarning($"[ServerDiscovery] サーバーが見つかりませんでした{(r?.error != null ? $"（{r.error}）" : "")}。" +
                             $"接続先は {ServerConfig.ApiBaseUrl} のままです。" +
                             "PC でサーバーが起動しているか、同じ Wi-Fi か、PC のファイアウォールで python の UDP が許可されているかを確認してください。");
        }
        Settled = true;
    }

    /// <summary>
    /// サーバーとの通信の成否を知らせる（ExperimentRemoteControl のポーリングから呼ぶ）。
    /// つながらない状態が続いたら探し直す。
    /// </summary>
    public static void ReportRequestResult(bool reachedServer)
    {
        if (reachedServer) { _consecutiveFailures = 0; return; }
        _consecutiveFailures++;
        if (_instance == null || _instance._usingOverride || !ServerConfig.AutoDiscover) return;
        if (_consecutiveFailures < FailuresBeforeRetry || Searching) return;
        if (Time.realtimeSinceStartup - _lastSearchAt < MinRetryInterval) return;
        Debug.Log("[ServerDiscovery] サーバーにつながらない状態が続いているため、探し直します。");
        _instance.StartSearch(RetrySearchSeconds);
    }

    /// <summary>手動で探し直す（Inspector の右クリックメニューから）。</summary>
    [ContextMenu("今すぐ探し直す")]
    public void SearchNow() => StartSearch(RetrySearchSeconds);

    private void StartSearch(float seconds)
    {
        if (Searching) return;
        Searching = true;
        _lastSearchAt = Time.realtimeSinceStartup;
        // Resources の読み込みはメインスレッドで済ませてから、送受信は別スレッドで行う
        string apiKey = ServerConfig.ApiKey;
        int port = ServerConfig.DiscoveryPort;
        Debug.Log($"[ServerDiscovery] LAN 内のサーバーを探しています（UDP {port}）…");
        _task = Task.Run(() => Search(port, apiKey, seconds));
    }

    // ============================================================
    // 送受信（別スレッド）
    // ============================================================
    private static Found Search(int port, string apiKey, float seconds)
    {
        string nonce = Guid.NewGuid().ToString("N");
        byte[] query = Encoding.ASCII.GetBytes($"{Magic} {nonce}");
        var targets = BroadcastTargets();

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        udp.EnableBroadcast = true;
        udp.Client.ReceiveTimeout = 250;

        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        var nextSend = DateTime.UtcNow;
        string lastError = null;

        while (DateTime.UtcNow < deadline)
        {
            if (DateTime.UtcNow >= nextSend)
            {
                // 取りこぼしに備えて 0.4 秒ごとに送り直す
                foreach (var t in targets)
                {
                    try { udp.Send(query, query.Length, new IPEndPoint(t, port)); }
                    catch (Exception e) { lastError = e.Message; }
                }
                nextSend = DateTime.UtcNow.AddSeconds(0.4);
            }

            IPEndPoint from = null;
            byte[] data;
            try { data = udp.Receive(ref from); }
            catch (SocketException) { continue; }   // タイムアウト（まだ返事が無い）
            catch (Exception e) { lastError = e.Message; continue; }

            Reply r;
            try { r = JsonUtility.FromJson<Reply>(Encoding.ASCII.GetString(data)); }
            catch { continue; }
            if (r == null || r.service != Service || r.nonce != nonce || r.port <= 0) continue;

            if (!string.IsNullOrEmpty(apiKey))
            {
                string expected = Proof(apiKey, nonce);
                if (!string.Equals(expected, r.proof ?? "", StringComparison.OrdinalIgnoreCase))
                {
                    Debug.LogWarning($"[ServerDiscovery] {from.Address} が応答しましたが、API トークンが一致しないため使いません。");
                    continue;
                }
            }

            string scheme = r.scheme == "https" ? "https" : "http";
            string host = from.Address.ToString();
            return new Found { url = $"{scheme}://{host}:{r.port}", from = host };
        }
        return new Found { error = lastError };
    }

    private static string Proof(string apiKey, string nonce)
    {
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(apiKey));
        byte[] mac = h.ComputeHash(Encoding.UTF8.GetBytes($"{Service}:{nonce}"));
        var sb = new StringBuilder(mac.Length * 2);
        foreach (byte b in mac) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    /// <summary>送り先：全体ブロードキャスト（255.255.255.255）と、自分のネットワークのブロードキャストアドレス。</summary>
    private static List<IPAddress> BroadcastTargets()
    {
        var list = new List<IPAddress> { IPAddress.Broadcast };
        void Add(IPAddress a)
        {
            if (a != null && !list.Contains(a)) list.Add(a);
        }

        // 各ネットワークのアドレスとサブネットマスクから計算する（Android では取れないことがある）
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    IPAddress mask = null;
                    try { mask = ua.IPv4Mask; } catch { }
                    Add(DirectedBroadcast(ua.Address, mask));
                }
            }
        }
        catch { }

        // 取れなかったときの予備：外向きに使う自分の IP から /24 を仮定する（実際にはパケットは送られない）
        var own = PrimaryLocalAddress();
        if (own != null) Add(DirectedBroadcast(own, null));
        return list;
    }

    private static IPAddress DirectedBroadcast(IPAddress addr, IPAddress mask)
    {
        if (addr == null || IPAddress.IsLoopback(addr)) return null;
        byte[] a = addr.GetAddressBytes();
        if (a.Length != 4 || (a[0] == 169 && a[1] == 254)) return null;
        byte[] m = mask?.GetAddressBytes();
        if (m == null || m.Length != 4 || (m[0] == 0 && m[1] == 0 && m[2] == 0 && m[3] == 0))
            m = new byte[] { 255, 255, 255, 0 };
        var b = new byte[4];
        for (int i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
        return new IPAddress(b);
    }

    private static IPAddress PrimaryLocalAddress()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect("10.255.255.255", 1);   // 接続するだけでは何も送られない。経路から自分の IP を知るため
            return (s.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch { return null; }
    }

    private static bool IsOwnAddress(string ip)
    {
        if (!Application.isEditor && Application.platform != RuntimePlatform.WindowsPlayer) return false;
        if (!IPAddress.TryParse(ip, out var target)) return false;
        if (IPAddress.IsLoopback(target)) return true;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    if (ua.Address.Equals(target)) return true;
        }
        catch { }
        return false;
    }

    // ============================================================
    // 上書きファイル（非常用）
    // ============================================================
    private static string ReadOverrideFile()
    {
        try
        {
            string path = Path.Combine(Application.persistentDataPath, OverrideFileName);
            if (!File.Exists(path)) return null;
            var o = JsonUtility.FromJson<OverrideFile>(File.ReadAllText(path));
            string url = o?.apiBaseUrl?.Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(url)) return null;
            Debug.Log($"[ServerDiscovery] 上書きファイル {path} の接続先を使います: {url}");
            return url;
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[ServerDiscovery] 上書きファイルを読めません: {e.Message}");
            return null;
        }
    }
}
