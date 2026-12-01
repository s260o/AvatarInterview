using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 参加者の発話の「間」に合わせて、面接官アバターの頷きと短い表情を出す。
/// （これまでの「話している間、0.5〜2秒のランダム間隔で頷く」方式の置き換え）
///
/// 方針（角薫研究所/資料/implementation_plan_gemini_live_nonverbal_2026_1025.md 6節）:
///   - 発話の検出は High／Low 共通の閾値で行う。候補も両条件で検出・記録し、実行だけを High に限る
///   - 一定以上話した後に短い無音ができたら、反応の候補を1回だけ作る（同じ無音から再発火しない）
///   - 頷き・表情にはそれぞれ最小間隔を設け、全ての頷きに笑顔を重ねない
///   - 失敗・課題などの話題（allow_smile=false）では笑顔を出さない
///   - 面接官が話している間・回答受付外では反応しない
///   - High では、発話の間にときどき相槌の声（「はい」「うん」など）も返す（2026/10/28 追加。毎回は言わない）
/// 値はすべて実機調整の開始値で、文献で確定した最適値ではない。
/// </summary>
[DisallowMultipleComponent]
public class NonverbalReactionController : MonoBehaviour
{
    [Header("参照")]
    public PerfectInterviewer interviewer;
    public VrmExpressionApplier expressionApplier;
    public LiveInterviewClient liveClient;
    [Tooltip("旧経路（録音 → STT → 生成 → TTS）を使う場合の回答状態の取得元")]
    public VoiceInterviewClient legacyClient;

    [Header("発話の検出（High／Low 共通）")]
    [Tooltip("これを超える音量を「声がある」とみなす")]
    public float speechThreshold = 0.02f;
    [Tooltip("反応の候補を作るのに必要な、直前の候補からの発話の量（秒）")]
    public float minVoicedSeconds = 0.4f;
    [Tooltip("この長さの無音で「発話の間」とみなす（秒）。回答の終了には使わない")]
    public float pauseSeconds = 0.25f;

    [Header("頷き（High のみ実行）")]
    [Tooltip("前回の頷きから次の頷きまでの最小間隔（秒）。頷き1回の動作は約0.45秒")]
    public float nodCooldownSeconds = 1.0f;

    [Header("表情（High のみ実行）")]
    [Tooltip("頷きと同時に笑顔を出す（「わかってくれている」と感じてもらう意図）")]
    public bool smileWithNod = true;
    [Tooltip("頷きと同時に出す表情。許可ラベル（supportive_v2）から選ぶ")]
    public string reactionLabel = "穏やかな笑顔";
    [Tooltip("失敗・課題など、笑顔を控える話題（allow_smile=false）で頷きと同時に出す、控えめな表情")]
    public string gentleReactionLabel = "優しい";
    [Tooltip("頷きと同時の表情を保つ時間（秒）。過ぎたら落ち着いた顔へ戻る")]
    public float expressionHoldSeconds = 3.0f;

    [Header("面接官が話している間（High のみ）")]
    [Tooltip("面接官が話している間（質問・追質問・締め）は笑顔を保つ")]
    public bool smileWhileSpeaking = true;
    public string speakingLabel = "穏やかな笑顔";
    [Tooltip("話し終えた後も笑顔を保つ時間（秒）。過ぎたら落ち着いた顔へ戻る")]
    public float speakingHoldAfterSeconds = 3.0f;

    [Header("相槌の声（High のみ）")]
    [Tooltip("発話の間に、ときどき「はい」「うん」などの相槌を声で返す")]
    public bool backchannelVoice = true;
    [Tooltip("発話の間（反応の候補）ごとに相槌を声に出す確率。毎回は言わない")]
    [Range(0f, 1f)] public float backchannelChance = 0.8f;
    [Tooltip("前の相槌が鳴り終わってから、次の相槌を鳴らせるまでの間（秒）")]
    public float backchannelGapSeconds = 1.0f;
    [Range(0f, 1f)] public float backchannelVolume = 1.0f;
    [Tooltip("相槌の音声。空なら、その回の面接官の声に合わせて Resources/Backchannels/<声の名前> を使う（Server/make_backchannels.py で作る）")]
    public AudioClip[] backchannelClips;
    [Tooltip("面接官の声が分からないとき（旧経路など）に使う相槌のフォルダ名（Resources/Backchannels/<この名前>）")]
    public string defaultBackchannelVoice = "Charon";
    [Tooltip("相槌を鳴らす AudioSource。空なら面接官の声と同じもの（口パクも動く）")]
    public AudioSource backchannelOutput;

    [Header("回答の終わり（前傾の解除）")]
    [Tooltip("録音が終わって前傾が解除されるときに1回頷く（High のみ）")]
    public bool nodOnAnswerEnd = true;
    [Tooltip("これより短い押下（誤操作）では頷かない（秒）")]
    public float minAnswerSecondsForEndNod = 0.4f;

    [Header("状態（読み取り専用）")]
    [SerializeField] private float voicedSinceCandidate;
    [SerializeField] private float silence;
    [SerializeField] private int candidates, nodsExecuted, expressionsExecuted, backchannelsExecuted;

    private float _backchannelEnd = -999f;   // 鳴らしている相槌が終わる時刻
    private int _lastClip = -1;
    private readonly Dictionary<string, AudioClip[]> _clipsByVoice = new Dictionary<string, AudioClip[]>();

    private bool _candidateInThisPause;
    private float _lastNod = -999f;
    private bool _wasAnswering;
    private float _answerStartedAt;
    private bool _wasSpeaking;

    void Reset()
    {
        interviewer = GetComponent<PerfectInterviewer>();
        if (interviewer == null) interviewer = FindObjectOfType<PerfectInterviewer>(true);
        expressionApplier = FindObjectOfType<VrmExpressionApplier>(true);
        liveClient = FindObjectOfType<LiveInterviewClient>(true);
        legacyClient = FindObjectOfType<VoiceInterviewClient>(true);
    }

    void OnEnable()
    {
        if (interviewer == null) interviewer = FindObjectOfType<PerfectInterviewer>(true);
        if (expressionApplier == null) expressionApplier = FindObjectOfType<VrmExpressionApplier>(true);
        if (liveClient == null) liveClient = FindObjectOfType<LiveInterviewClient>(true);
        if (legacyClient == null) legacyClient = FindObjectOfType<VoiceInterviewClient>(true);
        // 旧方式（内部タイマーの頷き）と同時に動かさない
        if (interviewer != null) interviewer.externalNodControl = true;
        if (backchannelVoice && CurrentClips().Length == 0)
            Debug.LogWarning($"[NonverbalReaction] 相槌の音声がありません（Server/make_backchannels.py で Assets/Resources/Backchannels/{defaultBackchannelVoice} に作る）");
    }

    void OnDisable()
    {
        if (interviewer != null)
        {
            interviewer.externalNodControl = false;
            interviewer.SetAnswering(false);
        }
    }

    /// <summary>参加者が回答を入力している最中か（A ボタンを押している間）。</summary>
    private bool IsAnswering =>
        (liveClient != null && liveClient.IsRecording) ||
        (legacyClient != null && legacyClient.CurrentState == VoiceInterviewClient.State.Recording);

    private bool AllowSmile => liveClient == null || !liveClient.IsActive || liveClient.CurrentAllowSmile;

    private bool IsHigh => expressionApplier == null || expressionApplier.currentLevel == VrmExpressionApplier.NonverbalLevel.High;

    /// <summary>面接官の声が実際に鳴っている間か。</summary>
    private bool IsInterviewerSpeaking =>
        (liveClient != null && liveClient.CurrentState == LiveInterviewClient.State.Speaking) ||
        (legacyClient != null && legacyClient.CurrentState == VoiceInterviewClient.State.Speaking);

    void Update()
    {
        if (interviewer == null) return;

        // 面接官が話している間は笑顔を保ち、話し終えたら落ち着いた顔へ戻す（High のみ）
        bool speaking = IsInterviewerSpeaking;
        if (speaking != _wasSpeaking)
        {
            _wasSpeaking = speaking;
            if (expressionApplier != null)
            {
                if (speaking && smileWhileSpeaking && IsHigh)
                {
                    expressionApplier.BeginSustained(speakingLabel, "speaking");
                    Log("expression_speaking", true, "speaking");
                }
                else if (!speaking) expressionApplier.EndSustained(speakingHoldAfterSeconds);
            }
        }

        bool answering = IsAnswering;
        // 前傾は録音している間だけ（PerfectInterviewer.leanWhileAnswering が ON のとき）
        interviewer.SetAnswering(answering);
        if (answering != _wasAnswering)
        {
            if (answering) _answerStartedAt = Time.time;
            else if (nodOnAnswerEnd && Time.time - _answerStartedAt >= minAnswerSecondsForEndNod) AnswerEndNod();
            // 回答の開始・終了で状態をリセットする（前の回答の間で遅れて反応しない）
            voicedSinceCandidate = 0f;
            silence = 0f;
            _candidateInThisPause = true;   // 押した直後の無音を「間」とみなさない
            _wasAnswering = answering;
        }
        if (!answering) return;

        // suppressListening 中は音量が 0 になる（面接官の発話中）。回答受付中は通常 false
        float vol = interviewer.GetLastVolume();
        if (vol > speechThreshold)
        {
            voicedSinceCandidate += Time.deltaTime;
            silence = 0f;
            _candidateInThisPause = false;
            return;
        }

        silence += Time.deltaTime;
        if (_candidateInThisPause || silence < pauseSeconds || voicedSinceCandidate < minVoicedSeconds) return;

        // 発話の間 → 反応の候補（1つの無音区間につき1回）
        _candidateInThisPause = true;
        voicedSinceCandidate = 0f;
        candidates++;
        React();
    }

    /// <summary>録音が終わり、前傾が解除されるときの頷き（「受け取りました」の合図）。</summary>
    private void AnswerEndNod()
    {
        if (!IsHigh) { Log("nod_answer_end", false, "low"); return; }
        if (interviewer.GetIsNodding()) { Log("nod_answer_end", false, "nodding"); return; }
        interviewer.TriggerNod();
        _lastNod = Time.time;
        nodsExecuted++;
        Log("nod_answer_end", true, "answer_end");
        SmileWithNod("answer_end");
    }

    /// <summary>頷きと同時の笑顔。笑顔を控える話題では控えめな表情にする。</summary>
    private void SmileWithNod(string reason)
    {
        if (!smileWithNod || expressionApplier == null) return;
        string label = AllowSmile ? reactionLabel : gentleReactionLabel;
        string applied = expressionApplier.ApplyReaction(label, expressionHoldSeconds, "reaction");
        if (!string.IsNullOrEmpty(applied)) expressionsExecuted++;
        Log("expression", !string.IsNullOrEmpty(applied), AllowSmile ? reason : reason + "_gentle");
    }

    private void React()
    {
        float now = Time.time;
        if (!IsHigh)
        {
            // Low でも候補は記録する（候補数と実行数を分けて比べられるように）
            Log("nod", false, "low");
            Log("expression", false, "low");
            if (backchannelVoice) Log("backchannel", false, "low");
            return;
        }

        Backchannel(now);

        // 頷き（頷くときは同時に笑顔）
        if (now - _lastNod < nodCooldownSeconds) Log("nod", false, "cooldown");
        else if (interviewer.GetIsNodding()) Log("nod", false, "nodding");
        else
        {
            interviewer.TriggerNod();
            _lastNod = now;
            nodsExecuted++;
            Log("nod", true, "pause");
            SmileWithNod("pause");
        }
    }

    /// <summary>発話の間に、ときどき相槌を声で返す（同じ言葉は続けない）。</summary>
    private void Backchannel(float now)
    {
        if (!backchannelVoice) return;
        var clips = CurrentClips();
        if (clips.Length == 0) { Log("backchannel", false, "no_clips"); return; }
        // 自己紹介など、相槌を出さない話題（interview_questions.json の allow_backchannel=false）
        if (liveClient != null && liveClient.IsActive && !liveClient.CurrentAllowBackchannel)
        { Log("backchannel", false, "topic"); return; }
        // 前の相槌が鳴っている間と、鳴り終わってから backchannelGapSeconds の間は鳴らさない
        if (now < _backchannelEnd) { Log("backchannel", false, "playing"); return; }
        if (now < _backchannelEnd + backchannelGapSeconds) { Log("backchannel", false, "gap"); return; }
        if (Random.value > backchannelChance) { Log("backchannel", false, "chance"); return; }
        var output = BackchannelOutput();
        if (output == null) { Log("backchannel", false, "no_output"); return; }

        int i = Random.Range(0, clips.Length);
        if (clips.Length > 1 && i == _lastClip) i = (i + 1 + Random.Range(0, clips.Length - 1)) % clips.Length;
        _lastClip = i;
        _backchannelEnd = now + clips[i].length;
        output.PlayOneShot(clips[i], backchannelVolume);
        backchannelsExecuted++;
        Log("backchannel", true, clips[i].name);
    }

    /// <summary>今の面接官の声に合った相槌の音声（AI／人間と説明する回で声が変わるため）。</summary>
    private AudioClip[] CurrentClips()
    {
        if (backchannelClips != null && backchannelClips.Length > 0) return backchannelClips;   // インスペクタで指定したもの
        string voice = liveClient != null && liveClient.IsActive && !string.IsNullOrEmpty(liveClient.CurrentVoice)
            ? liveClient.CurrentVoice : defaultBackchannelVoice;
        if (!_clipsByVoice.TryGetValue(voice, out var clips))
        {
            clips = Resources.LoadAll<AudioClip>("Backchannels/" + voice);
            _clipsByVoice[voice] = clips;
            if (clips.Length == 0)
                Debug.LogWarning($"[NonverbalReaction] 声 {voice} の相槌の音声がありません（Server/make_backchannels.py --voice {voice}）");
        }
        return clips;
    }

    private AudioSource BackchannelOutput()
    {
        if (backchannelOutput != null) return backchannelOutput;
        if (liveClient != null && liveClient.player != null && liveClient.player.output != null) return liveClient.player.output;
        if (legacyClient != null) return legacyClient.audioSource;
        return null;
    }

    /// <summary>相槌の確率を変える（実験者用ページから。比較テスト用）。</summary>
    public void SetBackchannelChance(float chance)
    {
        backchannelChance = Mathf.Clamp01(chance);
        Log("backchannel_chance", true, backchannelChance.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
    }

    private void Log(string kind, bool executed, string reason)
    {
        if (liveClient != null) liveClient.SendReaction(kind, executed, reason);
    }
}
