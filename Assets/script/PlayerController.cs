using UnityEngine;
using UnityEngine.InputSystem;

// Main Cameraに付ける簡易移動+視点操作(プロトタイプ確認用)
public class PlayerController : MonoBehaviour
{
    public float moveSpeed = 4f;
    public float lookSpeed = 0.1f;

    float pitch;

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

        Vector2 look = mouse.delta.ReadValue() * lookSpeed;
        transform.Rotate(Vector3.up, look.x, Space.World);
        pitch = Mathf.Clamp(pitch - look.y, -89f, 89f);
        transform.localEulerAngles = new Vector3(pitch, transform.localEulerAngles.y, 0f);

        Vector3 move = Vector3.zero;
        if (kb.wKey.isPressed) move += transform.forward;
        if (kb.sKey.isPressed) move -= transform.forward;
        if (kb.aKey.isPressed) move -= transform.right;
        if (kb.dKey.isPressed) move += transform.right;

        transform.position += move.normalized * moveSpeed * Time.deltaTime;
    }
}
