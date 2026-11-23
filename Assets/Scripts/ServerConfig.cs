using System;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// サーバーの接続先と API トークンを、Git 管理外の設定ファイルから読み込む。
///
/// 設定ファイル: Assets/Resources/ServerSettings.json（.gitignore 済み。ビルドには含まれる）
///   { "apiBaseUrl": "http://192.168.x.x:8001", "apiKey": "（Server/.env の API_TOKEN と同じ値）",
///     "autoDiscover": true, "discoveryPort": 47801 }
/// ・apiBaseUrl が空なら VoiceInterviewClient のインスペクタの値を使う
/// ・ファイルが無ければ認証なしで接続する（このPC上の localhost サーバー向け）
/// ・autoDiscover（省略時 true）: 起動時に同じ LAN のサーバーを UDP で探し、見つかればその IP に接続する
///   （PC の IP が変わっても再ビルド不要。詳細は ServerDiscovery.cs）。見つからなければ apiBaseUrl を使う。
/// トークンをシーンやスクリプトに直接書かないこと（リポジトリに残るため）。
/// </summary>
public static class ServerConfig
{
    [Serializable]
    private class Data
    {
        public string apiBaseUrl = "";
        public string apiKey = "";
        public bool autoDiscover = true;
        public int discoveryPort = 47801;
    }

    private static Data _data;
    private static string _runtimeBaseUrl;   // 自動検出や上書きファイルで決まった接続先（実行中だけ有効）

    private static Data Settings
    {
        get
        {
            if (_data != null) return _data;
            _data = new Data();
            var asset = Resources.Load<TextAsset>("ServerSettings");
            if (asset == null)
            {
                Debug.Log("[ServerConfig] Resources/ServerSettings.json が無いため、認証なし・インスペクタの URL で接続します。");
                return _data;
            }
            try
            {
                JsonUtility.FromJsonOverwrite(asset.text, _data);
                Debug.Log($"[ServerConfig] 設定を読み込みました（URL={(string.IsNullOrEmpty(_data.apiBaseUrl) ? "(インスペクタの値)" : _data.apiBaseUrl)}, " +
                          $"APIキー={(string.IsNullOrEmpty(_data.apiKey) ? "なし" : "あり")}, 自動検出={(_data.autoDiscover ? "する" : "しない")}）");
            }
            catch (Exception e)
            {
                Debug.LogError($"[ServerConfig] ServerSettings.json を読めません: {e.Message}");
            }
            return _data;
        }
    }

    /// <summary>
    /// 今の接続先。自動検出（または Quest 内の上書きファイル）で決まっていればそれ、
    /// 無ければ設定ファイルの値（それも無ければ空）。
    /// </summary>
    public static string ApiBaseUrl => !string.IsNullOrEmpty(_runtimeBaseUrl) ? _runtimeBaseUrl : ConfiguredBaseUrl;

    /// <summary>設定ファイル（ビルド時）で指定された接続先（無ければ空）。</summary>
    public static string ConfiguredBaseUrl => Settings.apiBaseUrl?.Trim().TrimEnd('/') ?? "";

    /// <summary>自動検出を行うか（ServerSettings.json の autoDiscover。省略時 true）。</summary>
    public static bool AutoDiscover => Settings.autoDiscover;

    /// <summary>自動検出に使う UDP ポート（サーバーの DISCOVERY_PORT と揃える）。</summary>
    public static int DiscoveryPort => Settings.discoveryPort > 0 ? Settings.discoveryPort : 47801;

    /// <summary>接続先が実行中に変わったとき（自動検出で見つかったときなど）に呼ばれる。引数は新しい URL。</summary>
    public static event Action<string> BaseUrlChanged;

    /// <summary>実行中の接続先を設定する（ServerDiscovery から呼ぶ。メインスレッドで呼ぶこと）。</summary>
    public static void SetRuntimeBaseUrl(string url, string source)
    {
        url = url?.Trim().TrimEnd('/') ?? "";
        if (string.IsNullOrEmpty(url) || url == _runtimeBaseUrl) return;
        _runtimeBaseUrl = url;
        Debug.Log($"[ServerConfig] 接続先を {url} にしました（{source}）");
        BaseUrlChanged?.Invoke(url);
    }

    /// <summary>API トークン（無ければ空）。</summary>
    public static string ApiKey => Settings.apiKey?.Trim() ?? "";

    /// <summary>"Authorization: Bearer ..." ヘッダーの値（トークンが無ければ null）。</summary>
    public static string AuthorizationHeader => string.IsNullOrEmpty(ApiKey) ? null : "Bearer " + ApiKey;

    /// <summary>リクエストに認証ヘッダーを付ける。</summary>
    public static void Authorize(UnityWebRequest req)
    {
        var header = AuthorizationHeader;
        if (header != null) req.SetRequestHeader("Authorization", header);
    }
}
