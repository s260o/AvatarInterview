using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using PupilLabs;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// Pupil Neon の視線（Neon XR Core Package）を受け取り、毎フレーム「アバターの目・顔・体・それ以外のどこを見ていたか」を
/// 判定して、サーバー（Server/gaze_logger.py → logs/gaze/gaze_参加者ID_日時.csv）へ約1秒ごとにまとめて送る。
///
/// ■ 判定のしかた
///   視線（カメラから見た向き。Neon とカメラのずれは Neon XR の config.json の sensorCalibration で補正済み）を
///   ワールドの光線にして、当たったものを調べる。
///   ・AvatarGazeTargets が作る当たり判定（目・顔・体）のうち、優先度が高いもの（目 > 顔 > 体）を target にする
///   ・それより手前に壁・机などの普通のコライダーがあれば、遮られたとして other にする
///   ・何にも当たらなければ none、視線が届いていない（未接続・古い）ときは invalid
///     （Neon の装着中の判定 worn は当てにならない可能性があるため、判定には使わず列に残すだけ）
///   当たり判定とは別に、顔・目・体の中心から視線までの角度（angle_*_deg）も残す。分析で、精度に合わせて判定し直せる。
///
/// ■ 時刻
///   Quest の時計とサーバー PC の時計のずれを /api/time で測り（往復時間が最も短い測定を採用、30 秒ごとに測り直す）、
///   server_utc_ms_est = Quest の UTC + ずれ として、sync_events・Polar H10 と同じ PC の時計に揃える。
///   Neon 自身の時刻（neon_ts_ms）も残す。
///
/// ■ 失敗に備えて
///   サーバーに届かなかった行は持っておき、次の送信でまとめて送る（上限あり）。
///   さらに Quest 内にも控えの CSV を書く（Application.persistentDataPath/gaze_backup_*.csv。adb で取り出せる）。
///
/// シーンへの配置は不要（NeonXR があるシーンでは自動で追加される）。
/// </summary>
[DefaultExecutionOrder(1100)]   // AvatarGazeTargets（1000）が当たり判定を動かした後に判定する
public class GazeTargetLogger : MonoBehaviour
{
    // ===== サーバーへ送る1行（Server/gaze_logger.py の ROW_FIELDS と名前・順番を一致させる） =====
    // JsonUtility は NaN を正しい JSON にできないため、値がないときは -1 などの決まった値を入れる
    [Serializable]
    public class Row
    {
        public long server_utc_ms_est;   // サーバー PC の時計に換算した UTC（ミリ秒）。ずれ未測定なら -1
        public long device_utc_ms;       // Quest の時計の UTC（ミリ秒）
        public float unity_time;         // Time.realtimeSinceStartup
        public int frame;
        public string participant_id;
        public int session_number;       // 1..4（未開始は 0）
        public string condition_id;      // A..D（未開始は -、練習は P）
        public int session_active;       // 1 / 0
        public int practice_active;      // 1 / 0
        public int gaze_valid;           // 視線が使えるか（1 / 0）
        public int gaze_new;             // このフレームで新しい視線を受け取ったか（1 / 0）
        public float gaze_age_ms;        // 最後に視線を受け取ってからの時間（未受信は -1）
        public long neon_ts_ms;          // Neon の時刻（ミリ秒。不明は 0）
        public int neon_rtcp_sync;       // Neon の時刻が同期済みか（1 / 0）
        public int worn;                 // Neon が装着中と判定しているか（1 / 0 / 不明は -1）
        public string target;            // eyes / face / body / other / none / invalid
        public string hit_object;        // 当たったオブジェクトの名前（other のとき何に遮られたか）
        public float hit_dist;           // 当たった距離（m。なければ -1）
        public float angle_eyes_deg;     // 目の中心と視線のなす角（度。なければ -1）
        public float angle_face_deg;
        public float angle_body_deg;
        public float origin_x, origin_y, origin_z;   // 視線の起点（ワールド）
        public float dir_x, dir_y, dir_z;            // 視線の向き（ワールド）
        public float cam_x, cam_y, cam_z;            // 頭（カメラ）の位置
        public float cam_qx, cam_qy, cam_qz, cam_qw; // 頭（カメラ）の向き
        public float head_x, head_y, head_z;         // アバターの顔の中心
        public float clock_offset_ms;    // サーバー時刻 − Quest 時刻（未測定は 0、server_utc_ms_est が -1）
        public float clock_rtt_ms;       // ずれを測ったときの往復時間（未測定は -1）
    }

    [Serializable]
    private class Batch
    {
        public string participant_id;
        public string device;
        public float clock_offset_ms;
        public float clock_rtt_ms;
        public Row[] rows;
    }

    [Serializable]
    private class TimeResponse
    {
        public double server_unix_ms;
    }

    [Header("参照（空なら自動で探す）")]
    public ExperimentConditionManager conditionManager;
    public AvatarGazeTargets targets;
    [Tooltip("視線の基準になるカメラ（空なら Camera.main = CenterEyeAnchor）。Neon XR の GazeDataVisualizer と同じ基準にする")]
    public Transform reference;

    [Header("通信")]
    [Tooltip("空なら ServerSettings.json → VoiceInterviewClient.apiBaseUrl の順に使う")]
    public string apiBaseUrlOverride = "";
    [Tooltip("サーバーへ送る間隔（秒）")]
    public float sendInterval = 1f;
    [Tooltip("時計のずれを測り直す間隔（秒）")]
    public float clockSyncInterval = 30f;
    [Tooltip("サーバーに届かないときに持っておく最大の行数（約 72 行/秒）")]
    public int maxPendingRows = 40000;

    [Header("判定")]
    [Tooltip("光線を飛ばす最大距離（m）")]
    public float maxDistance = 10f;
    [Tooltip("この時間より古い視線は使えないとみなす（ミリ秒）")]
    public float maxGazeAgeMs = 200f;

    [Header("Quest 内の控え")]
    public bool writeLocalBackup = true;

    [Header("状態（読み取り専用）")]
    [SerializeField] private string lastTarget = "-";
    [SerializeField] private float clockOffsetMs;
    [SerializeField] private float clockRttMs = -1f;
    [SerializeField] private int pendingRows;
    [SerializeField] private int sentRows;
    [SerializeField] private string lastSendResult = "";

    private GazeDataProvider _provider;
    private bool _gazeNew;
    private float _lastGazeTime = -1f;
    private Ray _localRay;
    private bool _clockSynced;
    private readonly List<Row> _pending = new List<Row>();
    private bool _sending;
    private StreamWriter _backup;
    private string _backupParticipant;
    private VoiceInterviewClient _voiceClient;
    private readonly RaycastHit[] _hits = new RaycastHit[32];
    private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // NeonXR（ServiceLocator）があるシーンでは自動で有効にする（シーン編集不要）
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void AutoAttach()
    {
        if (FindObjectOfType<GazeTargetLogger>() != null) return;
        if (FindObjectOfType<ServiceLocator>() == null) return;
        var go = new GameObject("GazeLogging");
        go.AddComponent<AvatarGazeTargets>();
        go.AddComponent<GazeTargetLogger>();
    }

    private string ApiBaseUrl
    {
        get
        {
            if (!string.IsNullOrEmpty(apiBaseUrlOverride)) return apiBaseUrlOverride.TrimEnd('/');
            if (!string.IsNullOrEmpty(ServerConfig.ApiBaseUrl)) return ServerConfig.ApiBaseUrl;
            if (_voiceClient != null && !string.IsNullOrEmpty(_voiceClient.apiBaseUrl)) return _voiceClient.apiBaseUrl.TrimEnd('/');
            return "http://127.0.0.1:8001";
        }
    }

    private static long NowUtcMs() => (long)(DateTime.UtcNow - Epoch).TotalMilliseconds;
    private static double NowUtcMsPrecise() => (DateTime.UtcNow - Epoch).TotalMilliseconds;

    void Start()
    {
        if (conditionManager == null) conditionManager = FindObjectOfType<ExperimentConditionManager>();
        // ?? は Unity のオブジェクトの null 判定と相性が悪いので使わない
        if (targets == null) targets = GetComponent<AvatarGazeTargets>();
        if (targets == null) targets = FindObjectOfType<AvatarGazeTargets>();
        if (targets == null) targets = gameObject.AddComponent<AvatarGazeTargets>();
        _voiceClient = FindObjectOfType<VoiceInterviewClient>(true);
        StartCoroutine(ClockSyncLoop());
        StartCoroutine(SendLoop());
    }

    private void TryBindProvider()
    {
        if (_provider != null) return;
        var locator = ServiceLocator.Instance != null ? ServiceLocator.Instance : FindObjectOfType<ServiceLocator>();
        if (locator == null || locator.GazeDataProvider == null) return;
        _provider = locator.GazeDataProvider;
        _provider.gazeDataReady.AddListener(OnGazeDataReady);
        Debug.Log($"[GazeTargetLogger] 視線の受け取りを開始しました（{_provider.GetType().Name}）。送信先: {ApiBaseUrl}/api/gaze/batch");
    }

    private void OnGazeDataReady(GazeDataProvider provider)
    {
        _localRay = provider.GazeRay;   // カメラから見た視線（起点・向き）
        _gazeNew = true;
        _lastGazeTime = Time.realtimeSinceStartup;
    }

    void LateUpdate()
    {
        TryBindProvider();

        Transform cam = reference;
        if (cam == null && Camera.main != null) cam = Camera.main.transform;

        var row = new Row
        {
            device_utc_ms = NowUtcMs(),
            unity_time = Time.realtimeSinceStartup,
            frame = Time.frameCount,
            gaze_new = _gazeNew ? 1 : 0,
            gaze_age_ms = _lastGazeTime < 0 ? -1f : (Time.realtimeSinceStartup - _lastGazeTime) * 1000f,
            worn = -1,
            target = "invalid",
            hit_object = "",
            hit_dist = -1f,
            angle_eyes_deg = -1f,
            angle_face_deg = -1f,
            angle_body_deg = -1f,
            clock_offset_ms = _clockSynced ? clockOffsetMs : 0f,
            clock_rtt_ms = _clockSynced ? clockRttMs : -1f,
        };
        row.server_utc_ms_est = _clockSynced ? row.device_utc_ms + (long)Math.Round(clockOffsetMs) : -1;
        _gazeNew = false;

        FillCondition(row);
        FillNeon(row);

        if (cam != null)
        {
            row.cam_x = cam.position.x; row.cam_y = cam.position.y; row.cam_z = cam.position.z;
            row.cam_qx = cam.rotation.x; row.cam_qy = cam.rotation.y; row.cam_qz = cam.rotation.z; row.cam_qw = cam.rotation.w;
        }
        if (targets != null && targets.Face != null)
        {
            Vector3 h = targets.Face.position;
            row.head_x = h.x; row.head_y = h.y; row.head_z = h.z;
        }

        // worn（装着中の判定）は 11/19 の試し録画で当てにならない可能性があったため、判定には使わず列に残すだけにする
        bool valid = cam != null && _provider != null && row.gaze_age_ms >= 0 && row.gaze_age_ms <= maxGazeAgeMs;
        row.gaze_valid = valid ? 1 : 0;
        if (valid)
        {
            Vector3 origin = cam.TransformPoint(_localRay.origin);
            Vector3 dir = cam.TransformDirection(_localRay.direction).normalized;
            row.origin_x = origin.x; row.origin_y = origin.y; row.origin_z = origin.z;
            row.dir_x = dir.x; row.dir_y = dir.y; row.dir_z = dir.z;
            Classify(origin, dir, row);
        }

        lastTarget = row.target;
        _pending.Add(row);
        if (_pending.Count > maxPendingRows) _pending.RemoveRange(0, _pending.Count - maxPendingRows);
        pendingRows = _pending.Count;
        WriteBackup(row);
    }

    private void FillCondition(Row row)
    {
        if (conditionManager == null)
        {
            row.participant_id = "";
            row.condition_id = "-";
            return;
        }
        row.participant_id = conditionManager.participantId ?? "";
        bool practice = conditionManager.IsPracticeActive;
        row.practice_active = practice ? 1 : 0;
        row.session_active = conditionManager.IsSessionActive ? 1 : 0;
        row.session_number = practice ? 0 : Mathf.Max(0, conditionManager.SessionNumber);
        var c = conditionManager.CurrentCondition;
        row.condition_id = practice ? "P" : (c.HasValue && conditionManager.SessionNumber > 0 ? c.Value.id.ToString() : "-");
    }

    private void FillNeon(Row row)
    {
        if (_provider is NeonGazeDataProvider neon && neon.RTSPClient != null)
        {
            try
            {
                GazeData g = neon.RTSPClient.GazeData;
                row.neon_ts_ms = g.timestampMs;
                row.neon_rtcp_sync = g.rtcpSynchronized ? 1 : 0;
                row.worn = g.worn ? 1 : 0;
            }
            catch (Exception)
            {
                // 接続が切り替わる瞬間などは読めないことがある。その行は不明のまま残す
            }
        }
    }

    private void Classify(Vector3 origin, Vector3 dir, Row row)
    {
        if (targets != null)
        {
            row.angle_eyes_deg = AngleTo(origin, dir, targets.Eyes);
            row.angle_face_deg = AngleTo(origin, dir, targets.Face);
            row.angle_body_deg = AngleTo(origin, dir, targets.Body);
        }

        int n = Physics.RaycastNonAlloc(new Ray(origin, dir), _hits, maxDistance, ~0, QueryTriggerInteraction.Collide);
        float occluderDist = float.MaxValue;
        string occluderName = "";
        GazeTarget best = null;
        float bestDist = -1f;
        Transform ignoreRoot = ServiceLocator.Instance != null ? ServiceLocator.Instance.transform : null;

        for (int i = 0; i < n; i++)
        {
            var h = _hits[i];
            if (h.collider == null) continue;
            if (ignoreRoot != null && h.collider.transform.IsChildOf(ignoreRoot)) continue;   // Neon XR の視線ポインターなど
            var gt = h.collider.GetComponent<GazeTarget>();
            if (gt != null)
            {
                if (best == null || gt.priority > best.priority) { best = gt; bestDist = h.distance; }
            }
            else if (!h.collider.isTrigger && h.distance < occluderDist)
            {
                occluderDist = h.distance;     // 壁・机など（手前にあれば視線が遮られている）
                occluderName = h.collider.name;
            }
        }

        if (best != null && bestDist <= occluderDist + 0.01f)
        {
            row.target = best.label;
            row.hit_object = best.name;
            row.hit_dist = bestDist;
        }
        else if (occluderDist < float.MaxValue)
        {
            row.target = "other";
            row.hit_object = occluderName;
            row.hit_dist = occluderDist;
        }
        else
        {
            row.target = "none";
        }
    }

    private static float AngleTo(Vector3 origin, Vector3 dir, Transform t)
    {
        if (t == null) return -1f;
        Vector3 to = t.position - origin;
        return to.sqrMagnitude < 1e-8f ? -1f : Vector3.Angle(dir, to);
    }

    // ── 時計のずれ ──
    private IEnumerator ClockSyncLoop()
    {
        // 起動時のサーバー自動検出（ServerDiscovery）が終わるまで最大 3 秒待つ
        float t0 = Time.realtimeSinceStartup;
        while (!ServerDiscovery.Settled && Time.realtimeSinceStartup - t0 < 3f) yield return null;
        while (true)
        {
            yield return MeasureClockOffset(8);
            yield return new WaitForSecondsRealtime(_clockSynced ? clockSyncInterval : 3f);
        }
    }

    private IEnumerator MeasureClockOffset(int tries)
    {
        double bestRtt = double.MaxValue, bestOffset = 0;
        for (int i = 0; i < tries; i++)
        {
            using var req = UnityWebRequest.Get($"{ApiBaseUrl}/api/time");
            ServerConfig.Authorize(req);
            req.timeout = 3;
            double t0 = NowUtcMsPrecise();
            yield return req.SendWebRequest();
            double t1 = NowUtcMsPrecise();
            if (req.result != UnityWebRequest.Result.Success) continue;
            TimeResponse res;
            try { res = JsonUtility.FromJson<TimeResponse>(req.downloadHandler.text); }
            catch (Exception) { continue; }
            if (res == null || res.server_unix_ms <= 0) continue;
            double rtt = t1 - t0;
            if (rtt < bestRtt)
            {
                bestRtt = rtt;
                bestOffset = res.server_unix_ms - (t0 + t1) * 0.5;
            }
            yield return new WaitForSecondsRealtime(0.05f);
        }
        if (bestRtt < double.MaxValue)
        {
            bool first = !_clockSynced;
            clockOffsetMs = (float)bestOffset;
            clockRttMs = (float)bestRtt;
            _clockSynced = true;
            if (first) Debug.Log($"[GazeTargetLogger] サーバーとの時計のずれ: {clockOffsetMs:F1} ms（往復 {clockRttMs:F1} ms）");
        }
    }

    // ── 送信 ──
    private IEnumerator SendLoop()
    {
        var wait = new WaitForSecondsRealtime(sendInterval);
        while (true)
        {
            yield return wait;
            if (_sending || _pending.Count == 0) continue;
            yield return SendPending();
        }
    }

    private IEnumerator SendPending()
    {
        _sending = true;
        int count = Mathf.Min(_pending.Count, 2000);   // 溜まっているときは小分けにして送る
        var rows = _pending.GetRange(0, count).ToArray();
        var batch = new Batch
        {
            participant_id = conditionManager != null ? conditionManager.participantId : "",
            device = SystemInfo.deviceModel,
            clock_offset_ms = _clockSynced ? clockOffsetMs : 0f,
            clock_rtt_ms = _clockSynced ? clockRttMs : -1f,
            rows = rows,
        };
        string json = JsonUtility.ToJson(batch);
        using var req = new UnityWebRequest($"{ApiBaseUrl}/api/gaze/batch", "POST");
        req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
        req.downloadHandler = new DownloadHandlerBuffer();
        req.SetRequestHeader("Content-Type", "application/json");
        ServerConfig.Authorize(req);
        req.timeout = 10;
        yield return req.SendWebRequest();
        if (req.result == UnityWebRequest.Result.Success)
        {
            _pending.RemoveRange(0, Mathf.Min(count, _pending.Count));
            sentRows += count;
            lastSendResult = $"OK {count} 行";
        }
        else
        {
            lastSendResult = $"失敗: {req.error}（{_pending.Count} 行を保持）";
            if (sentRows == 0 || Time.frameCount % 600 == 0) Debug.LogWarning($"[GazeTargetLogger] 送信に失敗しました: {req.error}");
        }
        pendingRows = _pending.Count;
        _sending = false;
    }

    // ── Quest 内の控え ──
    private static readonly string[] CsvHeader =
    {
        "server_utc_ms_est", "device_utc_ms", "unity_time", "frame", "participant_id", "session_number", "condition_id",
        "session_active", "practice_active", "gaze_valid", "gaze_new", "gaze_age_ms", "neon_ts_ms", "neon_rtcp_sync", "worn",
        "target", "hit_object", "hit_dist", "angle_eyes_deg", "angle_face_deg", "angle_body_deg",
        "origin_x", "origin_y", "origin_z", "dir_x", "dir_y", "dir_z",
        "cam_x", "cam_y", "cam_z", "cam_qx", "cam_qy", "cam_qz", "cam_qw", "head_x", "head_y", "head_z",
        "clock_offset_ms", "clock_rtt_ms",
    };

    private void WriteBackup(Row r)
    {
        if (!writeLocalBackup) return;
        try
        {
            if (_backup == null || _backupParticipant != r.participant_id)
            {
                _backup?.Dispose();
                string pid = string.IsNullOrEmpty(r.participant_id) ? "unknown" : r.participant_id;
                foreach (char ch in Path.GetInvalidFileNameChars()) pid = pid.Replace(ch, '_');
                string path = Path.Combine(Application.persistentDataPath, $"gaze_backup_{pid}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
                _backup = new StreamWriter(path, true, new UTF8Encoding(false));
                _backup.WriteLine(string.Join(",", CsvHeader));
                _backupParticipant = r.participant_id;
                Debug.Log($"[GazeTargetLogger] Quest 内の控え: {path}");
            }
            var ci = CultureInfo.InvariantCulture;
            string F(float v) => v.ToString("0.#####", ci);
            _backup.WriteLine(string.Join(",", new[]
            {
                r.server_utc_ms_est.ToString(ci), r.device_utc_ms.ToString(ci), F(r.unity_time), r.frame.ToString(ci),
                r.participant_id, r.session_number.ToString(ci), r.condition_id, r.session_active.ToString(ci),
                r.practice_active.ToString(ci), r.gaze_valid.ToString(ci), r.gaze_new.ToString(ci), F(r.gaze_age_ms),
                r.neon_ts_ms.ToString(ci), r.neon_rtcp_sync.ToString(ci), r.worn.ToString(ci),
                r.target, (r.hit_object ?? "").Replace(",", "_"), F(r.hit_dist), F(r.angle_eyes_deg), F(r.angle_face_deg), F(r.angle_body_deg),
                F(r.origin_x), F(r.origin_y), F(r.origin_z), F(r.dir_x), F(r.dir_y), F(r.dir_z),
                F(r.cam_x), F(r.cam_y), F(r.cam_z), F(r.cam_qx), F(r.cam_qy), F(r.cam_qz), F(r.cam_qw),
                F(r.head_x), F(r.head_y), F(r.head_z), F(r.clock_offset_ms), F(r.clock_rtt_ms),
            }));
            if (Time.frameCount % 72 == 0) _backup.Flush();
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[GazeTargetLogger] 控えの CSV に書けません: {e.Message}");
            writeLocalBackup = false;
        }
    }

    void OnApplicationPause(bool paused)
    {
        if (paused) _backup?.Flush();
    }

    void OnDestroy()
    {
        if (_provider != null) _provider.gazeDataReady.RemoveListener(OnGazeDataReady);
        _backup?.Dispose();
        _backup = null;
    }
}
