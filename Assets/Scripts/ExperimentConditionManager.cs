using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

/// <summary>
/// 実験条件マネージャ（2×2・被験者内）。
///   Factor A: 面接官の制御主体についての説明（AI / 人間） … 実験者が口頭で教示（本パネルが台詞を提示）
///   Factor B: 非言語行動（High / Low）                    … EmotionManager.ApplyPreset で一括適用
///
/// 制御方式（controlMode）:
///   AutoAll（既定・2026/10/20 決定）: 4条件すべてを同じ自動プログラム（音声認識→LLM→音声合成）で進行し、
///     AI／人間の違いは教示だけにする。質問・声・非言語動作の規則は AI／人間で共通。
///     資料: 角薫研究所/資料/control_belief_experiment_summary_2026_1020.md
///   WoZ（旧方式）: 人間条件では評価者がアバターを通して肉声で話す。比較・予備用に残してある。
///
/// 4条件：A=AI×High / B=AI×Low / C=人間×High / D=人間×Low
/// 提示順はカウンターバランス（参加者を4群に均等配置）。
/// 各セッション約7分。開始時にサーバーの会話履歴をリセット（/api/reset）。
///
/// ※ 操作パネル(OnGUI)は Editor 限定。実機ビルドでは参加者の視界に評価主体ラベルが
///   映らないよう描画しない。実機では ExperimentRemoteControl 経由で、
///   PC ブラウザ（http://サーバー:8001/experimenter）から実験者が操作する。
/// </summary>
[DisallowMultipleComponent]
public class ExperimentConditionManager : MonoBehaviour
{
    /// <summary>参加者に説明する制御主体（AI／人間）。AutoAll では説明だけが異なる。</summary>
    public enum Evaluator { AI, Human }

    /// <summary>実際の制御方式。</summary>
    public enum ControlMode { AutoAll, WoZ }

    /// <summary>面接官の音声経路。セッション開始前に決め、途中で切り替えない。</summary>
    public enum AudioPipeline { Live, Legacy }

    [Serializable]
    public struct Condition
    {
        public char id;                                   // 'A'..'D'
        public Evaluator evaluator;                        // Factor A
        public VrmExpressionApplier.NonverbalLevel nonverbal; // Factor B
    }

    // ── カウンターバランス（4群の提示順）──
    private static readonly string[] ORDERS =
    {
        "ABDC", // 群1
        "BCAD", // 群2
        "CDBA", // 群3
        "DACB", // 群4
    };

    // ── シード質問（人間条件のオペレータが読み上げる用の表示）──
    //    Server/main.py の QUESTION_SETS と必ず一致させること。
    //    AI条件ではサーバーが同じ文をそのまま発話する。
    private static readonly string[][] SEED_QUESTIONS =
    {
        new[] { "自己紹介をお願いします。",
                "学生時代に最も力を入れたことは何ですか。",
                "そこで直面した課題と、その対処を教えてください。" },
        new[] { "あなたの長所を一つ挙げてください。",
                "それが活きた具体的な経験を教えてください。",
                "逆に、改善したいと感じている点は何ですか。" },
        new[] { "これまでで最も達成感を得た経験は何ですか。",
                "その中であなたが果たした役割を教えてください。",
                "難しかった点を、どのように乗り越えましたか。" },
        new[] { "チームで取り組んだ経験を教えてください。",
                "意見が対立したとき、どうしましたか。",
                "その経験から学んだことを教えてください。" },
    };

    // ── 4条件の定義 ──
    private Dictionary<char, Condition> _map;

    [Header("参照")]
    [Tooltip("非言語プリセットを一括適用する EmotionManager（VrmExpressionApplier）")]
    public VrmExpressionApplier emotionManager;
    [Tooltip("/api/reset を叩くための VoiceInterviewClient（AI条件で使用）")]
    public VoiceInterviewClient voiceClient;
    [Tooltip("人間条件（WoZ）で評価者音声を中継する HumanVoiceRelay")]
    public HumanVoiceRelay humanVoiceRelay;
    [Tooltip("Gemini Live 経路の面接クライアント（未設定なら自動で追加）")]
    public LiveInterviewClient liveClient;

    [Header("参加者設定")]
    public string participantId = "P01";
    [Range(1, 4)]
    [Tooltip("カウンターバランス群（1〜4）。提示順が決まる")]
    public int group = 1;

    [Header("制御方式")]
    [Tooltip("AutoAll: 全条件を同じ自動プログラムで進行し、AI／人間は教示だけ変える（本実験の既定）。\nWoZ: 人間条件は評価者がアバターを通して肉声で話す（旧方式）")]
    public ControlMode controlMode = ControlMode.AutoAll;

    [Header("音声経路")]
    [Tooltip("Live: 回答中から音声を送り、面接官の声を届いた順に再生する（2026/10/25〜・既定）。\nLegacy: 録音 → STT → 生成 → TTS を順に待つ旧経路（比較用）。\n本実験の途中で切り替えないこと")]
    public AudioPipeline audioPipeline = AudioPipeline.Live;

    [Header("セッション")]
    [Tooltip("1セッションの想定長（秒）。既定 420 = 7分")]
    public float sessionSeconds = 420f;
    [Tooltip("予定時間に達したら自動でセッションを終了する。既定 false（回答の途中切りを避け、実験者が手動終了）")]
    public bool autoEndOnTimeUp = false;

    [Header("練習面接（本番前・2026/11/19 追加）")]
    [Tooltip("練習面接の非言語レベル。AI／人間の教示はしない。\n【要確定】どちらのレベルで練習するかは指導教員と決める（全参加者で同じにする）")]
    public VrmExpressionApplier.NonverbalLevel practiceNonverbal = VrmExpressionApplier.NonverbalLevel.Low;
    [Tooltip("練習面接の想定長（秒）。面接官の操作説明＋質問1問・追質問は最大1回（Server/interview_questions.json の practice）")]
    public float practiceSeconds = 140f;

    [Header("操作パネル（Editor のみ表示）")]
    public bool showExperimenterPanel = true;

    [Header("状態（読み取り専用）")]
    [SerializeField] private int currentIndex = -1;    // 0..3。-1 は未開始
    [SerializeField] private bool sessionActive = false;
    [SerializeField] private bool practiceActive = false; // 練習面接中（sessionActive も true になる）
    [SerializeField] private string currentConditionId = "-";

    private float _sessionEndTime;
    private bool _timeUpNotified;
    private DateTime _sessionStartUtc;

    // ── 公開アクセサ ──
    public int SessionNumber => currentIndex + 1;               // 1..4
    public bool IsSessionActive => sessionActive;
    /// <summary>練習面接中か（本番のセッション番号・条件は進めない）。</summary>
    public bool IsPracticeActive => practiceActive;
    /// <summary>練習面接の前に実験者が読み上げる教示（AI／人間には触れない）。</summary>
    public string PracticeInstruction => PRACTICE_INSTRUCTION;
    public string CurrentOrder => ORDERS[Mathf.Clamp(group, 1, 4) - 1];
    public float RemainingSeconds => sessionActive ? Mathf.Max(0f, _sessionEndTime - Time.time) : 0f;
    public int SessionCount => CurrentOrder.Length;
    public bool AllSessionsDone => !sessionActive && currentIndex >= CurrentOrder.Length - 1;
    /// <summary>現在（または直前）のセッションの条件。未開始なら null。</summary>
    public Condition? CurrentCondition =>
        (_map != null && currentIndex >= 0 && currentIndex < CurrentOrder.Length)
            ? _map[CurrentOrder[currentIndex]] : (Condition?)null;
    /// <summary>次に［次のセッション開始］で始まる条件。全セッション完了後は null。
    /// 教示は開始ボタンの前に口頭で読むため、実験者ページに先に出す。</summary>
    public Condition? NextCondition =>
        (_map != null && !sessionActive && currentIndex + 1 < CurrentOrder.Length)
            ? _map[CurrentOrder[currentIndex + 1]] : (Condition?)null;
    public static string EvaluatorDisplayName(Evaluator e) => EvaluatorLabel(e);
    public string InstructionFor(Evaluator e) => InstructionText(e);
    public bool IsAutoAll => controlMode == ControlMode.AutoAll;

    /// <summary>参加者IDと群を設定し、状態を初期化する（セッション実行中は不可）。</summary>
    public bool SetParticipant(string id, int newGroup)
    {
        if (sessionActive)
        {
            Debug.LogWarning("[Experiment] セッション実行中は参加者を変更できません。");
            return false;
        }
        participantId = id;
        group = Mathf.Clamp(newGroup, 1, 4);
        ResetParticipant();
        return true;
    }

    void Reset()
    {
        emotionManager = FindObjectOfType<VrmExpressionApplier>(true);
        voiceClient = FindObjectOfType<VoiceInterviewClient>(true);
        humanVoiceRelay = FindObjectOfType<HumanVoiceRelay>(true);
    }

    void Awake()
    {
        _map = new Dictionary<char, Condition>
        {
            { 'A', new Condition { id = 'A', evaluator = Evaluator.AI,    nonverbal = VrmExpressionApplier.NonverbalLevel.High } },
            { 'B', new Condition { id = 'B', evaluator = Evaluator.AI,    nonverbal = VrmExpressionApplier.NonverbalLevel.Low  } },
            { 'C', new Condition { id = 'C', evaluator = Evaluator.Human, nonverbal = VrmExpressionApplier.NonverbalLevel.High } },
            { 'D', new Condition { id = 'D', evaluator = Evaluator.Human, nonverbal = VrmExpressionApplier.NonverbalLevel.Low  } },
        };
        EnsureLiveComponents();
    }

    /// <summary>Live 経路に必要なコンポーネントを、シーンを編集せずに用意する。</summary>
    private void EnsureLiveComponents()
    {
        if (voiceClient == null) voiceClient = FindObjectOfType<VoiceInterviewClient>(true);
        if (liveClient == null) liveClient = FindObjectOfType<LiveInterviewClient>(true);
        if (liveClient == null) liveClient = gameObject.AddComponent<LiveInterviewClient>();
        var player = FindObjectOfType<StreamingPcmPlayer>(true);
        if (player == null) player = gameObject.AddComponent<StreamingPcmPlayer>();
        // 再生先は旧経路と同じ VoiceOutput（口パクが監視している AudioSource）
        if (player.output == null && voiceClient != null) player.output = voiceClient.audioSource;
        if (liveClient.player == null) liveClient.player = player;
        if (FindObjectOfType<NonverbalReactionController>(true) == null)
            gameObject.AddComponent<NonverbalReactionController>();
    }

    void Start()
    {
        if (emotionManager == null) emotionManager = FindObjectOfType<VrmExpressionApplier>(true);
        if (voiceClient == null) voiceClient = FindObjectOfType<VoiceInterviewClient>(true);
        if (humanVoiceRelay == null) humanVoiceRelay = FindObjectOfType<HumanVoiceRelay>(true);
    }

    void Update()
    {
        if (sessionActive && !_timeUpNotified && Time.time >= _sessionEndTime)
        {
            _timeUpNotified = true;
            Debug.Log(practiceActive
                ? "[Experiment] 練習面接の予定時間に到達しました。区切りの良いところで練習を終了してください。"
                : "[Experiment] 予定時間（約7分）に到達しました。区切りの良いところでセッションを終了してください。");
            if (autoEndOnTimeUp) EndSession();
        }
    }

    // ============================================================
    // セッション制御
    // ============================================================

    /// <summary>新しい参加者用に状態を初期化する。</summary>
    public void ResetParticipant()
    {
        sessionActive = false;
        practiceActive = false;
        currentIndex = -1;
        currentConditionId = "-";
        Debug.Log($"[Experiment] 参加者 {participantId}（群{group}・順 {CurrentOrder}）で初期化しました。");
    }

    /// <summary>カウンターバランス順の次のセッションを開始する。</summary>
    public void StartNextSession() => StartSessionAt(currentIndex + 1);

    /// <summary>指定インデックス（0..3）のセッションを開始する。</summary>
    public void StartSessionAt(int index)
    {
        string order = CurrentOrder;
        if (index < 0 || index >= order.Length)
        {
            Debug.LogWarning($"[Experiment] セッション番号が範囲外です（index={index}）。全 {order.Length} セッション。");
            return;
        }
        if (sessionActive)
        {
            Debug.LogWarning("[Experiment] 実行中のセッションがあります。先に EndSession してください。");
            return;
        }

        currentIndex = index;
        Condition c = _map[order[index]];
        currentConditionId = c.id.ToString();

        ApplyCondition(c);

        _sessionStartUtc = DateTime.UtcNow;
        _sessionEndTime = Time.time + sessionSeconds;
        _timeUpNotified = false;
        sessionActive = true;

        Debug.Log($"[Experiment] ▶ セッション {SessionNumber}/4 開始 — 条件 {c.id}（説明={EvaluatorLabel(c.evaluator)} / 非言語={c.nonverbal} / 制御={controlMode}）");
        Debug.Log($"[Experiment] ★実験者が読み上げる教示: 「{InstructionText(c.evaluator)}」");
        if (IsAutoAll && c.evaluator == Evaluator.Human)
            Debug.Log("[Experiment] 人間と説明する条件です（実際は AI と同じ自動進行）。");
        if (!IsAutoAll && c.evaluator == Evaluator.Human)
        {
            Debug.Log("[Experiment] ⚠ 人間条件です。評価者が映像を観察・採点できる状態にしてから面接を開始してください。");
            Debug.Log("[Experiment] ★評価者が読み上げるシード質問（この順で）:" + SeedQuestionsText());
        }
    }

    /// <summary>
    /// 本番前の練習面接を開始する（Live 経路のみ）。本番のセッション番号・条件は進めない。
    /// 質問は練習用の1問（サーバーの question_set=0）、AI／人間の教示はしない。回答は総評に含めない。
    /// </summary>
    public bool StartPractice()
    {
        if (sessionActive)
        {
            Debug.LogWarning("[Experiment] 実行中のセッションがあります。先に終了してください。");
            return false;
        }
        if (audioPipeline != AudioPipeline.Live || voiceClient == null || liveClient == null)
        {
            Debug.LogWarning("[Experiment] 練習面接は Live 経路でのみ使えます。");
            return false;
        }

        if (emotionManager == null) emotionManager = FindObjectOfType<VrmExpressionApplier>(true);
        if (emotionManager != null) emotionManager.ApplyPreset(practiceNonverbal, applyToOthers: true);
        else Debug.LogError("[Experiment] VrmExpressionApplier が見つからないため非言語プリセットを適用できません。");

        // 人間の音声中継は使わない。旧経路の入力を止め、Live で練習用の質問セット（0）を始める
        if (humanVoiceRelay != null) humanVoiceRelay.StopRelay();
        voiceClient.inputEnabled = false;
        liveClient.StartSession($"{participantId}-practice-{DateTime.UtcNow:HHmmss}", participantId,
                                0, PRACTICE_CONDITION_ID, 0, practiceSeconds);

        _sessionStartUtc = DateTime.UtcNow;
        _sessionEndTime = Time.time + practiceSeconds;
        _timeUpNotified = false;
        practiceActive = true;
        sessionActive = true;
        Debug.Log($"[Experiment] ▶ 練習面接を開始（非言語={practiceNonverbal}・約{practiceSeconds:0}秒）。本番の回数には数えません。");
        Debug.Log($"[Experiment] ★実験者が読み上げる教示: 「{PRACTICE_INSTRUCTION}」");
        return true;
    }

    /// <summary>現在のセッションを終了し、ログを記録する。</summary>
    public void EndSession()
    {
        if (!sessionActive)
        {
            Debug.LogWarning("[Experiment] 実行中のセッションがありません。");
            return;
        }
        sessionActive = false;

        if (practiceActive)
        {
            practiceActive = false;
            if (liveClient != null) liveClient.StopSession();
            LogRow(0, PRACTICE_CONDITION_ID, "-", practiceNonverbal.ToString(), _sessionStartUtc, DateTime.UtcNow);
            Debug.Log("[Experiment] ■ 練習面接を終了しました。");
            return;
        }

        // 人間条件の音声中継・Live の面接が動いていれば止める
        if (humanVoiceRelay != null && humanVoiceRelay.IsRelaying)
            humanVoiceRelay.StopRelay();
        if (liveClient != null) liveClient.StopSession();

        string order = CurrentOrder;
        Condition c = _map[order[currentIndex]];
        LogSession(c, _sessionStartUtc, DateTime.UtcNow);

        Debug.Log($"[Experiment] ■ セッション {SessionNumber}/4 終了 — 条件 {c.id}");
        if (SessionNumber >= order.Length)
            Debug.Log("[Experiment] 全4セッションが完了しました。");
    }

    private void ApplyCondition(Condition c)
    {
        // Factor B: 非言語プリセットを一括適用（PerfectInterviewer・UdpReceiver へ伝播）
        // アバターは配置完了まで非アクティブなので、ここでも非アクティブを含めて探し直す
        if (emotionManager == null) emotionManager = FindObjectOfType<VrmExpressionApplier>(true);
        if (emotionManager != null)
        {
            emotionManager.ApplyPreset(c.nonverbal, applyToOthers: true);
            Debug.Log($"[Experiment] 非言語プリセット {c.nonverbal} を適用しました（{emotionManager.name}）。");
        }
        else
            Debug.LogError("[Experiment] VrmExpressionApplier が見つからないため非言語プリセットを適用できません。");

        // Factor A: AutoAll では AI／人間で同じ自動進行にする（違いは教示だけ）。
        // WoZ のときだけ、人間条件で評価者の肉声に切り替える。
        bool human = !IsAutoAll && (c.evaluator == Evaluator.Human);

        if (voiceClient != null)
        {
            // 人間条件では AI の Hold-to-Talk 入力を止める（参加者は自然に話し、評価者が肉声で応じる）
            voiceClient.inputEnabled = !human;

            if (human)
            {
                // WoZ: AI パイプラインは使わないので、サーバーの履歴だけクリアする
                if (liveClient != null) liveClient.StopSession();
                voiceClient.ResetInterview();
            }
            else if (audioPipeline == AudioPipeline.Live && liveClient != null)
            {
                // Live 経路：旧経路の入力を止め（A ボタンの二重録音を防ぐ）、Live で面接を始める。
                // 質問セットは面接の回（1〜4）で固定。AI／人間のラベルは Live には渡さない。
                voiceClient.inputEnabled = false;
                liveClient.StartSession($"{participantId}-{SessionNumber}-{DateTime.UtcNow:HHmmss}", participantId,
                                        SessionNumber, c.id.ToString(), SessionNumber, sessionSeconds);
            }
            else
            {
                // 旧経路：サーバーが「あいさつ＋シード質問1」を返し、アバターから話し始める。
                voiceClient.StartInterview(SessionNumber, sessionSeconds);
            }
        }
        else
        {
            Debug.LogWarning("[Experiment] voiceClient 未設定のため入力切替・面接開始を行えません。");
        }

        if (humanVoiceRelay != null)
        {
            if (human) humanVoiceRelay.StartRelay();  // 評価者マイク → VoiceOutput
            else humanVoiceRelay.StopRelay();
        }
        else if (human)
        {
            Debug.LogWarning("[Experiment] humanVoiceRelay 未設定のため人間音声を中継できません。");
        }
    }

    // ============================================================
    // 教示テキスト（Factor A）
    // ============================================================

    /// <summary>現在の面接の回に対応するシード質問（人間条件のオペレータ用）。</summary>
    public string[] CurrentSeedQuestions()
    {
        int idx = Mathf.Clamp(SessionNumber - 1, 0, SEED_QUESTIONS.Length - 1);
        return SEED_QUESTIONS[idx];
    }

    private string SeedQuestionsText()
    {
        var qs = CurrentSeedQuestions();
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < qs.Length; i++) sb.Append("  ").Append(i + 1).Append(". ").Append(qs[i]);
        return sb.ToString();
    }

    private static string EvaluatorLabel(Evaluator e) => e == Evaluator.AI ? "AI" : "人間";

    // AutoAll の教示。AI／人間で「誰が面接官を制御しているか」の1文だけが異なり、前後は同一。
    // 文言は指導教員の案（2026/10/20）。評価についての説明は、最初の共通説明で全条件同じに行う
    // （角薫研究所/資料/interview_script_2026_1020.md の 6・7-2）。文言を変えるときは台本も直すこと。
    private const string CONTROL_INSTRUCTION_PREFIX = "では、次の面接を始めます。";
    private const string CONTROL_INSTRUCTION_AI =
        "これから面接を担当するのは、AIによって制御されるアバター面接官です。";
    private const string CONTROL_INSTRUCTION_HUMAN =
        "これから面接を担当するのは、別室からアバターを介して面接する人間の面接官です。";
    private const string CONTROL_INSTRUCTION_SUFFIX = "準備ができたら、右手のAボタンを押して話し始めてください。";

    // 練習面接（本番前）。AI／人間には触れず、操作と「評価しない」ことだけを伝える。台本の 6 と合わせること
    private const string PRACTICE_CONDITION_ID = "P";
    private const string PRACTICE_INSTRUCTION =
        "まず、操作に慣れるための練習を1回行います。最初に面接官から操作の説明がありますので、そのとおりに答えてみてください。練習の回答は評価には含めません。";

    /// <summary>実験者が読み上げる教示。</summary>
    private string InstructionText(Evaluator e) => IsAutoAll
        ? CONTROL_INSTRUCTION_PREFIX + (e == Evaluator.AI ? CONTROL_INSTRUCTION_AI : CONTROL_INSTRUCTION_HUMAN) + CONTROL_INSTRUCTION_SUFFIX
        : WozInstructionText(e);

    /// <summary>旧方式（WoZ）の教示。AI/人間で評価主体だけが異なり、他は同一。</summary>
    private static string WozInstructionText(Evaluator e) => e == Evaluator.AI
        ? "この回の面接では、あなたの回答内容・話し方・声の調子・表情などを、AI（人工知能）が自動で分析し、評価します。準備ができたら、右手のAボタンを押して話し始めてください。"
        : "この回の面接では、あなたの回答内容・話し方・声の調子・表情などを、別室にいる評価者（人）が、映像を通してその場で見て評価します。準備ができたら、右手のAボタンを押して話し始めてください。";

    // ============================================================
    // ログ（CSV）
    // ============================================================

    private void LogSession(Condition c, DateTime startUtc, DateTime endUtc) =>
        LogRow(SessionNumber, c.id.ToString(), c.evaluator.ToString(), c.nonverbal.ToString(), startUtc, endUtc);

    /// <summary>CSV に1行書く。練習面接は session_index=0・condition=P。</summary>
    private void LogRow(int sessionIndex, string conditionId, string label, string nonverbal, DateTime startUtc, DateTime endUtc)
    {
        try
        {
            string dir = Path.Combine(Application.persistentDataPath, "experiment_logs");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"experiment_{participantId}.csv");
            bool isNew = !File.Exists(path);

            using (var sw = new StreamWriter(path, append: true, new UTF8Encoding(true)))
            {
                if (isNew)
                    sw.WriteLine("participant_id,group,order,session_index,condition,label,nonverbal,control_mode,audio_pipeline,start_utc,end_utc,duration_sec");
                double dur = (endUtc - startUtc).TotalSeconds;
                sw.WriteLine($"{participantId},{group},{CurrentOrder},{sessionIndex},{conditionId},{label},{nonverbal},{controlMode},{audioPipeline},{startUtc:o},{endUtc:o},{dur:F1}");
            }
            Debug.Log($"[Experiment] ログ保存: {path}");
        }
        catch (Exception e)
        {
            Debug.LogError($"[Experiment] ログ保存に失敗: {e.Message}");
        }
    }

    // ============================================================
    // 実験者用パネル（Editor のみ）
    // ============================================================
#if UNITY_EDITOR
    void OnGUI()
    {
        if (!showExperimenterPanel || GuiVisibility.Hidden) return;

        GUI.skin.label.richText = true; // <b> タグを太字として描画する

        const int w = 360;
        GUILayout.BeginArea(new Rect(Screen.width - w - 12, 12, w, 320), GUI.skin.box);
        GUILayout.Label("<b>実験条件マネージャ</b>");

        GUILayout.Label($"参加者: {participantId}   群: {group}   順: {CurrentOrder}");

        string order = CurrentOrder;
        if (currentIndex >= 0 && currentIndex < order.Length)
        {
            Condition c = _map != null ? _map[order[currentIndex]] : default;
            GUILayout.Label($"セッション: {SessionNumber} / {order.Length}");
            GUILayout.Label($"条件: <b>{c.id}</b>  説明: <b>{EvaluatorLabel(c.evaluator)}</b>  非言語: <b>{c.nonverbal}</b>  制御: {controlMode}");

            if (sessionActive)
            {
                float rem = RemainingSeconds;
                GUI.color = (rem <= 0f) ? Color.red : Color.white;
                GUILayout.Label($"残り時間: {Mathf.FloorToInt(rem / 60f):00}:{Mathf.FloorToInt(rem % 60f):00}");
                GUI.color = Color.white;
            }

            GUILayout.Space(4);
            GUILayout.Label("読み上げる教示:");
            GUILayout.Label(InstructionText(c.evaluator), GUI.skin.textArea);

            // 人間条件（WoZ）では、評価者が読む質問をその場で確認できるようにする
            if (!IsAutoAll && c.evaluator == Evaluator.Human)
            {
                GUILayout.Space(4);
                GUILayout.Label($"<b>評価者が読む質問（{SessionNumber}回目）</b>");
                var qs = CurrentSeedQuestions();
                for (int i = 0; i < qs.Length; i++)
                    GUILayout.Label($"{i + 1}. {qs[i]}", GUI.skin.textArea);
                GUILayout.Label("※ 各質問のあと、内容を掘り下げる追質問を入れて時間を調整する", GUI.skin.label);
            }
        }
        else
        {
            GUILayout.Label("未開始。［最初のセッション開始］を押してください。");
        }

        GUILayout.Space(6);
        GUILayout.BeginHorizontal();
        if (!sessionActive)
        {
            if (GUILayout.Button(currentIndex < 0 ? "最初のセッション開始" : "次のセッション開始"))
                StartNextSession();
        }
        else
        {
            if (GUILayout.Button("セッション終了")) EndSession();
        }
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        if (!sessionActive && GUILayout.Button("練習面接")) StartPractice();
        if (GUILayout.Button("参加者リセット")) ResetParticipant();
        GUILayout.EndHorizontal();
        if (practiceActive) GUILayout.Label("<b>練習面接中</b>（本番の回数に数えない）");

        GUILayout.EndArea();
    }
#endif
}
