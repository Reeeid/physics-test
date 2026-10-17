using UnityEngine;
using UnityEngine.InputSystem;

// Playerカプセル本体に付ける。移動と左右回転(yaw)だけを担当する
// 上下視点(pitch)は子のCameraに付けたCameraLookが担当する
// Rigidbodyなので重力は自動。物を押す強さはmassとaccelerationの組み合わせ(=質量×加速度の力の上限)で決まる
// → 手動で追加の力をかけず、自然な物理の衝突解決だけに任せる(物の質量との釣り合いで押しやすさが決まる)
[RequireComponent(typeof(Rigidbody))]
public class PlayerController : MonoBehaviour
{
    public float moveSpeed = 4f;
    public float lookSpeed = 0.1f;
    public float mass = 15f;
    public float acceleration = 15f; // 目標速度にどれくらいの速さで近づけるか(m/s^2)。瞬間的に上書きしないので衝突の押し負けが働く
    [Tooltip("飛行モード: 重力なしで、Spaceで上昇・Ctrlで下降、何も押さなければその高さで止まる(Fキーで切り替え)")]
    public bool flyMode = true;
    public float verticalSpeed = 4f;

    Rigidbody rb;
    Vector3 inputMove; // Updateで読んだ入力を、FixedUpdateで使うまで保持しておく箱
    float yawInput;
    float verticalInput; // 上昇+1 / 下降-1 / なし0

    void Awake()
    {
        rb = GetComponent<Rigidbody>();
        rb.mass = mass;
        rb.freezeRotation = true; // 衝突で転んだり傾いたりしないようにする。向きは自分のコードだけで変える
        rb.maxDepenetrationVelocity = 2f; // 物に深くめり込んだ時の強制引き離しで暴発的に飛ばないようにする
    }

    void Start()
    {
        Cursor.lockState = CursorLockMode.Locked;
    }

    void Update()
    {
        var kb = Keyboard.current;
        var mouse = Mouse.current;
        if (kb == null || mouse == null) return;

        if (kb.escapeKey.wasPressedThisFrame)
            Cursor.lockState = Cursor.lockState == CursorLockMode.Locked ? CursorLockMode.None : CursorLockMode.Locked;

        yawInput = mouse.delta.ReadValue().x * lookSpeed;

        Vector3 move = Vector3.zero;
        if (kb.wKey.isPressed) move += transform.forward;
        if (kb.sKey.isPressed) move -= transform.forward;
        if (kb.aKey.isPressed) move -= transform.right;
        if (kb.dKey.isPressed) move += transform.right;
        inputMove = move.normalized * moveSpeed;

        if (kb.fKey.wasPressedThisFrame) flyMode = !flyMode;
        verticalInput = 0f;
        if (kb.spaceKey.isPressed) verticalInput += 1f;
        if (kb.leftCtrlKey.isPressed || kb.rightCtrlKey.isPressed) verticalInput -= 1f;
    }

    void FixedUpdate()
    {
        // 左右回転は物理のトルクではなく直接向きを変える(freezeRotationと併用してもここは効く)
        rb.MoveRotation(rb.rotation * Quaternion.Euler(0f, yawInput, 0f));

        // 水平方向を目標速度に向けて、最大加速度の分だけ近づける(即座に上書きしない)
        // → 何かにぶつかって減速させられた場合、次のフレームでも一気には戻らず、押し負けがちゃんと起きる
        Vector3 velocity = rb.linearVelocity;
        Vector3 currentHorizontal = new Vector3(velocity.x, 0f, velocity.z);
        Vector3 newHorizontal = Vector3.MoveTowards(currentHorizontal, inputMove, acceleration * Time.fixedDeltaTime);
        velocity.x = newHorizontal.x;
        velocity.z = newHorizontal.z;

        // 飛行モードでは重力を切り、上下も水平と同じく加速度の上限つきで目標速度に近づける
        rb.useGravity = !flyMode;
        if (flyMode)
            velocity.y = Mathf.MoveTowards(velocity.y, verticalInput * verticalSpeed, acceleration * Time.fixedDeltaTime);

        rb.linearVelocity = velocity;
    }
}
