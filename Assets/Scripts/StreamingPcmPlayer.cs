using System;
using UnityEngine;

/// <summary>
/// サーバーから少しずつ届く面接官の音声（16bit・mono PCM）を、届いた順に再生する。
/// LiveInterviewClient が使う。
///
/// HumanVoiceRelay の再生処理と違い、遅れを詰めるために古い音声を捨てることはしない
/// （生成された質問の単語が欠けるため）。捨てるのは Clear()（中断・条件終了）のときだけ。
///
/// 再生先は VoiceOutput（AvatarLipSync が監視している AudioSource）なので、口も動く。
/// </summary>
[DisallowMultipleComponent]
public class StreamingPcmPlayer : MonoBehaviour
{
    [Tooltip("再生先。AvatarLipSync が監視している VoiceOutput を指定する")]
    public AudioSource output;
    [Tooltip("受信する音声のサンプリングレート（サーバーの Live 出力に合わせる）")]
    public int sampleRate = 24000;
    [Tooltip("鳴らし始める前に溜める量（秒）。小さいほど早く鳴るが途切れやすい")]
    [Range(0.04f, 0.5f)]
    public float prebufferSeconds = 0.12f;
    [Tooltip("バッファの上限（秒）。これを超えたら異常として記録し、受け付けを止める")]
    public float capacitySeconds = 120f;

    /// <summary>再生中の発話 ID（-1 は無し）。</summary>
    public int CurrentUtterance { get; private set; } = -1;
    /// <summary>今の発話の音が実際に鳴り始めたか。</summary>
    public bool Started { get; private set; }
    /// <summary>今の発話を最後まで鳴らし終えたか（サーバーの終了通知を受け、バッファが空になった）。</summary>
    public bool Finished { get; private set; }
    /// <summary>鳴り始めた時刻（Time.realtimeSinceStartup）。</summary>
    public float StartedAt { get; private set; }
    public float BufferedSeconds { get { lock (_lock) return _count / (float)sampleRate; } }

    private float[] _ring;
    private int _read, _count;
    private bool _priming = true;
    private bool _ended;                 // サーバーから発話の終了が届いた
    private volatile bool _startedFlag;  // 音声スレッド → メインスレッド
    private bool _overflowWarned;
    private AudioClip _clip;
    private readonly object _lock = new object();

    void Awake()
    {
        _ring = new float[Mathf.CeilToInt(sampleRate * capacitySeconds)];
    }

    /// <summary>出力先で再生を開始する（セッション開始時に1回）。</summary>
    public void Open()
    {
        if (output == null) { Debug.LogError("[StreamingPcmPlayer] output 未設定"); return; }
        if (_clip == null)
            _clip = AudioClip.Create("LiveInterviewer", sampleRate, 1, sampleRate, true, OnAudioRead);
        output.Stop();
        output.loop = true;
        output.clip = _clip;
        output.Play();
    }

    /// <summary>出力を止める（セッション終了時）。</summary>
    public void CloseOutput()
    {
        Clear();
        if (output != null && output.clip == _clip)
        {
            output.Stop();
            output.loop = false;
            output.clip = null;
        }
    }

    public void BeginUtterance(int utteranceId)
    {
        lock (_lock)
        {
            _read = _count = 0;
            _priming = true;
            _ended = false;
        }
        CurrentUtterance = utteranceId;
        Started = Finished = false;
        _startedFlag = false;
        _overflowWarned = false;
    }

    /// <summary>16bit little-endian PCM を追加する（メインスレッドから呼ぶ）。</summary>
    public void Enqueue(byte[] pcm16)
    {
        if (CurrentUtterance < 0 || pcm16 == null) return;
        lock (_lock)
        {
            int cap = _ring.Length;
            for (int i = 0; i + 1 < pcm16.Length; i += 2)
            {
                if (_count >= cap)
                {
                    if (!_overflowWarned) Debug.LogError("[StreamingPcmPlayer] バッファが一杯になりました（再生が止まっている可能性）");
                    _overflowWarned = true;
                    return;
                }
                short v = (short)(pcm16[i] | (pcm16[i + 1] << 8));
                _ring[(_read + _count) % cap] = v / 32768f;
                _count++;
            }
        }
    }

    /// <summary>サーバーから発話の終了が届いた。残りを鳴らし終えたら Finished になる。</summary>
    public void EndUtterance(int utteranceId)
    {
        if (utteranceId != CurrentUtterance) return;
        lock (_lock) { _ended = true; _priming = false; } // 短い発話でも溜まり待ちで止まらないように
    }

    /// <summary>未再生の音声を捨てる（中断・条件終了・復旧）。</summary>
    public void Clear()
    {
        lock (_lock) { _read = _count = 0; _priming = true; _ended = false; }
        CurrentUtterance = -1;
        Started = false;
        Finished = true;
    }

    void Update()
    {
        if (CurrentUtterance < 0) return;
        if (!Started && _startedFlag)
        {
            Started = true;
            StartedAt = Time.realtimeSinceStartup;
        }
        if (Started && !Finished)
        {
            lock (_lock)
            {
                if (_ended && _count == 0) Finished = true;
            }
        }
    }

    // 音声スレッド
    private void OnAudioRead(float[] data)
    {
        lock (_lock)
        {
            if (_ring == null) { Array.Clear(data, 0, data.Length); return; }
            int cap = _ring.Length;
            int prime = Mathf.CeilToInt(prebufferSeconds * sampleRate);
            if (_priming && _count >= prime) _priming = false;

            for (int i = 0; i < data.Length; i++)
            {
                if (!_priming && _count > 0)
                {
                    data[i] = _ring[_read];
                    _read = (_read + 1) % cap;
                    _count--;
                    _startedFlag = true;
                }
                else
                {
                    data[i] = 0f;
                    // 生成途中で受信が追いつかないときは、少し溜まるまで待ってから再開する
                    if (_count == 0 && !_ended) _priming = true;
                }
            }
        }
    }
}
