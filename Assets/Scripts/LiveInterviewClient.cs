using System;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/// <summary>
/// Gemini Live 経路の面接クライアント（サーバーの /ws/interview/live とやり取りする）。
///
///   A ボタンを押している間：マイク音声を 16kHz・16bit・mono に変換して少しずつ送る
///   A ボタンを離した時    ：回答終了を通知 → サーバーが次の行動（追質問／次の質問／締め）を決める
///   面接官の音声          ：届いた順に StreamingPcmPlayer で再生（全文の生成を待たない）
///
/// 旧経路（VoiceInterviewClient：録音 → STT → 生成 → TTS を順に待つ）は比較用に残してあり、
/// どちらを使うかは ExperimentConditionManager.audioPipeline でセッション開始前に決める。
/// 同時に2つの経路で録音しないよう、Live 使用中は旧経路の入力を止める。
/// </summary>
[DisallowMultipleComponent]
public class LiveInterviewClient : MonoBehaviour
{
    public enum State { Disconnected, Connecting, Ready, Speaking, Listening, Recording, WaitingResponse, Finished, Error }

    [Header("参照")]
    [Tooltip("マイクを起動している PerfectInterviewer（マイク共有元）")]
    public PerfectInterviewer interviewer;
    [Tooltip("面接官の音声を再生するプレイヤー（出力は VoiceOutput）")]
    public StreamingPcmPlayer player;
    [Tooltip("接続先 URL の取得元（apiBaseUrl）")]
    public VoiceInterviewClient legacyClient;

    [Header("操作")]
    public OVRInput.Button talkButton = OVRInput.Button.One;
    public OVRInput.Controller talkController = OVRInput.Controller.RTouch;
    [Tooltip("回答の入力を受け付けるか")]
    public bool inputEnabled = true;
    [Tooltip("1回の回答の上限（秒）。暴走防止用。回答の途中で切らないよう十分長くする")]
    public float maxAnswerSeconds = 300f;

    [Header("送信")]
    [Tooltip("1回に送る音声の長さ（ミリ秒）")]
    public int chunkMs = 40;

    [Header("状態（読み取り専用）")]
    [SerializeField] private State state = State.Disconnected;
    [SerializeField] private string lastBotText = "";
    [SerializeField] private float lastLatencySec = -1f;   // A ボタンを離してから、面接官の音が鳴り始めるまで

    public State CurrentState => state;
    public bool IsActive => state != State.Disconnected && state != State.Error;
    public bool IsRecording => state == State.Recording;
    public bool IsSpeaking => state == State.Speaking || state == State.WaitingResponse;
    public bool IsFinished => state == State.Finished;
    /// <summary>今答えている質問で、笑顔の反応を出してよいか（失敗・課題の話題では false）。</summary>
    public bool CurrentAllowSmile { get; private set; } = true;
    /// <summary>今答えている質問で、相槌の声を出してよいか（自己紹介では false）。</summary>
    public bool CurrentAllowBackchannel { get; private set; } = true;
    public string CurrentQuestionId { get; private set; } = "";
    /// <summary>この回の面接官の声（サーバーが ready で知らせる。AI／人間と説明する回で変わる）。相槌の音声をこの声に合わせる</summary>
    public string CurrentVoice { get; private set; } = "";
    public string LastBotText => lastBotText;
    public float LastLatencySec => lastLatencySec;

    const int INPUT_RATE = 16000;

    // 通信（受信・送信は別スレッド。Unity の API はメインスレッドの Update でだけ触る）
    private ClientWebSocket _ws;
    private CancellationTokenSource _cts;
    private readonly ConcurrentQueue<(int gen, bool isText, byte[] data)> _inbox = new ConcurrentQueue<(int, bool, byte[])>();
    private int _gen;                      // セッションの世代。前の接続から遅れて届いたものを捨てる
    private readonly ConcurrentQueue<(bool isText, byte[] data)> _outbox = new ConcurrentQueue<(bool, byte[])>();
    private readonly SemaphoreSlim _outSignal = new SemaphoreSlim(0);

    // セッション情報
    private string _sessionStartJson;
    private bool _beginSent;
    private int _answerSeq;
    private string _answerId;
    private float _answerStartTime;
    private float _releaseTime = -1f;
    private int _playingUtterance = -1;
    private bool _playingIsFinal;
    private bool _playbackStartedSent;

    // マイク → 16kHz 変換
    private int _micReadPos;
    private double _resamplePos;           // 入力サンプル上の読み位置（ブロックをまたいで持ち越す）
    private float _prevSample;             // 補間用：直前のブロックの最後のサンプル
    private readonly System.Collections.Generic.List<short> _pcmOut = new System.Collections.Generic.List<short>(4096);
    private float[] _micBuf = new float[0];

    void Reset()
    {
        interviewer = FindObjectOfType<PerfectInterviewer>(true);
        player = FindObjectOfType<StreamingPcmPlayer>(true);
        legacyClient = FindObjectOfType<VoiceInterviewClient>(true);
    }

    void Start()
    {
        if (interviewer == null) interviewer = FindObjectOfType<PerfectInterviewer>(true);
        if (player == null) player = FindObjectOfType<StreamingPcmPlayer>(true);
        if (legacyClient == null) legacyClient = FindObjectOfType<VoiceInterviewClient>(true);
    }

    private string WsUrl
    {
        get
        {
            string b = !string.IsNullOrEmpty(ServerConfig.ApiBaseUrl) ? ServerConfig.ApiBaseUrl
                     : legacyClient != null ? legacyClient.apiBaseUrl : "http://127.0.0.1:8001";
            if (b.StartsWith("https://")) b = "wss://" + b.Substring(8);
            else if (b.StartsWith("http://")) b = "ws://" + b.Substring(7);
            return b.TrimEnd('/') + "/ws/interview/live";
        }
    }

    // ============================================================
    // セッションの開始・終了（ExperimentConditionManager から呼ぶ）
    // ============================================================

    /// <summary>新しい面接を始める。接続 → session_start → 準備完了で面接官が話し始める。</summary>
    public void StartSession(string sessionId, string participantId, int sessionNumber, string conditionId,
                             int questionSet, float totalSeconds)
    {
        StopSession();
        while (_outbox.TryDequeue(out _)) { }   // 前のセッションの送り残しを新しい接続へ送らない
        _sessionStartJson = Json(
            ("type", "session_start"), ("session_id", sessionId), ("participant_id", participantId),
            ("session_number", sessionNumber), ("condition_id", conditionId),
            ("question_set", questionSet), ("total_sec", totalSeconds));
        _beginSent = false;
        _answerSeq = 0;
        lastBotText = "";
        lastLatencySec = -1f;
        state = State.Connecting;
        if (player != null) player.Open();
        _cts = new CancellationTokenSource();
        string url = WsUrl, auth = ServerConfig.AuthorizationHeader;   // Resources の読み込みはメインスレッドで
        var token = _cts.Token;
        int gen = ++_gen;
        Task.Run(() => ConnectLoop(url, auth, gen, token));
        Debug.Log($"[LiveInterview] 接続開始: {url}（{conditionId} / 質問セット {questionSet}）");
    }

    /// <summary>面接を止める（条件終了・中断）。再生・入力・反応を止める。</summary>
    public void StopSession()
    {
        if (_ws != null) Send(Json(("type", "stop")));
        _cts?.Cancel();
        _cts = null;
        _ws = null;
        _gen++;   // 止めた接続から遅れて届くもの（切断のエラーなど）を捨てる
        while (_inbox.TryDequeue(out _)) { }
        _answerId = null;
        _playingUtterance = -1;
        if (player != null) player.CloseOutput();
        if (interviewer != null) interviewer.suppressListening = false;
        if (state != State.Disconnected) Debug.Log("[LiveInterview] 停止");
        state = State.Disconnected;
    }

    /// <summary>固まったときに、再生を止めて回答待ちへ戻す（実験者ページの「アバター復旧」）。</summary>
    public void Recover()
    {
        if (!IsActive) return;
        if (player != null) player.Clear();
        _playingUtterance = -1;
        _answerId = null;
        if (interviewer != null) { interviewer.suppressListening = false; interviewer.EnsureMicRecording(); }
        state = State.Listening;
        Debug.LogWarning("[LiveInterview] 回答待ちへ戻しました。");
    }

    /// <summary>非言語反応の記録をサーバーへ送る（NonverbalReactionController から呼ぶ）。</summary>
    public void SendReaction(string kind, bool executed, string reason)
    {
        if (!IsActive) return;
        Send(Json(("type", "reaction"), ("kind", kind), ("executed", executed), ("reason", reason),
                  ("question_id", CurrentQuestionId), ("t", Math.Round(Time.realtimeSinceStartup, 2))));
    }

    void OnDisable() => StopSession();
    void OnApplicationQuit() => StopSession();

    // ============================================================
    // 毎フレーム
    // ============================================================
    void Update()
    {
        // 受信したメッセージを処理する
        while (_inbox.TryDequeue(out var m))
        {
            if (m.gen != _gen) continue;
            if (m.isText) OnServerMessage(Encoding.UTF8.GetString(m.data));
            else if (_playingUtterance >= 0 && player != null) player.Enqueue(m.data);
        }

        UpdatePlayback();
        UpdateInput();
        if (state == State.Recording) PumpMicrophone(false);
    }

    private void OnServerMessage(string text)
    {
        string type = JsonField(text, "type");
        switch (type)
        {
            case "ready":
                state = State.Ready;
                CurrentVoice = JsonField(text, "voice") ?? "";
                Debug.Log($"[LiveInterview] 準備完了（{JsonField(text, "model")} / {JsonField(text, "voice")}）");
                if (!_beginSent) { _beginSent = true; Send(Json(("type", "begin_interview"))); }
                break;

            case "utterance_start":
                _playingUtterance = JsonInt(text, "utterance_id");
                _playingIsFinal = JsonField(text, "is_final") == "true";
                _playbackStartedSent = false;
                CurrentQuestionId = JsonField(text, "question_id");
                CurrentAllowSmile = JsonField(text, "allow_smile") != "false";
                CurrentAllowBackchannel = JsonField(text, "allow_backchannel") != "false";
                if (player != null) player.BeginUtterance(_playingUtterance);
                // 面接官が話している間は自分の声に反応しない
                if (interviewer != null) interviewer.suppressListening = true;
                state = State.WaitingResponse;
                break;

            case "utterance_end":
                if (JsonField(text, "cancelled") == "true")
                {
                    // 主要質問を逐語で読めなかった発話。残りの音を捨て、サーバーが送る読み直しを待つ
                    if (player != null) player.Clear();
                    _playingUtterance = -1;
                    state = State.WaitingResponse;
                    Debug.LogWarning("[LiveInterview] 面接官の発話が指定の質問と違ったため止めました（読み直します）。");
                    break;
                }
                lastBotText = JsonField(text, "text");
                if (player != null) player.EndUtterance(JsonInt(text, "utterance_id"));
                Debug.Log($"[LiveInterview] 面接官: {lastBotText}");
                break;

            case "answer_ignored":
                Debug.Log($"[LiveInterview] 回答を送らなかった: {JsonField(text, "reason")}");
                if (state == State.Recording || state == State.WaitingResponse) state = State.Listening;
                break;

            case "warning":
                Debug.LogWarning($"[LiveInterview] {JsonField(text, "message")}");
                break;

            case "error":
                Debug.LogError($"[LiveInterview] サーバーのエラー: {JsonField(text, "message")}");
                if (state == State.WaitingResponse || state == State.Speaking)
                {
                    if (player != null) player.Clear();
                    _playingUtterance = -1;
                    if (interviewer != null) interviewer.suppressListening = false;
                    state = State.Listening;
                }
                break;
        }
    }

    private void UpdatePlayback()
    {
        if (_playingUtterance < 0 || player == null) return;

        if (player.Started && !_playbackStartedSent)
        {
            _playbackStartedSent = true;
            state = State.Speaking;
            if (_releaseTime > 0f) lastLatencySec = player.StartedAt - _releaseTime;
            Send(Json(("type", "playback_started"), ("utterance_id", _playingUtterance),
                      ("latency_sec", _releaseTime > 0f ? Math.Round(lastLatencySec, 2) : -1)));
            if (_releaseTime > 0f) Debug.Log($"[LiveInterview] 応答遅延（ボタンを離してから音が出るまで）{lastLatencySec:F2}s");
            _releaseTime = -1f;
        }

        if (player.Finished && _playbackStartedSent)
        {
            Send(Json(("type", "playback_finished"), ("utterance_id", _playingUtterance)));
            _playingUtterance = -1;
            if (interviewer != null) interviewer.suppressListening = false;
            state = _playingIsFinal ? State.Finished : State.Listening;
            if (_playingIsFinal) Debug.Log("[LiveInterview] 面接が終了しました（締めの発話）。");
        }
    }

    // ============================================================
    // 回答の入力（A ボタン）
    // ============================================================
    private void UpdateInput()
    {
        bool down = OVRInput.GetDown(talkButton, talkController);
        bool up = OVRInput.GetUp(talkButton, talkController);
#if UNITY_EDITOR && ENABLE_INPUT_SYSTEM
        var kb = Keyboard.current;
        if (kb != null) { down |= kb.spaceKey.wasPressedThisFrame; up |= kb.spaceKey.wasReleasedThisFrame; }
#endif
        if (down && inputEnabled && state == State.Listening) BeginAnswer();
        if (state == State.Recording && (up || Time.realtimeSinceStartup - _answerStartTime >= maxAnswerSeconds))
            EndAnswer();
    }

    private void BeginAnswer()
    {
        if (interviewer == null || !interviewer.IsMicReady())
        {
            Debug.LogWarning("[LiveInterview] マイクが利用できません。");
            return;
        }
        interviewer.EnsureMicRecording();
        _answerSeq++;
        _answerId = $"a{_answerSeq}";
        _answerStartTime = Time.realtimeSinceStartup;
        _micReadPos = Microphone.GetPosition(interviewer.GetMicName());
        _resamplePos = 0;
        _prevSample = 0f;
        _pcmOut.Clear();
        Send(Json(("type", "answer_start"), ("answer_id", _answerId)));
        state = State.Recording;
    }

    private void EndAnswer()
    {
        PumpMicrophone(true);   // 押している間の最後の音声まで送る
        Send(Json(("type", "answer_end"), ("answer_id", _answerId)));
        _releaseTime = Time.realtimeSinceStartup;
        _answerId = null;
        state = State.WaitingResponse;
    }

    /// <summary>
    /// 共有マイクのリングバッファから、前回の続きを読み出して 16kHz に変換し、チャンクごとに送る。
    /// 毎フレーム読むので、マイクのバッファ長（60秒）より長い回答でも先頭は欠けない。
    /// </summary>
    private void PumpMicrophone(bool flush)
    {
        var clip = interviewer != null ? interviewer.GetMicClip() : null;
        if (clip == null) return;
        int ch = Mathf.Max(1, clip.channels);
        int total = clip.samples;
        int pos = Microphone.GetPosition(interviewer.GetMicName());
        int frames = pos - _micReadPos;
        if (frames < 0) frames += total;
        if (frames > 0)
        {
            if (_micBuf.Length < frames * ch) _micBuf = new float[frames * ch];
            // 折り返しをまたぐ場合は2回に分けて読む
            int first = Mathf.Min(frames, total - _micReadPos);
            var a = new float[first * ch];
            clip.GetData(a, _micReadPos);
            Array.Copy(a, 0, _micBuf, 0, a.Length);
            if (first < frames)
            {
                var b = new float[(frames - first) * ch];
                clip.GetData(b, 0);
                Array.Copy(b, 0, _micBuf, a.Length, b.Length);
            }
            _micReadPos = pos;
            Resample(_micBuf, frames, ch, clip.frequency);
        }

        int chunk = INPUT_RATE * chunkMs / 1000;
        while (_pcmOut.Count >= chunk) SendPcm(chunk);
        if (flush && _pcmOut.Count > 0) SendPcm(_pcmOut.Count);
    }

    /// <summary>線形補間で INPUT_RATE に変換する。読み位置はブロックをまたいで連続させる。</summary>
    private void Resample(float[] src, int frames, int ch, int srcRate)
    {
        double step = (double)srcRate / INPUT_RATE;
        // _resamplePos は「直前のサンプル（_prevSample）を -1 とした」入力上の位置
        while (_resamplePos < frames - 1)
        {
            int i = (int)Math.Floor(_resamplePos);
            float f = (float)(_resamplePos - i);
            float s0 = i < 0 ? _prevSample : Mono(src, i, ch);
            float s1 = Mono(src, i + 1, ch);
            float s = s0 + (s1 - s0) * f;
            _pcmOut.Add((short)Mathf.Clamp(Mathf.RoundToInt(s * 32767f), -32768, 32767));
            _resamplePos += step;
        }
        _prevSample = Mono(src, frames - 1, ch);
        _resamplePos -= frames;
    }

    private static float Mono(float[] src, int frame, int ch)
    {
        if (ch == 1) return src[frame];
        float sum = 0f;
        for (int c = 0; c < ch; c++) sum += src[frame * ch + c];
        return sum / ch;
    }

    private void SendPcm(int samples)
    {
        var bytes = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            short v = _pcmOut[i];
            bytes[i * 2] = (byte)(v & 0xFF);
            bytes[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        _pcmOut.RemoveRange(0, samples);
        _outbox.Enqueue((false, bytes));
        _outSignal.Release();
    }

    // ============================================================
    // WebSocket（別スレッド）
    // ============================================================
    private void Send(string json)
    {
        _outbox.Enqueue((true, Encoding.UTF8.GetBytes(json)));
        _outSignal.Release();
    }

    private async Task ConnectLoop(string url, string auth, int gen, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        if (auth != null) ws.Options.SetRequestHeader("Authorization", auth);
        try
        {
            await ws.ConnectAsync(new Uri(url), ct);
            _ws = ws;
            // session_start を最初に送る（送信キューより先に）
            await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(_sessionStartJson)),
                               WebSocketMessageType.Text, true, ct);
            var sender = Task.Run(() => SendLoop(ws, ct));
            await ReceiveLoop(ws, gen, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (ct.IsCancellationRequested) { }   // 自分で止めたときの切断はエラーにしない
        catch (Exception e)
        {
            Debug.LogError($"[LiveInterview] 通信エラー: {e.Message}");
            _inbox.Enqueue((gen, true, Encoding.UTF8.GetBytes(Json(("type", "error"), ("message", "通信が切れました: " + e.Message)))));
        }
        finally
        {
            try { if (ws.State == WebSocketState.Open) await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); }
            catch { }
            ws.Dispose();
        }
    }

    private async Task SendLoop(ClientWebSocket ws, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            await _outSignal.WaitAsync(ct);
            while (_outbox.TryDequeue(out var m))
                await ws.SendAsync(new ArraySegment<byte>(m.data),
                                   m.isText ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, ct);
        }
    }

    private async Task ReceiveLoop(ClientWebSocket ws, int gen, CancellationToken ct)
    {
        var buf = new byte[16384];
        var msg = new System.IO.MemoryStream();
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            msg.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                // メッセージの末尾まで組み立てる（1回の受信を1メッセージとみなさない）
                r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                msg.Write(buf, 0, r.Count);
            } while (!r.EndOfMessage);
            _inbox.Enqueue((gen, r.MessageType == WebSocketMessageType.Text, msg.ToArray()));
        }
    }

    // ============================================================
    // 小さな JSON ヘルパー（フィールドの読み出しだけに使う）
    // ============================================================
    private static string Json(params (string key, object value)[] fields)
    {
        var sb = new StringBuilder("{");
        for (int i = 0; i < fields.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(fields[i].key).Append("\":");
            object v = fields[i].value;
            if (v == null) sb.Append("null");
            else if (v is string s) sb.Append('"').Append(Escape(s)).Append('"');
            else if (v is bool b) sb.Append(b ? "true" : "false");
            else sb.Append(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture));
        }
        return sb.Append('}').ToString();
    }

    private static string Escape(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                default: if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4")); else sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>トップレベルのフィールドを文字列で返す（文字列はエスケープを戻す。無ければ空）。</summary>
    private static string JsonField(string json, string key)
    {
        string pat = "\"" + key + "\":";
        int i = json.IndexOf(pat, StringComparison.Ordinal);
        if (i < 0) return "";
        i += pat.Length;
        while (i < json.Length && json[i] == ' ') i++;
        if (i >= json.Length) return "";
        if (json[i] == '"')
        {
            var sb = new StringBuilder();
            for (i++; i < json.Length && json[i] != '"'; i++)
            {
                if (json[i] == '\\' && i + 1 < json.Length)
                {
                    char n = json[++i];
                    if (n == 'u' && i + 4 < json.Length) { sb.Append((char)Convert.ToInt32(json.Substring(i + 1, 4), 16)); i += 4; }
                    else sb.Append(n == 'n' ? '\n' : n == 'r' ? '\r' : n == 't' ? '\t' : n);
                }
                else sb.Append(json[i]);
            }
            return sb.ToString();
        }
        int end = json.IndexOfAny(new[] { ',', '}' }, i);
        return (end < 0 ? json.Substring(i) : json.Substring(i, end - i)).Trim();
    }

    private static int JsonInt(string json, string key) =>
        int.TryParse(JsonField(json, key), out int v) ? v : -1;
}
