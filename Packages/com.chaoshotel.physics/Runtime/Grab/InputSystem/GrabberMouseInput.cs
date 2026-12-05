using UnityEngine;
using UnityEngine.InputSystem; // 新Input Systemのマウス入力(Mouse.current)を使うため

namespace ChaosHotel.Physics.Grab
{
    // Grabber をマウスで操作する入力。Grabber と同じGameObject(Main Camera)に付ける
    // 左クリックを押したら掴み、離したら手放す(押し続けている間だけ持つ)
    //
    // 入力を Grabber から分けているのは、ゲームパッドや別の操作方法に差し替えられるようにするため。
    // 付け忘れても Grabber の Awake が自動で付けるので、今までのシーンもそのまま動く(起動時に Grabber.DefaultInput に自分を登録する)
    //
    // Input System に頼るのはこのファイルだけなので、別のアセンブリ(ChaosHotel.Physics.InputSystem)に分けてある。
    // Input System が入っていないプロジェクトでは、このアセンブリごと読み込まれない(versionDefines + defineConstraints)
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Grabber))]
    public class GrabberMouseInput : MonoBehaviour
    {
        Grabber grabber;

        // シーンの物の Awake より前に、Grabber が自動で付ける既定の入力として登録する(ゲーム側が別の入力を登録していれば上書きしない)
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void RegisterAsDefault()
        {
            if (Grabber.DefaultInput == null) Grabber.DefaultInput = typeof(GrabberMouseInput);
        }

        void Awake()
        {
            grabber = GetComponent<Grabber>();
        }

        void Update()
        {
            // 無効な Grabber(Camera の無いGameObjectに付いていた等)は、入力を分ける前と同じく何もしない
            if (grabber == null || !grabber.isActiveAndEnabled) return;

            var mouse = Mouse.current;
            if (mouse == null) return; // マウスが認識されていなければ何もしない

            // 狙っているかの判定(と、掴んでいた物が消えた時の後片付け)は、掴む・放すより先に行う
            grabber.UpdateAim();

            if (mouse.leftButton.wasPressedThisFrame) grabber.TryGrab(); // 掴んでいない時だけ掴む(2個目は掴まない。判定は TryGrab の中)
            if (mouse.leftButton.wasReleasedThisFrame) grabber.Release();
        }
    }
}
