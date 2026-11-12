using UnityEngine;

/// <summary>
/// 画面上の GUI（OnGUI で描くパネル・スライダー・ログ）をまとめて消す／戻す。
/// H キーで切り替える（動画の撮影用）。各スクリプトの OnGUI は先頭で Hidden を見て描画をやめる。
///
/// シーンへの配置は不要（Play 開始時に自動で追加される）。
/// </summary>
public class GuiVisibility : MonoBehaviour
{
    /// <summary>true の間は、すべての GUI を描かない。</summary>
    public static bool Hidden { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Create()
    {
        Hidden = false;
        var go = new GameObject("[GuiVisibility]");
        go.AddComponent<GuiVisibility>();
        DontDestroyOnLoad(go);
    }

    void Update()
    {
#if ENABLE_INPUT_SYSTEM
        var kb = UnityEngine.InputSystem.Keyboard.current;
        if (kb != null && kb.hKey.wasPressedThisFrame)
        {
            Hidden = !Hidden;
            Debug.Log($"[GuiVisibility] GUI を{(Hidden ? "非表示" : "表示")}にしました（H キーで切り替え）");
        }
#endif
    }
}
