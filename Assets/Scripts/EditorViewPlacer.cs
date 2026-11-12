using UnityEngine;

/// <summary>
/// ヘッドセットをつながずに Unity エディタで Play したとき、カメラをアバターの正面・目の高さに置く。
///
/// ヘッドセットが無いと頭の位置が取れず、カメラがカメラリグの原点（床の高さ）に来てしまうため。
/// アバターが机に配置された後（SeatInterviewerAtTable）に1回だけ、カメラリグ全体を動かす。
/// ヘッドセットで動かしているときは何もしない（参加者の実際の位置を優先する）。
///
/// シーンへの配置は不要（SeatInterviewerAtTable があれば、エディタ実行時に自動で追加される）。
/// エディタ実行中は、画面左下のスライダーで距離・高さを調整できる（値はこの PC に保存され、次の Play でも使う）。
/// C キーで置き直し、V キーでスライダーの表示／非表示。
/// </summary>
[DisallowMultipleComponent]
public class EditorViewPlacer : MonoBehaviour
{
    [Tooltip("アバターの頭からカメラまでの水平距離（m）")]
    public float distance = 0.9f;
    [Tooltip("アバターの目の高さに対するカメラの高さの差（m）。0 で目線をそろえる")]
    public float heightOffset = 0.0f;
    [Tooltip("ヘッドセットが接続されているときは動かさない")]
    public bool onlyWithoutHeadset = true;
    [Tooltip("アバターが表示されてから置くまでの待ち時間（秒）。座りのアニメーションの姿勢が落ち着くのを待つ")]
    public float settleSeconds = 0.5f;
    [Tooltip("画面左下に調整用のスライダーを出す（エディタのみ）")]
    public bool showSliders = true;

    // スライダーの範囲
    const float MinDistance = 0.3f, MaxDistance = 2.0f;
    const float MinHeight = -0.3f, MaxHeight = 0.3f;
    // 調整した値を次の Play でも使うための保存先（この PC の PlayerPrefs）
    const string PrefDistance = "EditorViewPlacer.distance";
    const string PrefHeight = "EditorViewPlacer.heightOffset";

    private SeatInterviewerAtTable _seat;
    private bool _placed;
    private string _status = "アバターの配置を待っています…";
    private float _visibleSince = -1f;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void AutoAttach()
    {
        if (!Application.isEditor) return;
        if (FindObjectOfType<EditorViewPlacer>() != null) return;
        var seat = FindObjectOfType<SeatInterviewerAtTable>();
        if (seat != null) seat.gameObject.AddComponent<EditorViewPlacer>();
    }

    void Start()
    {
        distance = PlayerPrefs.GetFloat(PrefDistance, distance);
        heightOffset = PlayerPrefs.GetFloat(PrefHeight, heightOffset);
        _seat = GetComponent<SeatInterviewerAtTable>();
        if (_seat == null) _seat = FindObjectOfType<SeatInterviewerAtTable>();
        if (!Application.isEditor) { enabled = false; return; }
        if (onlyWithoutHeadset && HeadsetActive())
        {
            Debug.Log("[EditorViewPlacer] ヘッドセットが接続されているため、カメラは動かしません。");
            enabled = false;
            return;
        }
        Debug.Log("[EditorViewPlacer] 有効（画面左下にカメラ位置の調整スライダーを表示します）");
    }

    private static bool HeadsetActive() =>
        UnityEngine.XR.XRSettings.isDeviceActive && OVRManager.isHmdPresent;

    void LateUpdate()
    {
        if (_seat == null || _seat.avatar == null) { _status = "SeatInterviewerAtTable のアバターが未設定です"; return; }

#if ENABLE_INPUT_SYSTEM
        var kb = UnityEngine.InputSystem.Keyboard.current;
        if (kb != null && kb.cKey.wasPressedThisFrame) _placed = false;
        if (kb != null && kb.vKey.wasPressedThisFrame) showSliders = !showSliders;
#endif
        // アバターは配置が終わるまで非表示。表示されて姿勢が落ち着いたら一度だけ置く
        if (!_seat.avatar.gameObject.activeInHierarchy) { _visibleSince = -1f; _status = "アバターの配置を待っています…"; return; }
        if (_visibleSince < 0f) _visibleSince = Time.time;
        if (_placed || Time.time - _visibleSince < settleSeconds) return;
        if (Place()) { _placed = true; _status = ""; }
    }

    /// <summary>表示に使っているカメラ。Camera.main が無ければ OVR リグの目のカメラを使う。</summary>
    private static Camera FindCamera()
    {
        if (Camera.main != null) return Camera.main;
        var rig = FindObjectOfType<OVRCameraRig>();
        if (rig != null && rig.centerEyeAnchor != null)
        {
            var c = rig.centerEyeAnchor.GetComponent<Camera>();
            if (c != null) return c;
        }
        return FindObjectOfType<Camera>();
    }

    private bool Place(bool log = true)
    {
        var cam = FindCamera();
        if (cam == null) { _status = "カメラが見つかりません"; return false; }

        Transform avatar = _seat.avatar;
        var anim = avatar.GetComponentInChildren<Animator>();
        Transform head = anim != null ? anim.GetBoneTransform(HumanBodyBones.Head) : null;
        Vector3 headPos = head != null ? head.position : avatar.position + Vector3.up * 1.2f;

        // 体が実際に向いている方向を、左右の肩（上腕の付け根）から求める。
        // ルートの向き（avatar.forward）は、座りのアニメーションで上半身が回るとずれるため使わない
        Vector3 forward = BodyForward(anim, avatar);
        Vector3 eye = headPos + forward * distance + Vector3.up * heightOffset;

        // カメラ自体ではなく、カメラリグ全体を動かす（OVR が毎フレームカメラの位置を上書きするため）
        Transform rig = FindObjectOfType<OVRCameraRig>() is OVRCameraRig r ? r.transform : cam.transform.root;

        // 向き：カメラがアバターの頭を向くよう、リグを鉛直軸まわりに回す
        Vector3 toHead = Vector3.ProjectOnPlane(headPos - eye, Vector3.up);
        if (toHead.sqrMagnitude > 0.0001f)
        {
            Vector3 camFwd = Vector3.ProjectOnPlane(cam.transform.forward, Vector3.up);
            if (camFwd.sqrMagnitude < 0.0001f) camFwd = Vector3.ProjectOnPlane(rig.forward, Vector3.up);
            float yaw = Vector3.SignedAngle(camFwd, toHead, Vector3.up);
            rig.RotateAround(cam.transform.position, Vector3.up, yaw);
        }

        // 位置：カメラが目標の位置に来るよう、リグを平行移動する
        rig.position += eye - cam.transform.position;

        if (log) Debug.Log($"[EditorViewPlacer] ヘッドセット無しのため、カメラをアバターの正面（距離 {distance:F2}m・高さ {heightOffset:+0.00;-0.00;0.00}m）に置きました。左下のスライダーで調整できます。");
        return true;
    }

    // ── 調整用スライダー（エディタのみ）──
    void OnGUI()
    {
        if (!showSliders || GuiVisibility.Hidden) return;
        const int w = 340, h = 150;
        GUILayout.BeginArea(new Rect(12, Screen.height - h - 12, w, h), GUI.skin.box);
        GUILayout.Label("カメラ位置（アバターの正面）　V: 表示切替 / C: 置き直し");
        if (!string.IsNullOrEmpty(_status)) GUILayout.Label("※ " + _status);

        float d = distance, y = heightOffset;
        GUILayout.BeginHorizontal();
        GUILayout.Label($"距離 {d:F2} m", GUILayout.Width(90));
        d = GUILayout.HorizontalSlider(d, MinDistance, MaxDistance);
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        GUILayout.Label($"高さ {y:+0.00;-0.00;0.00} m", GUILayout.Width(90));
        y = GUILayout.HorizontalSlider(y, MinHeight, MaxHeight);
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        if (GUILayout.Button("リセット（0.9 m / 0）")) { d = 0.9f; y = 0f; }
        GUILayout.EndHorizontal();
        GUILayout.EndArea();

        if (!Mathf.Approximately(d, distance) || !Mathf.Approximately(y, heightOffset))
        {
            distance = Mathf.Round(d * 100f) / 100f;
            heightOffset = Mathf.Round(y * 100f) / 100f;
            PlayerPrefs.SetFloat(PrefDistance, distance);
            PlayerPrefs.SetFloat(PrefHeight, heightOffset);
            Place(log: false);   // 動かしたらその場で置き直す
        }
    }

    /// <summary>アバターの体の正面（水平）。肩が取れなければルートの向きを使う。</summary>
    private static Vector3 BodyForward(Animator anim, Transform avatar)
    {
        if (anim != null && anim.isHuman)
        {
            Transform l = anim.GetBoneTransform(HumanBodyBones.LeftUpperArm);
            Transform r = anim.GetBoneTransform(HumanBodyBones.RightUpperArm);
            if (l != null && r != null)
            {
                Vector3 right = Vector3.ProjectOnPlane(r.position - l.position, Vector3.up);
                if (right.sqrMagnitude > 0.0001f)
                {
                    // 右方向 × 上 ＝ 正面（Unity の左手系で +X × +Y = +Z）
                    Vector3 f = Vector3.Cross(right.normalized, Vector3.up).normalized;
                    // 念のため、ルートの向きと逆を向いていたら反転する
                    if (Vector3.Dot(f, avatar.forward) < 0f) f = -f;
                    return f;
                }
            }
        }
        Vector3 rootFwd = Vector3.ProjectOnPlane(avatar.forward, Vector3.up);
        return rootFwd.sqrMagnitude > 0.0001f ? rootFwd.normalized : Vector3.forward;
    }
}
