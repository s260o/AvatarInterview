using UnityEngine;

/// <summary>
/// アバターに「目・顔・体」の見えない当たり判定を作り、毎フレームボーンに合わせて動かす（視線の注視判定用）。
///
///   eyes … 両目のあたりの小さい球（目が合っていたかの判定用）
///   face … 頭部全体の球
///   body … 腰から首までのカプセル
///
/// ・トリガー（isTrigger）にして、物理や他の処理に影響しないようにする。
/// ・レイヤーは Ignore Raycast（2）。他のスクリプトの通常のレイキャストには当たらず、
///   GazeTargetLogger だけがこのレイヤーを明示して判定する。
/// ・大きさは Inspector で変えられる。Neon の視線の精度（数度程度のずれ）を考えて、少し大きめにしてある。
///   分析では、当たり判定とは別に「顔・目の中心からの角度」（CSV の angle_* 列）でも判定し直せる。
///
/// シーンへの配置は不要（GazeTargetLogger が自動で追加する）。
/// </summary>
[DefaultExecutionOrder(1000)]   // アニメーションの後（座りのポーズが反映された後）に位置を合わせる
public class AvatarGazeTargets : MonoBehaviour
{
    [Header("対象のアバター（空なら自動で探す）")]
    public Animator avatarAnimator;

    [Header("大きさ（m）")]
    public float eyesRadius = 0.05f;
    public float faceRadius = 0.12f;
    public float bodyRadius = 0.17f;

    [Header("位置の調整（m）")]
    [Tooltip("目の骨がないアバターで、頭の骨から目の中心までの高さ")]
    public float eyesUpFromHead = 0.07f;
    [Tooltip("目の骨がないアバターで、頭の骨から目の中心までの前方向の距離")]
    public float eyesForwardFromHead = 0.08f;
    [Tooltip("頭の骨から顔の球の中心までの高さ")]
    public float faceUpFromHead = 0.06f;
    [Tooltip("頭の骨から顔の球の中心までの前方向の距離")]
    public float faceForwardFromHead = 0.03f;

    [Header("確認用")]
    [Tooltip("当たり判定を半透明で表示する（Editor の Scene ビューのみ）")]
    public bool drawGizmos = true;

    public Transform Eyes => _eyes != null ? _eyes.transform : null;
    public Transform Face => _face != null ? _face.transform : null;
    public Transform Body => _body != null ? _body.transform : null;
    public Transform AvatarRoot => avatarAnimator != null ? avatarAnimator.transform : null;
    public bool Ready => avatarAnimator != null && _head != null;

    private const int IgnoreRaycastLayer = 2;

    private Transform _head, _leftEye, _rightEye, _hips, _neck, _leftArm, _rightArm;
    private SphereCollider _eyes, _face;
    private CapsuleCollider _body;
    private float _nextSearch;

    void LateUpdate()
    {
        if (!Ready)
        {
            if (Time.unscaledTime < _nextSearch) return;
            _nextSearch = Time.unscaledTime + 1f;
            if (!Setup()) return;
        }
        UpdatePoses();
    }

    private bool Setup()
    {
        if (avatarAnimator == null) avatarAnimator = FindAvatarAnimator();
        if (avatarAnimator == null || !avatarAnimator.isHuman) return false;

        _head = avatarAnimator.GetBoneTransform(HumanBodyBones.Head);
        if (_head == null) return false;
        _leftEye = avatarAnimator.GetBoneTransform(HumanBodyBones.LeftEye);
        _rightEye = avatarAnimator.GetBoneTransform(HumanBodyBones.RightEye);
        _hips = avatarAnimator.GetBoneTransform(HumanBodyBones.Hips);
        _neck = avatarAnimator.GetBoneTransform(HumanBodyBones.Neck);
        if (_neck == null) _neck = avatarAnimator.GetBoneTransform(HumanBodyBones.UpperChest);
        if (_neck == null) _neck = avatarAnimator.GetBoneTransform(HumanBodyBones.Chest);
        _leftArm = avatarAnimator.GetBoneTransform(HumanBodyBones.LeftUpperArm);
        _rightArm = avatarAnimator.GetBoneTransform(HumanBodyBones.RightUpperArm);

        // 当たり判定はアバターの子にせず、このオブジェクトの子にして毎フレーム位置を合わせる
        // （アバターのプレハブやボーンの構造を変えないため）
        _eyes = MakeSphere("GazeTarget_eyes", "eyes", 3, eyesRadius);
        _face = MakeSphere("GazeTarget_face", "face", 2, faceRadius);
        _body = MakeCapsule("GazeTarget_body", "body", 1, bodyRadius);

        Debug.Log($"[AvatarGazeTargets] 当たり判定を作りました（アバター: {avatarAnimator.name}、" +
                  $"目の骨: {(_leftEye != null && _rightEye != null ? "あり" : "なし（頭の骨から推定）")}）");
        return true;
    }

    private static Animator FindAvatarAnimator()
    {
        var seat = FindObjectOfType<SeatInterviewerAtTable>();
        if (seat != null && seat.avatar != null)
        {
            var a = seat.avatar.GetComponentInChildren<Animator>();
            if (a != null && a.isHuman) return a;
        }
        var vrm = FindObjectOfType<UniVRM10.Vrm10Instance>();
        if (vrm != null)
        {
            var a = vrm.GetComponentInChildren<Animator>();
            if (a != null && a.isHuman) return a;
        }
        foreach (var a in FindObjectsOfType<Animator>())
            if (a.isHuman && a.GetBoneTransform(HumanBodyBones.Head) != null) return a;
        return null;
    }

    private SphereCollider MakeSphere(string name, string label, int priority, float radius)
    {
        var go = new GameObject(name) { layer = IgnoreRaycastLayer };
        go.transform.SetParent(transform, false);
        var c = go.AddComponent<SphereCollider>();
        c.isTrigger = true;
        c.radius = radius;
        var t = go.AddComponent<GazeTarget>();
        t.label = label;
        t.priority = priority;
        return c;
    }

    private CapsuleCollider MakeCapsule(string name, string label, int priority, float radius)
    {
        var go = new GameObject(name) { layer = IgnoreRaycastLayer };
        go.transform.SetParent(transform, false);
        var c = go.AddComponent<CapsuleCollider>();
        c.isTrigger = true;
        c.radius = radius;
        c.direction = 1; // Y 軸
        var t = go.AddComponent<GazeTarget>();
        t.label = label;
        t.priority = priority;
        return c;
    }

    /// <summary>体の前方向。座りのアニメーションで上半身が回るので、ルートではなく左右の肩から求める。</summary>
    private Vector3 BodyForward()
    {
        Vector3 up = Vector3.up;
        if (_leftArm != null && _rightArm != null)
        {
            Vector3 right = _rightArm.position - _leftArm.position;
            Vector3 f = Vector3.Cross(right, up);
            if (f.sqrMagnitude > 1e-6f) return f.normalized;
        }
        Vector3 rf = avatarAnimator.transform.forward;
        rf.y = 0;
        return rf.sqrMagnitude > 1e-6f ? rf.normalized : Vector3.forward;
    }

    private void UpdatePoses()
    {
        Vector3 fwd = BodyForward();
        Vector3 head = _head.position;

        _face.radius = faceRadius;
        _face.transform.position = head + Vector3.up * faceUpFromHead + fwd * faceForwardFromHead;

        _eyes.radius = eyesRadius;
        _eyes.transform.position = (_leftEye != null && _rightEye != null)
            ? (_leftEye.position + _rightEye.position) * 0.5f
            : head + Vector3.up * eyesUpFromHead + fwd * eyesForwardFromHead;

        if (_hips != null && _neck != null)
        {
            Vector3 a = _hips.position, b = _neck.position;
            Vector3 axis = b - a;
            float len = axis.magnitude;
            _body.transform.position = (a + b) * 0.5f;
            _body.transform.rotation = len > 1e-4f ? Quaternion.FromToRotation(Vector3.up, axis / len) : Quaternion.identity;
            _body.radius = bodyRadius;
            _body.height = len + bodyRadius * 2f;
        }
    }

    void OnDrawGizmos()
    {
        if (!drawGizmos) return;
        if (_eyes != null) { Gizmos.color = new Color(1f, 0.2f, 0.2f, 0.35f); Gizmos.DrawSphere(_eyes.transform.position, _eyes.radius); }
        if (_face != null) { Gizmos.color = new Color(1f, 0.8f, 0.2f, 0.2f); Gizmos.DrawSphere(_face.transform.position, _face.radius); }
        if (_body != null)
        {
            Gizmos.color = new Color(0.2f, 0.6f, 1f, 0.6f);
            Vector3 up = _body.transform.up * (_body.height * 0.5f - _body.radius);
            Gizmos.DrawWireSphere(_body.transform.position + up, _body.radius);
            Gizmos.DrawWireSphere(_body.transform.position - up, _body.radius);
            Gizmos.DrawLine(_body.transform.position + up, _body.transform.position - up);
        }
    }
}
