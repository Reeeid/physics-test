using UnityEngine;
using UnityEngine.InputSystem;

// Playerカプセルの子にしたCameraに付ける。上下視点(pitch)だけを担当する
public class CameraLook : MonoBehaviour
{
    public float lookSpeed = 0.1f;

    float pitch;

    void Update()
    {
        var mouse = Mouse.current;
        if (mouse == null) return;

        pitch = Mathf.Clamp(pitch - mouse.delta.ReadValue().y * lookSpeed, -89f, 89f);
        transform.localEulerAngles = new Vector3(pitch, 0f, 0f);
    }
}
