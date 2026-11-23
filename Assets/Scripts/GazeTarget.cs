using UnityEngine;

/// <summary>
/// 視線の当たり判定（コライダー）に付ける目印。GazeTargetLogger が「どこを見ていたか」の名前として使う。
/// 1本の視線が複数に当たったときは priority が大きいものを採る（目 > 顔 > 体）。
/// 通常は AvatarGazeTargets が実行時に自動で作るので、手で付ける必要はない。
/// </summary>
[DisallowMultipleComponent]
public class GazeTarget : MonoBehaviour
{
    [Tooltip("CSV の target 列に入る名前（eyes / face / body など）")]
    public string label = "face";
    [Tooltip("重なったときの優先度（大きいほど優先）")]
    public int priority = 1;
}
